using System.Text.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed record CloudVersion(Guid Id, DateTimeOffset CreatedAt, string Kind, long Bytes);
public sealed record CloudVersions(long Cursor, long Epoch, long ExclusiveBytes, bool NeedsLocalRestore, CloudVersion[] Items);
public sealed record CloudVersionBook(Guid Id, string Title, bool Missing);
public sealed record CloudVersionPreview(Guid Id, long Cursor, long Epoch, int Added, int Removed, int Changed,
    int Annotations, int Bookmarks, CloudVersionBook[] Books);
public enum CloudRestoreMode { Merge, Replace, Selected, AdoptLatest }

public sealed partial class S3SyncService
{
    private sealed record RestoredPreference(PreferenceGroup Group, S3SyncAppSettings App, S3AppSettingStamp Stamp);
    private sealed record RestoredAppVersions(string DeviceId, string StorageIdentity, Dictionary<string, S3AppSettingStamp> Versions);
    private sealed record PreparedRestore(string Archive, string Digest, string SettingsDigest,
        LocalSyncPreflight Revision, List<LocalFileTarget> Targets, List<S3SyncLocalFileProof> Files,
        S3SyncStoredSettings Target, AccountChangeScope? Scope, List<RestoredPreference> Preferences);
    private PreparedRestore? _preparedRestore;

    public async Task<AppBackupImportResult> ImportPreparedCloudRestoreAsync(AppBackupService backups,
        string archive, CancellationToken token = default, IProgress<AppBackupProgress>? progress = null)
    {
        if (!await _syncGate.WaitAsync(0, token)) throw HistoryChanged();
        try
        {
            var pending = _preparedRestore;
            if (pending is null || pending.Archive != Path.GetFullPath(archive)) throw HistoryChanged();
            var restore = new AppBackupService.CloudRestoreImport(_paths.Data, async ct =>
            {
                // Import holds both the root writer lock and SettingsWriteLock.
                var current = await _appSettingsStore.LoadAsync(ct);
                if (await Hashing.Sha256Async(archive, ct) != pending.Digest
                    || await ReadLocalSyncPreflightAsync(ct) != pending.Revision
                    || ComputeSyncedSettingsDigest(ProjectAppSettings(current)) != pending.SettingsDigest)
                    throw LateRestoreEdit();
                var observed = await ObserveLocalFilesAsync(pending.Targets, pending.Files, ct);
                if (observed is null || !LocalFileProofsEqual(pending.Files, observed)) throw LateRestoreEdit();
                return RestorePreferences(pending, current);
            }, ct => AcquireRestoreOwnerAsync(pending.Target, pending.Scope, ct));
            var result = await backups.ImportValidatedAsync(archive, restore, token, progress);
            _preparedRestore = null;
            return result;
        }
        finally { _syncGate.Release(); }
    }

    private async Task<IDisposable?> AcquireRestoreOwnerAsync(S3SyncStoredSettings target, AccountChangeScope? scope,
        CancellationToken token)
    {
        var saved = await _settingsStore.LoadAsync(token, initializeIfMissing: false);
        if (saved.Suspended || !saved.Settings.Enabled || saved.DeviceId != target.DeviceId
            || !SameSavedProfile(saved.Settings, target.Settings)) throw HistoryChanged();
        if (_accounts is null) return null;
        if (scope is null || scope.Region != _dataRegion || scope.AccountId != target.Settings.AccountUserId
            || scope.Region != target.Settings.AccountRegion || scope.ServerUrl != target.Settings.AccountServerUrl)
            throw HistoryChanged();
        return await _accounts.AcquireCloudRestoreScopeAsync(scope, token);
    }

    // A historical replacement can intentionally restore an older value (including a
    // default). Compare versions only among the cloud heads, never against scratch
    // defaults or this device's pre-restore preference timestamps.
    private static List<RestoredPreference> SelectRestorePreferences(IReadOnlyList<S3SyncSnapshot> snapshots)
    {
        var result = new List<RestoredPreference>();
        foreach (var group in PreferenceGroups)
        {
            RestoredPreference? winner = null;
            foreach (var snapshot in snapshots)
            {
                if (snapshot.Settings is not { } settings || group.Digest(settings.App) is not { } digest) continue;
                var stamp = ReadStamp(settings, group.Name, digest, snapshot.DeviceId);
                if (winner is null || stamp.WinsOver(winner.Stamp)) winner = new(group, settings.App, stamp);
            }
            if (winner is not null) result.Add(winner);
        }
        return result;
    }

