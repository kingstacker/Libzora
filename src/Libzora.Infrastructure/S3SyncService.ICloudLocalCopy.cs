using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    /// <summary>
    /// Removes only this device's verified copies of a book's content. The book,
    /// metadata, cover, reading history, tombstones, and remote objects are not
    /// changed. Fail rather than evict the only trustworthy copy.
    /// </summary>
    public async Task<int> RemoveICloudBookLocalCopiesAsync(S3SyncStoredSettings current, Book book,
        CancellationToken token = default)
    {
        var normalized = NormalizeTransferSettings(current.Settings);
        if (normalized is not { Enabled: true, Provider: SyncProvider.ICloud, ProviderChosenByUser: true, DownloadBookFilesOnSync: false }
            || !string.Equals(normalized.EffectiveProviderId, SyncProviderIds.ICloud, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(normalized.EncryptionKey)
            || !_providers.TryGet(normalized, out var factory)
            || factory is not ISyncProviderLocalActivation activation || !activation.IsLocallyActivated(normalized))
            throw new InvalidOperationException(UiText.Get("请先在当前 iCloud 同步空间启用按需下载。"));
        ThrowIfInvalid(normalized);
        using var session = await EnterTransferAsync(normalized, token, downloadOnly: true);
        token = session?.Token ?? token;
        try
        {
            var saved = await _settingsStore.LoadAsync(token, initializeIfMissing: false);
            if (saved.DeviceId != current.DeviceId || !SameSavedProfile(saved.Settings, normalized))
                throw new InvalidOperationException(UiText.Get("同步设置已变化，请重新打开书籍菜单。"));

            var deviceId = NormalizeDeviceId(current.DeviceId);
            var storageIdentity = BuildStorageIdentity(normalized);
            var state = await LoadStateAsync(deviceId, storageIdentity, token);
            var baseline = state.LastUploadedSnapshot;
            var copies = new List<(BookFile File, string Path)>();
            foreach (var file in book.Files)
            {
                var path = ResolveDataPath(file.RelativePath);
                if (path is null || !File.Exists(path)) continue;
                if (file.BookId != book.Id || ResolveICloudLocalCopyPath(book.Id, file.RelativePath) is not { } ownedPath)
                    throw new InvalidOperationException(UiText.Get("本机文件已变化，请重试。"));
                copies.Add((file, ownedPath));
            }
            if (copies.Count == 0) return 0;
            if (baseline is null || !baseline.Books.Any(item => item.Id == book.Id)
                || copies.Count != copies.Select(copy => copy.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count()
                || copies.Any(copy => !IsSha256(copy.File.Sha256) || copy.File.Size <= 0
                    || !baseline.Files.Any(published => published.Id == copy.File.Id && published.BookId == book.Id
                        && string.Equals(published.Sha256, copy.File.Sha256, StringComparison.OrdinalIgnoreCase))))
                throw new InvalidOperationException(UiText.Get("这本书尚未完整同步，已保留本机文件。"));

            // Use the exact keys of the saved scope, not folder enumeration.
            // A hash from a previous sync cannot prove the remote bytes still
            // exist or decrypt on this Apple account, so re-read and verify.
            ResetEncryptionSession();
            _encryptionSession = CreateEncryptionSession(normalized.EncryptionKey);
            using var client = CreateStore(normalized);
            InitializeBlobNamingSession(normalized, state, [], createIfMissing: false);
            var temporary = Directory.CreateTempSubdirectory("libzora-evict-");
            try
            {
                foreach (var copy in copies.DistinctBy(copy => copy.File.Sha256, StringComparer.OrdinalIgnoreCase))
                {
                    var target = Path.Combine(temporary.FullName, copy.File.Sha256);
                    var remote = await DownloadBlobToStagingAsync(client, normalized, copy.File.Sha256, target, token);
                    try
                    {
                        if (new FileInfo(remote.Path).Length != copy.File.Size)
                            throw new InvalidDataException();
                    }
                    finally { TryDeleteSyncPartialFile(remote.Path); }
                }
            }
            catch (Exception e) when (e is IOException or InvalidDataException or TimeoutException
                or System.Security.Cryptography.CryptographicException)
            {
                // Do not send filenames, keys, or provider details to the UI/log.
                throw new InvalidOperationException(UiText.Get("无法验证 iCloud 副本，已保留本机文件。"));
            }
            finally { temporary.Delete(recursive: true); }

            // A user can switch Apple accounts while a large file is being
            // verified. Apple-backed providers recheck the independent system
            // identity before committing a destructive local operation.
            if (factory is ISyncProviderReadiness readiness &&
                (await readiness.CheckReadinessAsync(normalized, token)).State != SyncProviderReadinessState.Ready)
                throw new InvalidOperationException(UiText.Get("无法验证 iCloud 副本，已保留本机文件。"));

            using var processLease = await AppDataProcessLock.AcquireAsync(_paths, token);
            foreach (var copy in copies)
            {
                // The library may have changed during I/O. Never touch a replaced
                // row or file, symlinks, arbitrary paths, or another book's bytes.
                if (ResolveICloudLocalCopyPath(book.Id, copy.File.RelativePath) != copy.Path
                    || !await BookFileMatchesAsync(copy.File, copy.Path, token)
                    || !File.Exists(copy.Path) || !string.Equals(
                        await Hashing.Sha256Async(copy.Path, token), copy.File.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(UiText.Get("本机文件已变化，请重试。"));
            }

            state.RemoteOnlyFileHashes = (state.RemoteOnlyFileHashes ?? [])
                .Concat(copies.Select(copy => copy.File.Sha256)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // Persist the on-demand intent first. No Books/BookFiles/Trash writes,
            // and a failure before this point leaves every book copy present.
            await SaveStateAsync(state, token);
            token.ThrowIfCancellationRequested();
            var removed = 0;
            try
            {
                foreach (var copy in copies)
                {
                    File.Delete(copy.Path);
                    removed++;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Report a partial local removal accurately; retry is safe.
                throw new InvalidOperationException(UiText.Get("已移除 {0} 个本机文件，其余文件请重试。", removed));
            }
            return removed;
        }
        finally
        {
            ResetEncryptionSession();
            _syncGate.Release();
        }
    }

    private string? ResolveICloudLocalCopyPath(Guid bookId, string relative)
    {
        if (bookId == Guid.Empty || Path.IsPathRooted(relative)) return null;
        var expectedParent = Path.Combine(_paths.Library, bookId.ToString("N"));
        var name = Path.GetFileName(relative);
        if (string.IsNullOrEmpty(name) || relative != Path.Combine("library", bookId.ToString("N"), name)
            || name is "." or "..") return null;
        var path = Path.Combine(expectedParent, name);
        // Don't follow aliases or links out of the library. Other path schemes
        // or legacy roots remain readable but not eligible for this operation.
        foreach (var directory in new[] { _paths.Library, expectedParent })
        {
            if (!Directory.Exists(directory) || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                return null;
        }
        if (!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return null;
        return path;
    }
}
