using System.Text.Json;
using Libzora.Core;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    // Never use SyncAsync for export: it can upload, prune or merge into the user's library.
    public async Task<AppBackupExportResult> ExportBetaCloudAsync(AccountChangeScope scope, string destination,
        CancellationToken token = default, bool startNewRetainedExport = false)
    {
        if (!AccountServerEndpoints.IsFullBetaBuild || _accounts is not { OfficialCloudUsesSandbox: true })
            throw new InvalidOperationException("Cloud export unavailable.");
        return await ExportReadOnlyCloudAsync(scope, destination, token, startNewRetainedExport);
    }

    public async Task<AppBackupExportResult> ExportReadOnlyCloudAsync(AccountChangeScope scope, string destination,
        CancellationToken token = default, bool startNewRetainedExport = false)
    {
        if (_accounts is not { OfficialCloudProductConfigured: true } accounts
            || !(accounts.OfficialCloudUsesSandbox ? AccountServerEndpoints.IsFullBetaBuild : AccountServerEndpoints.IsProductionBuild)
            || _dataRegion != AccountRegion.International || scope.Region != _dataRegion)
            throw new InvalidOperationException("Cloud export unavailable.");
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
                EncryptionKey = stored.EncryptionKey, DownloadBookFilesOnSync = true
            });
            var window = await accounts.ReadCloudExportWindowAsync(scope, token);
            if (startNewRetainedExport && !window.RetentionOnly)
                throw new InvalidOperationException(UiText.Get("导出保留期已变化，请刷新后重试。"));
            var lease = window.RetentionOnly
                ? await accounts.BeginRetainedCloudExportAsync(scope, window, startNewRetainedExport, token)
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
                await engine.ReadBackupSnapshotsAsync(store, settings, token);
                if (await accounts.ReadCloudExportWindowAsync(scope, token) != window)
                    throw new SyncAuthExpiredException("Cloud export window changed.");
                var result = await new AppBackupService(paths, protector)
                    .ExportEncryptedAsync(preparedArchive, settings.EncryptionKey, token);
                if (await accounts.ReadCloudExportWindowAsync(scope, token) != window ||
                    lease is { } grant && grant.AccessUntil <= accounts.Clock.GetUtcNow())
                    throw new SyncAuthExpiredException("Cloud export window changed.");
                token.ThrowIfCancellationRequested();
                File.Move(preparedArchive, destination, overwrite: true);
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

    internal async Task ReadBackupSnapshotsAsync(ISyncObjectStore store, S3SyncSettings settings, CancellationToken token)
    {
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
            var remotes = await DownloadRemoteSnapshotsAsync(store, settings, snapshots, BuildStorageIdentity(settings),
                id, false, null, token);
            await ObserveRemoteVersionsAsync(remotes, id, null, token);
            InitializeBlobNamingSession(settings, state, remotes, createIfMissing: false);
            var merged = await ApplyRemoteSnapshotsAsync(store, settings, local, null, remotes, null, token);
            if (merged.IsPartial)
                throw new InvalidDataException(UiText.Get("云端文件不完整，未生成备份。"));
            var resolvedTrashHashes = await HydrateTrashForExportAsync(store, settings, token);
            if (merged.RemoteOnlyFileHashes.Any(hash => !resolvedTrashHashes.Contains(hash)))
                throw new InvalidDataException(UiText.Get("云端文件不完整，未生成备份。"));
            await ApplyRemoteSettingsAsync(local.Settings!, remotes, state, token);
        }
        finally { ResetEncryptionSession(); }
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

    private sealed class NoStoredSecrets : ISecretProtector
    {
        public byte[] Protect(byte[] value) => throw new InvalidOperationException("No secrets in a temporary library.");
        public byte[] Unprotect(byte[] value) => throw new InvalidOperationException("No secrets in a temporary library.");
    }
}
