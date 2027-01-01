using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class S3SyncIntegrationTests
{
    private static LocalPageTab NewTab(string title) => new(Guid.NewGuid(), title, "#F8CDBD",
        "text/chapter.xhtml", 5, 10, "quote", "start", "end");

    [Fact]
    public async Task PageTabs_IndependentEditsMergeAndDeletionSurvivesOfflinePeer()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        await using var c = await Device.CreateAsync(bucket);
        var book = await a.AddBookAsync();
        var note = await AddReadingNoteAsync(a, book.BookId, book.FileId, "real note");
        var first = NewTab("first") with { Id = note.Id };
        var second = NewTab("second");
        Task<List<LocalPageTab>> Tabs(Device d, Action<List<LocalPageTab>>? edit = null) =>
            d.Reader.UpdatePageTabsAsync(book.BookId, book.FileId, edit);
        await Tabs(a, list => list.AddRange([first, second]));
        await a.SyncAsync();
        await b.SyncAsync();
        await c.SyncAsync();
        Assert.Equal(first, Assert.Single(await Tabs(b), t => t.Id == first.Id));
        var title = "A long English title with several words";
        await Tabs(a, list => list[list.IndexOf(first)] = first with { Title = title });
        await Tabs(b, list => list[list.IndexOf(first)] = first with { Color = "#C9DFF3" });
        await a.SyncAsync();
        await b.SyncAsync();
        await a.SyncAsync();
        var expected = first with { Title = title, Color = "#C9DFF3" };
        foreach (var d in new[] { a, b })
        {
            Assert.Equal(expected, Assert.Single(await Tabs(d), t => t.Id == first.Id));
            Assert.Equal(second, Assert.Single(await Tabs(d), t => t.Id == second.Id));
        }
        await Tabs(a, list => list.RemoveAll(t => t.Id == first.Id));
        await a.SyncAsync();
        await c.SyncAsync();
        await b.SyncAsync();
        await a.SyncAsync();
        foreach (var d in new[] { a, b, c })
        {
            Assert.Equal(second, Assert.Single(await Tabs(d)));
            await AssertReadingNotesAsync(d, book.BookId, book.FileId, note.Id);
        }
        Assert.Contains(bucket.Snapshot(a.SnapshotKey).Tombstones,
            row => row.EntityType == "page-tab" && row.Key == first.Id.ToString("N"));
    }

    [Fact]
    public async Task PageTabs_MapFilesByHashAndConvergeAfterSimultaneousRenames()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        var one = await AddMatchingReadingBookAsync(a, DateTimeOffset.UtcNow.AddMinutes(-2));
        var two = await AddMatchingReadingBookAsync(b, DateTimeOffset.UtcNow.AddMinutes(-1));
        var tab = NewTab("original");
        await a.Reader.UpdatePageTabsAsync(one.BookId, one.FileId, list => list.Add(tab));
        await a.SyncAsync();
        await b.SyncAsync();
        await a.SyncAsync();
        async Task<LocalPageTab> Read(Device device, string? title = null)
        {
            var book = Assert.Single(await device.Library.SearchAsync());
            return Assert.Single(await device.Reader.UpdatePageTabsAsync(book.Id, Assert.Single(book.Files).Id,
                title is null ? null : list => list[0] = list[0] with { Title = title }));
        }
        Assert.NotEqual(one.FileId, two.FileId);
        Assert.Equal(tab, await Read(b));
        await Read(a, "alpha");
        await Read(b, "beta");
        await a.SyncAsync();
        await b.SyncAsync();
        await a.SyncAsync();
        var winner = await Read(a);
        Assert.Contains(winner.Title, new[] { "alpha", "beta" });
        await b.SyncAsync();
        await a.SyncAsync();
        Assert.Equal(winner, await Read(b));
        Assert.Equal(winner, await Read(a));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PageTabs_DeletedWhileDownloadingCannotReturn(bool deleteBook)
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        var book = await a.AddBookAsync();
        await a.Reader.UpdatePageTabsAsync(book.BookId, book.FileId, list => list.Add(NewTab("delete me")));
        await a.SyncAsync();
        await b.SyncAsync();
        var deleted = false;
        bucket.BeforeGet = async (key, token) =>
        {
            if (key != b.SnapshotKey || deleted) return;
            deleted = true;
            if (deleteBook) await a.Library.DeleteAsync(book.BookId, BookDeletionMode.DeleteAllRelatedData, token);
            else await a.Reader.UpdatePageTabsAsync(book.BookId, book.FileId, list => list.Clear(), token);
        };
        await a.SyncAsync();
        bucket.BeforeGet = null;
        Assert.True(deleted);
        Assert.Empty(await a.Reader.UpdatePageTabsAsync(book.BookId, book.FileId));
        await b.SyncAsync();
        Assert.Empty(await b.Reader.UpdatePageTabsAsync(book.BookId, book.FileId));
    }

    [Fact]
    public async Task PageTabs_UpgradeFindsLegacyTabsInTrashBeforeRestoringTheBook()
    {
        await using var device = await Device.CreateAsync(new MemoryBucket());
        var book = await device.AddBookAsync();
        var tab = NewTab("retained");
        await device.Library.DeleteAsync(book.BookId);
        var dir = Directory.CreateDirectory(Path.Combine(device.Root, "page-tabs"));
        await File.WriteAllTextAsync(Path.Combine(dir.FullName, $"{book.FileId:N}.json"), JsonSerializer.Serialize(new[] { tab }));
        await device.Library.InitializeAsync();
        Assert.Equal(1, await device.ScalarAsync("SELECT COUNT(*) FROM ReaderPageTabs"));
        await device.Library.RestoreTrashItemAsync(Assert.Single(await device.Library.GetTrashItemsAsync()).Id);
        Assert.Equal(tab, Assert.Single(await device.Reader.UpdatePageTabsAsync(book.BookId, book.FileId)));
    }

    [Fact]
    public async Task PageTabs_LegacyMigrationIsRegionalAtomicAndNeverReplaysDeletedRows()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        var book = await a.AddBookAsync();
        var broken = await a.AddBookAsync();
        var dir = Directory.CreateDirectory(Path.Combine(a.Root, "page-tabs"));
        string Sidecar(Guid id) => Path.Combine(dir.FullName, $"{id:N}.json");
        var tab = NewTab("old");
        var raw = JsonSerializer.Serialize(new[] { tab });
        await File.WriteAllTextAsync(Sidecar(book.FileId), raw);
        await File.WriteAllTextAsync(Sidecar(broken.FileId), "[");
        var unknown = Guid.NewGuid();
        await File.WriteAllTextAsync(Sidecar(unknown), JsonSerializer.Serialize(new[] { NewTab("unrelated") }));
        await a.Library.InitializeAsync();
        Assert.Equal(1, await a.ScalarAsync("SELECT COUNT(*) FROM ReaderPageTabs"));
        Assert.Equal("[", await File.ReadAllTextAsync(Sidecar(broken.FileId)));
        Assert.True(File.Exists(Sidecar(unknown)));
        Assert.Equal(raw, await File.ReadAllTextAsync(Sidecar(book.FileId) + ".migrated"));
        await a.SyncAsync();
        await using var b = await Device.CreateAsync(bucket);
        Assert.Empty(await b.Reader.UpdatePageTabsAsync(book.BookId, book.FileId));
        await b.SyncAsync();
        Assert.Equal(tab, Assert.Single(await b.Reader.UpdatePageTabsAsync(book.BookId, book.FileId)));
        var events = new List<LocalDataChangeKind>();
        a.Reader.DataChanged += (_, e) => events.Add(e.Kind);
        await a.Reader.UpdatePageTabsAsync(book.BookId, book.FileId, list => list.Clear());
        await File.WriteAllTextAsync(Sidecar(book.FileId), raw);
        await a.Reader.InitializeAsync();
        Assert.Empty(await a.Reader.UpdatePageTabsAsync(book.BookId, book.FileId));
        Assert.Equal(LocalDataChangeKind.Annotation, Assert.Single(events));
    }
}

