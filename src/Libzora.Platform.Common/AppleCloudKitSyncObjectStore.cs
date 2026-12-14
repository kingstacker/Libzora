using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Platform.Common;

internal sealed class AppleCloudKitSyncObjectStore(
    string zone, string account, S3SyncSettings settings, AppleCloudKitSyncProviderFactory.CloudKitCall call)
    : ISyncObjectStore
{
    private readonly TimeSpan _timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 10, 600));
    private readonly string _root = "regions/" + AccountRegions.Slug(settings.AccountRegion) + "/"
        + AppleCloudKitSyncProviderFactory.AutomaticPrefix + "/";
    private bool _disposed;

    public async Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken cancellationToken) =>
        (await ListObjectsAsync(prefix, cancellationToken).ConfigureAwait(false)).Select(item => item.Key).ToArray();

    public async Task<IReadOnlyList<SyncObjectMetadata>> ListObjectsAsync(string prefix, CancellationToken cancellationToken)
    {
        ValidateKey(prefix, isPrefix: true);
        // No legacy object directory exists in this CloudKit layout. Do not
        // pretend the device index is a complete listing of book/cover assets.
        if (!prefix.StartsWith(_root + "devices/", StringComparison.Ordinal))
            throw new SyncListingUnavailableException(AppleCloudKitSyncProviderFactory.Unavailable(),
                new NotSupportedException("CloudKit only lists indexed device snapshots."));
        try
        {
            var (status, value) = await CallAsync(1, _root + "devices/", null, cancellationToken).ConfigureAwait(false);
            if (status == 8) return []; // Confirmed by CloudKit: the exact scoped index does not exist yet.
            ThrowIfError(status);
            using var json = JsonDocument.Parse(value ?? "null");
            if (json.RootElement.ValueKind != JsonValueKind.Array)
                throw new IOException(AppleCloudKitSyncProviderFactory.Unavailable());
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in json.RootElement.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.ValueKind != JsonValueKind.String)
                    throw new IOException(AppleCloudKitSyncProviderFactory.Unavailable());
                var key = item.GetString()!;
                ValidateKey(key);
                if (key.StartsWith(prefix, StringComparison.Ordinal)) keys.Add(key);
            }

            return keys.OrderBy(key => key, StringComparer.Ordinal)
                .Select(key => new SyncObjectMetadata(key, null)).ToArray();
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
        if (status != 1) ThrowIfError(status);
    }

    // First run can check the private database without seeding a zone or
    // writing unencrypted test objects. An actual sync reports write errors.
    public async Task TestWriteAsync(string prefix, CancellationToken cancellationToken)
    {
        ValidateKey(prefix.TrimEnd('/') + "/", isPrefix: true);
        _ = await ListObjectsAsync(_root + "devices/", cancellationToken).ConfigureAwait(false);
    }

    private async Task<(int Status, string? Value)> CallAsync(
        int action, string? key, string? path, CancellationToken token, TimeSpan? timeout = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        token.ThrowIfCancellationRequested();
        var record = key is null || action == 1 ? null : "obj-" + AppleCloudKitSyncProviderFactory.Hash(zone + "\n" + key);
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
