using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Libzora.Tests;

public sealed class CloudKitV2SyncTrashReclamationTests
{
    private const string DefaultEncryptionKey = "cloudkit-v2-test-key";
    private const string AppleIdentityDigest = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public async Task MoveToTrashSyncsToPeerAndColdReinstallWithRetainedBlobsAndRestoresOnDemand()
    {
        var zone = new FakeCloudKitV2Zone();
        await using var deviceA = await Device.CreateAsync(zone);
        await using var deviceB = await Device.CreateAsync(zone);

        var book = await deviceA.AddBookAsync();
        var tab = new LocalPageTab(Guid.NewGuid(), "iCloud tab", "#FBE6A8", "chapter.xhtml", 0, 4, "text", "", "");
        await deviceA.Reader.UpdatePageTabsAsync(book.BookId, book.FileId, rows => rows.Add(tab));
        await deviceA.SetCoverAsync(book.BookId, "cover-bytes-" + book.BookId);
        await deviceA.SyncAsync();
        await deviceB.SyncAsync();
        Assert.Equal(1, await deviceB.BookCountAsync());

        // Move book to Trash on device A and sync.
        await deviceA.Library.DeleteAsync(book.BookId);
        Assert.Equal(0, await deviceA.BookCountAsync());
        Assert.Single(await deviceA.Library.GetTrashItemsAsync());

        await deviceA.SyncAsync();
        await deviceB.SyncAsync();

        // Device B removes the book from shelf and mirrors it in Trash.
        Assert.Equal(0, await deviceB.BookCountAsync());
        var trashB = Assert.Single(await deviceB.Library.GetTrashItemsAsync());
        Assert.Equal(book.BookId, trashB.BookId);

        // Encrypted blobs stay intact in CloudKit V2 while in Trash.
        Assert.NotEmpty(zone.ListObjectBlobs());

        // Cold reinstall (Device C) syncs and immediately sees the restorable Trash item.
        await using var cold = await Device.CreateAsync(zone);
        await cold.SyncAsync();
        Assert.Equal(0, await cold.BookCountAsync());
        var trashCold = Assert.Single(await cold.Library.GetTrashItemsAsync());
        Assert.Equal(book.BookId, trashCold.BookId);

        // Restore on cold reinstall -> book returns to shelf and downloads on demand.
        await cold.Library.RestoreTrashItemAsync(trashCold.Id);
        Assert.Equal(1, await cold.BookCountAsync());
        Assert.Empty(await cold.Library.GetTrashItemsAsync());
        var restoredBook = Assert.Single(await cold.Library.SearchAsync());
        var restoredFile = Assert.Single(restoredBook.Files);
        Assert.Equal(tab, Assert.Single(await cold.Reader.UpdatePageTabsAsync(restoredBook.Id, restoredFile.Id)));
        var downloadedPath = await cold.Service.EnsureBookFileDownloadedAsync(cold.Id, cold.Settings, restoredFile);
        Assert.Equal(book.Bytes, await File.ReadAllBytesAsync(downloadedPath));

        // Re-syncing after cold restore does not warn about missing files and clears Trash on Device A.
        var postRestoreSync = await cold.SyncAsync();
        Assert.False(postRestoreSync.IsPartial);
        Assert.Null(postRestoreSync.Warning);

        await deviceA.SyncAsync();
        Assert.Equal(1, await deviceA.BookCountAsync());
        Assert.Empty(await deviceA.Library.GetTrashItemsAsync());
    }

