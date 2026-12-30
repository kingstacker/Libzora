namespace Libzora.Infrastructure;

/// <summary>
/// The storage contract the snapshot/merge protocol depends on. Keys are
/// relative to the configured remote root; uploads leave the input stream open.
///
/// Implementations are intentionally limited to transport: they list, read,
/// write and delete objects. Entity merge, deletion inference, tombstones and
/// conflict resolution stay in <see cref="S3SyncService"/> and must not depend
/// on the provider.
/// </summary>
/// <remarks>
/// Contract requirements for future providers:
/// <list type="bullet">
/// <item><see cref="ListKeysAsync"/> and <see cref="ListObjectsAsync"/> must
/// return a complete listing for the prefix, or throw
/// <see cref="SyncListingUnavailableException"/>. A partial listing would make
/// remote snapshot/object cleanup unsafe.</item>
/// <item><see cref="PutAsync"/> must not expose a partially written object.
/// Replacing an existing key is atomic from the engine's point of view.</item>
/// <item><see cref="DeleteAsync"/> is idempotent; deleting a missing key is a
/// success.</item>
/// <item><see cref="OpenReadAsync"/> may fall back to a full read when range
/// reads are unsupported. Truncated or unverifiable reads must throw.</item>
/// </list>
/// </remarks>
public interface ISyncObjectStore : IDisposable
{
    Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken cancellationToken);
    Task<IReadOnlyList<SyncObjectMetadata>> ListObjectsAsync(string prefix, CancellationToken cancellationToken);
    Task<bool> ExistsAsync(string key, CancellationToken cancellationToken);
    Task<SyncObjectRead> OpenReadAsync(
        string key,
        CancellationToken cancellationToken,
        long rangeStart = 0);
    Task PutAsync(
        string key,
        Stream input,
        string contentType,
        CancellationToken cancellationToken,
        string? knownSha256 = null);
    Task DeleteAsync(string key, CancellationToken cancellationToken);
    Task TestWriteAsync(string prefix, CancellationToken cancellationToken);
}

public interface ISyncSnapshotReferencesStore
{
    bool SupportsSnapshotReferences { get; }
    Task SetSnapshotReferencesAsync(string key, IReadOnlyList<string> references, IReadOnlyList<string[]> requiredGroups, bool compatible, CancellationToken token);
}

/// <summary>Abort only outstanding multipart sessions under the mapped directory prefix.</summary>
internal interface ISyncMultipartCleanupStore
{
    bool SupportsMultipartCleanup { get; }
    Task<int> CleanupIncompleteMultipartUploadsAsync(string prefix, TimeSpan retention, CancellationToken cancellationToken);
}

public interface ISyncBatchDeleteStore
{
    Task DeleteBatchAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken);
}

public sealed record SyncVersionedListing(string Revision, IReadOnlyList<SyncObjectMetadata> Objects);

public sealed class SyncConflictException(string message, Exception? inner = null)
    : IOException(message, inner);

public interface ISyncRevisionedCleanupStore
{
    bool SupportsRevisionedCleanup { get; }
    Task<SyncVersionedListing> ListObjectsWithRevisionAsync(string prefix, CancellationToken cancellationToken);
    Task<string> DeleteBatchIfRevisionAsync(
        IReadOnlyList<string> keys,
        string expectedRevision,
        CancellationToken cancellationToken);
}

public sealed record SyncObjectMetadata(string Key, DateTimeOffset? LastModified, long? SizeBytes = null)
{
    public string? ETag { get; init; }
    /// <summary>Cleanup must read this head and retain its references without rewriting or retiring it.</summary>
    public bool Protected { get; init; }
    internal bool HasVersion => !string.IsNullOrWhiteSpace(ETag) && !ETag.StartsWith("W/", StringComparison.OrdinalIgnoreCase);
}

public sealed class SyncObjectRead(
    Stream stream,
    long contentLength,
    IDisposable owner,
    bool isPartialResponse = false,
    long? totalLength = null) : IDisposable
{
    public Stream ResponseStream { get; } = stream;
    public long ContentLength { get; } = contentLength;
    public bool IsPartialResponse { get; } = isPartialResponse;
    public long? TotalLength { get; } = totalLength;
    public void Dispose() => owner.Dispose();
}

public sealed class SyncObjectNotFoundException(string message, Exception? inner = null)
    : IOException(message, inner);

public sealed class SyncListingUnavailableException(string message, Exception inner)
    : IOException(message, inner);

/// <summary>OAuth token or official-server session expired and requires re-authentication.</summary>
public sealed class SyncAuthExpiredException(string message, Exception? inner = null)
    : UnauthorizedAccessException(message, inner);

/// <summary>Remote cloud storage or bandwidth quota is exhausted.</summary>
public sealed class SyncQuotaExceededException(string message, Exception? inner = null)
    : IOException(message, inner);

/// <summary>Remote provider throttled requests (e.g. HTTP 429); callers may retry after <see cref="RetryAfter"/>.</summary>
public sealed class SyncRateLimitedException(string message, TimeSpan? retryAfter = null, Exception? inner = null)
    : IOException(message, inner)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>Object exceeds the provider's declared <c>MaxObjectBytes</c> limit.</summary>
public sealed class SyncObjectTooLargeException(string message, long actualBytes, long limitBytes)
    : IOException(message)
{
    public long ActualBytes { get; } = actualBytes;
    public long LimitBytes { get; } = limitBytes;
}

/// <summary>
/// Another device restored the cloud library to a snapshot, advancing the cloud
/// restore epoch. Local sync must pause until the user explicitly applies the
/// cloud version from version history.
/// </summary>
public sealed class CloudRestoreRequiredException(long cloudEpoch, string message)
    : InvalidOperationException(message)
{
    public long CloudEpoch { get; } = cloudEpoch;
}

/// <summary>
/// Optional authoritative time source. The account server returns its clock in
/// response headers; custom S3/WebDAV stores do not, so the client falls back
/// to its own clock there.
/// </summary>
public interface ISyncServerClockSource
{
    TimeSpan? ServerClockOffset { get; }
}
