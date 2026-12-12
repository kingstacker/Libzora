using System.Text.Json;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Tests;

public sealed partial class S3SyncIntegrationTests
{
    [Fact]
    public async Task DeferredFirstSnapshotReusesAlreadyUploadedEncryptedObjects()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await a.AddBookAsync();
        var pending = await a.AddBookAsync();
        var path = Path.Combine(a.Paths.Library, pending.BookId.ToString("N"), "book.epub");
        var bytes = await File.ReadAllBytesAsync(path);
        await File.WriteAllTextAsync(path, "unexpected content");

        Assert.True((await a.SyncAsync()).IsPartial);
        Assert.DoesNotContain(a.SnapshotKey, bucket.Objects.Keys);
        var uploaded = Assert.Single(bucket.Objects.Keys, IsObject);
        Assert.True((await a.SyncAsync()).IsPartial);
        Assert.Equal(uploaded, Assert.Single(bucket.Objects.Keys, IsObject));

        await File.WriteAllBytesAsync(path, bytes);
        Assert.False((await a.SyncAsync()).IsPartial);
        Assert.Equal(2, bucket.Snapshot(a.SnapshotKey).Files.Count);
        Assert.Equal(2, bucket.Objects.Keys.Count(IsObject));

        static bool IsObject(string key) => key.Contains("/objects/", StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeferredSnapshotRetainsIncomingLazyDownloadProvenance()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        var incoming = await a.AddBookAsync();
        await a.SyncAsync();
        var pending = await b.AddBookAsync();
        var path = Path.Combine(b.Paths.Library, pending.BookId.ToString("N"), "book.epub");
        var bytes = await File.ReadAllBytesAsync(path);
        File.Delete(path);

        var result = await b.SyncAsync();

        Assert.True(result.IsPartial);
        Assert.True(result.Changed);
        Assert.Equal(1, result.BooksAdded);
        Assert.DoesNotContain(b.SnapshotKey, bucket.Objects.Keys);
        var state = JsonSerializer.Deserialize<S3SyncState>(
            await File.ReadAllTextAsync(Path.Combine(b.Paths.Data, "s3-sync-state.json")))!;
        Assert.Null(state.LastSyncAt);
        Assert.Contains(incoming.Hash, state.RemoteOnlyFileHashes);
        Assert.DoesNotContain(pending.Hash, state.RemoteOnlyFileHashes);

        await File.WriteAllBytesAsync(path, bytes);
        Assert.False((await b.SyncAsync()).IsPartial);
        Assert.Equal(2, bucket.Snapshot(b.SnapshotKey).Files.Count);
    }

    [Fact]
    public async Task MissingNewBodyPreservesPublishedSnapshotAndRetriesPendingDeletion()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        var old = await a.AddBookAsync();
        await a.SyncAsync();
        var published = bucket.Objects[a.SnapshotKey];
        var statePath = Path.Combine(a.Paths.Data, "s3-sync-state.json");
        async Task<S3SyncState> ReadStateAsync() =>
            JsonSerializer.Deserialize<S3SyncState>(await File.ReadAllTextAsync(statePath))!;
        var before = await ReadStateAsync();

        await a.DeleteBookAsync(old.BookId);
        var added = await a.AddBookAsync();
        var path = Path.Combine(a.Paths.Library, added.BookId.ToString("N"), "book.epub");
        var bytes = await File.ReadAllBytesAsync(path);
        File.Delete(path);
        Assert.True((await a.SyncAsync()).IsPartial);

        Assert.Equal(published, bucket.Objects[a.SnapshotKey]);
        var after = await ReadStateAsync();
        Assert.Equal(before.LastSyncAt, after.LastSyncAt);
        Assert.Equal(before.BaselineHash, after.BaselineHash);
        Assert.Equal(before.SnapshotWatermark, after.SnapshotWatermark);
        await using var b = await Device.CreateAsync(bucket);
        await b.SyncAsync();
        Assert.Equal(old.BookId, Assert.Single(await b.Library.SearchAsync()).Id);

        await File.WriteAllBytesAsync(path, bytes);
        Assert.False((await a.SyncAsync()).IsPartial);
        Assert.Contains(bucket.Snapshot(a.SnapshotKey).Tombstones, row => row.Key == old.BookId.ToString("N"));
        await b.SyncAsync();
        var imported = Assert.Single(await b.Library.SearchAsync());
        Assert.Equal(added.BookId, imported.Id);
        var downloaded = await b.Service.EnsureBookFileDownloadedAsync(b.Id, b.Settings, Assert.Single(imported.Files));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(downloaded));
    }
}
