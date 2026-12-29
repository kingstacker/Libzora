using System.Net;
using System.Text;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;

namespace Libzora.Tests;

public sealed partial class OfficialCloudQaObjectStoreTests
{
    [Fact]
    public Task CompiledFullBetaSyncsEncryptedBooksOnDemand() => AccountServerEndpoints.IsFullBetaBuild
        ? ProductEntryPointSyncsCiphertextWithOnDemandDownloadAndKeepsPersonalStorage(sandbox: true) : Task.CompletedTask;

    [Fact]
    public Task CompiledProductionRetention() => AccountServerEndpoints.IsProductionBuild
        ? ProductEntryPointSyncsCiphertextWithOnDemandDownloadAndKeepsPersonalStorage(sandbox: false) : Task.CompletedTask;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProductEntryPointSyncsCiphertextWithOnDemandDownloadAndKeepsPersonalStorage(bool sandbox)
    {
        const string text = "Synthetic product sync verification, not user data.";
        var owner = Guid.NewGuid();
        var remote = new DuplexQaFixture(sandbox) { SafeReclamation = true, DeltaProtocol = 7 };
        var origin = OfficialCloudEndpoints.Control(sandbox);
        using var httpA = ProductHttp(owner, remote);
        using var httpB = ProductHttp(owner, remote);
        var pathsA = AccountRegionPaths.ForRegion(new(Path.Combine(_root, "product-a")), AccountRegion.International);
        var pathsB = AccountRegionPaths.ForRegion(new(Path.Combine(_root, "product-b")), AccountRegion.International);
        var protector = new TestHelpers.PlaintextSecretProtector();
        using var accountA = ProductAccount(pathsA, protector, httpA, sandbox);
        using var accountB = ProductAccount(pathsB, protector, httpB, sandbox);
        await accountA.SignInAsync(origin, "offline_fixture_reader", AccountHttpHandler.TestPassword);
        await accountB.SignInAsync(origin, "offline_fixture_reader", AccountHttpHandler.TestPassword);

        var factoryA = Factory(accountA, remote, "one");
        var factoryB = Factory(accountB, remote, "two");
        var engineA = ProductEngine(pathsA, protector, accountA, factoryA);
        var engineB = ProductEngine(pathsB, protector, accountB, factoryB);
        var libA = new SqliteBookLibraryService(pathsA, new BookMetadataService());
        var libB = new SqliteBookLibraryService(pathsB, new BookMetadataService());
        var readerA = new ReaderDataService(pathsA);
        var readerB = new ReaderDataService(pathsB);
        await libA.InitializeAsync();
        await libB.InitializeAsync();
        await readerA.InitializeAsync();
        await readerB.InitializeAsync();
        var file = Path.Combine(_root, "synthetic-book.txt");
        await File.WriteAllTextAsync(file, text);
        await libA.ImportAsync([file]);
        var book = Assert.Single(await libA.SearchAsync());
        var source = Assert.Single(book.Files);
        await readerA.SaveProgressAsync(new(book.Id, source.Id, "chapter1", null, 0, 19, 43, 0, DateTimeOffset.UtcNow));

        const string deviceA = "a4103210b83945afa40679760554bc21";
        const string deviceB = "a4103210b83945afa40679760554bc22";
        var personal = new S3SyncSettings
        {
            AccountRegion = AccountRegion.International, AccountUserId = owner, AccountServerUrl = origin,
            EncryptionKey = "synthetic-backup-key", Prefix = "personal-books",
            Endpoint = "https://reader.example.invalid", AccessKey = "fictional-identity", SecretKey = "fictional-secret",
            WebDavPassword = "fictional-webdav", WebDavUsername = "fictional-reader", PathStyle = true, SkipTlsVerify = true
        };
        await new S3SyncSettingsStore(pathsA, protector).SaveAsync(deviceA, personal);
        await new S3SyncSettingsStore(pathsB, protector).SaveAsync(deviceB, personal);
        var request = personal with { Provider = SyncProvider.OfficialCloud, Prefix = "libzora", Enabled = true, ProviderChosenByUser = true };
        await engineA.SaveConnectionUsingLocalKeyAsync(deviceA, request with { EncryptionKey = "ignored-ui-input" }, default);
        await engineB.SaveConnectionUsingLocalKeyAsync(deviceB, request with { EncryptionKey = "ignored-ui-input" }, default);
        var a = (await engineA.LoadSettingsAsync()).Settings;
        var b = (await engineB.LoadSettingsAsync()).Settings;
        Assert.True(a.Enabled);
        Assert.Equal(owner, a.AccountUserId);
        Assert.Equal(origin, a.AccountServerUrl);
        Assert.Equal(personal.EncryptionKey, a.EncryptionKey);
        Assert.Equal(personal.SecretKey, a.SecretKey);
        Assert.Equal(personal.WebDavPassword, a.WebDavPassword);
        Assert.Equal(personal.Prefix, a.PersonalStoragePrefix);
        Assert.True(a.SkipTlsVerify);
        Assert.Equal("", factoryA.Normalize(a).Endpoint);
        Assert.Equal("", factoryA.Normalize(a).SecretKey);
        Assert.Equal("", factoryA.Normalize(a).WebDavPassword);
        Assert.False(factoryA.Normalize(a).SkipTlsVerify);

        var capabilities = remote.CapabilityRequests;
        Assert.False((await engineA.SyncAsync(deviceA, a)).IsPartial);
        Assert.Equal(capabilities + 1, remote.CapabilityRequests);
        Assert.Equal(0, remote.UploadStatusRequests);
        var blobListings = remote.BlobListingRequests;
        for (var idle = 0; idle < 3; idle++) Assert.False((await engineA.SyncAsync(deviceA, a)).IsPartial);
        Assert.Equal(blobListings, remote.BlobListingRequests);
        Assert.Equal(capabilities + 4, remote.CapabilityRequests);
        if (AccountServerEndpoints.IsFullBetaBuild)
        {
            // A newly signed-in device has not merged or downloaded any of this user's books.
            Assert.Empty(await libB.SearchAsync());
            var session = await accountB.GetStatusAsync();
            var scope = OfficialCloudQaObjectStore.ValidateAccount(session, b);
            var archived = Path.Combine(_root, "isolated.libzora");
            var restored = AccountRegionPaths.ForRegion(new(Path.Combine(_root, "isolated")), AccountRegion.International);
            await new S3SyncSettingsStore(restored, protector).SaveAsync(deviceB, personal);
            var published = remote.Published.ToDictionary(x => x.Key, x => x.Value.Version);
            remote.RestrictToReads = true;
            await engineB.ExportBetaCloudAsync(scope, archived);
            Assert.Empty(await libB.SearchAsync());
            Assert.Equal(published, remote.Published.ToDictionary(x => x.Key, x => x.Value.Version));
            await new SqliteBookLibraryService(restored, new BookMetadataService()).InitializeAsync();
            await new ReaderDataService(restored).InitializeAsync();
            await new AppBackupService(restored, protector).ImportAsync(archived);
            var restoredLibrary = new SqliteBookLibraryService(restored, new BookMetadataService());
            var restoredReader = new ReaderDataService(restored);
            await restoredLibrary.InitializeAsync();
            await restoredReader.InitializeAsync();
            var recovered = Assert.Single(Assert.Single(await restoredLibrary.SearchAsync()).Files);
            Assert.Equal(await File.ReadAllBytesAsync(libA.GetAbsoluteFilePath(source)),
                await File.ReadAllBytesAsync(restoredLibrary.GetAbsoluteFilePath(recovered)));
            Assert.Equal(43, (await restoredReader.GetProgressAsync(recovered.Id))!.ProgressPercent);
            using var exportOnly = factoryB.MakeStore(b, scope);
            await Assert.ThrowsAsync<InvalidOperationException>(() => exportOnly.DeleteAsync(published.Keys.First(), default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => exportOnly.TestWriteAsync("libzora", default));
            remote.RestrictToReads = false;
        }
        var received = await engineB.SyncAsync(deviceB, b);
        Assert.False(received.IsPartial, received.Warning);
        Assert.Equal(1, received.BooksAdded);
        Assert.Equal(0, received.FilesDownloaded);
        var destination = Assert.Single(Assert.Single(await libB.SearchAsync()).Files);
        if (sandbox ? AccountServerEndpoints.IsFullBetaBuild : AccountServerEndpoints.IsProductionBuild)
        {
            var session = await accountB.GetStatusAsync();
            var scope = OfficialCloudQaObjectStore.ValidateAccount(session, b, origin, DateTimeOffset.UtcNow);
            remote.RestrictToReads = true;
            foreach (var days in new[] { 7, 30 })
            {
                remote.RetainedDays = days;
                remote.RetentionStart = DateTimeOffset.UtcNow.AddDays(1 - days);
                foreach (var day in days == 7 ? new[] { 0, 5, 6 } : new[] { 0, 23, 29 })
                {
                    remote.ReminderDay = day;
                    Assert.Equal(remote.ReminderId, (await accountB.GetOfficialCloudStorageAsync()).Retention!.NoticeId);
                }
                remote.ReminderDay = 2;
                var grant = await accountB.GetOfficialCloudStorageAsync();
                Assert.Null(grant.Retention!.NoticeId);
                Assert.False(grant.SyncAvailable);
                Assert.True(grant.Retention?.MayRead(DateTimeOffset.UtcNow));
                Assert.False(grant.Retention!.MayRead(grant.Retention.RetentionExpiresAt));
                await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => engineB.SyncAsync(deviceB, b));
                var archived = Path.Combine(_root, $"retained-{days}.libzora");
                var previous = remote.Admissions;
                await engineB.ExportReadOnlyCloudAsync(scope, archived);
                Assert.Equal(previous + 1, remote.Admissions);
                Assert.True(File.Exists(archived));
                remote.RetentionStart = DateTimeOffset.UtcNow.AddDays(-days);
                foreach (var status in new[] { "readonly", "deletion_pending", "deleted" })
                {
                    remote.RetentionState = status;
                    Assert.False((await accountB.GetOfficialCloudStorageAsync()).Retention!.MayRead(DateTimeOffset.UtcNow));
                    await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() =>
                        engineB.EnsureBookFileDownloadedAsync(deviceB, b, destination));
                }
                remote.RetentionState = "readonly";
                remote.RetentionStart = DateTimeOffset.UtcNow.AddDays(1 - days);
            }
        }
        var admissions = remote.Admissions;
        var reads = remote.SnapshotReads;
        // Different local device identity: preserve only a known book row, not
        // a sync state/baseline. No snapshot or export lease is permitted here.
        const string cold = "a4103210b83945afa40679760554bc23";
        if (remote.RestrictToReads)
        {
            var envelope = Assert.Single(remote.Published, x => x.Key.Contains("/recovery/v1/", StringComparison.Ordinal));
            var damaged = envelope.Value.Payload.ToArray();
            damaged[^1] ^= 1;
            remote.Published[envelope.Key] = envelope.Value with { Payload = damaged };
            await Assert.ThrowsAsync<InvalidDataException>(() => engineB.EnsureBookFileDownloadedAsync(cold, b, destination));
            Assert.True(remote.Published.TryRemove(envelope.Key, out _));
            await Assert.ThrowsAsync<InvalidDataException>(() => engineB.EnsureBookFileDownloadedAsync(cold, b, destination));
            remote.Published[envelope.Key] = envelope.Value;
        }
        var local = await engineB.EnsureBookFileDownloadedAsync(remote.RestrictToReads ? cold : deviceB, b, destination);
        Assert.Equal(admissions, remote.Admissions);
        Assert.Equal(reads, remote.SnapshotReads);
        Assert.True(File.Exists(local));
        if (remote.RestrictToReads)
        {
            Assert.Equal(await File.ReadAllBytesAsync(libA.GetAbsoluteFilePath(source)), await File.ReadAllBytesAsync(local));
            remote.RetainedDays = 8;
            Assert.Equal(OfficialCloudStorageState.Unavailable, (await accountB.GetOfficialCloudStorageAsync()).State);
            remote.RetainedDays = 0;
            remote.RestrictToReads = false;
            Assert.True((await accountB.GetOfficialCloudStorageAsync()).SyncAvailable);
            Assert.False((await engineB.SyncAsync(deviceB, b)).IsPartial);
        }
        Assert.Equal(43, (await readerB.GetProgressAsync(destination.Id))!.ProgressPercent);
        Assert.All(remote.Published, pair =>
        {
            Assert.StartsWith("regions/international/libzora/", pair.Key);
            Assert.DoesNotContain(text, Encoding.UTF8.GetString(pair.Value.Payload));
            Assert.True(pair.Value.Payload.AsSpan().StartsWith("LIBZORA-SYNC1"u8)
                || pair.Value.Payload.AsSpan().StartsWith("LIBZORA-SYNC3"u8));
        });
    }

    [Theory]
    [InlineData(false, "cloud", false, false)]
    [InlineData(true, null, true, false)]
    [InlineData(true, "future_tier", true, false)]
    [InlineData(true, "trial", true, true)]
    public async Task ProductRequiresASeparateLiveCloudOfferAndEntitlement(bool offered, string? plan,
        bool expectOffered, bool expectGrant)
    {
        var remote = new DuplexQaFixture { SafeReclamation = true, DeltaProtocol = 7, Offering = offered, Plan = plan };
        var protector = new TestHelpers.PlaintextSecretProtector();
        using var client = ProductHttp(Guid.NewGuid(), remote);
        using var accounts = ProductAccount(new(_root), protector, client, sandbox: true);
        await accounts.SignInAsync(OfficialCloudEndpoints.Control(true), "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var status = await accounts.GetOfficialCloudStorageAsync();
        Assert.Equal(expectOffered, status.SyncOffered);
        Assert.Equal(expectGrant, status.SyncAvailable);
        using var tracking = await new DeviceMembershipService(accounts).TrackSyncAsync(SyncProvider.OfficialCloud, default);
        if (expectGrant)
            Assert.NotNull(await tracking.AuthorizeAsync());
        else
            await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => tracking.AuthorizeAsync());
        Assert.Empty(remote.Published);
    }

    [Fact]
    public void EnvironmentPinsCannotCrossAndHistoricalProviderRemainsRetired()
    {
        var qa = SignedUrl();
        var prod = new Uri(qa.AbsoluteUri.Replace("/example-r2-direct-beta/",
            $"/{OfficialCloudEndpoints.OfflineFixtureProductionBucket}/", StringComparison.Ordinal));
        Assert.Equal(prod, OfficialCloudQaObjectStore.PinnedDownloadUri(prod, sandbox: false, offlineFixture: true));
        Assert.Throws<InvalidDataException>(() => OfficialCloudQaObjectStore.PinnedDownloadUri(qa, sandbox: false, offlineFixture: true));
        Assert.Throws<InvalidDataException>(() => OfficialCloudQaObjectStore.PinnedDownloadUri(prod, sandbox: true, offlineFixture: true));
        Assert.False(OfficialCloudEndpoints.SupportsWorker(true, "worker", "uploads.legacy.example.invalid", 999, sandbox: false));
        var legacy = S3SyncSettings.Normalize(new() { Provider = SyncProvider.AccountServer, Enabled = true });
        Assert.False(legacy.Enabled);
        Assert.NotEqual(SyncProvider.OfficialCloud, legacy.Provider);
    }

    [Fact]
    public void ProductionReadPinUsesOnlyTheCanonicalBucketAuthorityAndObjectPath()
    {
        var qa = SignedUrl();
        var bucket = OfficialCloudEndpoints.OfflineFixtureProductionBucket;
        var pinned = qa.OriginalString.Replace("/example-r2-direct-beta/", $"/{bucket}/", StringComparison.Ordinal);
        var good = new Uri(pinned);
        Assert.Equal(good, OfficialCloudQaObjectStore.PinnedDownloadUri(good, sandbox: false, offlineFixture: true));
        // A fixture can never serve as the production path, even if a caller supplies
        // a different trusted hostname outside this offline test.
        Assert.False(OfficialCloudEndpoints.AllowsReadPath(good.AbsolutePath, sandbox: false, offlineFixture: false));
        string[] nonCanonical =
        [
            pinned.Replace("https://", "http://", StringComparison.Ordinal),
            pinned.Replace(ReadHost, "name@" + ReadHost, StringComparison.Ordinal),
            pinned.Replace(ReadHost, ReadHost + ":443", StringComparison.Ordinal),
            pinned.Replace(ReadHost, ReadHost + ".example.invalid", StringComparison.Ordinal),
            pinned.Replace($"/{bucket}/", "/other-bucket/", StringComparison.Ordinal),
            pinned.Replace($"/{bucket}/", "/%66" + bucket[1..] + "/", StringComparison.Ordinal),
            pinned.Replace($"/{bucket}/", $"/{bucket}%2f", StringComparison.Ordinal),
            pinned.Replace($"/{bucket}/", $"/{bucket}//", StringComparison.Ordinal),
            pinned.Replace($"/{bucket}/", $"/duplicate/../{bucket}/", StringComparison.Ordinal),
            pinned.Replace($"/{bucket}/", $"/duplicate/%2E%2E/{bucket}/", StringComparison.Ordinal),
            pinned.Replace("/official/", "/%6Ffficial/", StringComparison.Ordinal),
            pinned.Replace("/international/", "/other/", StringComparison.Ordinal),
            pinned.Replace("?", "/extra?", StringComparison.Ordinal),
            pinned + "#fragment"
        ];
        foreach (var candidate in nonCanonical)
            Assert.Throws<InvalidDataException>(() =>
                OfficialCloudQaObjectStore.PinnedDownloadUri(new Uri(candidate), sandbox: false, offlineFixture: true));
    }

    [Fact]
    public async Task CloudExportHydratesTrashedBookAndRejectsMissingLiveBlob()
    {
        var sandbox = AccountServerEndpoints.IsFullBetaBuild;
        const string liveText = "Live book content preserved across cloud export.";
        const string trashText = "Trashed book content hydrated during cloud export.";
        var owner = Guid.NewGuid();
        var remote = new DuplexQaFixture(sandbox) { SafeReclamation = true, DeltaProtocol = 7 };
        var origin = OfficialCloudEndpoints.Control(sandbox);
        using var httpA = ProductHttp(owner, remote);
        using var httpB = ProductHttp(owner, remote);
        var pathsA = AccountRegionPaths.ForRegion(new(Path.Combine(_root, "trash-export-a")), AccountRegion.International);
        var pathsB = AccountRegionPaths.ForRegion(new(Path.Combine(_root, "trash-export-b")), AccountRegion.International);
        var protector = new TestHelpers.PlaintextSecretProtector();
        using var accountA = ProductAccount(pathsA, protector, httpA, sandbox);
        using var accountB = ProductAccount(pathsB, protector, httpB, sandbox);
        await accountA.SignInAsync(origin, "offline_fixture_reader", AccountHttpHandler.TestPassword);
        await accountB.SignInAsync(origin, "offline_fixture_reader", AccountHttpHandler.TestPassword);

        var libA = new SqliteBookLibraryService(pathsA, new BookMetadataService());
        var libB = new SqliteBookLibraryService(pathsB, new BookMetadataService());
        await libA.InitializeAsync();
        await libB.InitializeAsync();
        await new ReaderDataService(pathsA).InitializeAsync();
        await new ReaderDataService(pathsB).InitializeAsync();

        var livePath = Path.Combine(_root, "live-export.txt");
        var trashPath = Path.Combine(_root, "trash-export.txt");
        await File.WriteAllTextAsync(livePath, liveText);
        await File.WriteAllTextAsync(trashPath, trashText);
        await libA.ImportAsync([livePath]);
        var liveBook = Assert.Single(await libA.SearchAsync());

        const string deviceA = "b4103210b83945afa40679760554bc21";
        const string deviceB = "b4103210b83945afa40679760554bc22";
        var settings = new S3SyncSettings
        {
            AccountRegion = AccountRegion.International, EncryptionKey = "synthetic-backup-key", Prefix = "personal-books",
            Provider = SyncProvider.OfficialCloud, ProviderChosenByUser = true, Enabled = true
        };
        var engineA = ProductEngine(pathsA, protector, accountA, Factory(accountA, remote, "trash-one"));
        var engineB = ProductEngine(pathsB, protector, accountB, Factory(accountB, remote, "trash-two"));
        await new S3SyncSettingsStore(pathsA, protector).SaveAsync(deviceA, settings);
        await new S3SyncSettingsStore(pathsB, protector).SaveAsync(deviceB, settings);
        await engineA.SaveConnectionUsingLocalKeyAsync(deviceA, settings, default);
        await engineB.SaveConnectionUsingLocalKeyAsync(deviceB, settings, default);
        var a = (await engineA.LoadSettingsAsync()).Settings;
        var b = (await engineB.LoadSettingsAsync()).Settings;

        var syncLive = await engineA.SyncAsync(deviceA, a);
        Assert.False(syncLive.IsPartial, syncLive.Warning);
        var liveObjectKeys = remote.Published.Keys
            .Where(k => k.Contains("/objects/encrypted/", StringComparison.Ordinal) && !remote.Published[k].Payload.AsSpan(13).StartsWith("LZ7D"u8))
            .ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(liveObjectKeys);

        var liveExpectedBytes = await File.ReadAllBytesAsync(libA.GetAbsoluteFilePath(Assert.Single(liveBook.Files)));
        await libA.ImportAsync([trashPath]);
        var trashBook = Assert.Single(await libA.SearchAsync(), book => book.Id != liveBook.Id);
        var trashExpectedBytes = await File.ReadAllBytesAsync(libA.GetAbsoluteFilePath(Assert.Single(trashBook.Files)));
        var syncBoth = await engineA.SyncAsync(deviceA, a);
        Assert.False(syncBoth.IsPartial, syncBoth.Warning);
        var trashObjectKeys = remote.Published.Keys
            .Where(k => k.Contains("/objects/encrypted/", StringComparison.Ordinal) && !remote.Published[k].Payload.AsSpan(13).StartsWith("LZ7D"u8) && !liveObjectKeys.Contains(k))
            .ToArray();
        Assert.NotEmpty(trashObjectKeys);

        await libA.DeleteAsync(trashBook.Id);
        var syncA = await engineA.SyncAsync(deviceA, a);
        Assert.False(syncA.IsPartial, syncA.Warning);

        var session = await accountB.GetStatusAsync();
        async Task ExportAsync(string destination)
        {
            if (AccountServerEndpoints.IsFullBetaBuild || AccountServerEndpoints.IsProductionBuild)
            {
                var scope = OfficialCloudQaObjectStore.ValidateAccount(session, b, origin, DateTimeOffset.UtcNow);
                remote.RestrictToReads = true;
                await engineB.ExportReadOnlyCloudAsync(scope, destination);
                return;
            }

            var exportSettings = new S3SyncSettings
            {
                Provider = SyncProvider.OfficialCloud, ProviderChosenByUser = true, Enabled = false,
                AccountRegion = AccountRegion.International, AccountUserId = owner, AccountServerUrl = origin,
                EncryptionKey = a.EncryptionKey, DownloadBookFilesOnSync = true, Prefix = "libzora"
            };
            var exportFactory = Factory(accountB, remote, "trash-export");
            var scratch = AccountRegionPaths.ForRegion(new(Path.Combine(_root, "scratch-" + Guid.NewGuid().ToString("N"))), AccountRegion.International);
            using var store = new RegionalSyncObjectStore(new GuardedSyncObjectStore(
                exportFactory.MakeStore(exportSettings),
                exportFactory.Descriptor.Capabilities,
                retryThrottle: false), accountB, AccountRegion.International);
            var exportEngine = new S3SyncService(scratch, protector,
                SyncProviderRegistry.CreateDefault().Register(exportFactory));
            await exportEngine.ReadBackupSnapshotsAsync(store, exportSettings, default);
            await new AppBackupService(scratch, protector).ExportEncryptedAsync(destination, exportSettings.EncryptionKey, default);
        }

        var archived = Path.Combine(_root, "with-trash.libzora");
        await ExportAsync(archived);
        Assert.True(File.Exists(archived));

        var restoredPaths = AccountRegionPaths.ForRegion(new(Path.Combine(_root, "trash-restored")), AccountRegion.International);
        await new S3SyncSettingsStore(restoredPaths, protector).SaveAsync(deviceB, settings);
        await new SqliteBookLibraryService(restoredPaths, new BookMetadataService()).InitializeAsync();
        await new ReaderDataService(restoredPaths).InitializeAsync();
        await new AppBackupService(restoredPaths, protector).ImportAsync(archived);

        var restoredLib = new SqliteBookLibraryService(restoredPaths, new BookMetadataService());
        await restoredLib.InitializeAsync();
        var restoredLive = Assert.Single(await restoredLib.SearchAsync());
        Assert.Equal(liveBook.Id, restoredLive.Id);
        Assert.Equal(liveExpectedBytes, await File.ReadAllBytesAsync(restoredLib.GetAbsoluteFilePath(Assert.Single(restoredLive.Files))));

        var restoredTrashItem = Assert.Single(await restoredLib.GetTrashItemsAsync());
        Assert.Equal(trashBook.Id, restoredTrashItem.BookId);
        await restoredLib.RestoreTrashItemAsync(restoredTrashItem.Id);
        var recoveredBooks = await restoredLib.SearchAsync();
        var recoveredTrashBook = Assert.Single(recoveredBooks, book => book.Id == trashBook.Id);
        Assert.Equal(trashExpectedBytes, await File.ReadAllBytesAsync(restoredLib.GetAbsoluteFilePath(Assert.Single(recoveredTrashBook.Files))));

        // Deleting trash-only blobs must still allow exporting live books; deleting live blobs must fail.
        foreach (var trashKey in trashObjectKeys)
            Assert.True(remote.Published.TryRemove(trashKey, out _));
        var archivedMissingTrash = Path.Combine(_root, "missing-trash-blob.libzora");
        await ExportAsync(archivedMissingTrash);
        Assert.True(File.Exists(archivedMissingTrash));

        foreach (var liveKey in liveObjectKeys)
            Assert.True(remote.Published.TryRemove(liveKey, out _));
        var archivedMissingLive = Path.Combine(_root, "missing-live-blob.libzora");
        await Assert.ThrowsAsync<InvalidDataException>(() => ExportAsync(archivedMissingLive));
    }

    [Fact]
    public async Task ReadBackupSnapshots_AndPackaging_ReportMonotonicByteProgress()
    {
        var origin = OfficialCloudEndpoints.Control(sandbox: true);
        var owner = Guid.NewGuid();
        var remote = new DuplexQaFixture(sandbox: true) { SafeReclamation = true, DeltaProtocol = 7 };
        var protector = new TestHelpers.PlaintextSecretProtector();
        const string deviceA = "c4103210b83945afa40679760554bc21";
        var pathsA = AccountRegionPaths.ForRegion(new(Path.Combine(_root, "prog-a")), AccountRegion.International);
        var pathsB = AccountRegionPaths.ForRegion(new(Path.Combine(_root, "prog-b")), AccountRegion.International);
        using var httpA = ProductHttp(owner, remote);
        using var httpB = ProductHttp(owner, remote);
        using var accountA = ProductAccount(pathsA, protector, httpA, sandbox: true);
        using var accountB = ProductAccount(pathsB, protector, httpB, sandbox: true);
        await accountA.SignInAsync(origin, "offline_fixture_reader", AccountHttpHandler.TestPassword);
        await accountB.SignInAsync(origin, "offline_fixture_reader", AccountHttpHandler.TestPassword);

        var libA = new SqliteBookLibraryService(pathsA, new BookMetadataService());
        await libA.InitializeAsync();
        await new ReaderDataService(pathsA).InitializeAsync();
        var samplePath = Path.Combine(_root, "progress-book.txt");
        var paragraph = "Chapter 1\n" + string.Join("\n", Enumerable.Range(0, 6000)
            .Select(i => $"Line {i:D5}: Libzora cloud export byte progress verification payload with distinct index {i * 7919}."));
        await File.WriteAllTextAsync(samplePath, paragraph);
        await libA.ImportAsync([samplePath]);
        var importedBook = Assert.Single(await libA.SearchAsync());
        var importedFile = Assert.Single(importedBook.Files);
        Assert.True(importedFile.Size > 100_000);

        var factoryA = Factory(accountA, remote, "prog-a");
        var factoryB = Factory(accountB, remote, "prog-b");
        var engineA = ProductEngine(pathsA, protector, accountA, factoryA);
        var syncKey = "progress-export-key-2026";
        var settings = new S3SyncSettings
        {
            Provider = SyncProvider.OfficialCloud, ProviderChosenByUser = true, Enabled = true,
            AccountRegion = AccountRegion.International, AccountUserId = owner, AccountServerUrl = origin,
            EncryptionKey = syncKey, DownloadBookFilesOnSync = true, Prefix = "personal-books"
        };
        await new S3SyncSettingsStore(pathsA, protector).SaveAsync(deviceA, settings);
        await engineA.SaveConnectionUsingLocalKeyAsync(deviceA, settings, default);
        var a = (await engineA.LoadSettingsAsync()).Settings;
        Assert.False((await engineA.SyncAsync(deviceA, a)).IsPartial);

        // Verify expired retention still exposes server-reported used bytes.
        remote.RetainedDays = 7;
        remote.RestrictToReads = true;
        remote.RetentionState = "readonly";
        remote.RetentionStart = DateTimeOffset.UtcNow.AddDays(-1);
        var expiredStatus = await accountB.GetOfficialCloudStorageAsync();
        Assert.Equal(OfficialCloudStorageState.Expired, expiredStatus.State);
        Assert.NotNull(expiredStatus.Retention);
        Assert.Equal(42, expiredStatus.UsedBytes);
        Assert.Equal(0, expiredStatus.QuotaBytes);
        Assert.Equal(0, expiredStatus.RemainingBytes);
        remote.RetainedDays = 0;
        remote.RestrictToReads = false;

        var exportSettings = new S3SyncSettings
        {
            Provider = SyncProvider.OfficialCloud, ProviderChosenByUser = true, Enabled = false,
            AccountRegion = AccountRegion.International, AccountUserId = owner, AccountServerUrl = origin,
            EncryptionKey = syncKey, DownloadBookFilesOnSync = true, Prefix = "libzora"
        };
        var scratch = AccountRegionPaths.ForRegion(new(Path.Combine(_root, "prog-scratch")), AccountRegion.International);
        using var store = new RegionalSyncObjectStore(new GuardedSyncObjectStore(
            factoryB.MakeStore(exportSettings),
            factoryB.Descriptor.Capabilities,
            retryThrottle: false), accountB, AccountRegion.International);
        var exportEngine = new S3SyncService(scratch, protector,
            SyncProviderRegistry.CreateDefault().Register(factoryB));

        var downloadReports = new List<AppBackupProgress>();
        var hadDownloadBytes = await exportEngine.ReadBackupSnapshotsAsync(
            store, exportSettings, default,
            new TestHelpers.InlineProgress<AppBackupProgress>(downloadReports.Add));
        Assert.True(hadDownloadBytes);
        Assert.Contains(downloadReports, item => item.IsIndeterminate);
        var determinateDownloads = downloadReports.Where(item => !item.IsIndeterminate).ToList();
        Assert.NotEmpty(determinateDownloads);
        Assert.True(determinateDownloads.All(item => item.TotalBytes is > 0 && item.TotalBytes >= importedFile.Size));
        Assert.Equal(0.75, determinateDownloads[^1].Fraction, 3);
        Assert.Equal(determinateDownloads[^1].TotalBytes, determinateDownloads[^1].CompletedBytes);
        for (var i = 1; i < determinateDownloads.Count; i++)
            Assert.True(determinateDownloads[i].Fraction >= determinateDownloads[i - 1].Fraction);

        var packageReports = new List<AppBackupProgress>();
        var destination = Path.Combine(_root, "progress-export.libzora");
        var exportResult = await new AppBackupService(scratch, protector).ExportEncryptedAsync(
            destination, syncKey, default,
            new TestHelpers.InlineProgress<AppBackupProgress>(packageReports.Add));
        Assert.True(exportResult.ArchiveSize > 0);
        var bytePackages = packageReports.Where(item => !item.IsIndeterminate && item.TotalBytes is > 0).ToList();
        Assert.NotEmpty(bytePackages);
        Assert.Equal(1.0, bytePackages[^1].Fraction, 3);
        Assert.True(bytePackages.Count >= 2);
        for (var i = 1; i < bytePackages.Count; i++)
            Assert.True(bytePackages[i].Fraction >= bytePackages[i - 1].Fraction);
    }

    private OfficialCloudProviderFactory Factory(AccountService accounts, DuplexQaFixture mock, string leaf) =>
        new(accounts, Path.Combine(_root, "product-cache", leaf), () => new Handler(mock.ReadAsync), () => new Handler(mock.WorkerAsync));

    private static S3SyncService ProductEngine(AppPaths paths, ISecretProtector protector, AccountService accounts, OfficialCloudProviderFactory factory) =>
        new(paths, protector, accounts, AccountRegion.International, new DeviceMembershipService(accounts) { RequireSyncBuyout = true },
            SyncProviderRegistry.CreateDefault().Register(factory));

    private static AccountService ProductAccount(AppPaths paths, ISecretProtector protector, HttpClient client, bool sandbox) =>
        new(paths, protector, client, dataRegion: AccountRegion.International,
            defaultServerUrl: _ => OfficialCloudEndpoints.Control(sandbox), officialCloudProduct: true, officialCloudProductSandbox: sandbox);

    private static HttpClient ProductHttp(Guid account, DuplexQaFixture remote) => CreateAccountClient(account, (request, token) =>
    {
        var segments = request.RequestUri!.Segments;
        if (request.RequestUri.AbsolutePath.StartsWith("/api/accounts/", StringComparison.Ordinal)
            && Guid.TryParse(segments[^1], out var device))
        {
            var now = DateTimeOffset.UtcNow;
            var member = new AccountMembership(account, AccountRegion.International, "free", false, null,
                MemberEntitlements.DeviceLimit, 1, 0, 0, 0, 0, 0, 0, 0, 0, null);
            return Task.FromResult(Reply(new DeviceFeatureStatus(member,
                [new(device, "fixture", "fixture", "active", now, now)], device)));
        }
        return remote.VpsAsync(request, token);
    });
}