    [Fact]
    public async Task PurgeTrashImmediatelyPhysicallyDeletesUnreferencedBlobsFromCloudKitV2()
    {
        var zone = new FakeCloudKitV2Zone();
        await using var deviceA = await Device.CreateAsync(zone);

        var book = await deviceA.AddBookAsync();
        await deviceA.SetCoverAsync(book.BookId, "purge-cover");
        await deviceA.SyncAsync();
        Assert.Equal(2, zone.ListObjectBlobs().Count); // 1 book file + 1 cover

        await deviceA.Library.DeleteAsync(book.BookId);
        var trashItem = Assert.Single(await deviceA.Library.GetTrashItemsAsync());
        await deviceA.Library.PurgeTrashItemAsync(trashItem.Id);
        Assert.Equal(1, await deviceA.Library.GetPendingCloudPurgeCountAsync());

        // Next sync immediately deletes unreferenced blobs via atomic batch delete and clears pending count.
        var syncResult = await deviceA.SyncAsync();
        Assert.False(syncResult.IsPartial);
        Assert.Empty(zone.ListObjectBlobs());
        Assert.True(zone.BatchDeleteCalls > 0);
        Assert.Equal(0, await deviceA.Library.GetPendingCloudPurgeCountAsync());

        // Attempting to restore or re-import cannot bring the purged book back.
        await Assert.ThrowsAsync<FileNotFoundException>(() => deviceA.Library.RestoreTrashItemAsync(trashItem.Id));
    }

    [Fact]
    public async Task PurgePreservesBlobsSharedWithAnotherLiveOrTrashedBook()
    {
        var zone = new FakeCloudKitV2Zone();
        await using var deviceA = await Device.CreateAsync(zone);

        var book1 = await deviceA.AddBookAsync();
        var book2 = await deviceA.AddBookAsync();
        const string sharedCover = "shared-cover-bytes-0123456789";
        await deviceA.SetCoverAsync(book1.BookId, sharedCover);
        await deviceA.SetCoverAsync(book2.BookId, sharedCover);
        await deviceA.SyncAsync();

        // 2 unique book files + 1 shared deduplicated cover = 3 blobs in CloudKit V2.
        var blobsBefore = zone.ListObjectBlobs();
        Assert.Equal(3, blobsBefore.Count);

        // Move book1 to Trash and purge it while book2 remains live sharing the cover blob.
        await deviceA.Library.DeleteAsync(book1.BookId);
        var trashItem = Assert.Single(await deviceA.Library.GetTrashItemsAsync());
        await deviceA.Library.PurgeTrashItemAsync(trashItem.Id);

        var syncResult = await deviceA.SyncAsync();
        Assert.False(syncResult.IsPartial);
        Assert.Equal(0, await deviceA.Library.GetPendingCloudPurgeCountAsync());

        // book1's unique body blob was reclaimed (3 -> 2), while shared cover + book2 body remain!
        var blobsAfter = zone.ListObjectBlobs();
        Assert.Equal(2, blobsAfter.Count);

        // Cold device can still sync book2 and download its body.
        await using var deviceB = await Device.CreateAsync(zone);
        await deviceB.SyncAsync();
        var bBook = Assert.Single(await deviceB.Library.SearchAsync());
        Assert.Equal(book2.BookId, bBook.Id);
        var downloaded = await deviceB.Service.EnsureBookFileDownloadedAsync(deviceB.Id, deviceB.Settings, Assert.Single(bBook.Files));
        Assert.Equal(book2.Bytes, await File.ReadAllBytesAsync(downloaded));
    }

    [Fact]
    public async Task StaleOfflineDeviceCannotResurrectTerminallyPurgedBook()
    {
        var zone = new FakeCloudKitV2Zone();
        await using var deviceA = await Device.CreateAsync(zone);
        await using var deviceB = await Device.CreateAsync(zone);

        var book = await deviceA.AddBookAsync();
        await deviceA.SyncAsync();
        await deviceB.SyncAsync();
        Assert.Equal(1, await deviceB.BookCountAsync());

        // Device A moves book to Trash, purges it, and syncs (blobs physically reclaimed).
        await deviceA.Library.DeleteAsync(book.BookId);
        var trashA = Assert.Single(await deviceA.Library.GetTrashItemsAsync());
        await deviceA.Library.PurgeTrashItemAsync(trashA.Id);
        await deviceA.SyncAsync();
        Assert.Empty(zone.ListObjectBlobs());

        // Offline Device B edits the book's metadata with a newer timestamp!
        await deviceB.SqlAsync(
            "UPDATE Books SET Title = 'Edited Offline Later', UpdatedAt = $now WHERE Id = $id;",
            ("$now", DateTimeOffset.UtcNow.AddHours(1).ToString("O")),
            ("$id", book.BookId.ToString()));

        // When Device B comes online and syncs, terminal purge fence prevents resurrection and deletes locally.
        await deviceB.SyncAsync();
        Assert.Equal(0, await deviceB.BookCountAsync());
        Assert.Empty(await deviceB.Library.GetTrashItemsAsync());
        Assert.Empty(zone.ListObjectBlobs());

        // Device A re-syncs and still sees 0 books (no resurrection).
        await deviceA.SyncAsync();
        Assert.Equal(0, await deviceA.BookCountAsync());
    }

