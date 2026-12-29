using System.Text.Json;
using Libzora.Core;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    // Never use SyncAsync for export: it can upload, prune or merge into the user's library.
    public async Task<AppBackupExportResult> ExportBetaCloudAsync(AccountChangeScope scope, string destination,
        CancellationToken token = default, IProgress<AppBackupProgress>? progress = null)
    {
        if (!AccountServerEndpoints.IsFullBetaBuild || _accounts is not { OfficialCloudUsesSandbox: true })
            throw new InvalidOperationException("Cloud export unavailable.");
        return await ExportReadOnlyCloudAsync(scope, destination, token, progress);
    }

    public async Task<AppBackupExportResult> ExportReadOnlyCloudAsync(AccountChangeScope scope, string destination,
        CancellationToken token = default, IProgress<AppBackupProgress>? progress = null)
    {
        if (_accounts is not { OfficialCloudProductConfigured: true } accounts
            || !(accounts.OfficialCloudUsesSandbox ? AccountServerEndpoints.IsFullBetaBuild : AccountServerEndpoints.IsProductionBuild)
            || _dataRegion != AccountRegion.International || scope.Region != _dataRegion)
            throw new InvalidOperationException("Cloud export unavailable.");
        progress?.Report(new AppBackupProgress(0, UiText.Get("正在准备官方云备份…"), IsIndeterminate: true));
        await _syncGate.WaitAsync(token);
        try
        {
            var stored = (await _settingsStore.LoadAsync(token, initializeIfMissing: false)).Settings;
            if (string.IsNullOrWhiteSpace(stored.EncryptionKey)) throw new SyncEncryptionKeyRequiredException();
            if (stored.AccountUserId != Guid.Empty && (stored.AccountUserId != scope.AccountId
                || stored.AccountServerUrl != scope.ServerUrl || stored.AccountRegion != scope.Region))
                throw new SyncAuthExpiredException("Cloud export account mismatch.");
            var settings = NormalizeTransferSettings(new()
            {
                Provider = SyncProvider.OfficialCloud, ProviderChosenByUser = true, Enabled = false,
                AccountRegion = scope.Region, AccountUserId = scope.AccountId, AccountServerUrl = scope.ServerUrl,
                EncryptionKey = stored.EncryptionKey, DownloadBookFilesOnSync = true,
                OfficialCloudGeneration = stored.OfficialCloudGeneration
            });
            var window = await accounts.ReadCloudExportWindowAsync(scope, token);
            var lease = window.RetentionOnly
                ? await accounts.BeginRetainedCloudExportAsync(scope, window, token, settings.OfficialCloudGeneration)
                : null;
            var scratch = Directory.CreateTempSubdirectory("libzora-cloud-export-");
            // Keep the user's existing destination intact until a valid encrypted archive
            // exists and the same account/read window is reconfirmed.
            var preparedArchive = destination + $".{Guid.NewGuid():N}.prepared";
            try
            {
                var paths = AccountRegionPaths.ForRegion(new(scratch.FullName), scope.Region);
                var protector = new NoStoredSecrets();
                using var store = CreateReadOnlyCloudStore(settings, scope, lease);
                var engine = new S3SyncService(paths, protector, _providers);
                var hadDownloadBytes = await engine.ReadBackupSnapshotsAsync(store, settings, token, progress);
                if (await accounts.ReadCloudExportWindowAsync(scope, token) != window)
                    throw new SyncAuthExpiredException("Cloud export window changed.");
                var downloadWeight = hadDownloadBytes ? 0.75 : 0.0;
                IProgress<AppBackupProgress>? packageProgress = progress is null
                    ? null
                    : new DirectProgress<AppBackupProgress>(update =>
                    {
                        var localized = UiText.Localize(update.Message);
                        if (downloadWeight > 0 && update.IsIndeterminate)
                        {
                            progress.Report(new AppBackupProgress(downloadWeight, localized));
                            return;
                        }
                        var fraction = downloadWeight + (0.99 - downloadWeight) * Math.Clamp(update.Fraction, 0, 1);
                        progress.Report(new AppBackupProgress(
                            fraction, localized, update.CompletedBytes, update.TotalBytes, update.IsIndeterminate));
                    });
                var result = await new AppBackupService(paths, protector)
                    .ExportEncryptedAsync(preparedArchive, settings.EncryptionKey, token, packageProgress);
                if (await accounts.ReadCloudExportWindowAsync(scope, token) != window ||
                    lease is { } grant && grant.AccessUntil <= accounts.Clock.GetUtcNow())
                    throw new SyncAuthExpiredException("Cloud export window changed.");
                token.ThrowIfCancellationRequested();
                File.Move(preparedArchive, destination, overwrite: true);
                progress?.Report(new AppBackupProgress(1, UiText.Get("备份已完成。"), result.ArchiveSize, result.ArchiveSize));
                return result;
            }
            finally
            {
                try { File.Delete(preparedArchive); }
                finally { scratch.Delete(recursive: true); }
            }
        }
        finally { _syncGate.Release(); }
    }

    private ISyncObjectStore CreateReadOnlyCloudStore(S3SyncSettings settings, AccountChangeScope scope,
        RetainedCloudExportLease? lease = null)
    {
        if (_accounts is null || _providers.Get(settings) is not OfficialCloudProviderFactory provider)
            throw new InvalidOperationException("Cloud export unavailable.");
        return new RegionalSyncObjectStore(new GuardedSyncObjectStore(provider.MakeStore(settings, scope, lease),
            provider.Descriptor.Capabilities, retryThrottle: false), _accounts, scope.Region);
    }

    internal async Task<bool> ReadBackupSnapshotsAsync(
        ISyncObjectStore store,
        S3SyncSettings settings,
        CancellationToken token,
        IProgress<AppBackupProgress>? progress = null, S3SyncSnapshot? selected = null,
        Action<IReadOnlyList<S3SyncSnapshot>>? restorePreferences = null)
    {
        progress?.Report(new AppBackupProgress(0, UiText.Get("正在准备官方云备份…"), IsIndeterminate: true));
        var snapshots = await ListSnapshotObjectsAsync(store, settings, token);
        if (snapshots.Count == 0) throw new InvalidOperationException(UiText.Get("云端没有可导出的同步快照。"));
        var id = Guid.NewGuid().ToString("N");
        _paths.EnsureDirectories();
        await new SqliteBookLibraryService(_paths, new BookMetadataService()).InitializeAsync(token);
        await new ReaderDataService(_paths).InitializeAsync(token);
        await InitializeDeletionTrackingAsync(token, id);
        try
        {
            _encryptionSession = CreateEncryptionSession(settings.EncryptionKey);
            var local = await CaptureSnapshotAsync(id, [], token);
            var state = await LoadStateAsync(id, BuildStorageIdentity(settings), token);
            StampLocalSettings(local.Settings!, null, id, state.PendingAppVersions);
            List<S3SyncSnapshot> remotes = selected is not null ? [selected]
                : await DownloadRemoteSnapshotsAsync(store, settings, snapshots, BuildStorageIdentity(settings),
                    id, false, null, token);
            await ObserveRemoteVersionsAsync(remotes, id, null, token);
            InitializeBlobNamingSession(settings, state, remotes, createIfMissing: false);

            var estimatedDownloadBytes = progress is null
                ? 0L
                : await EstimateBackupDownloadBytesAsync(store, settings, remotes, token);
            var downloadStore = store;
            var downloadedBytes = 0L;
            var lastReportedBytes = -1L;
            var progressGate = new object();
            void ReportDownload(long delta, bool force = false)
            {
                if (progress is null || estimatedDownloadBytes <= 0) return;
                long current;
                lock (progressGate)
                {
                    if (delta > 0) downloadedBytes += delta;
                    if (!force && lastReportedBytes >= 0 && downloadedBytes - lastReportedBytes < 128 * 1024)
                        return;
                    lastReportedBytes = downloadedBytes;
                    current = downloadedBytes;
                }
                var total = Math.Max(estimatedDownloadBytes, current);
                var fraction = 0.75 * Math.Min(1.0, (double)current / total);
                progress.Report(new AppBackupProgress(fraction, UiText.Get("正在下载云端书籍…"), current, total));
            }

            if (progress is not null)
            {
                if (estimatedDownloadBytes > 0)
                {
                    ReportDownload(0, force: true);
                    downloadStore = new ProgressSyncObjectStore(store, bytes => ReportDownload(bytes));
                }
                else
                {
                    progress.Report(new AppBackupProgress(0, UiText.Get("正在读取云端数据…"), IsIndeterminate: true));
                }
            }

            var merged = await ApplyRemoteSnapshotsAsync(downloadStore, settings, local, null, remotes, null, token);
            if (merged.IsPartial)
                throw new InvalidDataException(UiText.Get("云端文件不完整，未生成备份。"));
            var resolvedTrashHashes = await HydrateTrashForExportAsync(downloadStore, settings, token);
            if (merged.RemoteOnlyFileHashes.Any(hash => !resolvedTrashHashes.Contains(hash)))
                throw new InvalidDataException(UiText.Get("云端文件不完整，未生成备份。"));
            if (progress is not null && estimatedDownloadBytes > 0)
            {
                long current;
                lock (progressGate) { current = downloadedBytes; }
                var completed = current > 0 ? current : estimatedDownloadBytes;
                progress.Report(new AppBackupProgress(0.75, UiText.Get("正在下载云端书籍…"), completed, completed));
            }
            if (restorePreferences is not null) restorePreferences(remotes);
            else await ApplyRemoteSettingsAsync(local.Settings!, remotes, state, token);
            return estimatedDownloadBytes > 0;
        }
        finally { ResetEncryptionSession(); }
    }

    private async Task<long> EstimateBackupDownloadBytesAsync(
        ISyncObjectStore store,
        S3SyncSettings settings,
        IReadOnlyList<S3SyncSnapshot> remotes,
        CancellationToken token)
    {
        var remoteObjectSizes = new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            var listed = await store.ListObjectsAsync($"{settings.Prefix}/objects/", token);
            foreach (var item in listed)
                if (item.SizeBytes is > 0)
                    remoteObjectSizes[item.Key] = item.SizeBytes.Value;
        }
        catch (SyncListingUnavailableException)
        {
        }

        var tombstones = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        foreach (var tombstone in remotes.SelectMany(snapshot => snapshot.Tombstones))
        {
            if (string.IsNullOrWhiteSpace(tombstone.EntityType) || string.IsNullOrWhiteSpace(tombstone.Key)) continue;
            var key = VersionKey(tombstone.EntityType, NormalizeTombstoneKey(tombstone.EntityType, tombstone.Key));
            if (!tombstones.TryGetValue(key, out var existing) || tombstone.DeletedAt > existing)
                tombstones[key] = tombstone.DeletedAt;
        }

        var fallbackSizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        void RegisterHash(string? hash, long fallbackSize = 0)
        {
            if (!IsSha256(hash)) return;
            var normalized = hash!.ToLowerInvariant();
            if (!fallbackSizes.TryGetValue(normalized, out var existing) || fallbackSize > existing)
                fallbackSizes[normalized] = Math.Max(0, fallbackSize);
        }

        foreach (var snapshot in remotes)
        {
            foreach (var file in snapshot.Files)
            {
                if (tombstones.TryGetValue(VersionKey("file", NormalizeTombstoneKey("file", file.Id.ToString("N"))), out var deletedFile) && file.ModifiedAt <= deletedFile)
                    continue;
                if (tombstones.TryGetValue(VersionKey("book", NormalizeTombstoneKey("book", file.BookId.ToString("N"))), out var deletedBook) && file.ModifiedAt <= deletedBook)
                    continue;
                RegisterHash(file.Sha256, file.Size);
            }
            foreach (var book in snapshot.Books)
            {
                if (tombstones.TryGetValue(VersionKey("book", NormalizeTombstoneKey("book", book.Id.ToString("N"))), out var deletedBook) && book.UpdatedAt <= deletedBook)
                    continue;
                RegisterHash(book.CoverHash);
            }
            foreach (var book in snapshot.ReadingMaterialBooks)
                RegisterHash(book.CoverHash);
            foreach (var trash in snapshot.TrashItems ?? [])
            {
                if (tombstones.TryGetValue(VersionKey("trash", NormalizeTombstoneKey("trash", trash.Id.ToString("N"))), out var deletedTrash) && trash.DeletedAt <= deletedTrash)
                    continue;
                RegisterHash(trash.CoverHash);
                if (trash.File is not null)
                    RegisterHash(trash.File.Sha256, trash.File.Size);
                if (trash.Files is not null)
                    foreach (var file in trash.Files)
                        RegisterHash(file.Sha256, file.Size);
            }
        }

        var total = 0L;
        foreach (var (hash, fallback) in fallbackSizes)
        {
            var resolved = 0L;
            foreach (var key in BlobKeys(settings, hash))
            {
                if (remoteObjectSizes.TryGetValue(key, out var bytes) && bytes > 0)
                {
                    resolved = bytes;
                    break;
                }
            }
            total += resolved > 0 ? resolved : fallback;
        }
        return total;
    }

    private async Task<HashSet<string>> HydrateTrashForExportAsync(
        ISyncObjectStore store,
        S3SyncSettings settings,
        CancellationToken token)
    {
        var resolvedTrashHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pendingRows = new List<(string Id, LibraryTrashItemKind Kind, string? BookJson, string? FileJson,
            string? OriginalCoverPath, string? CoverSha256)>();
        var unresolvedLiveHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await using (var connection = await OpenDatabaseConnectionAsync(token))
        {
            if (!await TableExistsAsync(connection, null, "LibraryTrash", token))
                return resolvedTrashHashes;

            using (var liveCheck = CreateCommand(connection, null, "SELECT RelativePath, Sha256 FROM BookFiles;"))
            await using (var liveReader = await liveCheck.ExecuteReaderAsync(token))
            {
                while (await liveReader.ReadAsync(token))
                {
                    var relativePath = NullableString(liveReader, 0);
                    var hash = NullableString(liveReader, 1);
                    if (!IsSha256(hash)) continue;
                    var absolutePath = string.IsNullOrWhiteSpace(relativePath) ? null : ResolveDataPath(relativePath);
                    if (absolutePath is null || !File.Exists(absolutePath))
                        unresolvedLiveHashes.Add(hash!);
                }
            }

            using var read = CreateCommand(connection, null, """
                SELECT Id, Kind, BookJson, FileJson, OriginalCoverPath, CoverSha256
                FROM LibraryTrash
                WHERE TrashPath = '';
                """);
            await using var reader = await read.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                if (!Enum.IsDefined(typeof(LibraryTrashItemKind), reader.GetInt32(1))) continue;
                pendingRows.Add((
                    reader.GetString(0),
                    (LibraryTrashItemKind)reader.GetInt32(1),
                    NullableString(reader, 2),
                    NullableString(reader, 3),
                    NullableString(reader, 4),
                    NullableString(reader, 5)));
            }
        }

        if (pendingRows.Count == 0) return resolvedTrashHashes;

        var trashRoot = Path.GetFullPath(_paths.Trash);
        if (!trashRoot.EndsWith(Path.DirectorySeparatorChar))
            trashRoot += Path.DirectorySeparatorChar;

        string? SafeTrashTarget(params string[] segments)
        {
            var combined = Path.GetFullPath(Path.Combine(segments));
            return combined.StartsWith(trashRoot, Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                ? combined : null;
        }

        var updates = new List<(string Id, string TrashPath, string? TrashCoverPath)>();
        foreach (var row in pendingRows)
        {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParse(row.Id, out var trashId) || trashId == Guid.Empty) continue;

            if (row.Kind == LibraryTrashItemKind.Book)
            {
                var book = string.IsNullOrWhiteSpace(row.BookJson)
                    ? null
                    : JsonSerializer.Deserialize<Book>(row.BookJson, SyncTrashJsonOptions);
                if (book is null) continue;

                var trashDirectory = Path.Combine(_paths.Trash, "books", trashId.ToString("N"));
                var anyFileDownloaded = false;
                foreach (var file in book.Files)
                {
                    if (!IsSha256(file.Sha256)) continue;
                    var fileName = Path.GetFileName((file.RelativePath ?? string.Empty).Replace('\\', '/'));
                    if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or "..") continue;
                    var targetPath = SafeTrashTarget(trashDirectory, fileName);
                    if (targetPath is null) continue;

                    await HydrateTrashBlobAsync(store, settings, file.Sha256, targetPath, token,
                        downloaded => anyFileDownloaded |= downloaded);
                    if (!unresolvedLiveHashes.Contains(file.Sha256))
                        resolvedTrashHashes.Add(file.Sha256);
                }

                string? trashCoverPath = null;
                if (IsSha256(row.CoverSha256) && !string.IsNullOrWhiteSpace(row.OriginalCoverPath))
                {
                    var coverTarget = SafeTrashTarget(_paths.Trash, "covers", trashId.ToString("N"),
                        "cover" + NormalizeCoverExtension(row.OriginalCoverPath));
                    if (coverTarget is not null)
                    {
                        await HydrateTrashBlobAsync(store, settings, row.CoverSha256!, coverTarget, token,
                            downloaded =>
                            {
                                if (downloaded)
                                    trashCoverPath = Path.GetRelativePath(_paths.Data, coverTarget);
                            });
                    }
                }

                if (anyFileDownloaded || trashCoverPath is not null)
                {
                    updates.Add((row.Id,
                        anyFileDownloaded ? Path.GetRelativePath(_paths.Data, trashDirectory) : string.Empty,
                        trashCoverPath));
                }
            }
            else if (row.Kind == LibraryTrashItemKind.File)
            {
                var file = string.IsNullOrWhiteSpace(row.FileJson)
                    ? null
                    : JsonSerializer.Deserialize<BookFile>(row.FileJson, SyncTrashJsonOptions);
                if (file is null || !IsSha256(file.Sha256)) continue;

                var fileName = Path.GetFileName((file.RelativePath ?? string.Empty).Replace('\\', '/'));
                if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or "..") continue;
                var targetPath = SafeTrashTarget(_paths.Trash, "files", trashId.ToString("N"), fileName);
                if (targetPath is null) continue;

                var downloaded = false;
                await HydrateTrashBlobAsync(store, settings, file.Sha256, targetPath, token,
                    ok => downloaded |= ok);
                if (!unresolvedLiveHashes.Contains(file.Sha256))
                    resolvedTrashHashes.Add(file.Sha256);
                if (downloaded)
                    updates.Add((row.Id, Path.GetRelativePath(_paths.Data, targetPath), null));
            }
        }

        if (updates.Count > 0)
        {
            await using var connection = await OpenDatabaseConnectionAsync(token);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(token);
            try
            {
                foreach (var update in updates)
                {
                    using var command = CreateCommand(connection, transaction, """
                        UPDATE LibraryTrash
                        SET TrashPath = $trashPath,
                            TrashCoverPath = COALESCE($trashCoverPath, TrashCoverPath)
                        WHERE Id = $id;
                        """);
                    AddParameter(command, "$id", update.Id);
                    AddParameter(command, "$trashPath", update.TrashPath);
                    AddParameter(command, "$trashCoverPath", (object?)update.TrashCoverPath ?? DBNull.Value);
                    await command.ExecuteNonQueryAsync(token);
                }
                await transaction.CommitAsync(token);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }
        }

        return resolvedTrashHashes;
    }

    private async Task HydrateTrashBlobAsync(
        ISyncObjectStore store,
        S3SyncSettings settings,
        string hash,
        string targetPath,
        CancellationToken token,
        Action<bool> onDownloaded)
    {
        StagedSyncBlob? staged = null;
        try
        {
            staged = await DownloadBlobToStagingAsync(store, settings, hash, targetPath, token);
            PublishStagedSyncBlob(staged.Path, targetPath, overwrite: true);
            onDownloaded(true);
        }
        catch (SyncObjectNotFoundException)
        {
            // A trash entry whose blob never reached the cloud should not block exporting live books.
            onDownloaded(false);
        }
        catch
        {
            if (staged is not null) TryDeleteSyncPartialFile(staged.Path);
            throw;
        }
    }

    private sealed class DirectProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class ProgressSyncObjectStore(ISyncObjectStore inner, Action<long> onBytesRead) : ISyncObjectStore
    {
        public Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken cancellationToken) =>
            inner.ListKeysAsync(prefix, cancellationToken);

        public Task<IReadOnlyList<SyncObjectMetadata>> ListObjectsAsync(string prefix, CancellationToken cancellationToken) =>
            inner.ListObjectsAsync(prefix, cancellationToken);

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken) =>
            inner.ExistsAsync(key, cancellationToken);

        public async Task<SyncObjectRead> OpenReadAsync(string key, CancellationToken cancellationToken, long rangeStart = 0)
        {
            var response = await inner.OpenReadAsync(key, cancellationToken, rangeStart);
            return new SyncObjectRead(
                new ProgressReadStream(response.ResponseStream, onBytesRead),
                response.ContentLength,
                response,
                response.IsPartialResponse,
                response.TotalLength);
        }

        public Task PutAsync(string key, Stream input, string contentType, CancellationToken cancellationToken, string? knownSha256 = null) =>
            inner.PutAsync(key, input, contentType, cancellationToken, knownSha256);

        public Task DeleteAsync(string key, CancellationToken cancellationToken) =>
            inner.DeleteAsync(key, cancellationToken);

        public Task TestWriteAsync(string prefix, CancellationToken cancellationToken) =>
            inner.TestWriteAsync(prefix, cancellationToken);

        public void Dispose() { }
    }

    private sealed class ProgressReadStream(Stream inner, Action<long> onBytesRead) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            if (read > 0) onBytesRead(read);
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer);
            if (read > 0) onBytesRead(read);
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            if (read > 0) onBytesRead(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read > 0) onBytesRead(read);
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class NoStoredSecrets : ISecretProtector
    {
        public byte[] Protect(byte[] value) => throw new InvalidOperationException("No secrets in a temporary library.");
        public byte[] Unprotect(byte[] value) => throw new InvalidOperationException("No secrets in a temporary library.");
    }
}
