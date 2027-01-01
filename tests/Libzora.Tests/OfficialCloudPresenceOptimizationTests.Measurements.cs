using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Platform.Common;
using Xunit.Abstractions;

namespace Libzora.Tests;

public sealed partial class OfficialCloudPresenceOptimizationTests
{
    private readonly ITestOutputHelper _output;
    public OfficialCloudPresenceOptimizationTests(ITestOutputHelper output) => _output = output;
    private sealed record Measurement(string Name, long ReadBytes, long Hashes, long RowsRead,
        long FullScans, long Captures, long JournalCaptures, long IdentityRowsRead, long IdentityFullScans, double Milliseconds);
    private static async Task<Measurement> Measure(string name, S3SyncService engine, Func<Task> run)
    {
        var bytes = engine.LocalFileReadBytes; var hashes = engine.LocalFileHashCount;
        var rows = engine.SnapshotRowsRead; var scans = engine.SnapshotFullTableScans;
        var captures = engine.LocalSnapshotCaptureCount; var journals = engine.JournalCaptureCount;
        var identities = engine.IdentityRowsRead; var identityScans = engine.IdentityFullTableScans;
        var time = Stopwatch.StartNew(); await run(); time.Stop();
        return new(name, engine.LocalFileReadBytes - bytes, engine.LocalFileHashCount - hashes,
            engine.SnapshotRowsRead - rows, engine.SnapshotFullTableScans - scans,
            engine.LocalSnapshotCaptureCount - captures, engine.JournalCaptureCount - journals,
            engine.IdentityRowsRead - identities, engine.IdentityFullTableScans - identityScans, time.Elapsed.TotalMilliseconds);
    }

    [Fact]
    public async Task NativeStampDetectsSameSizeRestoredMtimeReplacementAndMissingFile()
    {
        var path = Path.Combine(_root, "stamp.txt"); await File.WriteAllTextAsync(path, "before");
        var source = new LocalFileChangeStampSource(); var before = source.Read(path);
        Assert.NotNull(before); Assert.True(before.Exists);
        var modified = File.GetLastWriteTimeUtc(path);
        await File.WriteAllTextAsync(path, "after!"); File.SetLastWriteTimeUtc(path, modified);
        Assert.NotEqual(before, source.Read(path));
        var written = source.Read(path);
        var next = path + ".next"; await File.WriteAllTextAsync(next, "after!");
        File.SetLastWriteTimeUtc(next, modified); File.Move(next, path, true);
        Assert.NotEqual(written, source.Read(path));
        File.Delete(path); Assert.Equal(false, source.Read(path)?.Exists);
    }

    [Fact]
    public async Task IdleAndProgressOnlyPassesReadNoUnchangedBookBytes()
    {
        var f = await CreateFixture(withBook: true);
        var file = Assert.Single(Assert.Single(await f.Library.SearchAsync()).Files);
        var idle = await Measure("idle", f.Engine, async () => await f.Sync());
        Assert.Equal(0, idle.ReadBytes); Assert.Equal(0, idle.Hashes); Assert.Equal(0, idle.RowsRead);
        await f.Reader.SaveProgressAsync(new ReaderProgressRow(file.BookId, file.Id, "chapter.xhtml", null,
            1, 10, 25, 0, DateTimeOffset.UtcNow));
        var progress = await Measure("progress", f.Engine, async () => await f.Sync());
        Assert.Equal(0, progress.ReadBytes); Assert.Equal(0, progress.Hashes);
        Assert.Equal(0, progress.FullScans); Assert.InRange(progress.RowsRead, 1, 3);
        Assert.NotNull((await f.State()).LocalProof);
    }

