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
/// Synchronisation entry point.
/// </summary>
public sealed partial class S3SyncService : ISyncService
{
    public async Task<S3SyncResult> SyncAsync(
        string deviceId,
        S3SyncSettings settings,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        S3SyncOptions? options = null)
    {
        var normalized = NormalizeTransferSettings(settings);
        ThrowIfInvalid(normalized);
        deviceId = NormalizeDeviceId(deviceId);

        using var session = await EnterTransferAsync(normalized, cancellationToken,
            prefetchSnapshotsExcludeDeviceId: normalized.Provider == SyncProvider.OfficialCloud ? deviceId : null);
        cancellationToken = session?.Token ?? cancellationToken;
        try
        {
            progress?.Report(UiText.Get("正在准备同步任务…"));
            ResetEncryptionSession();
            _encryptionSession = normalized.EncryptionKey.Length == 0
                ? null
                : CreateEncryptionSession(normalized.EncryptionKey);
            _paths.EnsureDirectories();
            await InitializeDeletionTrackingAsync(cancellationToken, deviceId);
            if (File.Exists(GetPendingBaselineResetPath()))
            {
                using var processLease = await AppDataProcessLock.AcquireAsync(_paths, cancellationToken);
                await ResetLocalBaselineCoreAsync(deviceId, cancellationToken);
            }
            var storageIdentity = BuildStorageIdentity(normalized);
            var state = await LoadStateAsync(deviceId, storageIdentity, cancellationToken);
            var local = await CaptureSnapshotWithBaselineAsync(
                deviceId,
                state.Tombstones,
                cancellationToken,
                state.LastUploadedSnapshot,
                state.SnapshotWatermark);
            var deferredProgressBookFileId = options?.DeferredProgressBookFileId;
            ApplyDeferredReadingProgress(local, state.LastUploadedSnapshot, deferredProgressBookFileId);
            local.TombstonesPrunedBefore = state.LastUploadedSnapshot?.TombstonesPrunedBefore;
            StampLocalSettings(local.Settings!, state.LastUploadedSnapshot?.Settings, deviceId, state.PendingAppVersions);
            var recordedDeletionTimes = local.LocalDeletionTimes;
            var detectedDeletions = DetectDeletedEntitiesWithRecordedTimes(
                state.LastUploadedSnapshot,
                local,
                recordedDeletionTimes);
            EnsureDeletionVolumeIsSafe(state.LastUploadedSnapshot, detectedDeletions, options?.ConfirmedDeletionFingerprint);
            local.Tombstones = MergeTombstones(
                local.Tombstones,
                detectedDeletions.Concat(GetRecordedTombstones(recordedDeletionTimes, local, state.LastUploadedSnapshot)));
            await AssignTombstoneVersionsAsync(local, deviceId, cancellationToken);

            progress?.Report(UiText.Get("正在连接 {0}…", normalized.ProviderName));
            using var client = CreateStore(normalized, session);
            var snapshotObjects = await ListSnapshotObjectsAsync(client, normalized, cancellationToken);
            var snapshotKeys = snapshotObjects.Select(item => item.Key).ToList();
            var ownSnapshotPresent = snapshotKeys.Any(key => IsSnapshotKeyForDevice(key, normalized, deviceId));
            // A removed remote baseline (including a remotely wiped library) invalidates local presence hints.
            if (normalized.Provider == SyncProvider.OfficialCloud && !ownSnapshotPresent)
                state.KnownUploadedBlobKeys.Clear();

            var remoteFingerprint = ComputeRemoteSnapshotsFingerprint(snapshotObjects, normalized, deviceId);
            var pendingReclamation = normalized.Provider == SyncProvider.OfficialCloud
                && (await ReadPendingTerminalPurgesAsync(cancellationToken)).Count > 0;
            if (!pendingReclamation && CanSkipUnchangedSync(
                    normalized,
                    state,
                    local,
                    ownSnapshotPresent,
                    remoteFingerprint,
                    detectedDeletions.Count))
            {
                progress?.Report(UiText.Get("同步快照没有变化，跳过上传。"));
                var otherDeviceCount = snapshotObjects
                    .Where(item => !IsSnapshotKeyForDevice(item.Key, normalized, deviceId))
                    .Select(item => item.Key)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count();
                return new S3SyncResult(
                    otherDeviceCount,
                    0,
                    0,
                    0,
                    0,
                    false,
                    null);
            }

            // Validate remote encryption before uploading any local bytes.
            progress?.Report(UiText.Get("正在读取其他设备的同步快照…"));
            var remoteSnapshots = await DownloadRemoteSnapshotsAsync(
                client,
                normalized,
                snapshotObjects,
                storageIdentity,
                deviceId,
                state.LastUploadedSnapshot is not null,
                progress,
                cancellationToken);
            var hasUnknownSyncData = HasForwardCompatibleData(local) || remoteSnapshots.Any(HasForwardCompatibleData)
                || state.LastUploadedSnapshot is { } oldSnapshot && HasForwardCompatibleData(oldSnapshot);
            var serverOffset = (client as ISyncServerClockSource)?.ServerClockOffset;
            await ObserveRemoteVersionsAsync(remoteSnapshots, deviceId, serverOffset, cancellationToken);
            InitializeBlobNamingSession(normalized, state, remoteSnapshots, createIfMissing: true);

            var tombstoneWatermark = Max(
                local.TombstonesPrunedBefore ?? DateTimeOffset.MinValue,
                remoteSnapshots.Select(snapshot => snapshot.TombstonesPrunedBefore ?? DateTimeOffset.MinValue)
                    .DefaultIfEmpty(DateTimeOffset.MinValue)
                    .Max());
            if (tombstoneWatermark > DateTimeOffset.MinValue)
            {
                local.TombstonesPrunedBefore = tombstoneWatermark;
                local.Tombstones = local.Tombstones
                    .Where(tombstone => tombstone.DeletedAt > tombstoneWatermark)
                    .ToList();
                local.LocalDeletionTimes = local.LocalDeletionTimes
                    .Where(entry => entry.Value > tombstoneWatermark)
                    .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase);
                recordedDeletionTimes = local.LocalDeletionTimes;
                state.Tombstones = local.Tombstones;
                detectedDeletions = detectedDeletions
                    .Where(tombstone => tombstone.DeletedAt > tombstoneWatermark)
                    .ToList();
                foreach (var remote in remoteSnapshots)
                {
                    remote.TombstonesPrunedBefore = Max(
                        remote.TombstonesPrunedBefore ?? DateTimeOffset.MinValue,
                        tombstoneWatermark);
                    remote.Tombstones = (remote.Tombstones ?? [])
                        .Where(tombstone => tombstone.DeletedAt > tombstoneWatermark)
                        .ToList();
                }
            }

            local.Tombstones = MergeTombstones(
                local.Tombstones,
                remoteSnapshots.SelectMany(snapshot => snapshot.Tombstones ?? []));
            var mergedTerminalPurges = MergeTerminalPurges([local], remoteSnapshots);
            EnforceTerminalPurgeFence(remoteSnapshots.Prepend(local), mergedTerminalPurges);
            var restoredEntityKeys = await ResolveLocalRestorationsAsync(
                local,
                state.LastUploadedSnapshot,
                remoteSnapshots,
                cancellationToken);
            EnforceTerminalPurgeFence(remoteSnapshots.Prepend(local), mergedTerminalPurges, restoredEntityKeys);
            if (restoredEntityKeys.Count > 0)
            {
                // Retain dominated tombstones as acknowledgements. Dropping
                // them makes another device's old deletion look unseen later.
                local.LocalDeletionTimes = local.LocalDeletionTimes
                    .Where(entry => !restoredEntityKeys.Contains(entry.Key))
                    .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase);
                recordedDeletionTimes = local.LocalDeletionTimes;
                detectedDeletions = detectedDeletions
                    .Where(tombstone => !restoredEntityKeys.Contains(VersionKey(tombstone.EntityType, tombstone.Key)))
                    .ToList();
                state.Tombstones = local.Tombstones;
            }
            LiftRemoteDeletionVersionsOverUnchangedLocalRows(
                local,
                state.LastUploadedSnapshot,
                remoteSnapshots);
            LiftLocalDeletionVersionsOverObservedRemoteRows(
                local,
                remoteSnapshots,
                detectedDeletions,
                tombstoneWatermark);
            await AssignTombstoneVersionsAsync(local, deviceId, cancellationToken);

