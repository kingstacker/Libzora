using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>
/// Wraps any <see cref="ISyncObjectStore"/> to uniformly enforce provider
/// <see cref="SyncProviderCapabilities.MaxObjectBytes"/> and retry transient
/// <see cref="SyncRateLimitedException"/> throttling across all providers.
/// </summary>
internal sealed class GuardedSyncObjectStore(
    ISyncObjectStore inner,
    SyncProviderCapabilities capabilities,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    bool retryThrottle = true)
    : ISyncObjectStore, ISyncBatchDeleteStore, ISyncRevisionedCleanupStore, ISyncMultipartCleanupStore,
      ISyncServerClockSource, ISyncSnapshotReferencesStore, IOfficialCloudDeltaStore
{
    private const int MaxRateLimitAttempts = 3;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    public int DeltaProtocol => (inner as IOfficialCloudDeltaStore)?.DeltaProtocol ?? 0;
    public long WriteEpoch => (inner as IOfficialCloudDeltaStore)?.WriteEpoch ?? 0;
    public long RestoreEpoch => (inner as IOfficialCloudDeltaStore)?.RestoreEpoch ?? 0;
    public void PrepareRestore(Guid source, long cursor) => ((IOfficialCloudDeltaStore)inner).PrepareRestore(source, cursor);
    public async Task<CloudHistoryView> HistoryAsync(CloudHistoryAction? action, CancellationToken token)
    {
        var page = await ((IOfficialCloudDeltaStore)inner).HistoryAsync(action, token);
        return page;
    }
    public long DeltaCursor => (inner as IOfficialCloudDeltaStore)?.DeltaCursor ?? 0;
    public void SuggestSnapshotReferences(IEnumerable<string> keys) =>
        (inner as IOfficialCloudDeltaStore)?.SuggestSnapshotReferences(keys);
    public string? SnapshotVersionTag(string key) => (inner as IOfficialCloudDeltaStore)?.SnapshotVersionTag(key);
    public void SetDeltaCommit(string key, string commitId) =>
        ((IOfficialCloudDeltaStore)inner).SetDeltaCommit(key, commitId);

    public Task<CloudDeltaPage> ReadDeltaChangesAsync(long after, CancellationToken token) =>
        RetryAsync(ct => ((IOfficialCloudDeltaStore)inner).ReadDeltaChangesAsync(after, ct), token, retryTransientTimeout: true);

    public bool SupportsSnapshotReferences => inner is ISyncSnapshotReferencesStore { SupportsSnapshotReferences: true };

    public async Task SetSnapshotReferencesAsync(string key, IReadOnlyList<string> references, IReadOnlyList<string[]> requiredGroups, bool compatible, CancellationToken token)
    {
        if (inner is ISyncSnapshotReferencesStore registry)
            await registry.SetSnapshotReferencesAsync(key, references, requiredGroups, compatible, token);
    }

    public TimeSpan? ServerClockOffset => (inner as ISyncServerClockSource)?.ServerClockOffset;
    public bool SupportsRevisionedCleanup => inner is ISyncRevisionedCleanupStore { SupportsRevisionedCleanup: true };
    public bool SupportsMultipartCleanup => inner is ISyncMultipartCleanupStore { SupportsMultipartCleanup: true };

    public Task<int> CleanupIncompleteMultipartUploadsAsync(string prefix, TimeSpan retention, CancellationToken cancellationToken) =>
        inner is ISyncMultipartCleanupStore { SupportsMultipartCleanup: true } multipart
            ? RetryAsync(ct => multipart.CleanupIncompleteMultipartUploadsAsync(prefix, retention, ct), cancellationToken)
            : Task.FromResult(0);

    public Task<SyncVersionedListing> ListObjectsWithRevisionAsync(string prefix, CancellationToken cancellationToken) =>
        inner is ISyncRevisionedCleanupStore revisioned
            ? RetryAsync(ct => revisioned.ListObjectsWithRevisionAsync(prefix, ct), cancellationToken, retryTransientTimeout: true)
            : throw new NotSupportedException("Store does not support revisioned cleanup.");

    public Task<string> DeleteBatchIfRevisionAsync(
        IReadOnlyList<string> keys,
        string expectedRevision,
        CancellationToken cancellationToken) =>
        inner is ISyncRevisionedCleanupStore revisioned
            ? RetryAsync(ct => revisioned.DeleteBatchIfRevisionAsync(keys, expectedRevision, ct), cancellationToken)
            : throw new NotSupportedException("Store does not support revisioned cleanup.");

    public Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken cancellationToken) =>
        RetryAsync(ct => inner.ListKeysAsync(prefix, ct), cancellationToken, retryTransientTimeout: true);

    public Task<IReadOnlyList<SyncObjectMetadata>> ListObjectsAsync(string prefix, CancellationToken cancellationToken) =>
        RetryAsync(ct => inner.ListObjectsAsync(prefix, ct), cancellationToken, retryTransientTimeout: true);

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken) =>
        RetryAsync(ct => inner.ExistsAsync(key, ct), cancellationToken, retryTransientTimeout: true);

    public Task<SyncObjectRead> OpenReadAsync(string key, CancellationToken cancellationToken, long rangeStart = 0) =>
        RetryAsync(ct => inner.OpenReadAsync(key, ct, rangeStart), cancellationToken, retryTransientTimeout: true);

    public async Task PutAsync(
        string key,
        Stream input,
        string contentType,
        CancellationToken cancellationToken,
        string? knownSha256 = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (capabilities.MaxObjectBytes is { } limit && limit > 0 && input.CanSeek && input.Length > limit)
        {
            throw new SyncObjectTooLargeException(
                UiText.Get("文件大小超过当前同步服务的单文件上限，无法上传。"),
                input.Length,
                limit);
        }

        var startPosition = input.CanSeek ? input.Position : -1;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await inner.PutAsync(key, input, contentType, cancellationToken, knownSha256).ConfigureAwait(false);
                return;
            }
            catch (SyncRateLimitedException ex) when (retryThrottle && attempt < MaxRateLimitAttempts && startPosition >= 0 && input.CanSeek)
            {
                await _delay(ResolveDelay(ex.RetryAfter, attempt), cancellationToken).ConfigureAwait(false);
                input.Position = startPosition;
            }
        }
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken) =>
        RetryAsync(async ct =>
        {
            await inner.DeleteAsync(key, ct).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    public Task DeleteBatchAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        if (inner is ISyncBatchDeleteStore batchStore)
        {
            return RetryAsync(async ct =>
            {
                await batchStore.DeleteBatchAsync(keys, ct).ConfigureAwait(false);
                return true;
            }, cancellationToken);
        }
        return DeleteIndividuallyAsync(keys, cancellationToken);
    }

    private async Task DeleteIndividuallyAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        foreach (var key in keys)
            await DeleteAsync(key, cancellationToken).ConfigureAwait(false);
    }

    public Task TestWriteAsync(string prefix, CancellationToken cancellationToken) =>
        RetryAsync(async ct =>
        {
            await inner.TestWriteAsync(prefix, ct).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    public void Dispose() => inner.Dispose();

    private async Task<T> RetryAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken,
        bool retryTransientTimeout = false)
    {
        var timeoutRetries = 0;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation(cancellationToken).ConfigureAwait(false);
            }
            catch (SyncRateLimitedException ex) when (retryThrottle && attempt < MaxRateLimitAttempts)
            {
                await _delay(ResolveDelay(ex.RetryAfter, attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException) when (retryTransientTimeout && timeoutRetries < 1 && !cancellationToken.IsCancellationRequested)
            {
                timeoutRetries++;
                await _delay(TimeSpan.FromMilliseconds(400), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static TimeSpan ResolveDelay(TimeSpan? retryAfter, int attempt)
    {
        var fallback = TimeSpan.FromMilliseconds(400 * (1 << Math.Min(attempt, 4)));
        var chosen = retryAfter is { } hint && hint > TimeSpan.Zero ? hint : fallback;
        return chosen > MaxRetryDelay ? MaxRetryDelay : chosen;
    }
}
