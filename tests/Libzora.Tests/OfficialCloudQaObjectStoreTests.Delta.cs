using System.Net;
using System.Text;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;

namespace Libzora.Tests;

public sealed partial class OfficialCloudQaObjectStoreTests
{
    private const string OfficialObjectNamespace = "regions/international/libzora/";

    [Theory]
    [InlineData(true)]
    public async Task ReferenceAndCleanupWireShapesAreVersionedWithoutDowngrading(bool v7)
    {
        await using var fixture = await DeltaTransportFixture.CreateAsync(_root, v7, generation: 3, cursor: 11);
        Assert.Equal(v7 ? 7 : 0, fixture.Store.DeltaProtocol);
        Assert.Equal(v7 ? 11 : 0, fixture.Store.DeltaCursor);

        var snapshotKey = OfficialObjectNamespace + "devices/" + fixture.DeviceId + "/snapshot.bin";
        var segmentKey = OfficialObjectNamespace + "objects/encrypted/"
            + new string('a', 64) + "/" + new string('b', 64);
        if (v7)
        {
            Assert.Throws<InvalidDataException>(() =>
                fixture.Store.SetDeltaCommit(snapshotKey, new string('A', 32)));
            var commitId = new string('c', 32);
            fixture.Remote.ExpectedCommitId = commitId;
            fixture.Store.SetDeltaCommit(snapshotKey, commitId);
        }
        else
        {
            Assert.Throws<InvalidDataException>(() =>
                fixture.Store.SetDeltaCommit(snapshotKey, new string('c', 32)));
        }

        var listings = fixture.Remote.BlobListingRequests;
        await fixture.Store.PutAsync(segmentKey, CiphertextStream(1),
            "application/octet-stream", default);
        await fixture.Store.SetSnapshotReferencesAsync(snapshotKey, [segmentKey], [[segmentKey]], true, default);
        Assert.Equal(listings, fixture.Remote.BlobListingRequests);
        await fixture.Store.PutAsync(snapshotKey, CiphertextStream(2),
            "application/octet-stream", default);

        Assert.Single(fixture.Remote.UploadReferenceBodies);
        Assert.Contains(segmentKey, fixture.Remote.References[snapshotKey]);

        var listing = await fixture.Store.ListObjectsWithRevisionAsync(OfficialObjectNamespace, default);
        await fixture.Store.DeleteBatchIfRevisionAsync([snapshotKey, segmentKey], listing.Revision, default);
        Assert.Single(fixture.Remote.CleanupDeleteBodies);
        Assert.Empty(fixture.Remote.Published);
    }

    [Fact]
    public async Task CleanupListingPreservesHeadProtectionAcrossRegionalMapping()
    {
        await using var fixture = await DeltaTransportFixture.CreateAsync(_root, v7: true, generation: 0, cursor: 2);
        const string pinned = "devices/11111111111111111111111111111111/snapshot.bin";
        const string other = "devices/22222222222222222222222222222222/snapshot.bin";
        fixture.Remote.Published[OfficialObjectNamespace + pinned] = new(Guid.NewGuid(), new byte[96]);
        fixture.Remote.Published[OfficialObjectNamespace + other] = new(Guid.NewGuid(), new byte[96]);
        fixture.Remote.ProtectedHead = OfficialObjectNamespace + pinned;
        var regional = new RegionalSyncObjectStore(fixture.Store, fixture.Accounts, AccountRegion.International);

        var listing = await regional.ListObjectsWithRevisionAsync("libzora/", default);

        Assert.True(Assert.Single(listing.Objects, item => item.Key == "libzora/" + pinned).Protected);
        Assert.False(Assert.Single(listing.Objects, item => item.Key == "libzora/" + other).Protected);
    }