            progress?.Report(UiText.Get("正在合并书籍和阅读数据…"));
            var databaseResult = await ApplyRemoteSnapshotsCoreAsync(
                client,
                normalized,
                local,
                state.LastUploadedSnapshot,
                remoteSnapshots,
                progress,
                cancellationToken,
                mergedTerminalPurges);

            // The database transaction commits before the remaining network
            // work. Persist the remote provenance immediately so a later
            // object/snapshot upload failure cannot make an incoming book look
            // like a locally-created, already-synced book on the next retry.
            var remoteOnlyFileHashes = (state.RemoteOnlyFileHashes ?? [])
                .Where(IsSha256)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            remoteOnlyFileHashes.UnionWith(databaseResult.RemoteOnlyFileHashes);
            state.RemoteBookIds = (state.RemoteBookIds ?? [])
                .Concat(databaseResult.RemoteBookIds.Select(id => id.ToString("N")))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (databaseResult.RemoteBookIds.Count > 0 || databaseResult.RemoteOnlyFileHashes.Count > 0)
            {
                state.RemoteOnlyFileHashes = remoteOnlyFileHashes.ToList();
                await SaveStateAsync(state, cancellationToken);
            }

            progress?.Report(UiText.Get("正在合并同步设置…"));
            var (settingsChanged, mergedSettings) = await ApplyRemoteSettingsAsync(
                local.Settings!, remoteSnapshots, state, cancellationToken);