    [Fact]
    public async Task DeferredProgressSurvivesPublicationAndRestartWithoutAnotherReaderWrite()
    {
        var a = await CreateFixture(withBook: true);
        var book = Assert.Single(await a.Library.SearchAsync());
        var file = Assert.Single(book.Files);
        await a.Reader.SaveProgressAsync(new ReaderProgressRow(book.Id, file.Id, "chapter", null,
            1, 10, 35, 0, DateTimeOffset.UtcNow));
        await a.Library.RenameBookAsync(book.Id, "Publish this title first");
        Assert.False((await a.Sync(new S3SyncOptions { DeferredProgressBookFileId = file.Id })).IsPartial);
        var saved = await a.State();
        Assert.Equal(file.Id, saved.DeferredProgressBookFileId);
        Assert.NotNull(saved.LocalProof);
        // Keep the remote fingerprint unchanged until restart: a new peer would
        // force a merge independently of the deferred-progress marker.
        var published = await (Task<S3SyncState>)typeof(S3SyncService).GetMethod("LoadStateAsync", Hidden)!
            .Invoke(a.Engine, [a.Device, saved.StorageIdentity, CancellationToken.None])!;
        Assert.Equal("Publish this title first", Assert.Single(published.LastUploadedSnapshot!.Books).Title);
        Assert.Empty(published.LastUploadedSnapshot.Progress);
        var restarted = new S3SyncService(a.Paths, new TestHelpers.PlaintextSecretProtector(),
            SyncProviderRegistry.CreateDefault().Register(new Factory(a.Store)), new AllowAllFeatures())
            { LocalFileChangeStamps = new LocalFileChangeStampSource() };
        Assert.False((await restarted.SyncAsync(a.Device, a.Settings)).IsPartial);
        Assert.Null((await a.State()).DeferredProgressBookFileId);
        Assert.Equal(0, restarted.LocalFileReadBytes);
        var b = await PeerFixture(a);
        await b.Sync();
        Assert.Equal(35, (await b.Reader.GetProgressAsync(file.Id))!.ProgressPercent);
    }

    [Fact]
    public async Task RestartKeepsUnchangedFileCacheButDetectsRestoredMtimeTampering()
    {
        var f = await CreateFixture(withBook: true);
        S3SyncService Restart() => new(f.Paths, new TestHelpers.PlaintextSecretProtector(),
            SyncProviderRegistry.CreateDefault().Register(new Factory(f.Store)), new AllowAllFeatures())
            { LocalFileChangeStamps = new LocalFileChangeStampSource() };
        var restarted = Restart(); await restarted.SyncAsync(f.Device, f.Settings);
        Assert.Equal(0, restarted.LocalFileReadBytes); Assert.Equal(0, restarted.LocalFileHashCount);
        var file = Assert.Single(Assert.Single(await f.Library.SearchAsync()).Files);
        var path = f.Library.GetAbsoluteFilePath(file); var bytes = await File.ReadAllBytesAsync(path);
        var modified = File.GetLastWriteTimeUtc(path); bytes[0] ^= 1;
        await File.WriteAllBytesAsync(path, bytes); File.SetLastWriteTimeUtc(path, modified);
        restarted = Restart(); Assert.True((await restarted.SyncAsync(f.Device, f.Settings)).IsPartial);
        Assert.True(restarted.LocalFileReadBytes > 0);
    }

    private sealed class UnavailableStampSource : ILocalFileChangeStampSource
    { public LocalFileChangeStamp? Read(string path) => null; }
    [Fact]
    public async Task UnavailableKernelStampVerifiesBytesRatherThanTrustingMtime()
    {
        var f = await CreateFixture(withBook: true);
        var unsupported = new S3SyncService(f.Paths, new TestHelpers.PlaintextSecretProtector(),
            SyncProviderRegistry.CreateDefault().Register(new Factory(f.Store)), new AllowAllFeatures())
            { LocalFileChangeStamps = new UnavailableStampSource() };
        await unsupported.SyncAsync(f.Device, f.Settings);
        Assert.True(unsupported.LocalFileReadBytes > 0); Assert.True(unsupported.LocalFileHashCount > 0);
    }

