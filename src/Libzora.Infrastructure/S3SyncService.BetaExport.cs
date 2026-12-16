using Libzora.Core;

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

    private async Task ReadBackupSnapshotsAsync(ISyncObjectStore store, S3SyncSettings settings, CancellationToken token)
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
            if (merged.IsPartial || merged.RemoteOnlyFileHashes.Count != 0)
                throw new InvalidDataException(UiText.Get("云端文件不完整，未生成备份。"));
            await ApplyRemoteSettingsAsync(local.Settings!, remotes, state, token);
        }
        finally { ResetEncryptionSession(); }
    }

    private sealed class NoStoredSecrets : ISecretProtector
    {
        public byte[] Protect(byte[] value) => throw new InvalidOperationException("No secrets in a temporary library.");
        public byte[] Unprotect(byte[] value) => throw new InvalidOperationException("No secrets in a temporary library.");
    }
}