    [Fact]
    public async Task V7SnapshotPublicationRefusesAnUnstagedCommit()
    {
        await using var fixture = await DeltaTransportFixture.CreateAsync(_root, v7: true, generation: 0, cursor: 4);
        var snapshotKey = OfficialObjectNamespace + "devices/" + fixture.DeviceId + "/snapshot.bin";
        var segmentKey = OfficialObjectNamespace + "objects/encrypted/"
            + new string('d', 64) + "/" + new string('e', 64);
        await fixture.Store.PutAsync(segmentKey, CiphertextStream(3),
            "application/octet-stream", default);
        await fixture.Store.SetSnapshotReferencesAsync(snapshotKey, [segmentKey], [[segmentKey]], true, default);

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Store.PutAsync(
            snapshotKey, CiphertextStream(4), "application/octet-stream", default));

        Assert.DoesNotContain(snapshotKey, fixture.Remote.Published.Keys);
        Assert.Empty(fixture.Remote.UploadReferenceBodies);
    }

    [Theory]
    [InlineData(true)]
    public async Task UnknownReferencesUseHeadAndInconclusiveProbesFallBackToDirectoryListing(bool v7)
    {
        await using var fixture = await DeltaTransportFixture.CreateAsync(_root, v7, generation: 0, cursor: 2);
        var firstKey = OfficialObjectNamespace + "objects/plain/" + new string('1', 64);
        var fallbackKey = OfficialObjectNamespace + "objects/plain/" + new string('2', 64);
        fixture.Remote.Published[firstKey] = new(Guid.NewGuid(), new byte[64]);
        fixture.Remote.Published[fallbackKey] = new(Guid.NewGuid(), new byte[64]);
        var snapshotKey = OfficialObjectNamespace + "devices/" + fixture.DeviceId + "/snapshot.bin";
        var listings = fixture.Remote.BlobListingRequests;

        await fixture.Store.SetSnapshotReferencesAsync(snapshotKey, [firstKey], [[firstKey]], true, default);
        Assert.Equal(listings, fixture.Remote.BlobListingRequests);

        fixture.Remote.FailHeadKey = fallbackKey;
        var fallbackSnapshot = OfficialObjectNamespace + "devices/"
            + Guid.NewGuid().ToString("N") + "/snapshot.bin";
        await fixture.Store.SetSnapshotReferencesAsync(
            fallbackSnapshot, [fallbackKey], [[fallbackKey]], true, default);
        Assert.Equal(listings + 1, fixture.Remote.BlobListingRequests);
    }

    [Fact]
    public async Task PriorVerifiedReferencesAvoidDirectoryListingWithoutMaskingMissingObjects()
    {
        await using var fixture = await DeltaTransportFixture.CreateAsync(_root, v7: true, generation: 0, cursor: 2);
        var keys = Enumerable.Range(1, 1000).Select(i => OfficialObjectNamespace + "objects/encrypted/"
            + new string('d', 64) + "/" + i.ToString("x64")).ToArray();
        var head = OfficialObjectNamespace + "devices/" + fixture.DeviceId + "/snapshot.bin";
        var lists = fixture.Remote.BlobListingRequests;
        fixture.Store.SuggestSnapshotReferences(keys);
        await fixture.Store.SetSnapshotReferencesAsync(head, keys, keys.Select(k => new[] { k }).ToArray(), true, default);
        Assert.Equal(lists, fixture.Remote.BlobListingRequests);
        Assert.False(await fixture.Store.ExistsAsync(keys[0], default));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(4, 0)]
    [InlineData(4, 11)]
    public async Task HistoryListAcceptsExplicitEmptyViewInCurrentGeneration(long generation, long cursor)
    {
        await using var fixture = await DeltaTransportFixture.CreateAsync(_root, true, generation, cursor,
            () => Reply(new { cursor, epoch = 0, sharedBytes = 0, items = Array.Empty<object>() }));
        var view = await fixture.Store.HistoryAsync(null, default);
        Assert.Empty(view.Items);
        Assert.Equal(cursor, view.Cursor);
        Assert.Equal(0, view.Epoch);
        Assert.Empty(fixture.Remote.Published);
    }

    [Fact]
    public async Task HistoryListReturnsVerifiedVersionAndUsage()
    {
        var id = Guid.NewGuid();
        var item = new CloudHistoryItem(id, new string('a', 32), $"{OfficialObjectNamespace}history/{id:N}.bin",
            DateTimeOffset.UnixEpoch, "auto", 128);
        await using var fixture = await DeltaTransportFixture.CreateAsync(_root, true, 4, 11,
            () => Reply(new { cursor = 11, epoch = 0, sharedBytes = 256, items = new[] { item } }));
        var view = await fixture.Store.HistoryAsync(null, default);
        Assert.Equal(item, Assert.Single(view.Items));
        Assert.Equal(256, view.SharedBytes);
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.PartialContent)]
    public async Task HistoryListRequiresCompleteResponse(HttpStatusCode status)
    {
        await using var fixture = await DeltaTransportFixture.CreateAsync(_root, true, 4, 0, () =>
        {
            var reply = Reply(new { cursor = 0, epoch = 0, sharedBytes = 0, items = Array.Empty<object>() });
            reply.StatusCode = status;
            return reply;
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Store.HistoryAsync(null, default));
    }

    [Theory]
    [InlineData(0, "{\"items\":[],\"sharedBytes\":0}")]
    [InlineData(0, "{\"cursor\":0,\"epoch\":0,\"sharedBytes\":0,\"items\":null}")]
    [InlineData(0, "{\"cursor\":0,\"epoch\":1,\"sharedBytes\":0,\"items\":[]}")]
    [InlineData(1, "{\"cursor\":0,\"epoch\":0,\"sharedBytes\":0,\"items\":[]}")]
    [InlineData(0, "not-json-private")]
    public async Task HistoryListNeverTreatsMalformedOrStaleViewAsEmpty(long cursor, string json)
    {
        await using var fixture = await DeltaTransportFixture.CreateAsync(_root, true, 4, cursor,
            () => new(HttpStatusCode.OK) { Content = new StringContent(json) });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Store.HistoryAsync(null, default));
        Assert.Equal(UiText.Get("官方云同步暂不可用，请稍后重试。"), error.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    [InlineData(HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.OK, true)]
    public async Task HistoryListPreservesHttpStatusWithoutTrustingUnverifiedResponses(HttpStatusCode status, bool invalidMarker)
    {
        if (invalidMarker && !AccountServerEndpoints.IsFullBetaBuild) return;
        await using var fixture = await DeltaTransportFixture.CreateAsync(_root, true, 4, 0, () =>
        {
            var reply = Reply(new { cursor = 0, epoch = 0, sharedBytes = 0, items = Array.Empty<object>(), detail = "private" });
            reply.StatusCode = status;
            // The fixture also supplies the correct marker; any additional value must fail closed.
            if (invalidMarker) reply.Headers.Add("X-Libzora-Full-Beta", "0");
            return reply;
        });
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Store.HistoryAsync(null, default));
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(HttpRequestError.InvalidResponse, error.HttpRequestError);
        Assert.Equal(status == HttpStatusCode.OK ? UiText.Get("官方云同步暂不可用，请稍后重试。")
            : UiText.Get("官方云服务暂不可用（HTTP {0}），请稍后重试。", (int)status), error.Message);
    }

    [Theory]
    [InlineData(HttpRequestError.NameResolutionError, "无法解析官方云服务器地址，请检查网络或代理设置。")]
    [InlineData(HttpRequestError.ConnectionError, "无法连接官方云服务器，请检查网络或代理设置。")]
    [InlineData(HttpRequestError.Unknown, "官方云同步暂不可用，请稍后重试。")]
    public async Task HistoryListOnlyReportsKnownNetworkFailuresAsConnectionErrors(HttpRequestError reason, string expected)
    {
        await using var fixture = await DeltaTransportFixture.CreateAsync(_root, true, 4, 0,
            () => throw new HttpRequestException(reason, "private"));
        var error = await Assert.ThrowsAnyAsync<IOException>(() => fixture.Store.HistoryAsync(null, default));
        Assert.Equal(UiText.Get(expected), error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task HistoryListPreservesResetFenceRatherThanReturningEmpty()
    {
        await using var fixture = await DeltaTransportFixture.CreateAsync(_root, true, 4, 0, () =>
        {
            var reply = new HttpResponseMessage(HttpStatusCode.Conflict);
            reply.Headers.Add("X-Libzora-Error", "cloud_sync_generation_mismatch");
            return reply;
        });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Store.HistoryAsync(null, default));
        Assert.Equal(UiText.Get("云端同步已重置，请设置新密钥并重新确认同步。"), error.Message);
    }

    [Fact]
    public async Task DeltaPageUsesCamelCaseAndPreservesAuthorizedOrder()
    {
        await using var fixture = await DeltaTransportFixture.CreateAsync(_root, v7: true, generation: 4, cursor: 7);
        var deviceA = "11111111111111111111111111111111";
        var deviceB = "22222222222222222222222222222222";
        var keyA = OfficialObjectNamespace + "devices/" + deviceA + "/snapshot.bin";
        var keyB = OfficialObjectNamespace + "devices/" + deviceB + "/snapshot.bin";
        var commitId = new string('a', 32);
        fixture.Remote.DeltaHandler = (request, _) =>
        {
            Assert.Equal("?after=5", request.RequestUri!.Query);
            return Task.FromResult(Reply(new
            {
                cursor = 7L,
                resetRequired = false,
                changes = new object[]
                {
                    new { sequence = 6L, key = keyA, deleted = false, commitId },
                    new { sequence = 7L, key = keyB, deleted = true, commitId = (string?)null }
                }
            }));
        };

        var page = await fixture.Store.ReadDeltaChangesAsync(5, default);

        Assert.Equal(7, page.Cursor);
        Assert.False(page.ResetRequired);
        Assert.Collection(page.Changes,
            change =>
            {
                Assert.Equal(6, change.Sequence);
                Assert.Equal(keyA, change.Key);
                Assert.False(change.Deleted);
                Assert.Equal(commitId, change.CommitId);
            },
            change =>
            {
                Assert.Equal(7, change.Sequence);
                Assert.Equal(keyB, change.Key);
                Assert.True(change.Deleted);
                Assert.Null(change.CommitId);
            });
        Assert.Equal(1, fixture.Remote.DeltaRequests);
    }

    [Fact]
    public async Task DeltaResetMustBeExplicitAndEmpty()
    {
        await using var fixture = await DeltaTransportFixture.CreateAsync(_root, v7: true, generation: 0, cursor: 7);
        fixture.Remote.DeltaHandler = (_, _) => Task.FromResult(Reply(new
        {
            cursor = 7L,
            resetRequired = true,
            changes = Array.Empty<object>()
        }));

        var page = await fixture.Store.ReadDeltaChangesAsync(5, default);

        Assert.Equal(7, page.Cursor);
        Assert.True(page.ResetRequired);
        Assert.Empty(page.Changes);
    }

    [Theory]
    [InlineData("cursor-below-after")]
    [InlineData("negative-cursor")]
    [InlineData("missing-reset")]
    [InlineData("missing-changes")]
    [InlineData("cursor-gap")]
    [InlineData("shorter-than-cursor")]
    [InlineData("out-of-order")]
    [InlineData("out-of-scope")]
    [InlineData("missing-commit")]
    [InlineData("uppercase-commit")]
    [InlineData("deleted-commit")]
    [InlineData("reset-with-change")]
    [InlineData("too-many")]
    public async Task DeltaPageRejectsMalformedOrOutOfScopeChanges(string scenario)
    {
        await using var fixture = await DeltaTransportFixture.CreateAsync(_root, v7: true, generation: 0, cursor: 7);
        var keyA = OfficialObjectNamespace + "devices/11111111111111111111111111111111/snapshot.bin";
        var keyB = OfficialObjectNamespace + "devices/22222222222222222222222222222222/snapshot.bin";
        var commitId = new string('f', 32);
        object[] Changes() =>
        [
            new { sequence = 6L, key = keyA, deleted = false, commitId },
            new { sequence = 7L, key = keyB, deleted = true, commitId = (string?)null }
        ];
        var json = scenario switch
        {
            "cursor-below-after" => JsonSerializer.Serialize(new
            {
                cursor = 4L, resetRequired = false, changes = Array.Empty<object>()
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            "negative-cursor" => JsonSerializer.Serialize(new
            {
                cursor = -1L, resetRequired = false, changes = Array.Empty<object>()
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            "missing-reset" => JsonSerializer.Serialize(new
            {
                cursor = 7L, changes = Array.Empty<object>()
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            "missing-changes" => JsonSerializer.Serialize(new
            {
                cursor = 7L, resetRequired = false
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            "cursor-gap" => JsonSerializer.Serialize(new
            {
                cursor = 7L, resetRequired = false, changes = new object[]
                {
                    new { sequence = 6L, key = keyA, deleted = false, commitId = (string?)commitId }
                }
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            "shorter-than-cursor" => JsonSerializer.Serialize(new
            {
                cursor = 8L, resetRequired = false, changes = Changes()
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            "out-of-order" => JsonSerializer.Serialize(new
            {
                cursor = 7L, resetRequired = false, changes = new[]
                {
                    new { sequence = 7L, key = keyB, deleted = true, commitId = (string?)null },
                    new { sequence = 6L, key = keyA, deleted = false, commitId = (string?)commitId }
                }
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            "out-of-scope" => JsonSerializer.Serialize(new
            {
                cursor = 6L, resetRequired = false, changes = new object[]
                {
                    new
                    {
                        sequence = 6L,
                        key = "regions/china/libzora/devices/11111111111111111111111111111111/snapshot.bin",
                        deleted = false,
                        commitId
                    }
                }
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            "missing-commit" => JsonSerializer.Serialize(new
            {
                cursor = 6L, resetRequired = false, changes = new object[]
                {
                    new { sequence = 6L, key = keyA, deleted = false, commitId = (string?)null }
                }
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            "uppercase-commit" => JsonSerializer.Serialize(new
            {
                cursor = 6L, resetRequired = false, changes = new object[]
                {
                    new { sequence = 6L, key = keyA, deleted = false, commitId = new string('A', 32) }
                }
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            "deleted-commit" => JsonSerializer.Serialize(new
            {
                cursor = 6L, resetRequired = false, changes = new object[]
                {
                    new { sequence = 6L, key = keyA, deleted = true, commitId }
                }
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            "reset-with-change" => JsonSerializer.Serialize(new
            {
                cursor = 6L, resetRequired = true, changes = new object[]
                {
                    new { sequence = 6L, key = keyA, deleted = false, commitId }
                }
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            "too-many" => JsonSerializer.Serialize(new
            {
                cursor = 10_003L,
                resetRequired = false,
                changes = Enumerable.Range(0, 10_001).Select(index => new
                {
                    sequence = 6L + index,
                    key = keyA,
                    deleted = false,
                    commitId
                }).ToArray()
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            _ => throw new InvalidOperationException("Unknown delta wire scenario.")
        };
        fixture.Remote.DeltaHandler = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Store.ReadDeltaChangesAsync(5, default));
        Assert.Equal(1, fixture.Remote.DeltaRequests);
    }

    [Fact]
    public async Task OversizedDeltaReplyIsRejectedBeforeReading()
    {
        await using var fixture = await DeltaTransportFixture.CreateAsync(_root, v7: true, generation: 0, cursor: 7);
        fixture.Remote.DeltaHandler = (_, _) =>
        {
            var content = new StringContent("{}", Encoding.UTF8, "application/json");
            content.Headers.ContentLength = 8 * 1024 * 1024 + 1;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        };

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Store.ReadDeltaChangesAsync(5, default));
        Assert.Equal(1, fixture.Remote.DeltaRequests);
    }

    [Fact]
    public async Task DeltaFeedRequiresV7CurrentScopeAndAuthorizedNonregressingCursor()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            DeltaTransportFixture.CreateAsync(_root, v7: false, generation: 0, cursor: 7));
        await using var v7 = await DeltaTransportFixture.CreateAsync(_root, v7: true, generation: 5, cursor: 7);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => v7.Store.ReadDeltaChangesAsync(-1, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => v7.Store.ReadDeltaChangesAsync(8, default));
        Assert.Equal(0, v7.Remote.DeltaRequests);

        await v7.Accounts.SignOutAsync(revokeRemote: false);
        await Assert.ThrowsAsync<SyncAuthExpiredException>(() => v7.Store.ReadDeltaChangesAsync(5, default));
        Assert.Equal(0, v7.Remote.DeltaRequests);
    }

    [Fact]
    public async Task V7StatusForTheWrongGenerationIsRejectedBeforeAnyObjectAccess()
    {
        var owner = Guid.NewGuid();
        var remote = new DuplexQaFixture { SafeReclamation = true, DeltaProtocol = 7, DeltaCursor = 3, SyncGeneration = 5 };
        using var http = CreateAccountClient(owner, remote.VpsAsync);
        using var accounts = ProductAccount(new AppPaths(Path.Combine(_root, "delta-generation")),
            new TestHelpers.PlaintextSecretProtector(), http, sandbox: true);
        var status = await accounts.SignInAsync(OfficialCloudEndpoints.Control(true),
            "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var scope = new AccountChangeScope(status.User!.Id, status.Region, status.ServerUrl, status.SessionGeneration);
        var verified = await accounts.GetOfficialCloudStorageAsync(scope, default);
        var settings = DeltaSettings(scope, generation: 4);

        Assert.Throws<InvalidOperationException>(() => new OfficialCloudQaObjectStore(
            accounts, settings, Path.Combine(_root, "delta-generation-cache"), new(),
            new Handler(remote.ReadAsync), new Handler(remote.WorkerAsync),
            sandbox: true, product: true, verifiedCloud: verified));
    }

    [Fact]
    public async Task ReadOnlyExportNeverExposesDeltaOperations()
    {
        if (!AccountServerEndpoints.IsFullBetaBuild) return;
        await using var fixture = await DeltaTransportFixture.CreateAsync(_root, v7: true, generation: 0, cursor: 7);
        var snapshotKey = OfficialObjectNamespace + "devices/" + fixture.DeviceId + "/snapshot.bin";
        using var export = new OfficialCloudQaObjectStore(fixture.Accounts, fixture.Settings with { Enabled = false },
            Path.Combine(_root, "delta-export-cache"), new(),
            new Handler(fixture.Remote.ReadAsync), new Handler(fixture.Remote.WorkerAsync),
            sandbox: true, product: true, exportOnly: fixture.Scope);

        await Assert.ThrowsAsync<InvalidOperationException>(() => export.ReadDeltaChangesAsync(0, default));
        Assert.Throws<InvalidOperationException>(() =>
            export.SetDeltaCommit(snapshotKey, new string('a', 32)));
        Assert.Equal(0, fixture.Remote.DeltaRequests);
    }

    private static S3SyncSettings DeltaSettings(AccountChangeScope scope, long generation) => new()
    {
        Provider = SyncProvider.OfficialCloud,
        ProviderChosenByUser = true,
        Enabled = true,
        AccountRegion = AccountRegion.International,
        AccountServerUrl = scope.ServerUrl,
        AccountUserId = scope.AccountId,
        OfficialCloudGeneration = generation,
        Prefix = "libzora",
        EncryptionKey = "synthetic-delta-sync-key"
    };

    private static MemoryStream CiphertextStream(byte marker)
    {
        var ciphertext = new byte[96];
        "LIBZORA-SYNC3"u8.CopyTo(ciphertext);
        ciphertext[^1] = marker;
        return new MemoryStream(ciphertext, writable: false);
    }

    private sealed class DeltaTransportFixture : IAsyncDisposable
    {
        private readonly HttpClient _http;
        private readonly AppPaths _paths;
        private readonly TestHelpers.PlaintextSecretProtector _protector;
        private readonly ISecretProtector _accountProtector;

        private DeltaTransportFixture(HttpClient http, AppPaths paths,
            TestHelpers.PlaintextSecretProtector protector, ISecretProtector accountProtector,
            DuplexQaFixture remote, AccountService accounts, OfficialCloudQaObjectStore store,
            AccountChangeScope scope, S3SyncSettings settings)
        {
            _http = http;
            _paths = paths;
            _protector = protector;
            _accountProtector = accountProtector;
            Remote = remote;
            Accounts = accounts;
            Store = store;
            Scope = scope;
            Settings = settings;
        }

        public DuplexQaFixture Remote { get; }
        public AccountService Accounts { get; }
        public OfficialCloudQaObjectStore Store { get; }
        public AccountChangeScope Scope { get; }
        public S3SyncSettings Settings { get; }
        public string DeviceId { get; } = "33333333333333333333333333333333";

        public static async Task<DeltaTransportFixture> CreateAsync(string root, bool v7,
            long generation, long cursor, Func<HttpResponseMessage>? history = null)
        {
            var owner = Guid.NewGuid();
            var remote = new DuplexQaFixture
            {
                SafeReclamation = true,
                SyncGeneration = generation,
                DeltaProtocol = v7 ? 7 : 0,
                DeltaCursor = cursor
            };
            var http = CreateAccountClient(owner, (request, token) =>
            {
                if (history is null || request.RequestUri!.AbsolutePath != "/api/cloud-sync/history")
                    return remote.VpsAsync(request, token);
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Assert.Single(request.Headers.GetValues("X-Libzora-Sync-Generation")));
                return Task.FromResult(history());
            });
            var directory = Path.Combine(root, "delta-transport-" + Guid.NewGuid().ToString("N"));
            var paths = new AppPaths(directory);
            var protector = new TestHelpers.PlaintextSecretProtector();
            var accounts = ProductAccount(paths, protector, http, sandbox: true);
            var status = await accounts.SignInAsync(OfficialCloudEndpoints.Control(true),
                "offline_fixture_reader", AccountHttpHandler.TestPassword);
            var scope = new AccountChangeScope(status.User!.Id, status.Region, status.ServerUrl, status.SessionGeneration);
            var verified = await accounts.GetOfficialCloudStorageAsync(scope, default);
            Assert.True(verified.SyncAvailable);
            Assert.Equal(v7 ? 7 : 0, verified.DeltaProtocol);
            var settings = DeltaSettings(scope, generation);
            var store = new OfficialCloudQaObjectStore(accounts, settings, Path.Combine(directory, "cache"), new(),
                new Handler(remote.ReadAsync), new Handler(remote.WorkerAsync),
                sandbox: true, product: true, verifiedCloud: verified);
            return new(http, paths, protector, protector, remote, accounts, store, scope, settings);
        }

        public ValueTask DisposeAsync()
        {
            Store.Dispose();
            Accounts.Dispose();
            _http.Dispose();
            if (Directory.Exists(_paths.Root)) TestHelpers.TryDelete(_paths.Root);
            return ValueTask.CompletedTask;
        }
    }
}