    [Fact]
    public async Task TrashAndArchivedCoverCanReachPersistentIdleProof()
    {
        var f = await CreateFixture(withBook: true); var book = Assert.Single(await f.Library.SearchAsync());
        var file = Assert.Single(book.Files);
        await File.WriteAllTextAsync(Path.Combine(f.Paths.Covers, "archive.jpg"), "Synthetic archived cover");
        await f.Sql($"UPDATE Books SET CoverPath='covers/archive.jpg' WHERE Id='{book.Id}';");
        await f.Reader.SaveAnnotationAsync(new ReaderAnnotation { Id = Guid.NewGuid(), BookId = book.Id,
            BookFileId = file.Id, ChapterPath = "chapter", SelectedText = "Synthetic archived quote" });
        await f.Sync(); await f.Library.DeleteAsync(book.Id); Assert.False((await f.Sync()).IsPartial);
        Assert.NotNull((await f.State()).LocalProof);
        var idle = await Measure("trash-idle", f.Engine, async () => await f.Sync());
        Assert.Equal(0, idle.ReadBytes); Assert.Equal(0, idle.Hashes); Assert.Equal(0, idle.Captures);
        var restarted = new S3SyncService(f.Paths, new TestHelpers.PlaintextSecretProtector(),
            SyncProviderRegistry.CreateDefault().Register(new Factory(f.Store)), new AllowAllFeatures())
            { LocalFileChangeStamps = new LocalFileChangeStampSource() };
        await restarted.SyncAsync(f.Device, f.Settings);
        Assert.Equal(0, restarted.LocalFileReadBytes); Assert.Equal(0, restarted.LocalSnapshotCaptureCount);
        var state = await f.State(); Assert.NotEmpty(state.LocalTrashFilePaths); Assert.NotEmpty(state.LocalReadingMaterialCoverPaths);
        var cover = Path.Combine(f.Paths.Data, state.LocalReadingMaterialCoverPaths.Values.First());
        await File.AppendAllTextAsync(cover, " changed");
        var changed = await Measure("archive-changed", f.Engine, async () => await f.Sync());
        Assert.True(changed.ReadBytes > 0); Assert.True(changed.Captures > 0);
    }

    private async Task<Fixture> PeerFixture(Fixture source)
    {
        var paths = new AppPaths(Path.Combine(_root, "peer"));
        var library = new SqliteBookLibraryService(paths, new BookMetadataService()); await library.InitializeAsync();
        var reader = new ReaderDataService(paths); await reader.InitializeAsync();
        var engine = new S3SyncService(paths, new TestHelpers.PlaintextSecretProtector(),
            SyncProviderRegistry.CreateDefault().Register(new Factory(source.Store)), new AllowAllFeatures())
            { LocalFileChangeStamps = new LocalFileChangeStampSource() };
        return new(paths, engine, source.Store, library, reader, source.Settings, Guid.NewGuid().ToString("N"));
    }

    [Fact]
    public async Task ProgressReusesOnlyUnchangedPeersAndPeerEditsStillConverge()
    {
        var a = await CreateFixture(withBook: true);
        var book = Assert.Single(await a.Library.SearchAsync());
        var file = Assert.Single(book.Files);
        var b = await PeerFixture(a);
        await b.Sync();
        await a.Sync();
        async Task Move(int percent) => await a.Reader.SaveProgressAsync(new ReaderProgressRow(
            book.Id, file.Id, "chapter", null, 0, percent, percent, 0, DateTimeOffset.UtcNow));
        await Move(25);
        var scans = a.Engine.IdentityFullTableScans;
        var result = await a.Sync();
        Assert.False(result.IsPartial);
        Assert.Equal(1, result.DeviceCount);
        Assert.Equal(scans, a.Engine.IdentityFullTableScans);
        await b.Sync();
        Assert.Equal(25, (await b.Reader.GetProgressAsync(file.Id))!.ProgressPercent);
        await b.Reader.SaveAnnotationAsync(new ReaderAnnotation { Id = Guid.NewGuid(), BookId = book.Id,
            BookFileId = file.Id, ChapterPath = "chapter", SelectedText = "peer quote", Note = "new note" });
        await b.Sync();
        await Move(50);
        Assert.False((await a.Sync()).IsPartial);
        Assert.True(a.Engine.IdentityFullTableScans > scans);
        Assert.Equal("new note", Assert.Single(await a.Reader.GetAnnotationsAsync(file.Id)).Note);
        await b.Sync();
        Assert.Equal(50, (await b.Reader.GetProgressAsync(file.Id))!.ProgressPercent);
    }

