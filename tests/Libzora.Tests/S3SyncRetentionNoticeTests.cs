using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class S3SyncIntegrationTests
{
    [Theory]
    [InlineData(SyncProvider.S3)]
    [InlineData(SyncProvider.WebDav)]
    public async Task LogicalPurgeConvergesWithNoticeAndPreservesRemoteBytes(SyncProvider provider)
    {
        var bucket = new MemoryBucket();
        var dav = new WebDavTestServer();
        await using var device = await Device.CreateAsync(bucket, dav.Settings().EncryptionKey, store: settings => provider == SyncProvider.WebDav
            ? new WebDavSyncObjectStore(settings, dav.Handler())
            : new S3SyncObjectStore(settings, new MemoryClient(bucket)));
        if (provider == SyncProvider.WebDav)
        {
            device.Settings = dav.Settings();
            await device.Service.SaveSettingsAsync(device.Id, device.Settings);
        }
        var book = await device.AddBookAsync();
        Assert.False((await device.SyncAsync()).IsPartial);
        var objects = provider == SyncProvider.WebDav ? dav.Files : bucket.Objects;
        var body = Assert.Single(objects, pair => pair.Key.Contains("/objects/", StringComparison.Ordinal));
        var original = body.Value.ToArray();
        await device.Library.DeleteAsync(book.BookId);
        await device.Library.PurgeTrashItemAsync(Assert.Single(await device.Library.GetTrashItemsAsync()).Id);

        for (var pass = 0; pass < 2; pass++)
        {
            var result = await device.SyncAsync();
            Assert.False(result.IsPartial, result.Warning);
            Assert.Contains(UiText.Get("当前云存储不支持安全回收，已保留远端文件；清空回收站不会释放这部分云端空间。"), result.Warning);
            Assert.Equal(1, await device.Library.GetPendingCloudPurgeCountAsync());
            Assert.Equal(original, objects[body.Key]);
            Assert.Empty(await device.Library.SearchAsync());
        }

        var bad = await device.AddBookAsync();
        await File.WriteAllTextAsync(Path.Combine(device.Paths.Library, bad.BookId.ToString("N"), "book.epub"), "changed");
        Assert.True((await device.SyncAsync()).IsPartial);
    }

    [Fact]
    public async Task RevisionedCleanupFailureRemainsPartialAfterPublication()
    {
        var bucket = new MemoryBucket();
        await using var device = await Device.CreateAsync(bucket, store: settings =>
            new FailingRevisionStore(new S3SyncObjectStore(settings, new MemoryClient(bucket))));
        await device.AddBookAsync();
        var result = await device.SyncAsync();
        Assert.True(result.IsPartial);
        Assert.Contains("cleanup-list-failure", result.Warning);
        Assert.Contains(device.SnapshotKey, bucket.Objects.Keys);
    }

    private sealed class FailingRevisionStore(ISyncObjectStore inner) : ISyncObjectStore, ISyncRevisionedCleanupStore
    {
        public bool SupportsRevisionedCleanup => true;
        public Task<SyncVersionedListing> ListObjectsWithRevisionAsync(string prefix, CancellationToken token) =>
            throw new IOException("cleanup-list-failure");
        public Task<string> DeleteBatchIfRevisionAsync(IReadOnlyList<string> keys, string revision, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected deletion");
        public Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken token) => inner.ListKeysAsync(prefix, token);
        public Task<IReadOnlyList<SyncObjectMetadata>> ListObjectsAsync(string prefix, CancellationToken token) => inner.ListObjectsAsync(prefix, token);
        public Task<bool> ExistsAsync(string key, CancellationToken token) => inner.ExistsAsync(key, token);
        public Task<SyncObjectRead> OpenReadAsync(string key, CancellationToken token, long rangeStart = 0) => inner.OpenReadAsync(key, token, rangeStart);
        public Task PutAsync(string key, Stream input, string contentType, CancellationToken token, string? knownSha256 = null) =>
            inner.PutAsync(key, input, contentType, token, knownSha256);
        public Task DeleteAsync(string key, CancellationToken token) => throw new InvalidOperationException("Unexpected deletion");
        public Task TestWriteAsync(string prefix, CancellationToken token) => inner.TestWriteAsync(prefix, token);
        public void Dispose() => inner.Dispose();
    }
}
