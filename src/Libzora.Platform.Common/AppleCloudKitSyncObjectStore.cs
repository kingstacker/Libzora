using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Platform.Common;

internal sealed class AppleCloudKitSyncObjectStore(
    string zone, string account, S3SyncSettings settings, AppleCloudKitSyncProviderFactory.CloudKitCall call)
    : ISyncObjectStore, ISyncBatchDeleteStore
{
    private const int MaxBatchDeleteCount = 32;
    private readonly TimeSpan _timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 10, 600));
    private readonly string _root = "regions/" + AccountRegions.Slug(settings.AccountRegion) + "/"
        + AppleCloudKitSyncProviderFactory.AutomaticPrefix + "/";
    private bool _disposed;

    public async Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken cancellationToken) =>
        (await ListObjectsAsync(prefix, cancellationToken).ConfigureAwait(false)).Select(item => item.Key).ToArray();

    public async Task<IReadOnlyList<SyncObjectMetadata>> ListObjectsAsync(string prefix, CancellationToken cancellationToken)
    {
        ValidateKey(prefix, isPrefix: true);
        try
        {
            var (status, value) = await CallAsync(1, prefix, null, cancellationToken).ConfigureAwait(false);
            if (status == 8) return []; // Confirmed by CloudKit: the V2 zone or manifest does not exist yet.
            ThrowIfError(status);
            using var json = JsonDocument.Parse(value ?? "null");
            if (json.RootElement.ValueKind != JsonValueKind.Array)
                throw new IOException(AppleCloudKitSyncProviderFactory.Unavailable());
            var entries = new Dictionary<string, DateTimeOffset?>(StringComparer.Ordinal);
            foreach (var item in json.RootElement.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("k", out var keyElement) || keyElement.ValueKind != JsonValueKind.String
                    || !item.TryGetProperty("m", out var modifiedElement) || !modifiedElement.TryGetInt64(out var unixSeconds))
                    throw new IOException(AppleCloudKitSyncProviderFactory.Unavailable());
                var key = keyElement.GetString()!;
                ValidateKey(key);
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                    entries[key] = unixSeconds > 0 ? DateTimeOffset.FromUnixTimeSeconds(unixSeconds) : null;
            }

            return entries.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new SyncObjectMetadata(pair.Key, pair.Value)).ToArray();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or ArgumentException or TimeoutException)
        {
            throw new SyncListingUnavailableException(AppleCloudKitSyncProviderFactory.Unavailable(), error);
        }
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken)
    {
        ValidateKey(key);
        var (status, _) = await CallAsync(2, key, null, cancellationToken).ConfigureAwait(false);
        if (status == 1) return false;
        ThrowIfError(status);
        return true;
    }

    public async Task<SyncObjectRead> OpenReadAsync(string key, CancellationToken cancellationToken, long rangeStart = 0)
    {
        ValidateKey(key);
        if (rangeStart < 0) throw new ArgumentOutOfRangeException(nameof(rangeStart));
        var directory = Directory.CreateTempSubdirectory("libzora-ck-");
        var path = Path.Combine(directory.FullName, "asset");
        try
        {
            var (status, _) = await CallAsync(3, key, path, cancellationToken,
                MinAssetTimeout()).ConfigureAwait(false);
            ThrowIfError(status);
            var lease = new LocalReadLease(directory, path);
            return new(lease.Stream, lease.Stream.Length, lease);
        }
        catch
        {
            TryRemoveDirectory(directory);
            throw;
        }
    }

    public async Task PutAsync(string key, Stream input, string contentType,
        CancellationToken cancellationToken, string? knownSha256 = null)
    {
        ValidateKey(key);
        if (key.Contains("/objects/plain/", StringComparison.Ordinal))
            throw new InvalidDataException(UiText.Get("请先设置同步密钥。"));
        var directory = Directory.CreateTempSubdirectory("libzora-ck-");
        var path = Path.Combine(directory.FullName, "asset");
        try
        {
            long size;
            await using (var staged = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await input.CopyToAsync(staged, cancellationToken).ConfigureAwait(false);
                size = staged.Length;
            }
            var timeout = TimeSpan.FromSeconds(Math.Min(900, Math.Max(_timeout.TotalSeconds, 60 + size / (256.0 * 1024))));
            var (status, _) = await CallAsync(4, key, path, cancellationToken, timeout).ConfigureAwait(false);
            ThrowIfError(status);
        }
        finally { TryRemoveDirectory(directory); }
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        ValidateKey(key);
        var (status, _) = await CallAsync(5, key, null, cancellationToken).ConfigureAwait(false);
        if (status is not (0 or 1 or 8)) ThrowIfError(status);
    }

    public async Task DeleteBatchAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var validated = new List<string>(keys.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            ValidateKey(key);
            if (seen.Add(key)) validated.Add(key);
        }
        for (var offset = 0; offset < validated.Count; offset += MaxBatchDeleteCount)
        {
            var chunk = validated.Skip(offset).Take(MaxBatchDeleteCount).ToArray();
            var payload = JsonSerializer.Serialize(chunk);
            var (status, _) = await CallAsync(8, payload, null, cancellationToken).ConfigureAwait(false);
            if (status is not (0 or 8)) ThrowIfError(status);
        }
    }

    public async Task TestWriteAsync(string prefix, CancellationToken cancellationToken)
    {
        ValidateKey(prefix.TrimEnd('/') + "/", isPrefix: true);
        var (status, _) = await CallAsync(6, null, null, cancellationToken).ConfigureAwait(false);
        if (status is not (0 or 8)) ThrowIfError(status);
    }

    private async Task<(int Status, string? Value)> CallAsync(
        int action, string? key, string? path, CancellationToken token, TimeSpan? timeout = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        token.ThrowIfCancellationRequested();
        var record = key is null || action is 1 or 6 or 7 or 8
            ? null
            : "obj-" + AppleCloudKitSyncProviderFactory.Hash(zone + "\n" + key);
        // Keep temp-file ownership until the bounded native call has returned.
        // Cancellation suppresses subsequent operations and consumes no stale
        // result; it cannot undo a write already committed by CloudKit.
        var result = await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            return call(zone, action, record, key, path, account, (timeout ?? _timeout).TotalSeconds);
        }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return result;
    }

    private TimeSpan MinAssetTimeout() => TimeSpan.FromSeconds(Math.Max(_timeout.TotalSeconds, 150));

    private void ValidateKey(string key, bool isPrefix = false)
    {
        if (!key.StartsWith(_root, StringComparison.Ordinal) || key.Length > 1024 || key.Contains('\\')
            || key.Any(char.IsControl) || key.Contains("//", StringComparison.Ordinal)
            || key.TrimEnd('/').Split('/').Any(part => part is "." or "..")
            || (!isPrefix && key.EndsWith('/')))
            throw new InvalidDataException(UiText.Get("iCloud 同步对象路径无效。"));
    }

    private static void ThrowIfError(int status)
    {
        switch (status)
        {
            case 0: return;
            case 1: throw new SyncObjectNotFoundException(UiText.Get("iCloud 同步文件尚不可用，请稍后重试。"));
            case 2: throw new InvalidOperationException(AppleCloudKitSyncProviderFactory.SignedOut());
            case 3: throw new InvalidOperationException(AppleCloudKitSyncProviderFactory.AccountChanged());
            case 4: throw new TimeoutException(UiText.Get("等待 iCloud 文件超时，请检查网络连接后重试。"));
            case 5: throw new SyncQuotaExceededException(UiText.Get("iCloud 存储空间不足。"));
            case 7: throw new SyncRateLimitedException(AppleCloudKitSyncProviderFactory.Unavailable());
            default: throw new IOException(AppleCloudKitSyncProviderFactory.Unavailable());
        }
    }

    private static void TryRemoveDirectory(DirectoryInfo directory)
    {
        try { directory.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class LocalReadLease(DirectoryInfo directory, string path) : IDisposable
    {
        public FileStream Stream { get; } = new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);

        public void Dispose()
        {
            Stream.Dispose();
            TryRemoveDirectory(directory);
        }
    }

    public void Dispose() => _disposed = true;
}