    [Fact]
    public async Task JournalOldTimestampEditPublishesToActualPeerAndLazyPeerCanSkip()
    {
        var a = await CreateFixture(withBook: true); var book = Assert.Single(await a.Library.SearchAsync());
        var file = Assert.Single(book.Files); var id = Guid.NewGuid();
        await a.Reader.SaveAnnotationAsync(new ReaderAnnotation { Id = id, BookId = book.Id,
            BookFileId = file.Id, ChapterPath = "chapter", SelectedText = "quote", Note = "before" });
        await a.Sync(); var b = await PeerFixture(a); Assert.False((await b.Sync()).IsPartial);
        Assert.NotNull((await b.State()).LocalProof);
        var lazy = await Measure("lazy-peer-idle", b.Engine, async () => await b.Sync());
        Assert.Equal(0, lazy.ReadBytes); Assert.Equal(0, lazy.Captures);
        await a.Sql($"UPDATE ReaderAnnotations SET Note='old-timestamp-edit' WHERE Id='{id}';");
        Assert.False((await a.Sync()).IsPartial); Assert.False((await b.Sync()).IsPartial);
        Assert.Equal("old-timestamp-edit", Assert.Single(await b.Reader.GetAnnotationsAsync(file.Id)).Note);
        await b.Library.RenameBookAsync(book.Id, "Peer edit"); await b.Sync(); await a.Sync();
        Assert.Equal("Peer edit", Assert.Single(await a.Library.SearchAsync()).Title);
    }

    private sealed class ImmediateProgress(Action<string> report) : IProgress<string>
    { public void Report(string value) => report(value); }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JournalRebaseIncludesOldTimestampWriteDuringRemoteDownload(bool loseTrigger)
    {
        var a = await CreateFixture(withBook: true); var book = Assert.Single(await a.Library.SearchAsync());
        var file = Assert.Single(book.Files); var id = Guid.NewGuid();
        await a.Reader.SaveAnnotationAsync(new ReaderAnnotation { Id = id, BookId = book.Id,
            BookFileId = file.Id, ChapterPath = "chapter", SelectedText = "quote", Note = "before" });
        await a.Sync(); var b = await PeerFixture(a); await b.Sync();
        await b.Library.RenameBookAsync(book.Id, "Remote metadata"); await b.Sync();
        var written = false;
        var progress = new ImmediateProgress(message =>
        {
            if (written || message != UiText.Get("正在读取其他设备的同步快照…")) return;
            written = true;
            if (loseTrigger) a.Sql("DROP TRIGGER S3SyncLocalMutation_ReaderAnnotations_Update;").GetAwaiter().GetResult();
            a.Sql($"UPDATE ReaderAnnotations SET Note='during-download' WHERE Id='{id}';").GetAwaiter().GetResult();
        });
        Assert.False((await a.Engine.SyncAsync(a.Device, a.Settings, progress)).IsPartial);
        Assert.True(written); await b.Sync();
        Assert.Equal("during-download", Assert.Single(await b.Reader.GetAnnotationsAsync(file.Id)).Note);
    }

    [Fact]
    public async Task LazyPeerTrashWithoutLocalBodyStillGetsIdleProof()
    {
        var a = await CreateFixture(withBook: true); var b = await PeerFixture(a);
        await b.Sync(); var book = Assert.Single(await b.Library.SearchAsync());
        await b.Library.DeleteAsync(book.Id); Assert.False((await b.Sync()).IsPartial);
        Assert.NotNull((await b.State()).LocalProof);
        var idle = await Measure("lazy-trash-idle", b.Engine, async () => await b.Sync());
        Assert.Equal(0, idle.ReadBytes); Assert.Equal(0, idle.Captures);
    }

    [Theory]
    [InlineData("DROP TRIGGER S3SyncLocalMutation_Books_Update;")]
    [InlineData("DROP TABLE S3SyncLocalChanges;")]
    public async Task TriggerCoverageIsCachedButLossInvalidatesEpochOnlyOnce(string damage)
    {
        var f = await CreateFixture(withBook: true); var installs = f.Engine.MutationSchemaInstallCount;
        await f.Sync(); await f.Sync(); Assert.Equal(installs, f.Engine.MutationSchemaInstallCount);
        await f.Sql(damage); await f.Sync();
        Assert.Equal(installs + 1, f.Engine.MutationSchemaInstallCount);
        Assert.NotNull((await f.State()).LocalProof);
        var next = await Measure("after-trigger-repair", f.Engine, async () => await f.Sync());
        Assert.Equal(0, next.Captures); Assert.Equal(0, next.ReadBytes);
    }

