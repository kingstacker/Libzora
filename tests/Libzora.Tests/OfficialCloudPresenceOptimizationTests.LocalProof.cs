using System.Text;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Libzora.Tests;

public sealed partial class OfficialCloudPresenceOptimizationTests
{
    private sealed record Fixture(AppPaths Paths, S3SyncService Engine, FullStore Store,
        SqliteBookLibraryService Library, ReaderDataService Reader, S3SyncSettings Settings, string Device)
    {
        public string OwnKey => $"{Settings.Prefix}/devices/{Device}/snapshot.bin";
        public Task<S3SyncResult> Sync(S3SyncOptions? options = null) => Engine.SyncAsync(Device, Settings, options: options);
        public async Task<S3SyncState> State() => JsonSerializer.Deserialize<S3SyncState>(
            await File.ReadAllTextAsync(Path.Combine(Paths.Data, "s3-sync-state.json")))!;
        public async Task EditState(Action<S3SyncState> edit)
        {
            var state = await State(); edit(state);
            await File.WriteAllTextAsync(Path.Combine(Paths.Data, "s3-sync-state.json"), JsonSerializer.Serialize(state));
        }
        public async Task Sql(string sql)
        {
            await using var connection = new SqliteConnection($"Data Source={Paths.Database}");
            await connection.OpenAsync();
            using var command = connection.CreateCommand(); command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
        public async Task<Book> AddBook()
        {
            var input = Path.Combine(Paths.Root, Guid.NewGuid().ToString("N") + ".txt");
            await File.WriteAllTextAsync(input, "Synthetic book for official cloud local-proof regression.");
            await Library.ImportAsync([input]);
            return Assert.Single(await Library.SearchAsync());
        }
    }

    private async Task<Fixture> CreateFixture(bool revisioned = false, bool withBook = false)
    {
        var paths = new AppPaths(_root); paths.EnsureDirectories();
        var store = new FullStore { SupportsRevisionedCleanup = revisioned };
        var engine = new S3SyncService(paths, new TestHelpers.PlaintextSecretProtector(),
            SyncProviderRegistry.CreateDefault().Register(new Factory(store)), new AllowAllFeatures())
            { LocalFileChangeStamps = new Libzora.Platform.Common.LocalFileChangeStampSource() };
        var settings = new S3SyncSettings { Enabled = true, Provider = SyncProvider.OfficialCloud,
            AccountRegion = AccountRegion.International, AccountUserId = Guid.NewGuid(),
            AccountServerUrl = "https://api.libzora.org", Prefix = "libzora", EncryptionKey = "fictional-local-proof-key" };
        var library = new SqliteBookLibraryService(paths, new BookMetadataService()); await library.InitializeAsync();
        var reader = new ReaderDataService(paths); await reader.InitializeAsync();
        var fixture = new Fixture(paths, engine, store, library, reader, settings, Guid.NewGuid().ToString("N"));
        if (withBook) await fixture.AddBook();
        Assert.False((await fixture.Sync()).IsPartial);
        Assert.NotNull((await fixture.State()).LocalProof);
        return fixture;
    }

    private static void AssertNoCapture(Fixture fixture, int captures, int hashes)
    {
        Assert.Equal(captures, fixture.Engine.LocalSnapshotCaptureCount);
        Assert.Equal(hashes, fixture.Engine.SnapshotContentHashCount);
    }

    [Fact]
    public async Task LocalProofHitsBeforeCaptureWithOwnSnapshotExcludedAndSurvivesRestart()
    {
        var f = await CreateFixture(withBook: true);
        f.Store.ExcludedDevice = f.Device;
        var captures = f.Engine.LocalSnapshotCaptureCount; var hashes = f.Engine.SnapshotContentHashCount;
        var lists = f.Store.Lists; var puts = f.Store.Puts; var reads = f.Store.Reads;
        var baseline = await File.ReadAllBytesAsync(Path.Combine(f.Paths.Data, "s3-sync-baseline.json.gz"));
        Assert.False((await f.Sync()).Changed);
        AssertNoCapture(f, captures, hashes);
        Assert.Equal(lists + 1, f.Store.Lists); Assert.Equal(puts, f.Store.Puts); Assert.Equal(reads, f.Store.Reads);
        Assert.True(f.Store.Heads > 0);
        Assert.Equal(baseline, await File.ReadAllBytesAsync(Path.Combine(f.Paths.Data, "s3-sync-baseline.json.gz")));
        var restarted = new S3SyncService(f.Paths, new TestHelpers.PlaintextSecretProtector(),
            SyncProviderRegistry.CreateDefault().Register(new Factory(f.Store)), new AllowAllFeatures())
            { LocalFileChangeStamps = new Libzora.Platform.Common.LocalFileChangeStampSource() };
        await restarted.SyncAsync(f.Device, f.Settings);
        Assert.Equal(0, restarted.LocalSnapshotCaptureCount); Assert.Equal(0, restarted.SnapshotContentHashCount);
    }

    [Theory]
    [InlineData("book")]
    [InlineData("settings")]
    [InlineData("delete")]
    [InlineData("progress")]
    [InlineData("stats")]
    [InlineData("annotation-old-time")]
    [InlineData("metadata")]
    [InlineData("cleanup")]
    [InlineData("trigger-removed")]
    public async Task DurableLocalChangesInvalidateProof(string change)
    {
        var f = await CreateFixture(withBook: true);
        var book = Assert.Single(await f.Library.SearchAsync()); var file = Assert.Single(book.Files);
        var annotation = new ReaderAnnotation { Id = Guid.NewGuid(), BookId = book.Id, BookFileId = file.Id,
            ChapterPath = "chapter.xhtml", SelectedText = "Synthetic quote", Note = "before" };
        if (change == "annotation-old-time") { await f.Reader.SaveAnnotationAsync(annotation); await f.Sync(); }
        var captures = f.Engine.LocalSnapshotCaptureCount;
        switch (change)
        {
            case "book": await f.Library.RenameBookAsync(book.Id, "Edited synthetic title"); break;
            case "settings": await new AppSettingsStore(f.Paths).SaveAsync(new AppSettings { AutoBackupRetention = 17 }); break;
            case "delete": await f.Library.DeleteAsync(book.Id); break;
            case "progress": await f.Reader.SaveProgressAsync(new ReaderProgressRow(book.Id, file.Id,
                "chapter.xhtml", null, 1, 10, 20, 0, DateTimeOffset.UtcNow)); break;
            case "stats": await f.Reader.AddReadingTimeAsync(book.Id, file.Id, 100, 20, 1, 5); break;
            case "annotation-old-time": await f.Sql($"UPDATE ReaderAnnotations SET Note='after' WHERE Id='{annotation.Id}';"); break;
            case "metadata": await f.Sql("INSERT OR REPLACE INTO S3SyncLocalMetadata(Key,Value) VALUES('proof-regression','1');"); break;
            case "cleanup": await f.Sql("INSERT INTO LocalFileCleanupQueue(RelativePath) VALUES('covers/missing.jpg');"); break;
            case "trigger-removed": await f.Sql("DROP TRIGGER S3SyncLocalMutation_Books_Update;"); break;
        }
        await f.Sync();
        Assert.True(f.Engine.LocalSnapshotCaptureCount > captures);
        if (change == "annotation-old-time")
            Assert.Equal("after", (await f.Reader.GetAnnotationsAsync(file.Id)).Single().Note);
        if (change == "settings") Assert.Equal(17, (await new AppSettingsStore(f.Paths).LoadAsync()).AutoBackupRetention);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedFileBytesOrMissingFileNeverHitEvenWithOriginalTimestamp(bool missing)
    {
        var f = await CreateFixture(withBook: true);
        var file = Assert.Single(Assert.Single(await f.Library.SearchAsync()).Files);
        var path = f.Library.GetAbsoluteFilePath(file); var original = await File.ReadAllBytesAsync(path);
        var modified = File.GetLastWriteTimeUtc(path); var captures = f.Engine.LocalSnapshotCaptureCount;
        if (missing) File.Delete(path);
        else
        {
            var changed = original.ToArray(); changed[0] ^= 1;
            await File.WriteAllBytesAsync(path, changed); File.SetLastWriteTimeUtc(path, modified);
        }
        Assert.True((await f.Sync()).IsPartial);
        Assert.True(f.Engine.LocalSnapshotCaptureCount > captures);
        await File.WriteAllBytesAsync(path, original);
        Assert.False((await f.Sync()).IsPartial);
        captures = f.Engine.LocalSnapshotCaptureCount; var hashes = f.Engine.SnapshotContentHashCount;
        await f.Sync(); AssertNoCapture(f, captures, hashes);
    }

    [Fact]
    public async Task MissingLocalBodyReportsOnlyLocalIdsAndRecoversWithDownloadOptIn()
    {
        var f = await CreateFixture(withBook: true);
        var book = Assert.Single(await f.Library.SearchAsync());
        var file = Assert.Single(book.Files);
        var path = f.Library.GetAbsoluteFilePath(file);
        var original = await File.ReadAllBytesAsync(path);
        File.Delete(path);

        var partial = await f.Sync();
        Assert.True(partial.IsPartial);
        Assert.Equal(book.Id, Assert.Single(partial.MissingBookIds));
        Assert.Contains("云端仍有副本", partial.Warning);
        Assert.DoesNotContain(book.Title, partial.Warning);
        Assert.DoesNotContain(file.Sha256, partial.Warning, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(f.Paths.Root, partial.Warning);
        Assert.DoesNotContain(book.Id.ToString(), JsonSerializer.Serialize(partial));
        Assert.False(File.Exists(path));
        Assert.Empty((await f.State()).RemoteOnlyFileHashes);
        Assert.True((await f.Sync()).IsPartial);

        var restored = await f.Engine.SyncAsync(f.Device, f.Settings with { DownloadBookFilesOnSync = true });
        Assert.False(restored.IsPartial, restored.Warning);
        Assert.Empty(restored.MissingBookIds);
        Assert.True(restored.Changed);
        Assert.Equal(1, restored.FilesDownloaded);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.NotNull((await f.State()).LocalProof);
    }

    private async Task<Fixture> CreateBodyOnlyFixture()
    {
        var f = await CreateFixture();
        await f.AddBook();
        // Exclude generated covers so the only uploaded blob is the body.
        await f.Sql("UPDATE Books SET CoverPath=NULL;");
        Assert.False((await f.Sync()).IsPartial);
        return f;
    }

    [Fact]
    public async Task LostLocalBodyAndReclaimedObjectCannotUseCachedUploadHintToPublish()
    {
        var f = await CreateBodyOnlyFixture();
        var book = Assert.Single(await f.Library.SearchAsync());
        var file = Assert.Single(book.Files);
        var before = await f.State();
        File.Delete(f.Library.GetAbsoluteFilePath(file));
        await f.Store.DeleteAsync(Assert.Single(before.KnownUploadedBlobKeys), default);
        await f.Sql($"UPDATE Books SET Title='Unsynced edit' WHERE Id='{book.Id}';");
        var puts = f.Store.Puts;

        var partial = await f.Engine.SyncAsync(f.Device, f.Settings with { DownloadBookFilesOnSync = true });
        Assert.True(partial.IsPartial);
        Assert.Equal(book.Id, Assert.Single(partial.MissingBookIds));
        Assert.Contains("云端也未找到副本", partial.Warning);
        Assert.Equal(puts, f.Store.Puts);
        var after = await f.State();
        Assert.Equal(before.BaselineHash, after.BaselineHash);
        Assert.Equal(before.DeltaCursor, after.DeltaCursor);
        Assert.Empty(after.RemoteOnlyFileHashes);
        Assert.Equal("Unsynced edit", Assert.Single(await f.Library.SearchAsync()).Title);
    }

    [Fact]
    public async Task InvalidCloudCopyNeverReplacesMissingBodyOrAdvancesBaseline()
    {
        var f = await CreateBodyOnlyFixture();
        var book = Assert.Single(await f.Library.SearchAsync());
        var path = f.Library.GetAbsoluteFilePath(Assert.Single(book.Files));
        var before = await f.State();
        File.Delete(path);
        f.Store.Inject(Assert.Single(before.KnownUploadedBlobKeys), new byte[128], DateTimeOffset.UtcNow);
        var puts = f.Store.Puts;

        var partial = await f.Engine.SyncAsync(f.Device, f.Settings with { DownloadBookFilesOnSync = true });
        Assert.True(partial.IsPartial);
        Assert.Equal(book.Id, Assert.Single(partial.MissingBookIds));
        Assert.Contains("未能安全恢复", partial.Warning);
        Assert.False(File.Exists(path));
        Assert.Equal(puts, f.Store.Puts);
        Assert.Equal(before.LastSyncAt, (await f.State()).LastSyncAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingBodyRecoveryRespectsConcurrentFileOrRowChange(bool changeRow)
    {
        var f = await CreateBodyOnlyFixture();
        var book = Assert.Single(await f.Library.SearchAsync());
        var file = Assert.Single(book.Files);
        var path = f.Library.GetAbsoluteFilePath(file);
        var before = await f.State();
        var key = Assert.Single(before.KnownUploadedBlobKeys);
        File.Delete(path);
        f.Store.BeforeOpenRead = requested =>
        {
            if (requested != key) return;
            if (!changeRow) { File.WriteAllText(path, "Concurrent edit"); return; }
            using var db = new SqliteConnection($"Data Source={f.Paths.Database}");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE BookFiles SET RelativePath=RelativePath || '.renamed' WHERE Id=$id;";
            command.Parameters.AddWithValue("$id", file.Id.ToString());
            Assert.Equal(1, command.ExecuteNonQuery());
        };

        var partial = await f.Engine.SyncAsync(f.Device, f.Settings with { DownloadBookFilesOnSync = true });
        Assert.True(partial.IsPartial);
        Assert.Equal(0, partial.FilesDownloaded);
        Assert.Equal(before.LastSyncAt, (await f.State()).LastSyncAt);
        if (changeRow) Assert.False(File.Exists(path));
        else Assert.Equal("Concurrent edit", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task MissingCoverIsNotReportedAsAMissingBookBody()
    {
        var f = await CreateFixture(withBook: true);
        var book = Assert.Single(await f.Library.SearchAsync());
        await File.WriteAllTextAsync(Path.Combine(f.Paths.Covers, "synthetic.jpg"), "cover");
        await f.Sql($"UPDATE Books SET CoverPath='covers/synthetic.jpg' WHERE Id='{book.Id}';");
        Assert.False((await f.Sync()).IsPartial);
        File.Delete(Path.Combine(f.Paths.Covers, "synthetic.jpg"));

        var partial = await f.Sync();
        Assert.True(partial.IsPartial);
        Assert.Empty(partial.MissingBookIds);
        Assert.Contains("封面文件缺失", partial.Warning);
    }

    [Fact]
    public async Task CoverBytesChangedWithoutDatabaseWriteInvalidateProof()
    {
        var f = await CreateFixture(withBook: true);
        var book = Assert.Single(await f.Library.SearchAsync());
        await File.WriteAllTextAsync(Path.Combine(f.Paths.Covers, "synthetic.jpg"), "cover-before");
        await f.Sql($"UPDATE Books SET CoverPath='covers/synthetic.jpg' WHERE Id='{book.Id}';");
        await f.Sync(); Assert.NotNull((await f.State()).LocalProof);
        var path = Path.Combine(f.Paths.Covers, "synthetic.jpg"); var modified = File.GetLastWriteTimeUtc(path);
        await File.WriteAllTextAsync(path, "cover-after!"); File.SetLastWriteTimeUtc(path, modified);
        var captures = f.Engine.LocalSnapshotCaptureCount;
        Assert.False((await f.Sync()).IsPartial); Assert.True(f.Engine.LocalSnapshotCaptureCount > captures);
        Assert.NotNull((await f.State()).LocalProof);
    }

    [Theory]
    [InlineData("wipe")]
    [InlineData("peer")]
    [InlineData("weak-etag")]
    [InlineData("republish")]
    [InlineData("no-proof")]
    [InlineData("pending-settings")]
    [InlineData("deferred-progress")]
    public async Task RemoteOrPendingWorkCannotBeSkipped(string change)
    {
        var f = await CreateFixture();
        var captures = f.Engine.LocalSnapshotCaptureCount;
        S3SyncOptions? options = null;
        switch (change)
        {
            case "wipe": f.Store.ExcludedDevice = f.Device; f.Store.Clear(); break;
            case "peer": await (await PeerFixture(f)).Sync(); break;
            case "weak-etag":
                await (await PeerFixture(f)).Sync();
                await f.Sync(); captures = f.Engine.LocalSnapshotCaptureCount; f.Store.WeakVersions = true; break;
            case "republish": await f.EditState(state => state.LastSnapshotUploadAt = DateTimeOffset.UtcNow.AddDays(-31)); break;
            case "no-proof": await f.EditState(state => state.LocalProof = null); break;
            case "pending-settings": await f.EditState(state => state.PendingAppVersions = new() { ["app"] = new S3AppSettingStamp("pending", "pending") }); break;
            case "deferred-progress": options = new S3SyncOptions { DeferredProgressBookFileId = Guid.NewGuid() }; break;
        }
        await f.Sync(options);
        Assert.True(f.Engine.LocalSnapshotCaptureCount > captures);
    }

    [Fact]
    public async Task WriteDuringSnapshotPublicationCannotBeHiddenByNewProof()
    {
        var f = await CreateFixture(withBook: true);
        var book = Assert.Single(await f.Library.SearchAsync());
        await f.Library.RenameBookAsync(book.Id, "First edit");
        f.Store.BeforeSnapshotPut = () => f.Library.RenameBookAsync(book.Id, "Concurrent edit");
        await f.Sync(); f.Store.BeforeSnapshotPut = null;
        Assert.Null((await f.State()).LocalProof);
        var captures = f.Engine.LocalSnapshotCaptureCount;
        await f.Sync(); Assert.True(f.Engine.LocalSnapshotCaptureCount > captures);
        Assert.NotNull((await f.State()).LocalProof);
    }

    [Fact]
    public async Task ConcurrentWriteDuringRemotePresenceCheckIsCaptured()
    {
        var f = await CreateFixture(withBook: true);
        var book = Assert.Single(await f.Library.SearchAsync());
        f.Store.ExcludedDevice = f.Device;
        f.Store.BeforeHead = () => f.Library.RenameBookAsync(book.Id, "Write during HEAD");
        var captures = f.Engine.LocalSnapshotCaptureCount;
        await f.Sync();
        Assert.True(f.Engine.LocalSnapshotCaptureCount > captures);
        Assert.Equal("Write during HEAD", Assert.Single(await f.Library.SearchAsync()).Title);
    }

    private sealed class RevokedFeatures : IDeviceFeatureAccess
    {
        public Task EnsureFeatureAsync(DeviceFeature feature, CancellationToken cancellationToken = default) =>
            throw new DeviceFeatureRequiredException("Synthetic revoked grant.");
    }

    [Fact]
    public async Task ExistingLocalProofDoesNotBypassLiveFeatureAuthorization()
    {
        var f = await CreateFixture();
        var revoked = new S3SyncService(f.Paths, new TestHelpers.PlaintextSecretProtector(),
            SyncProviderRegistry.CreateDefault().Register(new Factory(f.Store)), new RevokedFeatures());
        var lists = f.Store.Lists;
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => revoked.SyncAsync(f.Device, f.Settings));
        Assert.Equal(lists, f.Store.Lists); Assert.Equal(0, revoked.LocalSnapshotCaptureCount);
    }

    [Fact]
    public async Task DailyRevisionCleanupWithoutCandidatesDoesNotCaptureOrReadSnapshots()
    {
        var f = await CreateFixture(revisioned: true);
        await (await PeerFixture(f)).Sync();
        await f.Sync();
        await f.EditState(state => state.LastRemoteCleanupAt = DateTimeOffset.UtcNow.AddDays(-2));
        var captures = f.Engine.LocalSnapshotCaptureCount; var hashes = f.Engine.SnapshotContentHashCount;
        var reads = f.Store.Reads; var lists = f.Store.RevisionLists;
        await f.Sync(); AssertNoCapture(f, captures, hashes);
        Assert.Equal(reads, f.Store.Reads); Assert.Equal(lists + 1, f.Store.RevisionLists);
        Assert.True((await f.State()).LastRemoteCleanupAt > DateTimeOffset.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public async Task CleanupFailureRemainsDueAndRetriesOnNextIdlePass()
    {
        var f = await CreateFixture(revisioned: true);
        var due = DateTimeOffset.UtcNow.AddDays(-2);
        await f.EditState(state => state.LastRemoteCleanupAt = due); f.Store.FailCleanup = true;
        var captures = f.Engine.LocalSnapshotCaptureCount; var hashes = f.Engine.SnapshotContentHashCount;
        Assert.True((await f.Sync()).IsPartial); AssertNoCapture(f, captures, hashes);
        Assert.Equal(due, (await f.State()).LastRemoteCleanupAt);
        f.Store.FailCleanup = false; Assert.False((await f.Sync()).IsPartial);
        AssertNoCapture(f, captures, hashes); Assert.True((await f.State()).LastRemoteCleanupAt > due);
    }

    [Fact]
    public async Task RevisionConflictNeverDeletesOrStampsCleanupComplete()
    {
        var f = await CreateFixture(revisioned: true, withBook: true);
        var due = DateTimeOffset.UtcNow.AddDays(-2);
        var existingBlob = (await f.State()).KnownUploadedBlobKeys.First();
        var prefix = existingBlob[..(existingBlob.LastIndexOf('/') + 1)];
        f.Store.Inject(prefix + new string('a', 64), Encoding.UTF8.GetBytes("orphan"), DateTimeOffset.UtcNow.AddDays(-40));
        await f.EditState(state => state.LastRemoteCleanupAt = due); f.Store.ConflictCleanup = true;
        var captures = f.Engine.LocalSnapshotCaptureCount; await f.Sync();
        Assert.Equal(0, f.Store.Deletes); Assert.Equal(due, (await f.State()).LastRemoteCleanupAt);
        f.Store.ConflictCleanup = false; await f.Sync();
        Assert.Equal(1, f.Store.Deletes); Assert.Equal(captures, f.Engine.LocalSnapshotCaptureCount);
    }
}