    private AppBackupService.RestoredPreferences RestorePreferences(PreparedRestore pending, AppSettings current)
    {
        if (pending.Preferences.Count == 0) return new(null, null, null);
        var merged = current;
        foreach (var preference in pending.Preferences) merged = preference.Group.Apply(merged, preference.App);
        merged = AppSettings.Normalize(merged);
        var versions = new RestoredAppVersions(pending.Target.DeviceId, BuildStorageIdentity(pending.Target.Settings),
            pending.Preferences.ToDictionary(p => p.Group.Name, p => p.Stamp, StringComparer.Ordinal));
        var ticks = versions.Versions.Values.Max(stamp => S3SyncVersion.PhysicalTicks(stamp.Version, default));
        return new(HaveSyncedAppSettingsChanged(current, merged) ? merged : null,
            ticks > DateTimeOffset.UnixEpoch.UtcTicks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null,
            JsonSerializer.Serialize(versions, JsonOptions));
    }

    private static InvalidOperationException LateRestoreEdit() => new(UiText.Get("本机已有新修改，未覆盖书库。请刷新历史快照。"));
    private static InvalidOperationException HistoryChanged() => new(UiText.Get("请先同步书库，再刷新历史快照。"));

    // The restore epoch travels with the authenticated library, not with a
    // replaceable sync baseline. A crashed import stays fenced on restart.
    private async Task<long> ReadLibraryEpochAsync(string scope, CancellationToken token)
    {
        await using var db = await OpenDatabaseConnectionAsync(token);
        if (!await TableExistsAsync(db, null, "OfficialRestoreEpoch", token)) return 0;
        using var cmd = CreateCommand(db, null, "SELECT Epoch FROM OfficialRestoreEpoch WHERE Scope=$scope");
        AddParameter(cmd, "$scope", scope);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token));
    }

    private async Task SetLibraryEpochAsync(string scope, long epoch, CancellationToken token)
    {
        await using var db = await OpenDatabaseConnectionAsync(token);
        using var cmd = CreateCommand(db, null, """
            CREATE TABLE IF NOT EXISTS OfficialRestoreEpoch(Scope TEXT PRIMARY KEY,Epoch INTEGER NOT NULL);
            INSERT INTO OfficialRestoreEpoch VALUES($scope,$epoch) ON CONFLICT(Scope) DO UPDATE SET Epoch=excluded.Epoch;
            """);
        AddParameter(cmd, "$scope", scope);
        AddParameter(cmd, "$epoch", epoch);
        await cmd.ExecuteNonQueryAsync(token);
    }

    private sealed record HistoryContext(S3SyncStoredSettings Target, ISyncObjectStore Store,
        IOfficialCloudDeltaStore Delta, S3SyncState State, CloudHistoryView View, bool NeedsLocalRestore, CancellationToken Token);

    private async Task<T> WithHistoryAsync<T>(S3SyncStoredSettings target, Func<HistoryContext, Task<T>> work, CancellationToken token)
    {
        var settings = NormalizeTransferSettings(target.Settings);
        if (target.Suspended || !settings.Enabled || settings.Provider != SyncProvider.OfficialCloud) throw HistoryChanged();
        ThrowIfInvalid(settings);
        using var session = await EnterTransferAsync(settings, token, prefetchSnapshotsExcludeDeviceId: target.DeviceId);
        token = session?.Token ?? token;
        try
        {
            ResetEncryptionSession();
            _encryptionSession = CreateEncryptionSession(settings.EncryptionKey);
            using var store = CreateStore(settings, session);
            if (store is not IOfficialCloudDeltaStore { DeltaProtocol: 7 } delta) throw HistoryChanged();
            var state = await LoadStateAsync(NormalizeDeviceId(target.DeviceId), BuildStorageIdentity(settings), token);
            var view = await delta.HistoryAsync(null, token);
            if (view.Cursor != delta.DeltaCursor || view.Epoch != delta.RestoreEpoch) throw HistoryChanged();
            var stale = await ReadLibraryEpochAsync(DeltaScope(settings), token) != view.Epoch;
            return await work(new(target with { Settings = settings }, store, delta, state, view, stale, token));
        }
        finally { ResetEncryptionSession(); _syncGate.Release(); }
    }

    public Task<CloudVersions> CloudVersionsAsync(S3SyncStoredSettings target, CancellationToken token = default) =>
        WithHistoryAsync(target, context => Task.FromResult(new CloudVersions(context.View.Cursor, context.View.Epoch,
            context.View.SharedBytes, context.NeedsLocalRestore, context.View.Items.Select(item =>
                new CloudVersion(item.Id, item.CreatedAt, item.Kind, item.Bytes)).ToArray())), token);

    public async Task PinCloudVersionAsync(S3SyncStoredSettings target, CancellationToken token = default,
        Func<S3SyncResult, Task>? onSyncApplied = null)
    {
        if (target.Suspended || target.Settings is not { Enabled: true, Provider: SyncProvider.OfficialCloud }) throw HistoryChanged();
        var result = await SyncAsync(target.DeviceId, target.Settings, cancellationToken: token);
        // Sync has committed local changes and released its gate. Notify the UI
        // before pinning can fail, including when only part of the sync completed.
        if (onSyncApplied is not null) await onSyncApplied(result);
        if (result.IsPartial) throw HistoryChanged();
        await WithHistoryAsync(target, async context =>
        {
            await RequireConvergedHistoryAsync(context);
            if (!Guid.TryParseExact(context.State.DeltaHeadETag?.Trim('"'), "N", out var id)) throw HistoryChanged();
            return await context.Delta.HistoryAsync(new(id, "pin", context.View.Cursor), context.Token);
        }, token);
    }

    public Task DeleteCloudVersionAsync(S3SyncStoredSettings target, Guid id, long cursor, CancellationToken token = default) =>
        WithHistoryAsync(target, context => context.View.Cursor == cursor && context.View.Items.Any(item => item.Id == id)
            ? context.Delta.HistoryAsync(new(id, "delete", cursor), context.Token) : throw HistoryChanged(), token);

    private async Task RequireConvergedHistoryAsync(HistoryContext context)
    {
        var state = context.State;
        if (context.NeedsLocalRestore || state.LastUploadedSnapshot is null || state.DeltaHead is null
            || state.DeferredProgressBookFileId is not null || state.LastRemoteSnapshotsFingerprint is null
            || state.PendingAppVersions is { Count: > 0 } || File.Exists(GetPendingBaselineResetPath())) throw HistoryChanged();
        var settings = context.Target.Settings;
        var objects = await ListSnapshotObjectsAsync(context.Store, settings, context.Token);
        var key = SnapshotKey(settings, state.DeviceId);
        var own = objects.SingleOrDefault(item => item.Key == key)?.ETag;
        if (own is null && await context.Store.ExistsAsync(key, context.Token)) own = context.Delta.SnapshotVersionTag(key);
        if (own is null || own != state.DeltaHeadETag
            || ComputeRemoteSnapshotsFingerprint(objects, settings, state.DeviceId) != state.LastRemoteSnapshotsFingerprint)
            throw HistoryChanged();
        await using (var db = await OpenDatabaseConnectionAsync(context.Token))
            await EnsureLocalMutationTrackingAsync(db, context.Token);
        var preflight = await ReadLocalSyncPreflightAsync(context.Token);
        if (preflight.PendingTerminalPurges != 0 || preflight.PendingLocalCleanup != 0
            || await VerifyLocalStateProofAsync(state, preflight, context.Token) != LocalProofCheck.Verified)
            throw HistoryChanged();
    }

    private async Task<S3SyncSnapshot> ReadVersionAsync(HistoryContext context, Guid id)
    {
        var item = context.View.Items.SingleOrDefault(row => row.Id == id) ?? throw HistoryChanged();
        var settings = context.Target.Settings;
        var deviceKey = SnapshotKey(settings, item.Device);
        if (item.Key != deviceKey && item.Key != $"{settings.Prefix}/history/{id:N}.bin") throw HistoryChanged();
        var bytes = await DownloadObjectBytesAsync(context.Store, item.Key, context.Token);
        if (context.Delta.SnapshotVersionTag(item.Key) != $"\"{id:N}\"") throw HistoryChanged();
        var envelope = await DecodeSnapshotAsync(bytes, settings.EncryptionKey, context.Token);
        var snapshot = await ResolveCloudHeadAsync(context.Store, settings, deviceKey, envelope, context.Token, historical: true);
        if (HasForwardCompatibleData(snapshot)) throw HistoryChanged();
        return snapshot;
    }

    public Task<CloudVersionPreview> PreviewCloudVersionAsync(S3SyncStoredSettings target, Guid id, CancellationToken token = default) =>
        WithHistoryAsync(target, async context =>
        {
            await RequireConvergedHistoryAsync(context);
            var old = await ReadVersionAsync(context, id);
            var current = context.State.LastUploadedSnapshot!.Books.ToDictionary(book => book.Id);
            return new CloudVersionPreview(id, context.View.Cursor, context.View.Epoch,
                old.Books.Count(book => !current.ContainsKey(book.Id)), current.Keys.Except(old.Books.Select(book => book.Id)).Count(),
                old.Books.Count(book => current.TryGetValue(book.Id, out var row) && !SnapshotRowContentEqual(row, book)),
                old.Annotations.Count, old.Bookmarks.Count,
                old.Books.Select(book => new CloudVersionBook(book.Id, book.Title, !current.ContainsKey(book.Id))).ToArray());
        }, token);

    // A merge adds missing content only. Never replace a current note, a more
    // recent reading position or a current preference with an older value.
    internal static S3SyncSnapshot MergeHistory(S3SyncSnapshot current, S3SyncSnapshot old, Guid? selected)
    {
        var result = CloneCloudDeltaSnapshot(current);
        var chosen = old.Books.Where(b => selected is null || b.Id == selected).Select(b => b.Id).ToHashSet();
        if (selected is not null && chosen.Count != 1) throw HistoryChanged();
        var existingFiles = result.Files.ToDictionary(f => f.Id);
        foreach (var file in old.Files.Where(f => chosen.Contains(f.BookId)))
            if (existingFiles.TryGetValue(file.Id, out var existing) && (existing.BookId != file.BookId
                || !string.Equals(existing.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))) throw HistoryChanged();
        result.Books = result.Books.UnionBy(old.Books.Where(b => chosen.Contains(b.Id)), b => b.Id).ToList();
        result.Files = result.Files.UnionBy(old.Files.Where(f => chosen.Contains(f.BookId)), f => f.Id).ToList();
        // Annotations outlive library membership, even on older snapshots without archived metadata.
        result.Annotations = result.Annotations.UnionBy(old.Annotations.Where(x => selected is null || x.BookId == selected), x => x.Id).ToList();
        var tabs = (result.PageTabs ?? []).UnionBy((old.PageTabs ?? []).Where(x => selected is null || x.BookId == selected), x => x.Id).ToList();
        result.PageTabs = tabs.Count == 0 ? null : tabs;
        if (selected is null)
        {
            var archived = result.Annotations.Select(x => x.BookId).ToHashSet();
            archived.ExceptWith(result.Books.Select(x => x.Id));
            result.ReadingMaterialBooks = result.ReadingMaterialBooks.UnionBy(
                old.ReadingMaterialBooks.Where(x => archived.Contains(x.Id)), x => x.Id).ToList();
        }
        result.Bookmarks = result.Bookmarks.UnionBy(old.Bookmarks.Where(x => chosen.Contains(x.BookId)), x => x.Id).ToList();
        result.BookReflections = result.BookReflections.UnionBy(old.BookReflections.Where(x => chosen.Contains(x.BookId)), x => x.BookId).ToList();
        if (current.ReadingDataReset == old.ReadingDataReset)
        {
            result.Progress = result.Progress.UnionBy(old.Progress.Where(x => chosen.Contains(x.BookId)), x => x.BookFileId).ToList();
            result.ReadingStats = result.ReadingStats.UnionBy(old.ReadingStats.Where(x => chosen.Contains(x.BookId)), x => x.BookFileId).ToList();
        }
        result.Layouts = result.Layouts.UnionBy(old.Layouts.Where(x => chosen.Contains(x.BookId)), x => x.BookFileId).ToList();
        var memberships = old.CollectionItems.Where(x => chosen.Contains(x.BookId)).ToList();
        var shelves = memberships.Select(x => x.CollectionId).ToHashSet();
        result.Collections = result.Collections.UnionBy(old.Collections.Where(x => shelves.Contains(x.Id)), x => x.Id).ToList();
        result.CollectionItems = result.CollectionItems.UnionBy(memberships, x => (x.BookId, x.CollectionId)).ToList();
        result.BlobNamingSalts = CollectBlobNamingSalts([current, old]);
        result.ReadingMaterialBooks.RemoveAll(x => chosen.Contains(x.Id));
        var live = GetSnapshotEntityVersions(result);
        result.Tombstones.RemoveAll(x => live.ContainsKey(VersionKey(x.EntityType, NormalizeTombstoneKey(x.EntityType, x.Key))));
        var files = result.Files.Select(f => f.Id).ToHashSet();
        result.TerminalPurges = result.TerminalPurges?.Where(x => !chosen.Contains(x.BookId)
            || x.BookFileId is { } file && !files.Contains(file)).ToArray();
        result.TrashItems = result.TrashItems?.Where(x => !chosen.Contains(x.BookId)
            || x.BookFileId is { } file && !files.Contains(file)).ToArray();
        return result;
    }

    private async Task PreserveOfflineLibraryAsync(HistoryContext context, S3SyncSnapshot localView)
    {
        var scratch = Directory.CreateTempSubdirectory("libzora-offline-protection-");
        try
        {
            var paths = AccountRegionPaths.ForRegion(new(scratch.FullName), context.Target.Settings.AccountRegion);
            paths.EnsureDirectories();
            // Include local-only imports before materializing cloud-only files.
            // No connection profiles or credentials leave the original root.
            using (await AppDataProcessLock.AcquireAsync(_paths, context.Token))
            {
                // Preserve the committed SQLite view verbatim, including its
                // previous epoch, device-only records and unsynced local IDs.
                await AppBackupService.CopyDatabaseAsync(_paths.Database, paths.Database, context.Token);
                foreach (var folder in new[] { "library", "covers", "trash", "reading-material-covers" })
                {
                    var source = Path.Combine(_paths.Data, folder);
                    if (!Directory.Exists(source)) continue;
                    CopyDirectory(source, Path.Combine(paths.Data, folder));
                }
            }
            var protector = new NoStoredSecrets();
            var engine = new S3SyncService(paths, protector, _providers);
            try
            {
                var settings = context.Target.Settings;
                engine.InitializeBlobNamingSession(settings, context.State, [localView], createIfMissing: false);
                foreach (var file in localView.Files)
                {
                    if (!localView.LocalFilePaths.TryGetValue(file.Id, out var relative)
                        || engine.ResolveDataPath(relative) is not { } path
                        || !path.StartsWith(paths.Library + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                        throw HistoryChanged();
                    // An existing but altered local file must fail backup validation,
                    // never be silently replaced by its previous cloud content.
                    if (!File.Exists(path))
                        await engine.EnsureLocalBlobAsync(context.Store, settings, file.Sha256, path, null, context.Token);
                }
                await engine.HydrateTrashForExportAsync(context.Store, settings, context.Token);
            }
            finally { engine.ResetEncryptionSession(); }
            Directory.CreateDirectory(_paths.Backups);
            await new AppBackupService(paths, protector).ExportEncryptedAsync(
                Path.Combine(_paths.Backups,$"before-cloud-restore-{Guid.NewGuid():N}.libzora"),
                context.Target.Settings.EncryptionKey, context.Token, libraryOnly: true);

            void CopyDirectory(string from, string to)
            {
                context.Token.ThrowIfCancellationRequested();
                if ((File.GetAttributes(from) & FileAttributes.ReparsePoint) != 0) throw HistoryChanged();
                Directory.CreateDirectory(to);
                foreach (var file in Directory.EnumerateFiles(from))
                {
                    context.Token.ThrowIfCancellationRequested();
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw HistoryChanged();
                    File.Copy(file,Path.Combine(to,Path.GetFileName(file)),overwrite:true);
                }
                foreach (var child in Directory.EnumerateDirectories(from))
                    CopyDirectory(child,Path.Combine(to,Path.GetFileName(child)));
            }
        }
        finally { scratch.Delete(recursive:true); }
    }

    // Prepare a fully authenticated archive *before* changing the remote head.
    // The host applies it through the normal exclusive backup/rollback path.
    public Task PrepareCloudRestoreAsync(S3SyncStoredSettings target, Guid source, long cursor, long epoch,
        CloudRestoreMode mode, Guid? selected, string archive, CancellationToken token = default) =>
        WithHistoryAsync(target, async context =>
        {
            var settings = context.Target.Settings;
            var ct = context.Token;
            var adopt = mode == CloudRestoreMode.AdoptLatest;
            if (!Enum.IsDefined(mode) || context.View.Cursor != cursor || context.View.Epoch != epoch
                || adopt != context.NeedsLocalRestore || (mode == CloudRestoreMode.Selected) != selected.HasValue
                || File.Exists(archive)) throw HistoryChanged();
            _preparedRestore = null;
            AccountChangeScope? scope = null;
            if (_accounts is not null)
            {
                var account = await _accounts.GetStatusAsync(cancellationToken: ct);
                if (!account.IsLoggedIn || account.RequiresDataRestart) throw HistoryChanged();
                scope = new(account.User!.Id, account.Region, account.ServerUrl, account.SessionGeneration);
                using var owner = await AcquireRestoreOwnerAsync(context.Target, scope, ct);
            }
            S3SyncSnapshot? desired = null;
            if (!adopt)
            {
                await RequireConvergedHistoryAsync(context);
                var old = await ReadVersionAsync(context, source);
                var current = context.State.LastUploadedSnapshot!;
                if (mode == CloudRestoreMode.Replace)
                {
                    desired = CloneCloudDeltaSnapshot(old);
                    // Old checkpoints have no typography edit. The restore runs
                    // against an empty scratch database, so carry current values
                    // for these exact rows before publishing and importing it.
                    var currentLayouts = current.Layouts.ToDictionary(row => (row.BookId, row.BookFileId));
                    foreach (var row in desired.Layouts.Where(row => row.NeedsTypographyCapture))
                    {
                        if (!currentLayouts.TryGetValue((row.BookId, row.BookFileId), out var saved)) continue;
                        row.TypographyMode ??= saved.TypographyMode;
                        row.ParagraphSpacing ??= saved.ParagraphSpacing;
                        row.AlignLeft ??= saved.AlignLeft;
                    }
                    // Retain newer namespaces for revision-pinned cleanup after protection versions expire.
                    desired.BlobNamingSalts = CollectBlobNamingSalts([current, old]);
                }
                else desired = MergeHistory(current, old, selected);
                desired.DeviceId = context.State.DeviceId;
                desired.CreatedAt = DateTimeOffset.UtcNow;
                ValidateCloudDeltaSnapshot(desired);
            }
            // Capture local inputs before downloading. The eventual import
            // rechecks them under its exclusive data lock, including the file
            // contents and preferences not tracked by SQLite.
            await using (var db = await OpenDatabaseConnectionAsync(ct)) await EnsureLocalMutationTrackingAsync(db, ct);
            var localView = adopt ? await CaptureSnapshotAsync(context.State.DeviceId, context.State.Tombstones, ct)
                : context.State.LastUploadedSnapshot!;
            if (adopt) localView.BlobNamingSalts = (context.State.LastUploadedSnapshot?.BlobNamingSalts ?? [])
                .Concat(context.State.PendingBlobNamingSalts ?? []).Distinct(StringComparer.Ordinal).ToArray();
            var targets = BuildLocalFileTargets(localView, context.State) ?? throw HistoryChanged();
            var observed = await ObserveLocalFilesAsync(targets, context.State.LocalProof?.Files ?? [], ct) ?? throw HistoryChanged();
            var revision = await ReadLocalSyncPreflightAsync(ct);
            var digest = await TryReadCurrentSettingsDigestAsync(ct) ?? throw HistoryChanged();
            if (adopt)
                await PreserveOfflineLibraryAsync(context, localView);
            var scratch = Directory.CreateTempSubdirectory("libzora-version-");
            try
            {
                var paths = AccountRegionPaths.ForRegion(new(scratch.FullName), settings.AccountRegion);
                var protector = new NoStoredSecrets();
                var engine = new S3SyncService(paths, protector, _providers);
                var download = settings with { DownloadBookFilesOnSync = true };
                List<RestoredPreference> preferences = [];
                await engine.ReadBackupSnapshotsAsync(context.Store, download, ct, selected: desired,
                    restorePreferences: snapshots => preferences = SelectRestorePreferences(snapshots));
                await engine.SetLibraryEpochAsync(DeltaScope(settings), adopt ? epoch : checked(epoch + 1), ct);
                await new AppBackupService(paths, protector).ExportEncryptedAsync(archive, settings.EncryptionKey, ct, libraryOnly: true);
                if (await ReadLocalSyncPreflightAsync(ct) != revision || await TryReadCurrentSettingsDigestAsync(ct) != digest)
                    throw HistoryChanged();
                if (desired is not null)
                {
                    await RequireConvergedHistoryAsync(context);
                    InitializeBlobNamingSession(settings, new S3SyncState(), [desired], false);
                    context.Delta.PrepareRestore(source, cursor);
                    await UploadSnapshotAsync(context.Store, settings, desired, ct);
                }
                _preparedRestore = new(Path.GetFullPath(archive), await Hashing.Sha256Async(archive, ct), digest,
                    revision, targets, observed, context.Target, scope, preferences);
                return true;
            }
            finally { scratch.Delete(recursive: true); }
        }, token);
}
