using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudPresenceOptimizationTests
{
    [Fact]
    public void MergeHistoryRecoversArchivedAnnotationsWithoutRestoringDeletedBooks()
    {
        var live = Guid.NewGuid();
        var removed = Guid.NewGuid();
        var retained = Guid.NewGuid();
        var existingNote = Guid.NewGuid();
        var missingNote = Guid.NewGuid();
        var cover = new string('a', 64);
        var current = new S3SyncSnapshot
        {
            Books = [new() { Id = live, Title = "Live" }],
            ReadingMaterialBooks = [new() { Id = retained, Title = "Current archive" }],
            Annotations = [new() { Id = existingNote, BookId = retained, Note = "Current" }],
            Tombstones = [new() { EntityType = "annotation", Key = missingNote.ToString("N") },
                new() { EntityType = "book", Key = removed.ToString("N") }],
            TerminalPurges = [new() { EntityKey = $"book:{removed:N}", BookId = removed }],
            TrashItems = [new() { Id = Guid.NewGuid(), BookId = retained }]
        };
        var old = new S3SyncSnapshot
        {
            ReadingMaterialBooks = [new() { Id = live, Title = "Previously removed" },
                new() { Id = retained, Title = "Old archive" },
                new() { Id = removed, Title = "Deleted", CoverHash = cover, CoverFileName = "cover.jpg" }],
            Annotations = [new() { Id = existingNote, BookId = retained, Note = "Old" },
                new() { Id = missingNote, BookId = removed, Note = "Recovered" },
                new() { Id = Guid.NewGuid(), BookId = live, Note = "Live note" },
                new() { Id = Guid.NewGuid(), BookId = Guid.NewGuid(), Note = "No metadata" }]
        };

        var merged = S3SyncService.MergeHistory(current, old, null);
        Assert.Equal(live, Assert.Single(merged.Books).Id);
        Assert.Equal(new[] { "Current", "Recovered", "Live note", "No metadata" }, merged.Annotations.Select(x => x.Note));
        Assert.Equal(2, merged.ReadingMaterialBooks.Count);
        Assert.Equal("Current archive", Assert.Single(merged.ReadingMaterialBooks, x => x.Id == retained).Title);
        var archived = Assert.Single(merged.ReadingMaterialBooks, x => x.Id == removed);
        Assert.Equal("Deleted", archived.Title);
        Assert.Equal(cover, archived.CoverHash);
        Assert.Equal("cover.jpg", archived.CoverFileName);
        Assert.Equal("book", Assert.Single(merged.Tombstones).EntityType);
        Assert.Equal(removed, Assert.Single(merged.TerminalPurges!).BookId);
        Assert.Equal(retained, Assert.Single(merged.TrashItems!).BookId);
        Assert.Single(current.Annotations);
    }

    [Fact]
    public void MergeHistorySelectedBookExcludesUnrelatedArchivesAndReplacesItsOwnArchivedMetadata()
    {
        var selected = Guid.NewGuid();
        var archived = Guid.NewGuid();
        var current = new S3SyncSnapshot { ReadingMaterialBooks = [new() { Id = selected }] };
        var old = new S3SyncSnapshot
        {
            Books = [new() { Id = selected }],
            ReadingMaterialBooks = [new() { Id = archived }],
            Annotations = [new() { Id = Guid.NewGuid(), BookId = selected }, new() { Id = Guid.NewGuid(), BookId = archived }]
        };
        var merged = S3SyncService.MergeHistory(current, old, selected);
        Assert.Equal(selected, Assert.Single(merged.Books).Id);
        Assert.Equal(selected, Assert.Single(merged.Annotations).BookId);
        Assert.Empty(merged.ReadingMaterialBooks);
        Assert.Throws<InvalidOperationException>(() => S3SyncService.MergeHistory(current, old, archived));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MergeHistoryRequiresMatchingReadingResetForProgressAndStatistics(bool selected)
    {
        var book = Guid.NewGuid();
        var file = Guid.NewGuid();
        var otherFile = Guid.NewGuid();
        var reset = new ReadingDataReset(2, Guid.NewGuid());
        var current = new S3SyncSnapshot
        {
            ReadingDataReset = reset,
            Progress = [new() { BookId = book, BookFileId = otherFile, ProgressPercent = 20 }],
            ReadingStats = [new() { BookId = book, BookFileId = otherFile, CumulativeSeconds = 30 }],
            Tombstones = [new() { EntityType = "stats", Key = file.ToString("N"), ReadingDataResetId = reset.Id }]
        };
        var old = new S3SyncSnapshot
        {
            Books = [new() { Id = book }],
            Progress = [new() { BookId = book, BookFileId = file, ProgressPercent = 70 }],
            ReadingStats = [new() { BookId = book, BookFileId = file, CumulativeSeconds = 900 }],
            Bookmarks = [new() { Id = Guid.NewGuid(), BookId = book, BookFileId = file }]
        };
        Guid? selection = selected ? book : null;
        foreach (var previous in new ReadingDataReset?[] { null, new(1, reset.Id), new(2, Guid.NewGuid()) })
        {
            old.ReadingDataReset = previous;
            var merged = S3SyncService.MergeHistory(current, old, selection);
            Assert.Equal(reset, merged.ReadingDataReset);
            Assert.Equal(20, Assert.Single(merged.Progress).ProgressPercent);
            Assert.Equal(30, Assert.Single(merged.ReadingStats).CumulativeSeconds);
            Assert.Single(merged.Tombstones);
            Assert.Single(merged.Bookmarks);
        }
        old.ReadingDataReset = new(reset.Generation, reset.Id);
        var matching = S3SyncService.MergeHistory(current, old, selection);
        Assert.Equal(2, matching.Progress.Count);
        Assert.Equal(2, matching.ReadingStats.Count);
        Assert.Empty(matching.Tombstones);

        var legacy = new S3SyncSnapshot();
        Assert.Empty(S3SyncService.MergeHistory(legacy, old, selection).ReadingStats);
        old.ReadingDataReset = null;
        var bothLegacy = S3SyncService.MergeHistory(legacy, old, selection);
        Assert.Single(bothLegacy.Progress);
        Assert.Single(bothLegacy.ReadingStats);
    }

    [Fact]
    public void MergeHistoryNormalizesNamespacesAndRejectsInvalidOrExcessSalts()
    {
        var current = new S3SyncSnapshot { BlobNamingSalts = [new string('a', 64)] };
        var old = new S3SyncSnapshot { BlobNamingSalts = [new string('A', 64)] };
        Assert.Equal(current.BlobNamingSalts, S3SyncService.MergeHistory(current, old, null).BlobNamingSalts);
        old.BlobNamingSalts = ["invalid"];
        Assert.Throws<InvalidDataException>(() => S3SyncService.MergeHistory(current, old, null));
        old.BlobNamingSalts = Enumerable.Range(0, 64).Select(i => i.ToString("x64")).ToArray();
        Assert.Throws<InvalidDataException>(() => S3SyncService.MergeHistory(current, old, null));
    }

    [Fact]
    public async Task HistoryReplaceRetainsNewerNamespacesForSafeCleanup()
    {
        var a = await NewCloud();
        a.Store.TrackHistory = true;
        var target = new S3SyncStoredSettings(a.Device, a.Settings);
        var original = Assert.Single(await a.Library.SearchAsync());
        static string Prefix(string key) => key[..(key.LastIndexOf('/') + 1)];
        var first = Assert.Single(a.Store.References[a.OwnKey].Select(Prefix).Distinct());
        await a.EditState(state => state.PendingBlobNamingSalts = [new string('f', 64)]);
        await a.Library.RenameBookAsync(original.Id, "After adding a namespace");
        Assert.False((await a.Sync()).IsPartial);
        var added = Assert.Single(a.Store.References[a.OwnKey].Select(Prefix).Distinct(), p => p != first);
        var versions = await a.Engine.CloudVersionsAsync(target);
        var source = Assert.Single(versions.Items);
        var archive = Path.Combine(_root, "namespace-restore.libzora");
        await a.Engine.PrepareCloudRestoreAsync(target, source.Id, versions.Cursor, versions.Epoch,
            CloudRestoreMode.Replace, null, archive);
        Assert.Contains(added, a.Store.References[a.OwnKey].Select(Prefix));
        var protector = new TestHelpers.PlaintextSecretProtector();
        await new S3SyncSettingsStore(a.Paths, protector).SaveAsync(a.Device, a.Settings);
        await a.Engine.ImportPreparedCloudRestoreAsync(new AppBackupService(a.Paths, protector), archive);
        Assert.Equal(original.Title, Assert.Single(await a.Library.SearchAsync()).Title);
        Assert.False((await a.Sync()).IsPartial);

        var expired = DateTimeOffset.UtcNow.AddDays(-40);
        var orphan = added + new string('1', 64);
        var recent = added + new string('2', 64);
        var unknown = $"{a.Settings.Prefix}/objects/encrypted/{new string('3', 64)}/{new string('4', 64)}";
        a.Store.Inject(orphan, [1], expired);
        a.Store.Inject(recent, [2], DateTimeOffset.UtcNow);
        a.Store.Inject(unknown, [3], expired);
        await a.EditState(state => state.LastRemoteCleanupAt = expired);
        Assert.False((await a.Sync()).IsPartial);
        Assert.False(await a.Store.ExistsAsync(orphan, default));
        Assert.True(await a.Store.ExistsAsync(recent, default));
        Assert.True(await a.Store.ExistsAsync(unknown, default));
    }
}
