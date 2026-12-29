using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudQaObjectStoreTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RealSyncEngineMovesEncryptedBookAndReadingProgressAcrossTwoIndependentQaProfiles(bool safeReclamation, bool loseReclamationResponse)
    {
        const string body = "Synthetic cross-device reading test; no user text.";
        var account = Guid.NewGuid();
        var remote = new DuplexQaFixture { SafeReclamation = safeReclamation, LoseReclamationResponse = loseReclamationResponse };
        using var httpA = CreateAccountClient(account, remote.VpsAsync);
        using var httpB = CreateAccountClient(account, remote.VpsAsync);
        var pathsA = AccountRegionPaths.ForRegion(new(Path.Combine(_root, "a")), AccountRegion.International);
        var pathsB = AccountRegionPaths.ForRegion(new(Path.Combine(_root, "b")), AccountRegion.International);
        var protector = new TestHelpers.PlaintextSecretProtector();
        using var accountsA = new AccountService(pathsA, protector, httpA, dataRegion: AccountRegion.International);
        using var accountsB = new AccountService(pathsB, protector, httpB, dataRegion: AccountRegion.International);
        var accountA = await LoginAsync(accountsA);
        var accountB = await LoginAsync(accountsB);
        var registryA = SyncProviderRegistry.CreateDefault().Register(new FixtureFactory(accountsA, remote, Path.Combine(_root, "cache-a")));
        var registryB = SyncProviderRegistry.CreateDefault().Register(new FixtureFactory(accountsB, remote, Path.Combine(_root, "cache-b")));
        var engineA = new S3SyncService(pathsA, protector, accountsA, AccountRegion.International, AllowAllDeviceFeatureAccess.Instance, registryA);
        var engineB = new S3SyncService(pathsB, protector, accountsB, AccountRegion.International, AllowAllDeviceFeatureAccess.Instance, registryB);
        var libraryA = new SqliteBookLibraryService(pathsA, new BookMetadataService());
        var libraryB = new SqliteBookLibraryService(pathsB, new BookMetadataService());
        var readerA = new ReaderDataService(pathsA);
        var readerB = new ReaderDataService(pathsB);
        await libraryA.InitializeAsync();
        await libraryB.InitializeAsync();
        await readerA.InitializeAsync();
        await readerB.InitializeAsync();
        var bookPath = Path.Combine(_root, "synthetic-worker-reading.txt");
        await File.WriteAllTextAsync(bookPath, body);
        await libraryA.ImportAsync([bookPath]);
        var bookA = Assert.Single(await libraryA.SearchAsync());
        var fileA = Assert.Single(bookA.Files);
        await readerA.SaveProgressAsync(new(bookA.Id, fileA.Id, "chapter1", null, 0, 17, 61, 0, DateTimeOffset.UtcNow));

        var settingsA = Enabled(accountA) with { DownloadBookFilesOnSync = true };
        var settingsB = Enabled(accountB) with { DownloadBookFilesOnSync = true };
        const string deviceA = "01bf73c239ab4a27abad4a1719b218d1";
        const string deviceB = "01bf73c239ab4a27abad4a1719b218d2";
        await engineA.SaveSettingsAsync(deviceA, settingsA);
        await engineB.SaveSettingsAsync(deviceB, settingsB);
        Assert.False((await engineA.SyncAsync(deviceA, settingsA)).IsPartial);
        Assert.All(remote.Published, row =>
        {
            Assert.StartsWith("regions/international/libzora/", row.Key);
            Assert.DoesNotContain(body, Encoding.UTF8.GetString(row.Value.Payload));
            Assert.True(row.Value.Payload.AsSpan().StartsWith("LIBZORA-SYNC1"u8)
                || row.Value.Payload.AsSpan().StartsWith("LIBZORA-SYNC3"u8));
        });

        var uniqueBlobs = remote.Published.Keys.Where(key => key.Contains("/objects/encrypted/", StringComparison.Ordinal)).Order().ToArray();
        Assert.NotEmpty(uniqueBlobs);
        var received = await engineB.SyncAsync(deviceB, settingsB);
        Assert.False(received.IsPartial, received.Warning);
        Assert.Equal(1, received.BooksAdded);
        Assert.Equal(1, received.FilesDownloaded);
        var fileB = Assert.Single(Assert.Single(await libraryB.SearchAsync()).Files);
        var local = await engineB.EnsureBookFileDownloadedAsync(deviceB, settingsB, fileB);
        using (var epub = ZipFile.OpenRead(local))
        {
            var chapters = new StringBuilder();
            foreach (var entry in epub.Entries.Where(item => item.Name.EndsWith(".xhtml", StringComparison.Ordinal)))
            {
                using var chapter = new StreamReader(entry.Open());
                chapters.Append(await chapter.ReadToEndAsync());
            }
            Assert.Contains(body, chapters.ToString());
        }
        await accountsB.GetOfficialCloudStorageAsync();
        Assert.Equal(61, (await readerB.GetProgressAsync(fileB.Id))!.ProgressPercent);
        Assert.Equal(uniqueBlobs, remote.Published.Keys.Where(key => key.Contains("/objects/encrypted/", StringComparison.Ordinal)).Order().ToArray());
        if (safeReclamation)
        {
            // B stays offline with a pre-purge snapshot. A publishes the terminal fence,
            // retires the fully subsumed snapshot and reclaims its now-unreferenced body.
            await libraryA.DeleteAsync(bookA.Id);
            await libraryA.PurgeTrashItemAsync(Assert.Single(await libraryA.GetTrashItemsAsync()).Id);
            var reclaimed = await engineA.SyncAsync(deviceA, settingsA);
            Assert.Equal(loseReclamationResponse, reclaimed.IsPartial);
            if (loseReclamationResponse) Assert.False((await engineA.SyncAsync(deviceA, settingsA)).IsPartial);
            Assert.True(remote.Reclaims > 0);
            Assert.DoesNotContain(remote.Published.Keys, key => key.Contains("/objects/encrypted/", StringComparison.Ordinal));
            Assert.False((await engineB.SyncAsync(deviceB, settingsB)).IsPartial);
            Assert.Empty(await libraryB.SearchAsync());
            Assert.DoesNotContain(remote.Published.Keys, key => key.Contains("/objects/encrypted/", StringComparison.Ordinal));
        }
    }

    private sealed class FixtureFactory(AccountService accounts, DuplexQaFixture remote, string cache)
        : ISyncProviderFactory
    {
        public SyncProviderDescriptor Descriptor { get; } = new(SyncProvider.Custom,
            OfficialCloudQaProviderFactory.ProviderId, OfficialCloudQaProviderFactory.DisplayLabel,
            new(SupportsRangeRead: true, MaxConcurrentRequests: 2, MaxObjectBytes: OfficialCloudWorkerUpload.MaxObjectBytes));

        public ISyncObjectStore Create(S3SyncSettings settings)
        {
            var store = new OfficialCloudQaObjectStore(accounts, settings, cache, new(), new Handler(remote.ReadAsync), new Handler(remote.WorkerAsync));
            // The fixture represents a verified new capability without opening a production service.
            typeof(OfficialCloudQaObjectStore).GetField("_safeReclamation", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .SetValue(store, remote.SafeReclamation);
            return store;
        }

        public string BuildStorageIdentity(S3SyncSettings settings) => "test-qa|" + settings.AccountUserId.ToString("N");
        public bool IsSameRemoteDirectory(S3SyncSettings left, S3SyncSettings right) => left.AccountUserId == right.AccountUserId;
    }

    private sealed class DuplexQaFixture(bool sandbox = true)
    {
        public bool SafeReclamation { get; init; }
        public string? ProtectedHead { get; set; }
        public bool LoseReclamationResponse { get; set; }
        public int Reclaims { get; private set; }
        public Dictionary<string, string[]> References { get; } = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, string[]> _references = new();
        private string Revision => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join("\n", Published.OrderBy(item => item.Key).Select(item => item.Key + item.Value.ETag)) + "|" +
            string.Join("\n", _pending.Where(item => !item.Value.Ready).OrderBy(item => item.Key).Select(item => item.Key)))));
        public bool RestrictToReads { get; set; }
        public int Admissions { get; private set; }
        public int SnapshotReads { get; private set; }
        private Guid ExportId { get; } = Guid.NewGuid();
        private DateTimeOffset BetaDeadline { get; } = DateTimeOffset.UtcNow.AddHours(2);
        public int RetainedDays { get; set; }
        public int ReminderDay { get; set; }
        public Guid ReminderId { get; } = Guid.NewGuid();
        public DateTimeOffset RetentionStart { get; set; } = DateTimeOffset.UtcNow.AddHours(-3);
        public string RetentionState { get; set; } = "readonly";
        public bool Offering { get; set; } = true;
        public string? Plan { get; set; } = "trial";
        public long SyncGeneration { get; set; }
        public int DeltaProtocol { get; set; }
        public long DeltaCursor { get; set; }
        public string? ExpectedCommitId { get; set; }
        public string? FailHeadKey { get; set; }
        public int DeltaRequests;
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? DeltaHandler { get; set; }
        public ConcurrentQueue<string> UploadReferenceBodies { get; } = new();
        public ConcurrentQueue<string> CleanupDeleteBodies { get; } = new();
        public ConcurrentDictionary<string, Stored> Published { get; } = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<Guid, Pending> _pending = new();

        internal record Stored(Guid Version, byte[] Payload)
        {
            public string ETag => $"\"{Version:N}\"";
        }
        internal int CapabilityRequests, UploadStatusRequests, BlobListingRequests;
        private sealed record Pending(string Key, long Bytes, string? IfMatch)
        {
            public ConcurrentDictionary<int, byte[]> Parts { get; } = new();
            public bool Ready { get; set; }
        }

        internal async Task<HttpResponseMessage> VpsAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(new Uri(OfficialCloudEndpoints.Control(sandbox)).Host, request.RequestUri!.Host);
            Assert.Equal(AccountServerEndpoints.IsFullBetaBuild, request.Headers.Contains("X-Libzora-Full-Beta"));
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Null(Sample(request));
            var path = request.RequestUri.AbsolutePath;
            if (path == "/api/cloud-sync/status") Interlocked.Increment(ref CapabilityRequests);
            if (path == "/api/cloud-sync/uploads/status") Interlocked.Increment(ref UploadStatusRequests);
            var query = request.RequestUri.Query;
            Assert.Equal(RestrictToReads && path is "/api/cloud-sync/objects" or "/api/cloud-sync/object",
                request.Headers.Contains("X-Libzora-Retention-Export"));
            if (SafeReclamation && path == "/api/cloud-sync/cleanup/list")
                return Reply(new { revision = Revision, objects = Published.OrderBy(x => x.Key).Select(x =>
                    new { key = x.Key, bytes = x.Value.Payload.LongLength, modifiedAt = DateTimeOffset.UtcNow,
                        eTag = x.Value.ETag, @protected = x.Key == ProtectedHead }).ToArray() });
            if (SafeReclamation && path == "/api/cloud-sync/cleanup/delete")
            {
                var raw = await request.Content!.ReadAsStringAsync(token);
                CleanupDeleteBodies.Enqueue(raw);
                using var cleanupRequest = JsonDocument.Parse(raw);
                var root = cleanupRequest.RootElement;
                if (DeltaProtocol == 7)
                {
                    Assert.Equal(new[] { "keys", "protocol", "revision" },
                        root.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
                    Assert.Equal(7, root.GetProperty("protocol").GetInt32());
                }
                else
                {
                    Assert.Equal(new[] { "keys", "revision" },
                        root.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
                    Assert.False(root.TryGetProperty("protocol", out _));
                }
                var dto = root.Deserialize(CloudReclamationJson.Default.CloudDeleteWire)!;
                Assert.Equal(Revision, dto.Revision);
                Assert.DoesNotContain(_pending, item => !item.Value.Ready);
                Assert.DoesNotContain(References.Where(item => !dto.Keys.Contains(item.Key)).SelectMany(item => item.Value), key => dto.Keys.Contains(key));
                foreach (var key in dto.Keys) { Published.TryRemove(key, out _); References.Remove(key); }
                Reclaims++;
                if (LoseReclamationResponse) { LoseReclamationResponse = false; throw new IOException("synthetic lost reclamation response"); }
                return Reply(new { revision = Revision });
            }
            if (SafeReclamation && path == "/api/cloud-sync/uploads/references")
            {
                var raw = await request.Content!.ReadAsStringAsync(token);
                UploadReferenceBodies.Enqueue(raw);
                using var referenceRequest = JsonDocument.Parse(raw);
                var root = referenceRequest.RootElement;
                if (DeltaProtocol == 7)
                {
                    Assert.Equal(new[] { "commitId", "compatible", "protocol", "references", "uploadId" },
                        root.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
                    Assert.Equal(7, root.GetProperty("protocol").GetInt32());
                    var commitId = root.GetProperty("commitId").GetString();
                    Assert.Matches("^[0-9a-f]{32}$", commitId);
                    if (ExpectedCommitId is not null) Assert.Equal(ExpectedCommitId, commitId);
                }
                else
                {
                    Assert.Equal(new[] { "compatible", "references", "uploadId" },
                        root.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
                    Assert.False(root.TryGetProperty("protocol", out _));
                    Assert.False(root.TryGetProperty("commitId", out _));
                }
                var dto = root.Deserialize(CloudReclamationJson.Default.CloudReferencesWire)!;
                Assert.True(dto.Compatible);
                Assert.All(dto.References, key => Assert.True(Published.ContainsKey(key)));
                _references[dto.UploadId] = dto.References;
                return new(HttpStatusCode.NoContent);
            }
            if (RetainedDays != 0 && path == "/api/cloud-sync/status")
            {
                var retained = new Dictionary<string, object?>
                {
                    ["version"] = 1, ["uploadEnabled"] = false, ["quotaBytes"] = 0, ["usedBytes"] = 42, ["pendingBytes"] = 0,
                    ["hasHistory"] = true, ["trialEnabled"] = false,
                    ["membershipType"] = RetainedDays == 7 ? "trial" : "cloud_subscription",
                    ["membershipExpiresAt"] = RetentionStart, ["retentionDays"] = RetainedDays,
                    ["retentionExpiresAt"] = RetentionStart.AddDays(RetainedDays), ["cloudDataStatus"] = RetentionState,
                    ["retentionNotice"] = new { id = ReminderId, day = ReminderDay, dueAt = RetentionStart.AddDays(ReminderDay) },
                    ["deletedAt"] = RetentionState == "deleted" ? DateTimeOffset.UtcNow : (DateTimeOffset?)null
                };
                AddVerifiedStatusFields(retained);
                return Reply(retained);
            }
            if (path == "/api/cloud-sync/retention/export")
            {
                Assert.True(RestrictToReads);
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.False(request.Headers.Contains("X-Libzora-Retention-Export-Id"));
                var dto = (await request.Content!.ReadFromJsonAsync(
                    RetainedCloudExportJsonContext.Default.RetainedCloudExportRequest, token))!;
                Admissions++;
                return Reply(new { exportId = ExportId, requestId = dto.RequestId,
                    accessUntil = RetainedDays == 0 ? BetaDeadline : RetentionStart.AddDays(RetainedDays) });
            }
            if (RestrictToReads && path != "/api/cloud-sync/status")
            {
                Assert.True(request.Method == HttpMethod.Get || request.Method == HttpMethod.Head);
                if (path == "/api/accounts/beta-access")
                    return Reply(new { betaState = "read_only", betaExpiresAt = DateTimeOffset.UtcNow.AddHours(-1),
                        betaExportUntil = BetaDeadline });
                Assert.True(path is "/api/cloud-sync/object" or "/api/cloud-sync/objects", path);
                if (Uri.UnescapeDataString(query).Contains("/devices/", StringComparison.Ordinal))
                {
                    SnapshotReads++;
                    Assert.Equal(ExportId.ToString("D"), Assert.Single(request.Headers.GetValues("X-Libzora-Retention-Export-Id")));
                }
                if (Uri.UnescapeDataString(query).Contains("/recovery/", StringComparison.Ordinal))
                    Assert.False(request.Headers.Contains("X-Libzora-Retention-Export-Id"));
            }
            if (path == "/api/cloud-sync/delta/changes")
            {
                Interlocked.Increment(ref DeltaRequests);
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(7, DeltaProtocol);
                Assert.Equal(SyncGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Assert.Single(request.Headers.GetValues("X-Libzora-Sync-Generation")));
                if (DeltaHandler is not null) return await DeltaHandler(request, token);
                return Reply(new { cursor = DeltaCursor, resetRequired = false, changes = Array.Empty<object>() });
            }
            if (path.EndsWith("/status", StringComparison.Ordinal) && !path.EndsWith("/uploads/status", StringComparison.Ordinal))
            {
                var status = new Dictionary<string, object?>
                {
                    ["version"] = 1, ["uploadEnabled"] = Offering, ["uploadTransport"] = "worker",
                    ["uploadHost"] = OfficialCloudEndpoints.Worker(sandbox),
                    ["maxObjectBytes"] = 1_000_000_000L, ["quotaBytes"] = Plan is null ? 0L : 500_000_000L,
                    ["plan"] = Plan, ["usedBytes"] = 0L, ["pendingBytes"] = 0L, ["hasHistory"] = Plan is not null,
                    ["expiresAt"] = Plan is null ? (DateTimeOffset?)null : DateTimeOffset.UtcNow.AddMinutes(20)
                };
                AddVerifiedStatusFields(status);
                return Reply(status);
            }

            if (path.EndsWith("/objects", StringComparison.Ordinal))
            {
                var prefix = Uri.UnescapeDataString(query["?prefix=".Length..]);
                if (prefix.Contains("/objects/", StringComparison.Ordinal)) Interlocked.Increment(ref BlobListingRequests);
                var rows = Published.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(x => x.Key, StringComparer.Ordinal)
                    .Select(x => new { key = x.Key, bytes = x.Value.Payload.LongLength, modifiedAt = DateTimeOffset.UtcNow, eTag = x.Value.ETag }).ToArray();
                return Reply(new { objects = rows, nextCursor = (string?)null });
            }
            if (path.EndsWith("/object", StringComparison.Ordinal))
            {
                var key = Uri.UnescapeDataString(query["?key=".Length..]);
                if (request.Method == HttpMethod.Head && key == FailHeadKey)
                    return new(HttpStatusCode.ServiceUnavailable);
                if (!Published.TryGetValue(key, out var item)) return new(HttpStatusCode.NotFound);
                var response = new HttpResponseMessage(request.Method == HttpMethod.Get ? HttpStatusCode.Redirect : HttpStatusCode.OK)
                    { Content = new ByteArrayContent(item.Payload) };
                // The body is absent at the real VPS. Fixture only sends the
                // response header length required by HEAD.
                response.Content.Headers.ContentLength = item.Payload.LongLength;
                response.Headers.Add("X-Libzora-Object-Length", item.Payload.LongLength.ToString(System.Globalization.CultureInfo.InvariantCulture));
                response.Headers.ETag = new(item.ETag);
                if (request.Method == HttpMethod.Get) response.Headers.Location = ProductUrl($"official/v3/international/{item.Version:N}");
                return response;
            }
            if (path.EndsWith("/uploads/status", StringComparison.Ordinal))
            {
                var id = Guid.Parse(query["?uploadId=".Length..]);
                return Status(id, _pending[id]);
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
            Assert.InRange(request.Content.Headers.ContentLength!.Value, 1, 4096);
            using var document = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
            var json = document.RootElement;
            if (path.EndsWith("/init", StringComparison.Ordinal))
            {
                var init = json.GetProperty("operationId").GetGuid();
                var key = json.GetProperty("key").GetString()!;
                var bytes = json.GetProperty("bytes").GetInt64();
                var replace = json.TryGetProperty("ifMatch", out var expected) ? expected.GetString() : null;
                Assert.Equal(replace is null, json.GetProperty("createOnly").GetBoolean());
                return Status(init, _pending.GetOrAdd(init, new Pending(key, bytes, replace)));
            }
            var operation = json.GetProperty("uploadId").GetGuid();
            var pending = _pending[operation];
            if (path.EndsWith("/part", StringComparison.Ordinal))
            {
                var number = json.GetProperty("partNumber").GetInt32();
                var offset = (number - 1L) * OfficialCloudWorkerUpload.PartBytes;
                var bytes = Math.Min(pending.Bytes - offset, OfficialCloudWorkerUpload.PartBytes);
                return Reply(new { url = "https://" + OfficialCloudEndpoints.Worker(sandbox) + "/v1/parts", partNumber = number, offset, bytes,
                    expiresAt = DateTimeOffset.UtcNow.AddMinutes(3), headers = new Dictionary<string, string>
                    {
                        ["X-Libzora-Upload-Ticket"] = $"{operation:N}.{number}",
                        ["Content-Type"] = "application/octet-stream",
                        ["Content-Length"] = bytes.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    } });
            }
            Assert.EndsWith("/uploads/complete", path);
            Assert.Equal(pending.IfMatch, Published.GetValueOrDefault(pending.Key)?.ETag);
            var payload = pending.Parts.OrderBy(x => x.Key).SelectMany(x => x.Value).ToArray();
            Assert.Equal(pending.Bytes, payload.LongLength);
            pending.Ready = true;
            var published = new Stored(operation, payload);
            if (SafeReclamation && pending.Key.EndsWith("/snapshot.bin", StringComparison.Ordinal))
            {
                References[pending.Key] = _references[operation];
                Assert.All(References[pending.Key], key => Assert.True(Published.ContainsKey(key)));
            }
            Published[pending.Key] = published;
            return new(HttpStatusCode.NoContent) { Headers = { ETag = new(published.ETag) } };
        }

        private Uri ProductUrl(string key) => new(SignedUrl(key).AbsoluteUri.Replace("/example-r2-direct-beta/",
            $"/{(sandbox ? OfficialCloudEndpoints.OfflineFixtureBetaBucket : OfficialCloudEndpoints.OfflineFixtureProductionBucket)}/",
            StringComparison.Ordinal));

        private void AddVerifiedStatusFields(Dictionary<string, object?> status)
        {
            status["syncGeneration"] = SyncGeneration;
            if (DeltaProtocol != 0)
            {
                status["deltaProtocol"] = DeltaProtocol;
                status["deltaCursor"] = DeltaCursor;
            }
            if (SafeReclamation) status["safeReclamationVersion"] = 1;
        }

        private static HttpResponseMessage Status(Guid id, Pending entry) => Reply(new
        {
            uploadId = id, transport = "worker", partBytes = OfficialCloudWorkerUpload.PartBytes,
            partCount = OfficialCloudWorkerUpload.PartCount(entry.Bytes), state = entry.Ready ? "ready" : "pending",
            expiresAt = DateTimeOffset.UtcNow.AddMinutes(20), completeBy = DateTimeOffset.UtcNow.AddMinutes(30),
            completedParts = entry.Parts.Keys.OrderBy(x => x).ToArray(), bytes = entry.Bytes
        });

        internal async Task<HttpResponseMessage> WorkerAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("https://" + OfficialCloudEndpoints.Worker(sandbox) + "/v1/parts", request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("X-Libzora-Retention-Export"));
            Assert.False(request.Headers.Contains("X-Libzora-Retention-Export-Id"));
            Assert.Null(Sample(request));
            Assert.False(request.Headers.Contains("X-Libzora-Full-Beta"));
            Assert.False(request.Headers.Contains("X-Libzora-Official-Cloud-QA"));
            Assert.False(request.Headers.Contains("Cookie"));
            var parts = request.Headers.GetValues("X-Libzora-Upload-Ticket").Single().Split('.');
            var pending = _pending[Guid.ParseExact(parts[0], "N")];
            pending.Parts[int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture)] =
                await request.Content!.ReadAsByteArrayAsync(token);
            return new(HttpStatusCode.NoContent);
        }

        internal Task<HttpResponseMessage> ReadAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = OfficialCloudQaObjectStore.PinnedDownloadUri(request.RequestUri, sandbox, offlineFixture: true);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("X-Libzora-Retention-Export"));
            Assert.False(request.Headers.Contains("X-Libzora-Retention-Export-Id"));
            Assert.Null(Sample(request));
            Assert.False(request.Headers.Contains("X-Libzora-Full-Beta"));
            Assert.False(request.Headers.Contains("X-Libzora-Official-Cloud-QA"));
            var physical = Guid.ParseExact(url.Segments[^1], "N");
            var content = Published.Values.Single(row => row.Version == physical).Payload;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) });
        }
    }
}