    [Fact]
    public async Task NoOpDatabaseUpdatesDoNotInvalidateProof()
    {
        var f = await CreateFixture(withBook: true);
        await f.Sql("UPDATE Books SET Title=Title; UPDATE BookFiles SET Size=Size; UPDATE S3SyncLocalMetadata SET Value=Value;");
        var result = await Measure("no-op-updates", f.Engine, async () => await f.Sync());
        Assert.Equal(0, result.Captures); Assert.Equal(0, result.RowsRead); Assert.Equal(0, result.ReadBytes);
    }

    [Fact]
    public async Task NonOfficialSyncDoesNotInstallMutationTracking()
    {
        var paths = new AppPaths(_root);
        await new SqliteBookLibraryService(paths, new BookMetadataService()).InitializeAsync();
        await new ReaderDataService(paths).InitializeAsync();
        var store = new FullStore { DeltaProtocol = 0 };
        var engine = new S3SyncService(paths, new TestHelpers.PlaintextSecretProtector(),
            _ => (ISyncObjectStore)store, new AllowAllFeatures());
        var settings = new S3SyncSettings { Enabled = true, Endpoint = "http://localhost", Bucket = "fixture",
            AccessKey = "fixture", SecretKey = "fixture", EncryptionKey = Guid.NewGuid().ToString("N") };
        await engine.SyncAsync(Guid.NewGuid().ToString("N"), settings);
        Assert.Equal(0, engine.MutationSchemaInstallCount);
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={paths.Database}");
        await connection.OpenAsync(); using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name='S3SyncLocalMutation';";
        Assert.Equal(0L, Convert.ToInt64(await command.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task LargeLibraryBenchmarkMeasuresBytesHashesAndSqlRows()
    {
        const int books = 64, bytesPerBook = 1024 * 1024, annotations = 4096;
        var f = await CreateFixture();
        var ids = new List<(Guid Book, Guid File)>();
        var payload = new byte[bytesPerBook]; new Random(1729).NextBytes(payload);
        var time = DateTimeOffset.UtcNow.AddDays(-1).ToString("O");
        for (var index = 0; index < books; index++)
        {
            var book = Guid.NewGuid(); var file = Guid.NewGuid(); ids.Add((book, file));
            BitConverter.GetBytes(index).CopyTo(payload, 0);
            var relative = $"library/{book:N}/book.txt"; var path = Path.Combine(f.Paths.Data, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!); await File.WriteAllBytesAsync(path, payload);
            var hash = await Hashing.Sha256Async(path);
            await f.Sql($"""
                INSERT INTO Books(Id,Title,Authors,Tags,Category,IsFavorite,ReadingStatus,CreatedAt,UpdatedAt)
                VALUES('{book}','Synthetic benchmark {index}','Fixture','','',0,0,'{time}','{time}');
                INSERT INTO BookFiles(Id,BookId,Format,RelativePath,Size,Sha256)
                VALUES('{file}','{book}','txt','{relative}',{bytesPerBook},'{hash}');
                """);
        }
        var sql = new System.Text.StringBuilder("BEGIN;");
        for (var index = 0; index < annotations; index++)
            sql.Append($"""
                INSERT INTO ReaderAnnotations(Id,BookId,BookFileId,ChapterPath,StartOffset,EndOffset,
                    SelectedText,Prefix,Suffix,Color,UnderlineStyle,Note,CreatedAt,UpdatedAt)
                VALUES('{Guid.NewGuid()}','{ids[0].Book}','{ids[0].File}','chapter',{index * 32},{index * 32 + 20},
                    'Synthetic quote {index}','','','yellow','solid','{index}','{time}','{time}');
                """);
        sql.Append("COMMIT;"); await f.Sql(sql.ToString()); Assert.False((await f.Sync()).IsPartial);
        async Task Progress(int percent) => await f.Reader.SaveProgressAsync(new ReaderProgressRow(ids[0].Book, ids[0].File,
            "chapter", null, 1, 10, percent, 0, DateTimeOffset.UtcNow));
        var measurements = new List<Measurement>();
        measurements.Add(await Measure("native-idle", f.Engine, async () => await f.Sync()));
        await Progress(10);
        measurements.Add(await Measure("native-progress", f.Engine, async () => await f.Sync()));
        var conservative = new S3SyncService(f.Paths, new TestHelpers.PlaintextSecretProtector(),
            SyncProviderRegistry.CreateDefault().Register(new Factory(f.Store)), new AllowAllFeatures());
        await Progress(20);
        measurements.Add(await Measure("byte-verification-control-progress", conservative,
            async () => await conservative.SyncAsync(f.Device, f.Settings)));
        // A separate measured full-capture control demonstrates actual rows
        // decoded and full SELECTs, not just a capture invocation counter.
        var full = new S3SyncService(f.Paths, new TestHelpers.PlaintextSecretProtector());
        var capture = typeof(S3SyncService).GetMethod("CaptureSnapshotAsync", Hidden)!;
        measurements.Add(await Measure("two-full-captures-control", full, async () =>
        {
            for (var i = 0; i < 2; i++) await (Task<S3SyncSnapshot>)capture.Invoke(full,
                [f.Device, Array.Empty<S3SyncTombstone>(), CancellationToken.None])!;
        }));
        var changedFile = Path.Combine(f.Paths.Data, $"library/{ids[1].Book:N}/book.txt");
        var modified = File.GetLastWriteTimeUtc(changedFile); var content = await File.ReadAllBytesAsync(changedFile);
        content[0] ^= 1; await File.WriteAllBytesAsync(changedFile, content); File.SetLastWriteTimeUtc(changedFile, modified);
        measurements.Add(await Measure("one-tampered-file", f.Engine, async () => Assert.True((await f.Sync()).IsPartial)));
        Assert.All(measurements.Take(2), row => { Assert.Equal(0, row.ReadBytes); Assert.Equal(0, row.Hashes); });
        Assert.Equal(0, measurements[0].RowsRead); Assert.Equal(0, measurements[1].FullScans);
        Assert.InRange(measurements[1].RowsRead, 1, 3);
        // Identity matching is a separate, existing merge cost. Include it in
        // the report so snapshot counters cannot imply all SQL work vanished.
        Assert.Equal(0, measurements[1].IdentityRowsRead);
        Assert.Equal(0, measurements[1].IdentityFullScans);
        Assert.True(measurements[2].ReadBytes >= (long)books * bytesPerBook);
        Assert.True(measurements[3].RowsRead >= 2L * (books * 2 + annotations));
        Assert.InRange(measurements[4].ReadBytes, bytesPerBook, 3L * bytesPerBook);
        Assert.InRange(measurements[4].Hashes, 1, 3);
        // Force a normal merge as a control, then change only the reader position
        // with exactly the same peers. Neither path should hash the book bodies.
        content[0] ^= 1; await File.WriteAllBytesAsync(changedFile, content); await f.Sync();
        var peer = await PeerFixture(f); await peer.Sync(); await f.Sync();
        await Progress(30);
        await f.EditState(state => state.LastRemoteSnapshotsFingerprint = null);
        var control = await Measure("full-peer-merge-control", f.Engine, async () => await f.Sync());
        measurements.Add(control);
        Assert.Equal(3, control.IdentityFullScans);
        await Progress(40);
        var withPeer = await Measure("native-progress-with-peer", f.Engine, async () => await f.Sync());
        measurements.Add(withPeer);
        Assert.Equal(0, withPeer.ReadBytes); Assert.Equal(0, withPeer.Hashes);
        Assert.Equal(0, withPeer.IdentityRowsRead);
        Assert.Equal(0, withPeer.IdentityFullScans);
        Assert.InRange(withPeer.RowsRead, 1, books + 3);
        var report = JsonSerializer.Serialize(new { books, bytesPerBook, annotations, measurements }, new JsonSerializerOptions { WriteIndented = true });
        _output.WriteLine(report);
        var output = Path.Combine(Path.GetTempPath(), "libzora-sync-benchmark-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(output, report); _output.WriteLine("Benchmark artifact: " + output);
    }
}
