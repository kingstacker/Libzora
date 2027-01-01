using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudPresenceOptimizationTests
{
    private sealed partial class FullStore
    {
        private readonly List<CloudHistoryItem> _history = [];
        public long RestoreEpoch { get; private set; }
        public long WriteEpoch => _restoring ? RestoreEpoch + 1 : RestoreEpoch;
        public bool TrackHistory;
        public Guid? ProtectedVersion { get; private set; }
        private bool _restoring;
        public Task<CloudHistoryView> HistoryAsync(CloudHistoryAction? action, CancellationToken token)
        {
            if (action?.Action == "protect") ProtectedVersion = action.Id;
            if (action?.Action == "delete") _history.RemoveAll(x => x.Id == action.Id);
            return Task.FromResult(new CloudHistoryView(DeltaCursor, RestoreEpoch, 0, _history.ToArray()));
        }
        public void PrepareRestore(Guid source, long cursor)
        {
            Assert.Contains(_history, item => item.Id == source);
            Assert.Equal(cursor, DeltaCursor);
            _restoring = true;
        }
        private void ArchivePrior(string key)
        {
            if (!TrackHistory) return;
            var restoring = _restoring;
            var keys = restoring ? _objects.Keys.Where(k => k.EndsWith("/snapshot.bin", StringComparison.Ordinal)).ToArray() : [key];
            foreach (var item in keys)
            {
                if (!_objects.TryGetValue(item, out var prior)) continue;
                var id = Guid.NewGuid();
                var root = item[..item.LastIndexOf("/devices/", StringComparison.Ordinal)];
                var archived = $"{root}/history/{id:N}.bin";
                _objects[archived] = prior;
                _history.Add(new(id, item.Split('/')[^2], archived, prior.Modified, restoring ? "protection" : "auto", prior.Data.Length));
                if (restoring && item != key) _objects.Remove(item);
            }
            if (restoring) RestoreEpoch++;
            _restoring = false;
        }
    }

    [Fact]
    public void HistorySummaryCountsReplacementsAndEditsWithoutReturningLibraryContent()
    {
        var book = Guid.NewGuid();
        var note = Guid.NewGuid();
        var first = Guid.NewGuid();
        var current = new S3SyncSnapshot
        {
            Books = [new() { Id = book, Title = "Private title" }, new() { Id = Guid.NewGuid() }],
            Annotations = [new() { Id = note, Note = "Private note" }, new() { Id = Guid.NewGuid() }],
            Bookmarks = [new() { Id = first, Quote = "Private quote" }],
            PageTabs = [new() { Id = note, Note = "Private tab" }]
        };
        var historical = new S3SyncSnapshot
        {
            Books = [new() { Id = book, Title = "Private title", UpdatedAt = DateTimeOffset.UtcNow }, new() { Id = Guid.NewGuid() }],
            Annotations = [new() { Id = note, Note = "Old note" }, new() { Id = Guid.NewGuid() }],
            Bookmarks = [new() { Id = first, Quote = "Old quote" }]
        };
        var summary = S3SyncService.SummarizeHistory(current, historical);
        Assert.Equal(new CloudHistorySummary(new(2, 2, 1, 1, 0), new(2, 2, 1, 1, 1), new(1, 1, 0, 0, 1),
            new(1, 0, 0, 1, 0)), summary);

        historical.Bookmarks[0].Quote = current.Bookmarks[0].Quote;
        historical.Bookmarks[0].CreatedAt = DateTimeOffset.UtcNow;
        Assert.Equal(0, S3SyncService.SummarizeHistory(current, historical).Bookmarks.Changed);
        historical.Bookmarks[0].ScrollPosition = 10;
        Assert.Equal(1, S3SyncService.SummarizeHistory(current, historical).Bookmarks.Changed);
    }

    [Fact]
    public async Task HistorySummaryIsReadOnlyAndRejectsAStaleListOrUnsyncedChanges()
    {
        var cloud = await NewCloud();
        cloud.Store.TrackHistory = true;
        var book = Assert.Single(await cloud.Library.SearchAsync());
        await cloud.Library.RenameBookAsync(book.Id, "New title");
        await cloud.Sync();
        var target = new S3SyncStoredSettings(cloud.Device, cloud.Settings);
        var page = await cloud.Engine.CloudVersionsAsync(target);
        var source = Assert.Single(page.Items);
        var puts = cloud.Store.Puts;
        Task<CloudHistorySummary> Preview(long cursor, long epoch) =>
            cloud.Engine.PreviewCloudRestoreAsync(target, source.Id, cursor, epoch);
        Assert.Equal(new CloudHistoryCounts(1, 1, 0, 0, 1), (await Preview(page.Cursor, page.Epoch)).Books);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Preview(page.Cursor - 1, page.Epoch));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Preview(page.Cursor, page.Epoch + 1));
        await cloud.Library.RenameBookAsync(book.Id, "Unsynced edit");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Preview(page.Cursor, page.Epoch));
        Assert.Equal(puts, cloud.Store.Puts);
        Assert.Equal(page.Epoch, cloud.Store.RestoreEpoch);
    }

    [Fact]
    public async Task CursorResetStillProtectsTheRemoteHeadBeforeBulkImport()
    {
        var a = await NewCloud();
        var prior = Guid.ParseExact(a.Store.SnapshotVersionTag(a.OwnKey)!.Trim('"'), "N");
        var files = Enumerable.Range(0, 10).Select(i => Path.Combine(_root, $"batch-{i}.txt")).ToArray();
        foreach (var file in files) await File.WriteAllTextAsync(file, Path.GetFileName(file));
        await a.Library.ImportAsync(files);
        await a.EditState(state => state.DeltaCursor = 0);
        a.Store.ForceReset = true;
        Assert.False((await a.Sync()).IsPartial);
        Assert.True(a.Store.FeedReads > 0);
        Assert.Equal(prior, a.Store.ProtectedVersion);
    }

    [Fact]
    public async Task HistoryPreviewRestoreAndUndoAreAuthenticatedNewPublications()
    {
        var a = await NewCloud();
        a.Store.TrackHistory = true;
        var target = new S3SyncStoredSettings(a.Device, a.Settings);
        var original = Assert.Single(await a.Library.SearchAsync());
        await a.Library.RenameBookAsync(original.Id, "Next title");
        await a.Sync();
        var versions = await a.Engine.CloudVersionsAsync(target);
        var source = Assert.Single(versions.Items);
        var preview = await a.Engine.PreviewCloudVersionAsync(target, source.Id);
        Assert.Equal(original.Title, Assert.Single(preview.Books).Title);
        Assert.Equal(1, preview.Changed);
        var file = Path.Combine(_root, "restore.libzora");
        await a.Engine.PrepareCloudRestoreAsync(target, source.Id, preview.Cursor, preview.Epoch, CloudRestoreMode.Replace, null, file);
        Assert.Equal(1, a.Store.RestoreEpoch);
        await Assert.ThrowsAsync<CloudRestoreRequiredException>(() => a.Sync());
        var protector = new TestHelpers.PlaintextSecretProtector();
        await new S3SyncSettingsStore(a.Paths, protector).SaveAsync(a.Device, a.Settings);
        var backups = new AppBackupService(a.Paths, protector);
        await a.Engine.ImportPreparedCloudRestoreAsync(backups, file);
        Assert.Equal(original.Title, Assert.Single(await a.Library.SearchAsync()).Title);
        Assert.False((await a.Sync()).IsPartial);
        var undo = Assert.Single((await a.Engine.CloudVersionsAsync(target)).Items, item => item.Kind == "protection");
        var before = await a.Engine.PreviewCloudVersionAsync(target, undo.Id);
        Assert.Equal("Next title", Assert.Single(before.Books).Title);
        var revert = Path.Combine(_root, "undo.libzora");
        await a.Engine.PrepareCloudRestoreAsync(target, undo.Id, before.Cursor, before.Epoch, CloudRestoreMode.Replace, null, revert);
        await a.Engine.ImportPreparedCloudRestoreAsync(backups, revert);
        Assert.Equal("Next title", Assert.Single(await a.Library.SearchAsync()).Title);
    }

    [Fact]
    public async Task HistoryDoesNotOverwriteUnsyncedEditsOrAcceptChangedCursor()
    {
        var a = await NewCloud();
        a.Store.TrackHistory = true;
        var target = new S3SyncStoredSettings(a.Device, a.Settings);
        var book = Assert.Single(await a.Library.SearchAsync());
        await a.Library.RenameBookAsync(book.Id, "Synced");
        await a.Sync();
        var source = Assert.Single((await a.Engine.CloudVersionsAsync(target)).Items);
        var preview = await a.Engine.PreviewCloudVersionAsync(target, source.Id);
        var puts = a.Store.Puts;
        var path = Path.Combine(_root, "failed.libzora");
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.Engine.PrepareCloudRestoreAsync(target,
            source.Id, preview.Cursor - 1, 0, CloudRestoreMode.Replace, null, path));
        await a.Library.RenameBookAsync(book.Id, "Not synced");
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.Engine.PrepareCloudRestoreAsync(target,
            source.Id, preview.Cursor, 0, CloudRestoreMode.Replace, null, path));
        Assert.False(File.Exists(path));
        Assert.Equal(puts, a.Store.Puts);
    }

    [Fact]
    public async Task PreparedRestoreRejectsLateEditsAndAdoptionKeepsThemInEncryptedBackup()
    {
        var a = await NewCloud();
        a.Store.TrackHistory = true;
        var target = new S3SyncStoredSettings(a.Device, a.Settings);
        var original = Assert.Single(await a.Library.SearchAsync());
        await a.Library.RenameBookAsync(original.Id, "Before restore");
        await a.Sync();
        var version = Assert.Single((await a.Engine.CloudVersionsAsync(target)).Items);
        var preview = await a.Engine.PreviewCloudVersionAsync(target, version.Id);
        var archive = Path.Combine(_root, "prepared.libzora");
        await a.Engine.PrepareCloudRestoreAsync(target, version.Id, preview.Cursor, preview.Epoch,
            CloudRestoreMode.Replace, null, archive);
        await a.Library.RenameBookAsync(original.Id, "Late edit");
        var protector = new TestHelpers.PlaintextSecretProtector();
        await new S3SyncSettingsStore(a.Paths, protector).SaveAsync(a.Device, a.Settings);
        var backups = new AppBackupService(a.Paths, protector);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.Engine.ImportPreparedCloudRestoreAsync(backups, archive));
        Assert.Equal("Late edit", Assert.Single(await a.Library.SearchAsync()).Title);
        var current = await a.Engine.CloudVersionsAsync(target);
        Assert.True(current.NeedsLocalRestore);
        var latest = Path.Combine(_root, "latest.libzora");
        await a.Engine.PrepareCloudRestoreAsync(target, Guid.Empty, current.Cursor, current.Epoch,
            CloudRestoreMode.AdoptLatest, null, latest);
        var protection = Assert.Single(Directory.GetFiles(a.Paths.Backups, "before-cloud-restore-*.libzora"));
        await a.Engine.ImportPreparedCloudRestoreAsync(backups, latest);
        Assert.Equal(original.Title, Assert.Single(await a.Library.SearchAsync()).Title);
        Assert.False((await a.Sync()).IsPartial);
        await backups.ImportAsync(protection);
        Assert.Equal("Late edit", Assert.Single(await a.Library.SearchAsync()).Title);
        var writes = a.Store.Puts;
        await Assert.ThrowsAsync<CloudRestoreRequiredException>(() => a.Sync());
        Assert.Equal(writes, a.Store.Puts);
    }

    [Fact]
    public async Task OfflineReplicaMustAdoptRestoreBeforeUploadingOlderLibrary()
    {
        var a = await NewCloud(); a.Store.TrackHistory = true;
        var book = Assert.Single(await a.Library.SearchAsync());
        var target = new S3SyncStoredSettings(a.Device,a.Settings);
        await a.Library.RenameBookAsync(book.Id,"New title"); await a.Sync();
        var b = await PeerFixture(a); await b.Sync(); await a.Sync();
        var versions = await a.Engine.CloudVersionsAsync(target);
        var source = versions.Items[0];
        var preview = await a.Engine.PreviewCloudVersionAsync(target,source.Id);
        var archive = Path.Combine(_root,"replica.libzora");
        await a.Engine.PrepareCloudRestoreAsync(target,source.Id,preview.Cursor,preview.Epoch,CloudRestoreMode.Replace,null,archive);
        await Assert.ThrowsAsync<CloudRestoreRequiredException>(() => b.Sync());
        var remote = new S3SyncStoredSettings(b.Device,b.Settings);
        var current = await b.Engine.CloudVersionsAsync(remote);
        Assert.True(current.NeedsLocalRestore);
        var localArchive = Path.Combine(_root,"adopt.libzora");
        await b.Engine.PrepareCloudRestoreAsync(remote,Guid.Empty,current.Cursor,current.Epoch,CloudRestoreMode.AdoptLatest,null,localArchive);
        var protector = new TestHelpers.PlaintextSecretProtector();
        await new S3SyncSettingsStore(b.Paths,protector).SaveAsync(b.Device,b.Settings);
        await b.Engine.ImportPreparedCloudRestoreAsync(new AppBackupService(b.Paths,protector),localArchive);
        Assert.False((await b.Sync()).IsPartial);
    }

    [Fact]
    public void MergeHistoryUsesOnlySelectedBookAndKeepsNewerNotes()
    {
        var one = Guid.NewGuid(); var two = Guid.NewGuid(); var note = Guid.NewGuid();
        var now = new S3SyncSnapshot { Books = [new() { Id = one, Title = "Today" }],
            Annotations = [new() { Id = note, BookId = one, Note = "New" }] };
        var old = new S3SyncSnapshot { Books = [new() { Id = one, Title = "Then" },new() { Id = two, Title = "Other" }],
            Annotations = [new() { Id = note, BookId = one, Note = "Old" },new() { Id = Guid.NewGuid(), BookId = one, Note = "Recovered" }] };
        var merged = S3SyncService.MergeHistory(now, old, one);
        Assert.Equal("Today", Assert.Single(merged.Books).Title);
        Assert.Equal(new[] { "New", "Recovered" }, merged.Annotations.Select(x => x.Note));
        Assert.Single(now.Annotations);
        Assert.Equal(2, S3SyncService.MergeHistory(now, old, null).Books.Count);
    }
}
