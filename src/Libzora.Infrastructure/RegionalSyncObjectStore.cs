using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>All application sync providers use a fixed namespace for the open library's region.</summary>
internal sealed class RegionalSyncObjectStore(ISyncObjectStore inner, AccountService accounts, AccountRegion region)
    : ISyncObjectStore, ISyncBatchDeleteStore, ISyncRevisionedCleanupStore, ISyncMultipartCleanupStore,
      ISyncServerClockSource, ISyncSnapshotReferencesStore, IOfficialCloudDeltaStore
{
    private readonly string _root = "regions/" + AccountRegions.Slug(region) + "/";

    public int DeltaProtocol => (inner as IOfficialCloudDeltaStore)?.DeltaProtocol ?? 0;
    public long WriteEpoch => (inner as IOfficialCloudDeltaStore)?.WriteEpoch ?? 0;
    public long RestoreEpoch => (inner as IOfficialCloudDeltaStore)?.RestoreEpoch ?? 0;
    public void PrepareRestore(Guid source, long cursor) => ((IOfficialCloudDeltaStore)inner).PrepareRestore(source, cursor);
    public async Task<CloudHistoryView> HistoryAsync(CloudHistoryAction? action, CancellationToken token)
    {
        await CheckAsync(token);
        var page = await ((IOfficialCloudDeltaStore)inner).HistoryAsync(action, token);
        return page with { Items = page.Items.Select(item => item with { Key = Unmap(item.Key) }).ToArray() };
    }
    public long DeltaCursor => (inner as IOfficialCloudDeltaStore)?.DeltaCursor ?? 0;
    public void SuggestSnapshotReferences(IEnumerable<string> keys) =>
        (inner as IOfficialCloudDeltaStore)?.SuggestSnapshotReferences(keys.Select(Map));
    public string? SnapshotVersionTag(string key) => (inner as IOfficialCloudDeltaStore)?.SnapshotVersionTag(Map(key));
    public void SetDeltaCommit(string key, string commitId) =>
        ((IOfficialCloudDeltaStore)inner).SetDeltaCommit(Map(key), commitId);

    public async Task<CloudDeltaPage> ReadDeltaChangesAsync(long after, CancellationToken token)
    {
        await CheckAsync(token);
        var page = await ((IOfficialCloudDeltaStore)inner).ReadDeltaChangesAsync(after, token);
        return page with { Changes = page.Changes.Select(change => change with { Key = Unmap(change.Key) }).ToArray() };
    }

    public bool SupportsSnapshotReferences => inner is ISyncSnapshotReferencesStore { SupportsSnapshotReferences: true };

    public async Task SetSnapshotReferencesAsync(string key, IReadOnlyList<string> references, IReadOnlyList<string[]> requiredGroups, bool compatible, CancellationToken token)
    {
        await CheckAsync(token);
        if (inner is ISyncSnapshotReferencesStore registry)
            await registry.SetSnapshotReferencesAsync(Map(key), references.Select(Map).ToArray(), requiredGroups.Select(group => group.Select(Map).ToArray()).ToArray(), compatible, token);
    }

    public TimeSpan? ServerClockOffset => (inner as ISyncServerClockSource)?.ServerClockOffset;
    public bool SupportsRevisionedCleanup => inner is ISyncRevisionedCleanupStore { SupportsRevisionedCleanup: true };
    public bool SupportsMultipartCleanup => inner is ISyncMultipartCleanupStore { SupportsMultipartCleanup: true };

    public async Task<int> CleanupIncompleteMultipartUploadsAsync(string prefix, TimeSpan retention, CancellationToken cancellationToken)
    {
        if (inner is not ISyncMultipartCleanupStore { SupportsMultipartCleanup: true } multipart) return 0;
        await CheckAsync(cancellationToken);
        return await multipart.CleanupIncompleteMultipartUploadsAsync(Map(prefix), retention, cancellationToken);
    }

    public async Task<SyncVersionedListing> ListObjectsWithRevisionAsync(string prefix, CancellationToken cancellationToken)
    {
        if (inner is not ISyncRevisionedCleanupStore revisioned)
            throw new NotSupportedException("Store does not support revisioned cleanup.");
        await CheckAsync(cancellationToken);
        var listing = await revisioned.ListObjectsWithRevisionAsync(Map(prefix), cancellationToken);
        return new(listing.Revision, listing.Objects.Select(item => item with { Key = Unmap(item.Key) }).ToArray());
    }

    public async Task<string> DeleteBatchIfRevisionAsync(
        IReadOnlyList<string> keys,
        string expectedRevision,
        CancellationToken cancellationToken)
    {
        if (inner is not ISyncRevisionedCleanupStore revisioned)
            throw new NotSupportedException("Store does not support revisioned cleanup.");
        await CheckAsync(cancellationToken);
        return await revisioned.DeleteBatchIfRevisionAsync(keys.Select(Map).ToArray(), expectedRevision, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken cancellationToken)
    {
        await CheckAsync(cancellationToken);
        var keys = await inner.ListKeysAsync(Map(prefix), cancellationToken);
        return keys.Select(Unmap).ToArray();
    }

    public async Task<IReadOnlyList<SyncObjectMetadata>> ListObjectsAsync(string prefix, CancellationToken cancellationToken)
    {
        await CheckAsync(cancellationToken);
        var items = await inner.ListObjectsAsync(Map(prefix), cancellationToken);
        return items.Select(item => item with { Key = Unmap(item.Key) }).ToArray();
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken)
    {
        await CheckAsync(cancellationToken);
        return await inner.ExistsAsync(Map(key), cancellationToken);
    }

    public async Task<SyncObjectRead> OpenReadAsync(string key, CancellationToken cancellationToken, long rangeStart = 0)
    {
        await CheckAsync(cancellationToken);
        return await inner.OpenReadAsync(Map(key), cancellationToken, rangeStart);
    }

    public async Task PutAsync(string key, Stream input, string contentType, CancellationToken cancellationToken, string? knownSha256 = null)
    {
        await CheckAsync(cancellationToken);
        await inner.PutAsync(Map(key), input, contentType, cancellationToken, knownSha256);
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        await CheckAsync(cancellationToken);
        await inner.DeleteAsync(Map(key), cancellationToken);
    }

    public async Task DeleteBatchAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        await CheckAsync(cancellationToken);
        var mapped = keys.Select(Map).ToArray();
        if (inner is ISyncBatchDeleteStore batchStore)
            await batchStore.DeleteBatchAsync(mapped, cancellationToken);
        else
            foreach (var key in mapped)
                await inner.DeleteAsync(key, cancellationToken);
    }

    public async Task TestWriteAsync(string prefix, CancellationToken cancellationToken)
    {
        await CheckAsync(cancellationToken);
        await inner.TestWriteAsync(Map(prefix), cancellationToken);
    }

    private Task CheckAsync(CancellationToken token) => accounts.EnsureSyncRegionAsync(region, token);

    private string Map(string key)
    {
        if (key.StartsWith('/') || key.Contains('\\') || key.Any(char.IsControl)
            || key.Split('/').Any(part => part is "." or "..") || key.Contains("//", StringComparison.Ordinal))
            throw new InvalidDataException("无效的同步对象路径。");
        return _root + key;
    }

    private string Unmap(string key)
    {
        if (!key.StartsWith(_root, StringComparison.Ordinal))
            throw new InvalidDataException("服务器返回了其他区域的同步对象，已停止同步。");
        var relative = key[_root.Length..];
        _ = Map(relative);
        return relative;
    }

    public void Dispose() => inner.Dispose();
}
