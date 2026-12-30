using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using Libzora.Core;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

/// <summary>
/// Snapshot keys, cache and upload.
/// </summary>
public sealed partial class S3SyncService : ISyncService
{
    private static async Task MoveFileWithRetryAsync(
        string source,
        string destination,
        CancellationToken cancellationToken)
    {
        // Antivirus/indexers can briefly hold files on Windows. A short retry
        // keeps a successful sync from failing on a transient sharing
        // violation.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception exception) when (attempt < 3
                && exception is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(25 * (attempt + 1), cancellationToken);
            }
        }
    }

    private static string SnapshotKey(S3SyncSettings settings, string deviceId) =>
        $"{settings.Prefix}/devices/{deviceId}/snapshot.bin";

    /// <summary>Snapshots older than this are republished even when unchanged, well before peers treat the device as retired.</summary>
    private static readonly TimeSpan SnapshotRepublishInterval = TimeSpan.FromDays(30);

    private static async Task<List<SyncObjectMetadata>> ListSnapshotObjectsAsync(
        ISyncObjectStore client,
        S3SyncSettings settings,
        CancellationToken cancellationToken)
    {
        var items = await client.ListObjectsAsync($"{settings.Prefix}/devices/", cancellationToken);
        return items.Where(item => item.Key.EndsWith("/snapshot.bin", StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private string SnapshotContentHash(S3SyncSnapshot snapshot)
    {
        SnapshotContentHashCount++;
        var created = snapshot.CreatedAt;
        try
        {
            snapshot.CreatedAt = default;
            return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions)));
        }
        finally { snapshot.CreatedAt = created; }
    }

    private string SnapshotCacheDirectory => Path.Combine(_paths.Data, "s3-sync-snapshot-cache");

    /// <summary>
    /// Cache only validated bytes. Modification times alone cannot distinguish same-second writes.
    /// </summary>
    private string? SnapshotCachePath(S3SyncSettings settings, string storageIdentity, SyncObjectMetadata item) =>
        !ProviderCapabilities(settings).ReliableLastModified || !item.HasVersion || item.LastModified is not { } modified ? null
            : Path.Combine(SnapshotCacheDirectory, SnapshotCacheStem(storageIdentity, item.Key) + "-" + modified.UtcTicks
                + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(item.ETag!))) + ".bin");

    private static string SnapshotCacheStem(string storageIdentity, string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(storageIdentity + "\n" + key))).ToLowerInvariant();

    private void PruneSnapshotCache(string storageIdentity, IEnumerable<string> keepPaths, IEnumerable<string> listedKeys)
    {
        if (!Directory.Exists(SnapshotCacheDirectory)) return;
        var keep = keepPaths.ToHashSet(StringComparer.Ordinal);
        var stems = listedKeys.Select(key => SnapshotCacheStem(storageIdentity, key)).ToHashSet(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(SnapshotCacheDirectory, "*.bin"))
        {
            var name = Path.GetFileName(file);
            var stem = name.Split('-')[0];
            // Drop superseded versions of listed keys; entries of other storages expire after 30 days unused.
            if (keep.Contains(file)) continue;
            if (stems.Contains(stem) || File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-30))
                try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<List<string>> ListSnapshotKeysAsync(
        ISyncObjectStore client,
        S3SyncSettings settings,
        CancellationToken cancellationToken)
    {
        var keys = await client.ListKeysAsync($"{settings.Prefix}/devices/", cancellationToken);
        return keys.Where(key => key.EndsWith("/snapshot.bin", StringComparison.OrdinalIgnoreCase)).ToList();
    }

    // One plan per book and upload pass. Register every distinct body before
    // starting workers. A filename is neither unique nor a transfer identity.
    internal sealed class BookUploadPlan
    {
        private readonly Dictionary<string, (double Size, double Ratio)> _pending = new(StringComparer.OrdinalIgnoreCase);
        private double _size;
        private double _sent;
        private bool _started;

        public void Register(S3SyncBookFile file)
        {
            var size = Math.Max(1, file.Size);
            if (_pending.TryAdd(file.Sha256 ?? string.Empty, (size, 0))) _size += size;
        }

        // Called under progressGate. A remote hit may close a started upload,
        // but checking an entirely cached book must never create a badge.
        public double? Update(string hash, long sent, long total, bool confirmed)
        {
            if (!_pending.TryGetValue(hash, out var body) || (!confirmed && total <= 0)) return null;
            _started |= total > 0;
            var ratio = confirmed ? 1d : Math.Clamp((double)sent / total, body.Ratio, 1);
            _sent += body.Size * (ratio - body.Ratio);
            if (confirmed) _pending.Remove(hash);
            else _pending[hash] = (body.Size, ratio);
            if (!_started) return null;
            return _pending.Count == 0 ? 1d : Math.Min(0.99, _sent / _size);
        }
    }

    private async Task<(string? Warning, bool DeferSnapshot, Guid[] MissingBookIds, int Restored)> UploadLocalObjectsAsync(
        ISyncObjectStore client,
        S3SyncSettings settings,
        S3SyncSnapshot snapshot,
        S3SyncState state,
        IReadOnlySet<string> remoteOnlyFileHashes,
        IReadOnlySet<string> pendingAfterMerge,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var objects = new List<LocalSyncObject>();
        var objectIndexByHash = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var bookIdsByHash = new Dictionary<string, HashSet<Guid>>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missingBodies = new List<S3SyncBookFile>();
        var missingCovers = new HashSet<string>(LocalFilePathComparer);
        var vanished = new ConcurrentBag<LocalSyncObject>();
        var invalid = new ConcurrentBag<string>();
        var unconfirmed = new ConcurrentBag<string>();
        var deferSnapshot = false;
        var fileProgress = progress as IProgress<S3SyncFileProgress>;
        var plans = new Dictionary<Guid, BookUploadPlan>();

        void RegisterBody(S3SyncBookFile file)
        {
            if (fileProgress is null) return;
            if (!plans.TryGetValue(file.BookId, out var plan)) plans[file.BookId] = plan = new();
            plan.Register(file);
        }

        foreach (var file in snapshot.Files)
        {
            if (!IsSha256(file.Sha256))
            {
                RegisterBody(file);
                deferSnapshot = true;
                invalid.Add(UiText.Get("本地文件“{0}”缺少有效的 SHA-256 校验值，已跳过上传。", file.FileName));
                continue;
            }
            var relativePath = snapshot.LocalFilePaths.GetValueOrDefault(file.Id)
                ?? Path.Combine("library", file.BookId.ToString("N"), file.FileName);
            var path = ResolveDataPath(relativePath);
            if (path is null || !File.Exists(path))
            {
                // Metadata-only sync never probes a remote-only body. When automatic
                // downloads are enabled, a converged self snapshot is not a peer:
                // fill any remaining holes from the live local rows instead. The
                // merge already reported failed downloads; don't retry those twice.
                if (remoteOnlyFileHashes.Contains(file.Sha256)
                    && (!settings.DownloadBookFilesOnSync || settings.Provider == SyncProvider.OfficialCloud
                        || pendingAfterMerge.Contains(file.Sha256))) continue;
                RegisterBody(file);
                unconfirmed.Add(file.Sha256);
                missingBodies.Add(file);
                continue;
            }
            RegisterBody(file);
            if (!bookIdsByHash.TryGetValue(file.Sha256, out var ids))
                bookIdsByHash[file.Sha256] = ids = [];
            ids.Add(file.BookId);
            if (seen.Add(file.Sha256))
            {
                objectIndexByHash[file.Sha256] = objects.Count;
                objects.Add(new LocalSyncObject(file.Sha256, path, "application/octet-stream")
                {
                    ForceVerify = RequiresLocalFileVerification(path)
                });
            }
        }
        foreach (var (hash, index) in objectIndexByHash)
            if (bookIdsByHash.TryGetValue(hash, out var ids) && ids.Count > 0)
                objects[index] = objects[index] with { BookIds = ids.ToArray() };

        foreach (var book in snapshot.Books.Concat(snapshot.ReadingMaterialBooks))
        {
            if (!IsSha256(book.CoverHash) || string.IsNullOrWhiteSpace(book.CoverFileName)) continue;
            var relativePath = book.LocalCoverPath
                ?? snapshot.LocalCoverPaths.GetValueOrDefault(book.Id)
                ?? Path.Combine("covers", book.CoverFileName);
            var path = ResolveDataPath(relativePath);
            if (path is null || !File.Exists(path))
            {
                missingCovers.Add(path ?? relativePath);
                continue;
            }
            if (seen.Add(book.CoverHash!))
                objects.Add(new LocalSyncObject(book.CoverHash!, path, "image/*")
                {
                    ForceVerify = RequiresLocalFileVerification(path)
                });
        }

        foreach (var trashItem in snapshot.TrashItems ?? [])
        {
            var trashFiles = trashItem.Files is not null
                ? trashItem.Files
                : trashItem.File is not null ? [trashItem.File] : [];
            foreach (var file in trashFiles)
            {
                if (!IsSha256(file.Sha256)) continue;
                var relativePath = snapshot.LocalTrashFilePaths.GetValueOrDefault(TrashFileMapKey(trashItem.Id, file.Id));
                var path = string.IsNullOrWhiteSpace(relativePath) ? null : ResolveDataPath(relativePath);
                if (path is not null && File.Exists(path) && seen.Add(file.Sha256))
                    objects.Add(new LocalSyncObject(file.Sha256, path, "application/octet-stream")
                    {
                        ForceVerify = RequiresLocalFileVerification(path)
                    });
            }

            if (IsSha256(trashItem.CoverHash)
                && snapshot.LocalTrashCoverPaths.TryGetValue(trashItem.Id, out var coverRelative)
                && ResolveDataPath(coverRelative) is { } coverPath
                && File.Exists(coverPath)
                && seen.Add(trashItem.CoverHash!))
            {
                objects.Add(new LocalSyncObject(trashItem.CoverHash!, coverPath, "image/*")
                {
                    ForceVerify = RequiresLocalFileVerification(coverPath)
                });
            }
        }

        // Objects are content-addressed and immutable. Listing the object
        // prefix once avoids one HEAD round-trip for every file. If a backend
        // does not allow listing this prefix, fall back to the existing HEAD
        // check so synchronization remains compatible.
        if (settings.Provider == SyncProvider.S3)
            PruneMultipartCiphertext();
        var cacheable = settings.Provider == SyncProvider.OfficialCloud && ProviderCapabilities(settings).ReliableListing;
        var known = cacheable ? state.KnownUploadedBlobKeys : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = objects.Where(item =>
            item.ForceVerify || !BlobKeys(settings, item.Hash).Any(known.Contains)).ToArray();
        var unresolved = unconfirmed.Any(hash => !BlobKeys(settings, hash).Any(known.Contains));
        var usingHints = candidates.Length == 0 && !unresolved;
        var existingKeys = usingHints
            ? new ConcurrentDictionary<string, byte>(known.Select(key => new KeyValuePair<string, byte>(key, 0)), StringComparer.OrdinalIgnoreCase)
            : await TryListBlobKeysAsync(client, settings, cancellationToken);
        if (cacheable && existingKeys is not null) known.IntersectWith(existingKeys.Keys);
        var confirmed = new ConcurrentBag<string>();

        var processed = 0;
        var progressGate = new object();

        void ReportFile(string hash, S3SyncFileStage stage, string? fileName, long bytes, Guid[]? bookIds,
            long completedBytes, long totalBytes)
        {
            lock (progressGate)
            {
                if (fileProgress is null || cancellationToken.IsCancellationRequested) return;
                if (bookIds is not { Length: > 0 })
                {
                    fileProgress.Report(new(stage, processed, objects.Count, fileName, bytes));
                    return;
                }
                foreach (var bookId in bookIds)
                {
                    double? ratio = null;
                    if (stage is S3SyncFileStage.Uploading or S3SyncFileStage.Checked)
                    {
                        ratio = plans[bookId].Update(hash, completedBytes, totalBytes, stage == S3SyncFileStage.Checked);
                        if (ratio is null) continue;
                    }
                    fileProgress.Report(new(stage, processed, objects.Count, fileName, bytes, bookId, completedBytes, totalBytes)
                    {
                        BookUploadRatio = ratio
                    });
                }
            }
        }

        var uploadConcurrency = settings.Provider == SyncProvider.OfficialCloud && !OfficialCloudWorkerUpload.IsFastLinkRecent()
            ? 1
            : EffectiveConcurrency(settings);
        await Parallel.ForEachAsync(
            objects,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = uploadConcurrency,
                CancellationToken = cancellationToken
            },
            async (item, token) =>
            {
                try
                {
                    confirmed.Add(await UploadObjectIfMissingAsync(client, settings, item, existingKeys,
                        fileProgress is null ? null : (stage, name, bytes, ids, sent, total) =>
                            ReportFile(item.Hash, stage, name, bytes, ids, sent, total), token));
                    // LIST/HEAD hits return without a transfer receipt. Complete their
                    // slot only after success, without adding a fictitious upload log.
                    if (fileProgress is not null && item.BookIds is { Length: > 0 } && !token.IsCancellationRequested)
                        ReportFile(item.Hash, S3SyncFileStage.Checked, null, 0, item.BookIds, 0, 0);
                }
                catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
                {
                    unconfirmed.Add(item.Hash);
                    vanished.Add(item);
                }
                catch (InvalidDataException exception)
                {
                    unconfirmed.Add(item.Hash);
                    invalid.Add(UiText.Get("本地文件“{0}”校验失败：{1}", Path.GetFileName(item.Path), UiText.Localize(exception.Message)));
                }
                lock (progressGate)
                {
                    processed++;
                    if (fileProgress is not null)
                        fileProgress.Report(new(S3SyncFileStage.Checked, processed, objects.Count));
                    else if (processed == objects.Count || processed % 10 == 0)
                        progress?.Report(UiText.Get("已处理 {0}/{1} 个同步对象…", processed, objects.Count));
                }
            });

        if (cacheable) known.UnionWith(confirmed);

        // Distinguish a vanished body from e.g. a missing temporary upload file.
        var otherMissing = 0;
        foreach (var item in vanished)
        {
            var body = item.BookIds is null ? null : snapshot.Files.FirstOrDefault(file =>
                string.Equals(file.Sha256, item.Hash, StringComparison.OrdinalIgnoreCase)
                && ResolveDataPath(snapshot.LocalFilePaths.GetValueOrDefault(file.Id)) is { } path
                && PathsEqual(path, item.Path));
            if (body is not null && !File.Exists(item.Path)) missingBodies.Add(body);
            else otherMissing++;
        }

        // Covers are optional. Never publish a body with no confirmed copy, even if
        // an earlier run uploaded it. A duplicate uploaded above also counts.
        var absent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!unconfirmed.IsEmpty)
        {
            foreach (var hash in snapshot.Files.Select(file => file.Sha256)
                         .Intersect(unconfirmed, StringComparer.OrdinalIgnoreCase))
            {
                if (await BlobExistsAsync(client, settings, hash, usingHints ? null : existingKeys, cancellationToken)) continue;
                absent.Add(hash);
                known.ExceptWith(BlobKeys(settings, hash));
                deferSnapshot = true;
            }
        }

        var missingBookIds = new HashSet<Guid>();
        var unavailable = 0;
        var onDemand = 0;
        var failed = 0;
        var restored = 0;
        foreach (var file in missingBodies)
        {
            if (absent.Contains(file.Sha256)) unavailable++;
            else if (!settings.DownloadBookFilesOnSync) onDemand++;
            else if (await TryRestoreMissingBodyAsync(client, settings, snapshot, file, cancellationToken))
            {
                restored++;
                if (fileProgress is not null)
                    ReportFile(file.Sha256, S3SyncFileStage.Checked, null, 0, [file.BookId], 0, 0);
                continue;
            }
            else
            {
                // The row changed, or the listed object was lost or failed verification.
                // Do not publish this view based on its earlier presence check.
                failed++;
                deferSnapshot = true;
            }
            missingBookIds.Add(file.BookId);
        }

        if (unavailable > 0)
            invalid.Add(UiText.Get("有 {0} 个书籍文件在本机缺失，云端也未找到副本。请先在保留原文件的设备上同步，或从备份恢复后重试。", unavailable));
        if (onDemand > 0)
            invalid.Add(UiText.Get("有 {0} 个书籍文件在本机缺失，云端仍有副本。请打开对应书籍重新下载。", onDemand));
        if (failed > 0)
            invalid.Add(UiText.Get("有 {0} 个书籍文件未能安全恢复。请检查本机空间和云端副本后重试。", failed));
        if (missingCovers.Count > 0)
            invalid.Add(UiText.Get("有 {0} 个本地封面文件缺失，请重新设置封面后同步。", missingCovers.Count));
        if (otherMissing > 0)
            invalid.Add(UiText.Get("有 {0} 个本地文件缺失，已跳过上传。", otherMissing));
        return (invalid.IsEmpty ? null : string.Join(" ", invalid.Distinct()), deferSnapshot, missingBookIds.ToArray(), restored);
    }

    private async Task<bool> TryRestoreMissingBodyAsync(ISyncObjectStore client, S3SyncSettings settings,
        S3SyncSnapshot snapshot, S3SyncBookFile file, CancellationToken token)
    {
        // Only restore into the managed book directory captured from SQLite. Never
        // invent a write target from a remote filename or search other libraries.
        if (!snapshot.LocalFilePaths.TryGetValue(file.Id, out var relative)
            || relative != Path.Combine("library", file.BookId.ToString("N"), Path.GetFileName(relative)))
            return false;
        StagedSyncBlob? staged = null;
        try
        {
            var target = ResolveCleanupPath(relative);
            if (target != ResolveDataPath(relative) || File.Exists(target)) return false;
            staged = await DownloadBlobToStagingAsync(client, settings, file.Sha256, target, token);

            // As for on-demand downloads, verify the live row after the authenticated
            // download under the library writer lease. A concurrent edit always wins.
            using var lease = await AppDataProcessLock.AcquireAsync(_paths, token);
            var expected = new BookFile { Id = file.Id, BookId = file.BookId, Sha256 = file.Sha256 };
            if (!await BookFileMatchesAsync(expected, target, token) || ResolveCleanupPath(relative) != target)
                return false;
            token.ThrowIfCancellationRequested();
            PublishStagedSyncBlob(staged.Path, target, overwrite: false);
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or CryptographicException or SyncObjectNotFoundException
            or FileNotFoundException or DirectoryNotFoundException or PathTooLongException
            || error.GetType() == typeof(IOException) || error.GetType() == typeof(UnauthorizedAccessException))
        {
            // Keep provider-specific failures (session, quota, throttling) and
            // cancellation intact; local I/O diagnostics can contain private paths.
            return false;
        }
        finally
        {
            if (staged is not null) TryDeleteSyncPartialFile(staged.Path);
        }
    }

    private async Task<bool> BlobExistsAsync(
        ISyncObjectStore client,
        S3SyncSettings settings,
        string hash,
        ConcurrentDictionary<string, byte>? existingKeys,
        CancellationToken cancellationToken)
    {
        // Concurrent first syncs may have created independent random naming salts.
        // Read/deduplicate every retained salt, then publish new objects under the
        // same canonical namespace on all devices. No salt can orphan an object.
        foreach (var candidate in BlobKeys(settings, hash))
        {
            if (existingKeys is not null ? existingKeys.ContainsKey(candidate)
                : await client.ExistsAsync(candidate, cancellationToken)) return true;
        }
        if (settings.Provider == SyncProvider.OfficialCloud || settings.EncryptionKey.Length == 0) return false;
        var legacy = await FindLegacyBlobKeyAsync(client, settings, hash, cancellationToken);
        return legacy is not null && (ProviderCapabilities(settings).ReliableListing
            || await client.ExistsAsync(legacy, cancellationToken));
    }

    private async Task<string> UploadObjectIfMissingAsync(
        ISyncObjectStore client,
        S3SyncSettings settings,
        LocalSyncObject item,
        ConcurrentDictionary<string, byte>? existingKeys,
        Action<S3SyncFileStage, string, long, Guid[]?, long, long>? report,
        CancellationToken cancellationToken)
    {
        var fileName = Path.GetFileName(item.Path);
        report?.Invoke(S3SyncFileStage.CheckingCloud, fileName, 0, null, 0, 0);
        if (!item.ForceVerify)
        {
            foreach (var candidate in BlobKeys(settings, item.Hash))
                if (existingKeys is not null ? existingKeys.ContainsKey(candidate)
                    : await client.ExistsAsync(candidate, cancellationToken)) return candidate;
        }
        var key = BlobKey(settings, item.Hash);

        // Hold the same input stream through validation and upload. On Windows
        // the sharing mode also prevents a concurrent edit or removal.
        await using var input = new FileStream(item.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, useAsync: true);
        report?.Invoke(S3SyncFileStage.Verifying, fileName, 0, null, 0, 0);
        var actualHash = await HashLocalStreamAsync(input, cancellationToken);
        if (!string.Equals(actualHash, item.Hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(UiText.Get("本地文件内容与 SHA-256 校验值不匹配，已跳过上传。"));
        input.Position = 0;
        // Verification of a changed local file must not rewrite a shared
        // immutable object that is already confirmed present.
        if (item.ForceVerify)
            foreach (var candidate in BlobKeys(settings, item.Hash))
                if (existingKeys is not null ? existingKeys.ContainsKey(candidate)
                    : await client.ExistsAsync(candidate, cancellationToken)) return candidate;

        string? temporaryEncryptedPath = null;
        string? checkpoint = null;
        try
        {
            if (settings.EncryptionKey.Length == 0)
            {
                var totalBytes = Math.Max(1, input.Length);
                report?.Invoke(S3SyncFileStage.Uploading, fileName, input.Length, item.BookIds, 0, totalBytes);
                if (report is not null && item.BookIds is { Length: > 0 } && settings.Provider != SyncProvider.OfficialCloud)
                {
                    await using var tracked = new SyncProgressReadStream(input, totalBytes,
                        (sent, total) => report(S3SyncFileStage.Uploading, fileName, input.Length, item.BookIds, sent, total));
                    await client.PutAsync(key, tracked, item.ContentType, cancellationToken, actualHash);
                }
                else
                {
                    using var byteScope = report is not null && item.BookIds is { Length: > 0 }
                        ? SyncByteProgressScope.Enter((sent, total) => report(S3SyncFileStage.Uploading, fileName, input.Length, item.BookIds, sent, Math.Max(1, total)))
                        : null;
                    await client.PutAsync(key, input, item.ContentType, cancellationToken, actualHash);
                }
                report?.Invoke(S3SyncFileStage.Checked, fileName, input.Length, item.BookIds, totalBytes, totalBytes);
            }
            else
            {
                var plainTotal = Math.Max(1, input.Length);
                report?.Invoke(S3SyncFileStage.Encrypting, fileName, 0, item.BookIds, 0, plainTotal);
                string? ciphertextHash = null;
                if (settings.Provider == SyncProvider.S3 && RequiresMultipartCiphertext(input.Length))
                    (checkpoint, ciphertextHash) = await StageVerifiedMultipartCiphertextAsync(
                        input, settings, key, actualHash, cancellationToken);
                else
                {
                    temporaryEncryptedPath = Path.Combine(Path.GetTempPath(), $"libzora-sync-{Guid.NewGuid():N}.bin");
                    await EncryptStreamToPathAsync(input, temporaryEncryptedPath, settings.EncryptionKey, cancellationToken);
                }
                await using var encrypted = new FileStream(checkpoint ?? temporaryEncryptedPath!, FileMode.Open,
                    FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
                var encryptedTotal = Math.Max(1, encrypted.Length);
                var encryptHead = Math.Max(1, encryptedTotal / 20);
                report?.Invoke(S3SyncFileStage.Uploading, fileName, encrypted.Length, item.BookIds, encryptHead, encryptedTotal);
                var lastUploaded = encryptHead;
                void ReportEncryptedBytes(long sent, long total)
                {
                    var effectiveTotal = Math.Max(1, total);
                    var clamped = Math.Clamp(sent, 0, effectiveTotal);
                    var scaled = encryptHead + (long)((effectiveTotal - encryptHead) * ((double)clamped / effectiveTotal));
                    if (checkpoint is not null)
                    {
                        // S3 can rewind for a part retry or restart. Reserve completion
                        // for the successful commit, even if all bytes were read.
                        scaled = Math.Min(scaled, encryptedTotal - encryptedTotal / 100);
                        if (scaled <= lastUploaded) return;
                        lastUploaded = scaled;
                    }
                    report?.Invoke(S3SyncFileStage.Uploading, fileName, encrypted.Length, item.BookIds, Math.Min(scaled, effectiveTotal), effectiveTotal);
                }
                if (report is not null && item.BookIds is { Length: > 0 } && settings.Provider != SyncProvider.OfficialCloud)
                {
                    await using var tracked = new SyncProgressReadStream(encrypted, encryptedTotal, ReportEncryptedBytes);
                    await client.PutAsync(key, tracked, item.ContentType, cancellationToken, ciphertextHash);
                }
                else
                {
                    using var byteScope = report is not null && item.BookIds is { Length: > 0 }
                        ? SyncByteProgressScope.Enter(ReportEncryptedBytes)
                        : null;
                    await client.PutAsync(key, encrypted, item.ContentType, cancellationToken, ciphertextHash);
                }
                report?.Invoke(S3SyncFileStage.Checked, fileName, encrypted.Length, item.BookIds, encryptedTotal, encryptedTotal);
            }
            if (checkpoint is not null) TryDeleteTemporaryFile(checkpoint);
            existingKeys?.TryAdd(key, 0);
            return key;
        }
        finally
        {
            if (temporaryEncryptedPath is not null)
                TryDeleteTemporaryFile(temporaryEncryptedPath);
        }
    }

    private void PruneMultipartCiphertext()
    {
        var folder = Path.Combine(_paths.Root, "s3-upload-cache");
        if (!Directory.Exists(folder)) return;
        var cutoff = DateTime.UtcNow.AddDays(-7);
        try
        {
            foreach (var path in Directory.EnumerateFiles(folder, "*.bin"))
                if (File.GetLastWriteTimeUtc(path) < cutoff) TryDeleteTemporaryFile(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static bool RequiresMultipartCiphertext(long length)
    {
        var payload = PaddedBlobPayloadLength(length);
        var chunks = (payload + BlobEncryptionChunkBytes - 1) / BlobEncryptionChunkBytes;
        var framing = PaddedEncryptionMagic.Length + EncryptionSaltBytes + 2 * sizeof(int)
            + chunks * (sizeof(int) + EncryptionNonceBytes + EncryptionTagBytes);
        return payload + framing >= S3SyncObjectStore.MultipartThresholdBytes;
    }

    // Keep only complete, verified ciphertext outside the portable library. The
    // S3 multipart state compares its digest and can reuse previously sent parts.
    internal async Task<string> StageMultipartCiphertextAsync(Stream input, S3SyncSettings settings,
        string key, string sourceHash, CancellationToken token) =>
        (await StageVerifiedMultipartCiphertextAsync(input, settings, key, sourceHash, token)).Path;

    private async Task<(string Path, string Sha256)> StageVerifiedMultipartCiphertextAsync(Stream input,
        S3SyncSettings settings, string key, string sourceHash, CancellationToken token)
    {
        var folder = Path.Combine(_paths.Root, "s3-upload-cache");
        Directory.CreateDirectory(folder);
        var stem = SnapshotCacheStem(BuildStorageIdentity(settings), key + "\n" + sourceHash);
        foreach (var path in Directory.EnumerateFiles(folder, stem + "-*.bin"))
        {
            token.ThrowIfCancellationRequested();
            await using (var saved = File.OpenRead(path))
            {
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(saved, token));
                if (Path.GetFileName(path) == $"{stem}-{hash}.bin") return (path, hash);
            }
            TryDeleteTemporaryFile(path);
        }
        var temp = Path.Combine(folder, $"{Guid.NewGuid():N}.tmp.bin");
        try
        {
            using var checkedInput = new OfficialCloudBookInput(input);
            await EncryptStreamToPathAsync(checkedInput, temp, settings.EncryptionKey, token);
            if (!checkedInput.FinishHash().Equals(sourceHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(UiText.Get("本地文件内容与 SHA-256 校验值不匹配，已跳过上传。"));
            string hash;
            await using (var saved = File.OpenRead(temp))
                hash = Convert.ToHexString(await SHA256.HashDataAsync(saved, token));
            var destination = Path.Combine(folder, $"{stem}-{hash}.bin");
            File.Move(temp, destination);
            return (destination, hash);
        }
        finally { TryDeleteTemporaryFile(temp); }
    }

    private async Task<ConcurrentDictionary<string, byte>?> TryListBlobKeysAsync(
        ISyncObjectStore client,
        S3SyncSettings settings,
        CancellationToken cancellationToken)
    {
        // An eventual store may list a complete local file whose cloud upload
        // is still pending. ExistsAsync must confirm publication before a new
        // snapshot can reference it; a listing is not a safe deduplication gate.
        if (!ProviderCapabilities(settings).ReliableListing) return null;
        var keys = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var prefix in BlobPrefixes(settings))
                foreach (var key in await client.ListKeysAsync(prefix, cancellationToken)) keys.TryAdd(key, 0);
            return keys;
        }
        catch (SyncListingUnavailableException)
        {
            return null;
        }
    }

    private async Task UploadSnapshotAsync(
        ISyncObjectStore client,
        S3SyncSettings settings,
        S3SyncSnapshot snapshot,
        CancellationToken cancellationToken, bool allowReclamation = true, S3SyncState? publicationState = null)
    {
        var key = SnapshotKey(settings, snapshot.DeviceId);
        CloudDeltaHead? head = null;
        if (settings.Provider == SyncProvider.OfficialCloud)
        {
            var delta = RequireCloudDeltaStore(client);
            if (client is not ISyncSnapshotReferencesStore { SupportsSnapshotReferences: true })
                throw new InvalidDataException("Cloud delta publication requires atomic references.");
            head = await StageDeltaHeadAsync(client, settings, snapshot, publicationState, cancellationToken);
            delta.SetDeltaCommit(key, head.Segments[^1].Id);
            snapshot.PublishedDeltaHead = head;
        }
        else if (snapshot.PublishedDeltaHead is not null || publicationState?.DeltaCursor is not null)
            throw new InvalidDataException("Cloud delta downgrade refused.");
        if (client is IOfficialCloudDeltaStore hints && publicationState is not null)
            hints.SuggestSnapshotReferences(publicationState.KnownUploadedBlobKeys
                .Concat((head?.Segments ?? []).Select(segment => segment.Key)));
        var registry = client as ISyncSnapshotReferencesStore;
        var compatible = allowReclamation && !HasForwardCompatibleData(snapshot);
        string[] references = [], hashes = [];
        string[][] groups = [];
        if (registry is not null)
        {
            references = CollectReferencedBlobKeys(settings, [snapshot]).Order(StringComparer.Ordinal).ToArray();
            hashes = snapshot.Files.Concat((snapshot.TrashItems ?? []).SelectMany(item => item.Files ?? []))
                .Concat((snapshot.TrashItems ?? []).Select(item => item.File).OfType<S3SyncBookFile>())
                .Where(file => IsSha256(file.Sha256)).Select(file => file.Sha256).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            groups = hashes.Select(hash => BlobKeys(settings, hash).ToArray())
                .Concat((head?.Segments ?? []).Select(segment => new[] { segment.Key })).ToArray();
            await registry.SetSnapshotReferencesAsync(key, references, groups, compatible, cancellationToken);
        }
        var compressed = await CompressSnapshotAsync(head is null ? snapshot : DeltaEnvelope(head), cancellationToken);
        var payload = settings.EncryptionKey.Length == 0
            ? compressed
            : ProtectPayloadForSync(compressed, settings.EncryptionKey);
        EnsureSnapshotSize(payload.Length);
        using var stream = new MemoryStream(payload, writable: false);
        try
        {
            await client.PutAsync(key, stream, "application/octet-stream", cancellationToken);
        }
        catch (SyncConflictException error) when (settings.Provider == SyncProvider.ICloud && registry is not null
            && error.InnerException is SyncObjectNotFoundException)
        {
            // Only a missing required group warrants legacy discovery. Never
            // guess a hash path, download on-demand bodies, or relax the CAS.
            var foundLegacy = false;
            for (var i = 0; i < hashes.Length; i++)
                if (await FindLegacyBlobKeyAsync(client, settings, hashes[i], cancellationToken) is { } listed)
                {
                    groups[i] = [.. groups[i], listed];
                    foundLegacy = true;
                }
            if (!foundLegacy) throw;
            await registry.SetSnapshotReferencesAsync(key, references, groups, compatible, cancellationToken);
            stream.Position = 0;
            await client.PutAsync(key, stream, "application/octet-stream", cancellationToken);
        }
    }
}