public sealed partial class OfficialCloudPresenceOptimizationTests
{
    [Fact]
    public async Task PageTabs_OnlyEditsAndLastDeletionReachPeerThroughEncryptedJournal()
    {
        var a = await NewCloud();
        var b = await PeerFixture(a);
        await b.Sync();
        var book = Assert.Single(await a.Library.SearchAsync());
        var file = Assert.Single(book.Files);
        var tab = new LocalPageTab(Guid.NewGuid(), "private tab", "#FBE6A8", "chapter.xhtml", 1, 6, "quote", "a", "b");
        foreach (var expected in new LocalPageTab?[] { tab, tab with { Title = "changed" }, null })
        {
            await a.Reader.UpdatePageTabsAsync(book.Id, file.Id, list =>
            {
                list.Clear();
                if (expected is not null) list.Add(expected);
            });
            Assert.False((await a.Sync()).IsPartial);
            var head = (await a.State()).DeltaHead!;
            Assert.Equal(-1, a.Store.Ciphertext(head.Segments.Last().Key).AsSpan().IndexOf("private tab"u8));
            Assert.False((await b.Sync()).IsPartial);
            Assert.Equal(expected, (await b.Reader.UpdatePageTabsAsync(book.Id, file.Id)).SingleOrDefault());
            Assert.Empty(await b.Reader.GetAnnotationsAsync(file.Id));
        }
    }
}