            // Both the SQLite merge and remote settings merge are now durable.
            // Notify UI hosts immediately so open readers display incoming
            // annotations and bookmarks without waiting for the converged
            // snapshot upload round-trips below.
            if (progress is IProgress<S3SyncRemoteApplied> remoteApplied
                && (databaseResult.Changed || settingsChanged))
            {
                remoteApplied.Report(new S3SyncRemoteApplied(
                    databaseResult.BooksAdded,
                    databaseResult.FilesDownloaded,
                    databaseResult.AnnotationsApplied,
                    settingsChanged ? 1 : 0,
                    databaseResult.Changed || settingsChanged));
            }

            // Capture again after the merge. This makes this device's snapshot
            // a complete converged view, so a third device can catch up from it
            // without having to contact every previous device forever.
            var remoteAnnotationIds = remoteSnapshots
                .SelectMany(snapshot => snapshot.Annotations)
                .Select(annotation => annotation.Id)
                .Distinct()
                .ToArray();
            // Reuse the sync-start capture's row versions when there was no
            // merge to establish a newer baseline. A plain full capture would
            // re-stamp every unchanged row with the sync time, letting a
            // device that merely syncs later overwrite a genuinely newer edit
            // from another device.
            var convergedBase = databaseResult.LocalBaseline ?? local;
            var finalSnapshot = await CaptureConvergedSnapshotAsync(
                deviceId, local.Tombstones, convergedBase, remoteAnnotationIds,
                databaseResult.ConsolidatedDuplicates, cancellationToken);
            ApplyDeferredReadingProgress(finalSnapshot, state.LastUploadedSnapshot, deferredProgressBookFileId);
            // Preserve the exact winning versions; only edits made after the
            // merge receive new stamps during this final capture.
            StampLocalSettings(finalSnapshot.Settings!, mergedSettings, deviceId);
            finalSnapshot.TombstonesPrunedBefore = local.TombstonesPrunedBefore;
            var finalDeletions = finalSnapshot.LocalDeletionTimes
                .Where(entry => finalSnapshot.TombstonesPrunedBefore is not { } watermark
                    || entry.Value > watermark)
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase);
            var recordedTombstones = GetRecordedTombstones(finalDeletions, finalSnapshot, state.LastUploadedSnapshot);
            EnsureDeletionVolumeIsSafe(state.LastUploadedSnapshot,
                MergeTombstones(FilterReadingTombstones(detectedDeletions, finalSnapshot.ReadingDataReset), recordedTombstones),
                options?.ConfirmedDeletionFingerprint);
            finalSnapshot.Tombstones = MergeTombstones(finalSnapshot.Tombstones, recordedTombstones);
            var convergedTerminalPurges = MergeTerminalPurges(
                mergedTerminalPurges.Count == 0 ? [] : [new S3SyncSnapshot { TerminalPurges = mergedTerminalPurges.ToArray() }],
                [finalSnapshot]);
            finalSnapshot.TerminalPurges = convergedTerminalPurges.Count == 0 ? null : convergedTerminalPurges.ToArray();
            EnforceTerminalPurgeFence([finalSnapshot], convergedTerminalPurges);
            finalSnapshot.BlobNamingSalts = _blobNamingSession?.Salts is { Count: > 0 } salts ? salts.ToArray() : null;
            PreserveForwardCompatibleData(finalSnapshot, state.LastUploadedSnapshot, remoteSnapshots);

            // Persist the object namespace before any upload. A canceled transfer or
            // failed snapshot publish must reuse the names and upload checkpoints.
            if (finalSnapshot.BlobNamingSalts is { Length: > 0 } pending
                && !pending.SequenceEqual(state.PendingBlobNamingSalts ?? state.LastUploadedSnapshot?.BlobNamingSalts ?? []))
            {
                state.PendingBlobNamingSalts = pending;
                await SaveStateAsync(state, cancellationToken);
            }

            // Publish exactly this captured view after all its objects exist.
            // Writes after capture remain outside the saved local baseline.
            progress?.Report(UiText.Get("正在上传本地书籍文件…"));
            var (uploadWarning, deferSnapshot) = await UploadLocalObjectsAsync(
                client, normalized, finalSnapshot, state, remoteOnlyFileHashes, progress, cancellationToken);
            if (deferSnapshot)
            {
                state.LastRemoteSnapshotsFingerprint = null;
                await SaveStateAsync(state, cancellationToken);
                return BuildResult(null);
            }

            var contentHash = SnapshotContentHash(finalSnapshot);
            if (ownSnapshotPresent && state.LastSnapshotContentHash == contentHash
                && state.LastSnapshotUploadAt is { } published && DateTimeOffset.UtcNow - published < SnapshotRepublishInterval)
            {
                // Same content as the published copy: keep its timestamp so other devices can reuse their cache.
                progress?.Report(UiText.Get("同步快照没有变化，跳过上传。"));
            }
            else
            {
                progress?.Report(UiText.Get("正在保存同步快照…"));
                if (normalized.Provider == SyncProvider.OfficialCloud &&
                    finalSnapshot.BlobNamingSalts is { Length: > 0 } recoverySalts &&
                    (!ownSnapshotPresent || !recoverySalts.SequenceEqual(state.LastUploadedSnapshot?.BlobNamingSalts ?? [])))
                    await PublishRecoveryAsync(client, normalized, recoverySalts, cancellationToken);
                try { await UploadSnapshotAsync(client, normalized, finalSnapshot, cancellationToken, allowReclamation: !hasUnknownSyncData); }
                catch (SyncConflictException) when (normalized.Provider == SyncProvider.OfficialCloud)
                {
                    // A key remembered from a previous run may have been reclaimed.
                    // Do not keep skipping its upload on subsequent retries.
                    state.KnownUploadedBlobKeys.Clear();
                    state.LastRemoteSnapshotsFingerprint = null;
                    await SaveStateAsync(state, CancellationToken.None);
                    throw;
                }
                state.LastSnapshotContentHash = contentHash;
                state.LastSnapshotUploadAt = DateTimeOffset.UtcNow;
            }

            state.DeviceId = deviceId;
            state.StorageIdentity = storageIdentity;
            state.LastSyncAt = DateTimeOffset.UtcNow;
            state.LastUploadedSnapshot = finalSnapshot;
            state.LastRemoteSnapshotsFingerprint = uploadWarning is null && !databaseResult.IsPartial
                ? remoteFingerprint
                : null;
            state.PendingBlobNamingSalts = null;
            state.PendingAppVersions = null;
            state.Tombstones = finalSnapshot.Tombstones;
            // Persist the local maps needed by the next incremental capture.
            // They are state-file only; S3SyncSnapshot keeps them [JsonIgnore]
            // so relative paths never reach the cloud.
            state.SnapshotWatermark = finalSnapshot.CreatedAt;
            state.LocalFilePaths = new Dictionary<Guid, string>(finalSnapshot.LocalFilePaths);
            state.LocalCoverPaths = new Dictionary<Guid, string>(finalSnapshot.LocalCoverPaths);
            state.LocalDeletionTimes = new Dictionary<string, DateTimeOffset>(
                finalSnapshot.LocalDeletionTimes, StringComparer.OrdinalIgnoreCase);
            var finalBookIds = finalSnapshot.Books.Select(book => book.Id).ToHashSet();
            state.RemoteBookIds = state.RemoteBookIds
                .Where(id => Guid.TryParse(id, out var parsed) && finalBookIds.Contains(parsed))
                .ToList();
            state.RemoteOnlyFileHashes = remoteOnlyFileHashes
                .Where(hash => (finalSnapshot.Files.Any(file =>
                            string.Equals(file.Sha256, hash, StringComparison.OrdinalIgnoreCase))
                        || (finalSnapshot.TrashItems ?? []).Any(item =>
                            (item.Files ?? []).Any(file => string.Equals(file.Sha256, hash, StringComparison.OrdinalIgnoreCase))
                            || string.Equals(item.File?.Sha256, hash, StringComparison.OrdinalIgnoreCase)))
                    && !finalSnapshot.Files.Any(file =>
                        string.Equals(file.Sha256, hash, StringComparison.OrdinalIgnoreCase)
                        && finalSnapshot.LocalFilePaths.TryGetValue(file.Id, out var relativePath)
                        && ResolveDataPath(relativePath) is { } path
                        && File.Exists(path)))
                .ToList();
            await SaveStateAsync(state, cancellationToken);

            string? cleanupWarning = null;
            try
            {
                cleanupWarning = hasUnknownSyncData ? null : await CleanupRemoteStorageAsync(
                    client,
                    normalized,
                    storageIdentity,
                    deviceId,
                    finalSnapshot,
                    state,
                    remoteSnapshots,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The converged snapshot and local sync state are already
                // durable. A cancelled cleanup can resume on the next sync.
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException or AmazonS3Exception or TimeoutException)
            {
                cleanupWarning = UiText.Get("远端清理未完成：{0}", UiText.Localize(exception.Message));
            }

            // Cleanup only mutates the persisted state in its rare snapshot
            // compaction path, which saves on its own. Re-saving the whole
            // snapshot here doubled the state write for every normal sync.
            return BuildResult(cleanupWarning);

            S3SyncResult BuildResult(string? cleanupWarning)
            {
                var warning = string.Join(
                    " ",
                    new[] { uploadWarning, databaseResult.Warning, cleanupWarning }
                        .Where(message => !string.IsNullOrWhiteSpace(message)));
                return new S3SyncResult(
                    remoteSnapshots
                        .Select(snapshot => NormalizeKnownDeviceId(snapshot.DeviceId))
                        .Where(remoteDeviceId => !string.Equals(remoteDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Count(),
                    databaseResult.BooksAdded,
                    databaseResult.FilesDownloaded,
                    databaseResult.AnnotationsApplied,
                    settingsChanged ? 1 : 0,
                    databaseResult.Changed || settingsChanged,
                    warning.Length == 0 ? null : warning)
                {
                    IsPartial = uploadWarning is not null
                        || cleanupWarning is not null
                        || databaseResult.IsPartial
                };
            }
        }
        finally
        {
            ResetEncryptionSession();
            _syncGate.Release();
        }
    }

    private static bool CanSkipUnchangedSync(
        S3SyncSettings settings,
        S3SyncState state,
        S3SyncSnapshot local,
        bool ownSnapshotPresent,
        string? remoteFingerprint,
        int detectedDeletionCount)
    {
        if (settings.Provider != SyncProvider.OfficialCloud
            || !ownSnapshotPresent
            || remoteFingerprint is null
            || !string.Equals(state.LastRemoteSnapshotsFingerprint, remoteFingerprint, StringComparison.Ordinal)
            || state.LastUploadedSnapshot is not { } baseline
            || string.IsNullOrEmpty(state.LastSnapshotContentHash)
            || state.LastSnapshotUploadAt is not { } published
            || state.PendingBlobNamingSalts is { Length: > 0 }
            || state.PendingAppVersions is { Count: > 0 }
            || detectedDeletionCount > 0
            || HasForwardCompatibleData(baseline))
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        if (now < published || now - published >= SnapshotRepublishInterval)
            return false;

        if (state.LastRemoteCleanupAt is not { } lastCleanup
            || now < lastCleanup
            || now - lastCleanup >= TimeSpan.FromDays(1))
        {
            return false;
        }

        var savedSalts = local.BlobNamingSalts;
        var savedPurges = local.TerminalPurges;
        try
        {
            local.BlobNamingSalts = baseline.BlobNamingSalts;
            // A provider without atomic cleanup retains pending physical purges indefinitely.
            // Compare their logical contents so a new purge still forces publication.
            var purges = MergeTerminalPurges([local], [baseline]);
            local.TerminalPurges = purges.Count == 0 ? null : purges.ToArray();
            var localHash = SnapshotContentHash(local);
            return string.Equals(localHash, state.LastSnapshotContentHash, StringComparison.Ordinal);
        }
        finally
        {
            local.BlobNamingSalts = savedSalts;
            local.TerminalPurges = savedPurges;
        }
    }

    private string? ComputeRemoteSnapshotsFingerprint(
        IReadOnlyList<SyncObjectMetadata> snapshotObjects,
        S3SyncSettings settings,
        string localDeviceId)
    {
        if (!ProviderCapabilities(settings).ReliableLastModified)
            return null;

        var peerObjects = snapshotObjects
            .Where(item => !IsSnapshotKeyForDevice(item.Key, settings, localDeviceId))
            .OrderBy(item => item.Key, StringComparer.Ordinal)
            .ToArray();
        var builder = new StringBuilder();
        foreach (var item in peerObjects)
        {
            if (!item.HasVersion || item.LastModified is not { } modified)
                return null;
            builder.Append(item.Key)
                .Append('|')
                .Append(item.ETag!.Length).Append(':').Append(item.ETag).Append('|')
                .Append(modified.UtcTicks)
                .Append('|')
                .Append(item.SizeBytes ?? -1)
                .Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static void ApplyDeferredReadingProgress(
        S3SyncSnapshot snapshot,
        S3SyncSnapshot? previousBaseline,
        Guid? deferredBookFileId)
    {
        if (deferredBookFileId is not { } fileId || fileId == Guid.Empty)
            return;
        snapshot.Progress.RemoveAll(item => item.BookFileId == fileId);
        var baselineProgress = previousBaseline?.Progress.FirstOrDefault(item => item.BookFileId == fileId);
        if (baselineProgress is not null)
            snapshot.Progress.Add(baselineProgress);
    }
}