    [Fact]
    public async Task RemoveICloudBookLocalCopiesVerifiesRemoteDecryptionAndFailsClosedOnCorruptionOrTamper()
    {
        var zone = new FakeCloudKitV2Zone();
        await using var device = await Device.CreateAsync(zone, downloadOnSync: false);

        var book = await device.AddBookAsync();
        await device.SyncAsync();

        var localPath = Path.Combine(device.Paths.Library, book.BookId.ToString("N"), "book.epub");
        Assert.True(File.Exists(localPath));

        var loadedBook = Assert.Single(await device.Library.SearchAsync());
        var stored = await device.Service.LoadSettingsAsync();

        // Tamper remote blob -> eviction must fail and preserve local copy!
        var blobKey = Assert.Single(zone.ListObjectBlobs());
        var originalRemoteBytes = zone.Objects[blobKey].Bytes;
        zone.Objects[blobKey] = (zone.Objects[blobKey].Modified, [0x01, 0x02, 0x03]);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            device.Service.RemoveICloudBookLocalCopiesAsync(stored, loadedBook));
        Assert.True(File.Exists(localPath));

        // Restore valid remote blob, then tamper local file -> eviction must fail and preserve file!
        zone.Objects[blobKey] = (DateTimeOffset.UtcNow, originalRemoteBytes);
        await File.WriteAllTextAsync(localPath, "locally-modified");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            device.Service.RemoveICloudBookLocalCopiesAsync(stored, loadedBook));
        Assert.True(File.Exists(localPath));

        // Restore exact local bytes -> eviction succeeds, removing local copy while keeping book & remote blob.
        await File.WriteAllBytesAsync(localPath, book.Bytes);
        var removedCount = await device.Service.RemoveICloudBookLocalCopiesAsync(stored, loadedBook);
        Assert.Equal(1, removedCount);
        Assert.False(File.Exists(localPath));
        Assert.Equal(1, await device.BookCountAsync());
        Assert.Single(zone.ListObjectBlobs());

        // User can re-download on demand afterwards.
        var redownloaded = await device.Service.EnsureBookFileDownloadedAsync(
            device.Id, device.Settings, Assert.Single(loadedBook.Files));
        Assert.Equal(book.Bytes, await File.ReadAllBytesAsync(redownloaded));
    }

    [Fact]
    public async Task AutomaticDownloadsRestoreEvictedICloudCopyWithoutAnotherDevice()
    {
        var zone = new FakeCloudKitV2Zone();
        await using var device = await Device.CreateAsync(zone, downloadOnSync: false);
        var added = await device.AddBookAsync();
        await device.SyncAsync();
        var book = Assert.Single(await device.Library.SearchAsync());
        var path = Path.Combine(device.Paths.Data, Assert.Single(book.Files).RelativePath);
        var stored = await device.Service.LoadSettingsAsync();
        Assert.Equal(1, await device.Service.RemoveICloudBookLocalCopiesAsync(stored, book));
        Assert.False((await device.SyncAsync()).IsPartial);
        Assert.False(File.Exists(path));
        Assert.Equal(1, (await device.Service.GetStatusAsync(device.Id, device.Settings)).PendingFileDownloadCount);

        device.Settings = device.Settings with { DownloadBookFilesOnSync = true };
        await device.Service.SaveSettingsAsync(device.Id, device.Settings);
        var result = await device.SyncAsync();
        Assert.False(result.IsPartial);
        Assert.Equal(0, result.DeviceCount);
        Assert.Equal(1, result.FilesDownloaded);
        Assert.True(result.Changed);
        Assert.Equal(added.Bytes, await File.ReadAllBytesAsync(path));
        Assert.Equal(0, (await device.Service.GetStatusAsync(device.Id, device.Settings)).PendingFileDownloadCount);
        Assert.Equal(0, (await device.SyncAsync()).FilesDownloaded);
    }

    [Fact]
    public async Task ProtocolV6LegacySnapshotWithoutTrashOrPurgesStillMergesCleanly()
    {
        var zone = new FakeCloudKitV2Zone();
        await using var deviceA = await Device.CreateAsync(zone);
        await using var deviceB = await Device.CreateAsync(zone);

        var bookA = await deviceA.AddBookAsync();
        await deviceA.SyncAsync();

        // Simulate a v6 peer snapshot lacking TrashItems & TerminalPurges fields.
        var legacyDeviceId = Guid.NewGuid().ToString("N");
        var legacyBookId = Guid.NewGuid();
        var legacyBook = new S3SyncBook
        {
            Id = legacyBookId,
            Title = "Legacy v6 Book",
            Authors = "Author",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-2)
        };
        var legacySnapshot = new S3SyncSnapshot
        {
            Version = 6,
            MinimumReaderVersion = 6,
            DeviceId = legacyDeviceId,
            CreatedAt = DateTimeOffset.UtcNow,
            Books = [legacyBook],
            TrashItems = null,
            TerminalPurges = null
        };
        var legacyKey = $"regions/international/libzora/devices/{legacyDeviceId}/snapshot.bin";
        zone.Objects[legacyKey] = (DateTimeOffset.UtcNow, EncodeSnapshot(legacySnapshot, DefaultEncryptionKey));

        var result = await deviceB.SyncAsync();
        Assert.False(result.IsPartial);
        var booksOnB = await deviceB.Library.SearchAsync();
        Assert.Equal(2, booksOnB.Count);
        Assert.Contains(booksOnB, b => b.Id == bookA.BookId);
        Assert.Contains(booksOnB, b => b.Id == legacyBookId);
    }

    [Fact]
    public async Task RevisionPinnedCleanupAbortsOnConflictAndPreservesBlobReferencedByConcurrentPeer()
    {
        var zone = new FakeCloudKitV2Zone();
        await using var deviceA = await Device.CreateAsync(zone);
        await using var deviceB = await Device.CreateAsync(zone);

        var book1 = await deviceA.AddBookAsync();
        await deviceA.SyncAsync();
        Assert.Single(zone.ListObjectBlobs());

        // Device A moves book1 to Trash and permanently purges it locally.
        await deviceA.Library.DeleteAsync(book1.BookId);
        var trashA = Assert.Single(await deviceA.Library.GetTrashItemsAsync());
        await deviceA.Library.PurgeTrashItemAsync(trashA.Id);

        // Right before Device A executes conditional physical deletion, Device B concurrently syncs a new book sharing the same blob!
        var raced = false;
        zone.BeforeConditionalDelete = async () =>
        {
            if (raced) return;
            raced = true;
            await deviceB.AddBookAsync(book1.Bytes);
            await deviceB.SyncAsync();
        };

        var syncResult = await deviceA.SyncAsync();
        Assert.True(raced);
        Assert.False(syncResult.IsPartial, syncResult.Warning);
        Assert.Null(syncResult.Warning);

        // Concurrent write caused SyncConflictException -> Device A re-read Device B's new snapshot and spared the shared blob!
        Assert.Single(zone.ListObjectBlobs());
        Assert.Equal(0, await deviceA.Library.GetPendingCloudPurgeCountAsync());

        // A cold device can still sync Device B's book and download its bytes.
        await using var cold = await Device.CreateAsync(zone);
        await cold.SyncAsync();
        var coldBook = Assert.Single(await cold.Library.SearchAsync());
        var downloaded = await cold.Service.EnsureBookFileDownloadedAsync(cold.Id, cold.Settings, Assert.Single(coldBook.Files));
        Assert.Equal(book1.Bytes, await File.ReadAllBytesAsync(downloaded));
    }

    [Fact]
    public async Task RevisionPinnedCleanupLeavesPurgePendingWhenConflictPersists()
    {
        var zone = new FakeCloudKitV2Zone();
        await using var deviceA = await Device.CreateAsync(zone);

        var book = await deviceA.AddBookAsync();
        await deviceA.SyncAsync();
        await deviceA.Library.DeleteAsync(book.BookId);
        var trashA = Assert.Single(await deviceA.Library.GetTrashItemsAsync());
        await deviceA.Library.PurgeTrashItemAsync(trashA.Id);

        var conflictCount = 0;
        zone.BeforeConditionalDelete = () =>
        {
            conflictCount++;
            zone.BumpRevision();
            return Task.CompletedTask;
        };

        var syncResult = await deviceA.SyncAsync();
        Assert.Equal(2, conflictCount);
        Assert.False(syncResult.IsPartial, syncResult.Warning);
        Assert.Single(zone.ListObjectBlobs());
        Assert.Equal(1, await deviceA.Library.GetPendingCloudPurgeCountAsync());

        // Once conflicts clear, the next sync reclaims the blob cleanly.
        zone.BeforeConditionalDelete = null;
        var retryResult = await deviceA.SyncAsync();
        Assert.False(retryResult.IsPartial, retryResult.Warning);
        Assert.Empty(zone.ListObjectBlobs());
        Assert.Equal(0, await deviceA.Library.GetPendingCloudPurgeCountAsync());
    }

    private static byte[] EncodeSnapshot(S3SyncSnapshot snapshot, string encryptionKey)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(snapshot);
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            gzip.Write(json, 0, json.Length);
        var plain = compressed.ToArray();

        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(encryptionKey), salt, 120_000, HashAlgorithmName.SHA256, 32);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        var magic = Encoding.ASCII.GetBytes("LIBZORA-SYNC1");
        using (var aes = new AesGcm(key, 16))
            aes.Encrypt(nonce, plain, cipher, tag, magic);

        using var output = new MemoryStream();
        output.Write(magic);
        output.Write(salt);
        output.Write(nonce);
        output.Write(tag);
        output.Write(cipher);
        return output.ToArray();
    }

    private sealed class FakeCloudKitV2Zone
    {
        private long _revision;
        public ConcurrentDictionary<string, (DateTimeOffset Modified, byte[] Bytes)> Objects { get; } =
            new(StringComparer.Ordinal);
        public int BatchDeleteCalls { get; private set; }
        public Func<Task>? BeforeConditionalDelete { get; set; }
        public long Revision => Interlocked.Read(ref _revision);
        public long BumpRevision() => Interlocked.Increment(ref _revision);

        public List<string> ListObjectBlobs() => Objects.Keys
            .Where(k => k.Contains("/objects/", StringComparison.Ordinal))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

        public void RecordBatchDelete() => BatchDeleteCalls++;
    }

    private sealed class FakeCloudKitV2ProviderFactory(FakeCloudKitV2Zone zone)
        : ISyncProviderFactory, ISyncProviderValidator, ISyncProviderAccountBinding,
          ISyncProviderReadiness, ISyncProviderLocalActivation, ISyncProviderAsyncActivation
    {
        public SyncProviderDescriptor Descriptor { get; } = new(
            SyncProvider.ICloud,
            SyncProviderIds.ICloud,
            "iCloud",
            new SyncProviderCapabilities(SupportsRangeRead: false, ReliableListing: true,
                ReliableLastModified: true, MaxConcurrentRequests: 2),
            new SyncProviderUiHints(SupportsProfileImportExport: false));

        public Task<SyncProviderReadiness> CheckReadinessAsync(S3SyncSettings settings, CancellationToken cancellationToken) =>
            Task.FromResult(new SyncProviderReadiness(SyncProviderReadinessState.Ready));

        public bool IsLocallyActivated(S3SyncSettings settings) =>
            settings.ICloudAccountIdentity == "ck2:" + AppleIdentityDigest;

        public S3SyncSettings Normalize(S3SyncSettings settings) => settings with { Prefix = "libzora" };
        public string? Validate(S3SyncSettings settings) => settings.AccountUserId == Guid.Empty ? "Missing account" : null;
        public S3SyncSettings BindAccount(S3SyncSettings settings, bool allowAccountChange = false) => Normalize(settings);
        public Task<S3SyncSettings> BindOnEnableAsync(S3SyncSettings settings, CancellationToken cancellationToken) =>
            Task.FromResult(Normalize(settings) with { ICloudAccountIdentity = "ck2:" + AppleIdentityDigest });

        public string BuildStorageIdentity(S3SyncSettings settings) =>
            $"cloudkit-v2|{settings.AccountRegion}|{settings.AccountUserId:N}|{settings.ICloudAccountIdentity}";

        public bool IsSameRemoteDirectory(S3SyncSettings left, S3SyncSettings right) =>
            left.AccountUserId == right.AccountUserId && left.AccountRegion == right.AccountRegion;

        public ISyncObjectStore Create(S3SyncSettings settings) => new FakeCloudKitV2Store(zone);
    }

    private sealed class FakeCloudKitV2Store(FakeCloudKitV2Zone zone) : ISyncObjectStore, ISyncBatchDeleteStore, ISyncRevisionedCleanupStore
    {
        public bool SupportsRevisionedCleanup => true;

        public Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>(zone.Objects.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToArray());

        public Task<IReadOnlyList<SyncObjectMetadata>> ListObjectsAsync(string prefix, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SyncObjectMetadata>>(zone.Objects
                .Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new SyncObjectMetadata(pair.Key, pair.Value.Modified))
                .ToArray());

        public async Task<SyncVersionedListing> ListObjectsWithRevisionAsync(string prefix, CancellationToken cancellationToken)
        {
            var rev = zone.Revision;
            var items = await ListObjectsAsync(prefix, cancellationToken);
            return new(rev.ToString(System.Globalization.CultureInfo.InvariantCulture), items);
        }

        public async Task<string> DeleteBatchIfRevisionAsync(
            IReadOnlyList<string> keys,
            string expectedRevision,
            CancellationToken cancellationToken)
        {
            if (zone.BeforeConditionalDelete is { } hook)
                await hook();
            var expected = long.Parse(expectedRevision, System.Globalization.CultureInfo.InvariantCulture);
            if (zone.Revision != expected)
                throw new SyncConflictException("Simulated CloudKit V2 manifest revision conflict.");
            zone.RecordBatchDelete();
            foreach (var key in keys)
                zone.Objects.TryRemove(key, out _);
            return zone.BumpRevision().ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult(zone.Objects.ContainsKey(key));

        public Task<SyncObjectRead> OpenReadAsync(string key, CancellationToken cancellationToken, long rangeStart = 0)
        {
            if (!zone.Objects.TryGetValue(key, out var entry))
                throw new SyncObjectNotFoundException("Not found: " + key);
            var stream = new MemoryStream(entry.Bytes, writable: false);
            return Task.FromResult(new SyncObjectRead(stream, entry.Bytes.Length, stream));
        }

        public async Task PutAsync(string key, Stream input, string contentType, CancellationToken cancellationToken,
            string? knownSha256 = null)
        {
            using var copy = new MemoryStream();
            await input.CopyToAsync(copy, cancellationToken);
            zone.Objects[key] = (DateTimeOffset.UtcNow, copy.ToArray());
            zone.BumpRevision();
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            zone.Objects.TryRemove(key, out _);
            zone.BumpRevision();
            return Task.CompletedTask;
        }

        public Task DeleteBatchAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
        {
            zone.RecordBatchDelete();
            foreach (var key in keys)
                zone.Objects.TryRemove(key, out _);
            zone.BumpRevision();
            return Task.CompletedTask;
        }

        public Task TestWriteAsync(string prefix, CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class Device : IAsyncDisposable
    {
        public required string Root { get; init; }
        public required AppPaths Paths { get; init; }
        public required SqliteBookLibraryService Library { get; init; }
        public required ReaderDataService Reader { get; init; }
        public required S3SyncService Service { get; init; }
        public required AccountService Accounts { get; init; }
        public required S3SyncSettings Settings { get; set; }
        public string Id { get; } = Guid.NewGuid().ToString("N");

        public Task<S3SyncResult> SyncAsync() => Service.SyncAsync(Id, Settings);

        public static async Task<Device> CreateAsync(FakeCloudKitV2Zone zone, bool downloadOnSync = true)
        {
            var root = TestHelpers.CreateTempDirectory();
            var paths = new AppPaths(root);
            var protector = new TestHelpers.PlaintextSecretProtector();
            var library = new SqliteBookLibraryService(paths, new BookMetadataService());
            var reader = new ReaderDataService(paths);
            await library.InitializeAsync();
            await reader.InitializeAsync();
            var accounts = new AccountService(paths, protector, dataRegion: AccountRegion.International);
            await accounts.SelectRegionAsync(AccountRegion.International);
            var registry = SyncProviderRegistry.CreateDefault().Register(new FakeCloudKitV2ProviderFactory(zone));
            var service = new S3SyncService(paths, protector, accounts, AccountRegion.International,
                TestHelpers.ActivatedFeatures, registry);
            var settings = new S3SyncSettings
            {
                Provider = SyncProvider.ICloud,
                ProviderChosenByUser = true,
                Enabled = true,
                DownloadBookFilesOnSync = downloadOnSync,
                AccountRegion = AccountRegion.International,
                AccountUserId = Guid.Parse("c0513a1c-cc15-4005-ab4a-2166141068a5"),
                AccountServerUrl = "https://example.invalid",
                EncryptionKey = DefaultEncryptionKey,
                Prefix = "libzora",
                ICloudAccountIdentity = "ck2:" + AppleIdentityDigest
            };
            var device = new Device
            {
                Root = root, Paths = paths, Library = library, Reader = reader,
                Accounts = accounts, Service = service, Settings = settings
            };
            await service.SaveSettingsAsync(device.Id, device.Settings);
            device.Settings = (await service.LoadSettingsAsync()).Settings;
            await service.InitializeDeletionTrackingAsync(deviceId: device.Id);
            return device;
        }

        public async Task<(Guid BookId, Guid FileId, byte[] Bytes)> AddBookAsync(byte[]? contentBytes = null)
        {
            var bookId = Guid.NewGuid();
            var fileId = Guid.NewGuid();
            var bytes = contentBytes ?? Encoding.UTF8.GetBytes("CloudKit V2 book content " + bookId);
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var relativePath = Path.Combine("library", bookId.ToString("N"), "book.epub");
            var path = Path.Combine(Paths.Data, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, bytes);
            await SqlAsync("""
                INSERT INTO Books (Id, Title, Authors, Tags, Category, IsFavorite, ReadingStatus, CreatedAt, UpdatedAt)
                VALUES ($book, $title, 'Author', '', '', 0, 0, $time, $time);
                INSERT INTO BookFiles (Id, BookId, Format, RelativePath, Size, Sha256)
                VALUES ($file, $book, 'epub', $path, $size, $hash);
                """, ("$book", bookId.ToString()), ("$file", fileId.ToString()), ("$title", "Book " + bookId),
                ("$time", DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O")),
                ("$path", relativePath), ("$size", bytes.Length), ("$hash", hash));
            return (bookId, fileId, bytes);
        }

        public async Task SetCoverAsync(Guid bookId, string content)
        {
            var relative = Path.Combine("covers", bookId.ToString("N") + ".jpg");
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Paths.Data, relative))!);
            await File.WriteAllBytesAsync(Path.Combine(Paths.Data, relative), Encoding.UTF8.GetBytes(content));
            await SqlAsync("UPDATE Books SET CoverPath = $path, UpdatedAt = $time WHERE Id = $book;",
                ("$path", relative), ("$time", DateTimeOffset.UtcNow.ToString("O")), ("$book", bookId.ToString()));
        }

        public async Task SqlAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using var connection = new SqliteConnection($"Data Source={Paths.Database}");
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync();
        }

        public async Task<long> BookCountAsync()
        {
            await using var connection = new SqliteConnection($"Data Source={Paths.Database}");
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM Books;";
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        public ValueTask DisposeAsync()
        {
            TestHelpers.TryDelete(Root);
            return ValueTask.CompletedTask;
        }
    }
}
