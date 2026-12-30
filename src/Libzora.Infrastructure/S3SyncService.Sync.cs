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
            _localFilesRequiringVerification = null;
            _encryptionSession = normalized.EncryptionKey.Length == 0
                ? null
                : CreateEncryptionSession(normalized.EncryptionKey);
            _paths.EnsureDirectories();
            _trackLocalMutations = normalized.Provider == SyncProvider.OfficialCloud;
            await InitializeDeletionTrackingAsync(cancellationToken, deviceId);
            if (File.Exists(GetPendingBaselineResetPath()))
            {
                using var processLease = await AppDataProcessLock.AcquireAsync(_paths, cancellationToken);
                await ResetLocalBaselineCoreAsync(deviceId, cancellationToken);
            }
            var storageIdentity = BuildStorageIdentity(normalized);
            var state = await LoadStateAsync(deviceId, storageIdentity, cancellationToken);
            var deferredProgressBookFileId = options?.DeferredProgressBookFileId;
            var pendingDownloads = _trackLocalMutations && normalized.DownloadBookFilesOnSync
                && state.RemoteOnlyFileHashes.Count != 0 && state.LastUploadedSnapshot is { } publishedView
                && state.RemoteOnlyFileHashes.ToHashSet(StringComparer.OrdinalIgnoreCase)
                    .Overlaps(publishedView.Files.Select(file => file.Sha256));
            DeltaRun? deltaRun = null;
            LocalSyncPreflight? localPreflight = null;
            var ownOfficialSnapshotPresent = false;
            using var earlyOfficialCloudClient = normalized.Provider == SyncProvider.OfficialCloud
                ? CreateStore(normalized, session)
                : null;
            IReadOnlyList<SyncObjectMetadata> snapshotObjects = [];
            var snapshotObjectsReady = false;
            if (earlyOfficialCloudClient is not null)
            {
                progress?.Report(UiText.Get("正在连接 {0}…", normalized.ProviderName));
                snapshotObjects = await ListSnapshotObjectsAsync(
                    earlyOfficialCloudClient, normalized, cancellationToken);
                snapshotObjectsReady = true;
                // Some listings omit the local device. Pin its version with HEAD
                // rather than treating an omitted entry as a remote wipe.
                ownOfficialSnapshotPresent = snapshotObjects.Any(item =>
                    IsSnapshotKeyForDevice(item.Key, normalized, deviceId))
                    || await earlyOfficialCloudClient.ExistsAsync(
                        SnapshotKey(normalized, deviceId), cancellationToken);
                if (!ownOfficialSnapshotPresent) state.KnownUploadedBlobKeys.Clear();
                deltaRun = await BeginDeltaRunAsync(earlyOfficialCloudClient, normalized, state, snapshotObjects,
                    ownOfficialSnapshotPresent, cancellationToken);
                if ((pendingDownloads || deltaRun.ReadOwn) && ownOfficialSnapshotPresent && !snapshotObjects.Any(item => IsSnapshotKeyForDevice(item.Key, normalized, deviceId)))
                    snapshotObjects = [.. snapshotObjects, new SyncObjectMetadata(SnapshotKey(normalized, deviceId), null)];
                localPreflight = await ReadLocalSyncPreflightAsync(cancellationToken);
                var remoteFingerprintNow = ComputeRemoteSnapshotsFingerprint(
                    snapshotObjects, normalized, deviceId);
                var localProofCheck = await VerifyLocalStateProofAsync(state, localPreflight, cancellationToken);
                if (!pendingDownloads && CanUseUnchangedOfficialCloudFastPath(
                        state,
                        localProofCheck,
                        localPreflight,
                        ownOfficialSnapshotPresent,
                        remoteFingerprintNow,
                        deferredProgressBookFileId))
                {
                    var unchanged = await CompleteUnchangedOfficialCloudSyncAsync(
                        earlyOfficialCloudClient,
                        normalized,
                        storageIdentity,
                        deviceId,
                        snapshotObjects,
                        state,
                        localPreflight,
                        progress,
                        cancellationToken);
                    if (!unchanged.IsPartial) await ConfirmIdleDeltaAsync(state, deltaRun, cancellationToken);
                    return unchanged;
                }
            }
            var local = await CaptureSnapshotWithBaselineAsync(
                deviceId,
                state.Tombstones,
                cancellationToken,
                state.LastUploadedSnapshot,
                state.SnapshotWatermark);
            local.DeferredProgressBookFileId = deferredProgressBookFileId;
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

            using var ownedClient = earlyOfficialCloudClient is null
                ? CreateStore(normalized, session)
                : null;
            var client = earlyOfficialCloudClient ?? ownedClient!;
            if (!snapshotObjectsReady)
            {
                progress?.Report(UiText.Get("正在连接 {0}…", normalized.ProviderName));
                snapshotObjects = await ListSnapshotObjectsAsync(client, normalized, cancellationToken);
            }
            var snapshotKeys = snapshotObjects.Select(item => item.Key).ToList();
            var ownSnapshotPresent = earlyOfficialCloudClient is not null
                ? ownOfficialSnapshotPresent
                : snapshotKeys.Any(key => IsSnapshotKeyForDevice(key, normalized, deviceId));
            // A removed remote baseline (including a remotely wiped library) invalidates local presence hints.
            if (normalized.Provider == SyncProvider.OfficialCloud && !ownSnapshotPresent)
                state.KnownUploadedBlobKeys.Clear();

            var remoteFingerprint = ComputeRemoteSnapshotsFingerprint(snapshotObjects, normalized, deviceId);
            var pendingReclamation = normalized.Provider == SyncProvider.OfficialCloud
                && (await ReadPendingTerminalPurgesAsync(cancellationToken)).Count > 0;
            if (!pendingDownloads && !pendingReclamation && _localFilesRequiringVerification is not { Count: > 0 }
                && localPreflight?.PendingLocalCleanup is not > 0 && CanSkipUnchangedSync(
                    normalized,
                    state,
                    local,
                    ownSnapshotPresent,
                    remoteFingerprint,
                    detectedDeletions.Count))
            {
                if (deferredProgressBookFileId is null)
                    await SaveUnchangedCaptureProofAsync(state, local, cancellationToken);
                await ConfirmIdleDeltaAsync(state, deltaRun, cancellationToken);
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

            // A restored profile can share a device ID with a newer remote view.
            // S3 pins the LIST ETag for conditional writes. WebDAV and CloudKit
            // need a live read, even when a local baseline exists.
            var ownVersion = GetOwnSnapshotVersion(normalized, snapshotObjects, deviceId);
            var skipOwnSnapshot = state.LastUploadedSnapshot is not null
                && (normalized.Provider == SyncProvider.OfficialCloud
                    ? !pendingDownloads && deltaRun?.ReadOwn != true
                    : ownVersion is not null && state.VerifiedOwnSnapshotVersion == ownVersion);
            // Validate remote encryption before uploading any local bytes.
            progress?.Report(UiText.Get("正在读取其他设备的同步快照…"));
            var remoteSnapshots = await DownloadRemoteSnapshotsAsync(
                client,
                normalized,
                snapshotObjects,
                storageIdentity,
                deviceId,
                skipOwnSnapshot,
                progress,
                cancellationToken);
            if (deltaRun is null && remoteSnapshots.Any(snapshot => snapshot.PublishedDeltaHead is not null))
                throw new InvalidDataException("Cloud delta downgrade refused.");
            ValidateDeltaFeed(deltaRun, remoteSnapshots, deviceId);
            S3SyncSnapshot? divergentOwn = null;
            if (normalized.Provider != SyncProvider.OfficialCloud && ownSnapshotPresent && !skipOwnSnapshot)
            {
                var own = remoteSnapshots.Single(snapshot => snapshot.DeviceId == deviceId);
                // Compare content, not capture time: idle captures advance the local
                // watermark without republishing. Replaying our unchanged view as
                // a peer can undo a local deletion or a deferred progress edit.
                if (state.LastUploadedSnapshot is { } baseline && SnapshotContentHash(own)
                    == (state.LastSnapshotContentHash ?? SnapshotContentHash(baseline)))
                    remoteSnapshots.Remove(own);
                else
                    divergentOwn = own;
            }
            var hasUnknownSyncData = HasForwardCompatibleData(local) || remoteSnapshots.Any(HasForwardCompatibleData)
                || state.LastUploadedSnapshot is { } oldSnapshot && HasForwardCompatibleData(oldSnapshot);
            // Only reuse the database merge after authenticating every peer.
            // Settings, deletion fences, publication and cleanup still use the
            // actual remote snapshots and the normal optimistic write checks.
            var reusePeerMerge = !pendingDownloads && remoteSnapshots.Count > 0 && !hasUnknownSyncData
                && !pendingReclamation && deferredProgressBookFileId is null
                && localPreflight is { PendingLocalCleanup: 0, PendingTerminalPurges: 0 }
                && _localFilesRequiringVerification is not { Count: > 0 }
                && CanReusePeerMerge(normalized, state, local, ownSnapshotPresent, remoteFingerprint, detectedDeletions.Count);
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
            var databaseResult = reusePeerMerge && restoredEntityKeys.Count == 0 && mergedTerminalPurges.Count == 0
                && await ReadLocalSyncPreflightAsync(cancellationToken) == localPreflight
                ? new DatabaseMergeResult(0, 0, 0, false, null)
                : await ApplyRemoteSnapshotsCoreAsync(
                    client, normalized, local, state.LastUploadedSnapshot, remoteSnapshots,
                    progress, cancellationToken, mergedTerminalPurges);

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
                await SaveStateMetadataOnlyAsync(state, cancellationToken);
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
            ApplyDeferredReadingProgress(finalSnapshot, divergentOwn ?? state.LastUploadedSnapshot, deferredProgressBookFileId);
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
                await SaveStateMetadataOnlyAsync(state, cancellationToken);
            }

            if (normalized.Provider == SyncProvider.OfficialCloud)
                await PreflightCloudReferencesAsync(client, normalized, finalSnapshot, cancellationToken);

            if (deltaRun is not null && ownSnapshotPresent && state.LastUploadedSnapshot is { } priorView)
            {
                var oldBooks = priorView.Books.Select(book => book.Id).ToHashSet();
                var newBooks = finalSnapshot.Books.Select(book => book.Id).ToHashSet();
                if (oldBooks.Except(newBooks).Take(10).Count() == 10 || newBooks.Except(oldBooks).Take(10).Count() == 10)
                {
                    // A cursor reset clears the append baseline, not the remote head we just read.
                    var delta = (IOfficialCloudDeltaStore)client;
                    var tag = deltaRun.ReadOwn ? delta.SnapshotVersionTag(SnapshotKey(normalized, deviceId)) : state.DeltaHeadETag;
                    if (!Guid.TryParseExact(tag?.Trim('"'), "N", out var priorId) || priorId == Guid.Empty)
                        throw HistoryChanged();
                    var history = await delta.HistoryAsync(null, cancellationToken);
                    await delta.HistoryAsync(new(priorId, "protect", history.Cursor), cancellationToken);
                }
            }

            // Publish exactly this captured view after all its objects exist.
            // Writes after capture remain outside the saved local baseline.
            progress?.Report(UiText.Get("正在上传本地书籍文件…"));
            var (uploadWarning, deferSnapshot, missingBookIds, restored) = await UploadLocalObjectsAsync(
                client, normalized, finalSnapshot, state, remoteOnlyFileHashes,
                databaseResult.RemoteOnlyFileHashes, progress, cancellationToken);
            if (deferSnapshot)
            {
                state.LastRemoteSnapshotsFingerprint = null;
                await SaveStateMetadataOnlyAsync(state, cancellationToken);
                return BuildResult(null);
            }

            var contentHash = SnapshotContentHash(finalSnapshot);
            if (deltaRun?.NeedsCheckpoint != true && ownSnapshotPresent && divergentOwn is null
                && state.LastSnapshotContentHash == contentHash
                && state.LastSnapshotUploadAt is { } published && DateTimeOffset.UtcNow - published < SnapshotRepublishInterval)
            {
                // Same content as the published copy: keep its timestamp so other devices can reuse their cache.
                state.VerifiedOwnSnapshotVersion = ownVersion;
                progress?.Report(UiText.Get("同步快照没有变化，跳过上传。"));
            }
            else
            {
                progress?.Report(UiText.Get("正在保存同步快照…"));
                if (normalized.Provider == SyncProvider.OfficialCloud &&
                    finalSnapshot.BlobNamingSalts is { Length: > 0 } recoverySalts &&
                    (!ownSnapshotPresent || !recoverySalts.SequenceEqual(state.LastUploadedSnapshot?.BlobNamingSalts ?? [])))
                    await PublishRecoveryAsync(client, normalized, recoverySalts, cancellationToken);
                try
                {
                    await UploadSnapshotWithCommitRetryAsync(client, normalized, finalSnapshot, state,
                        allowReclamation: !hasUnknownSyncData, cancellationToken);
                }
                catch (SyncConflictException) when (normalized.Provider == SyncProvider.OfficialCloud)
                {
                    // A key remembered from a previous run may have been reclaimed.
                    // Do not keep skipping its upload on subsequent retries.
                    state.KnownUploadedBlobKeys.Clear();
                    if (deltaRun is not null)
                    {
                        // A commit ID may already belong to an aborted upload.
                        // Reconcile the feed and stage a new ID on the next pass.
                        TryDeleteTemporaryFile(DeltaOutboxPath(DeltaScope(normalized), deviceId));
                    }
                    state.LastRemoteSnapshotsFingerprint = null;
                    await SaveStateMetadataOnlyAsync(state, CancellationToken.None);
                    throw;
                }
                // The LIST version preceded this PUT and cannot attest its result.
                state.VerifiedOwnSnapshotVersion = null;
                state.LastSnapshotContentHash = finalSnapshot.PublishedDeltaHead?.ContentHash ?? contentHash;
                state.LastSnapshotUploadAt = DateTimeOffset.UtcNow;
            }

            state.DeviceId = deviceId;
            state.StorageIdentity = storageIdentity;
            state.LastSyncAt = DateTimeOffset.UtcNow;
            if (deltaRun is not null)
            {
                if (finalSnapshot.PublishedDeltaHead is { } head) RememberDeltaHead(state, head, normalized, client);
                finalSnapshot.PublishedDeltaHead = state.DeltaHead;
                if (uploadWarning is null && !databaseResult.IsPartial) state.DeltaCursor = deltaRun.Cursor;
            }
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
            state.LocalSnapshotRevision = finalSnapshot.LocalMutationRevision;
            state.LocalSnapshotEpoch = finalSnapshot.LocalMutationEpoch;
            state.DeferredProgressBookFileId = _trackLocalMutations ? deferredProgressBookFileId : null;
            state.LocalReadingMaterialCoverPaths = finalSnapshot.ReadingMaterialBooks
                .Where(book => !string.IsNullOrWhiteSpace(book.LocalCoverPath)).ToDictionary(book => book.Id, book => book.LocalCoverPath!);
            state.LocalTrashFilePaths = new(finalSnapshot.LocalTrashFilePaths);
            state.LocalTrashCoverPaths = new(finalSnapshot.LocalTrashCoverPaths);
            state.LocalDeletionTimes = new Dictionary<string, DateTimeOffset>(
                finalSnapshot.LocalDeletionTimes, StringComparer.OrdinalIgnoreCase);
            var finalBookIds = finalSnapshot.Books.Select(book => book.Id).ToHashSet();
            state.RemoteBookIds = state.RemoteBookIds
                .Where(id => Guid.TryParse(id, out var parsed) && finalBookIds.Contains(parsed))
                .ToList();
            var finalFileHashes = finalSnapshot.Files
                .Select(file => file.Sha256).Where(IsSha256)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var finalTrashHashes = (finalSnapshot.TrashItems ?? [])
                .SelectMany(item => (IEnumerable<S3SyncBookFile>?)item.Files
                    ?? (item.File is null ? [] : [item.File]))
                .Select(file => file.Sha256).Where(IsSha256)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var finalLocalPresentHashes = finalSnapshot.Files
                .Where(file => finalSnapshot.LocalFilePaths.TryGetValue(file.Id, out var relativePath)
                    && ResolveDataPath(relativePath) is { } path
                    && File.Exists(path))
                .Select(file => file.Sha256).Where(IsSha256)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            state.RemoteOnlyFileHashes = remoteOnlyFileHashes
                .Where(hash => (finalFileHashes.Contains(hash) || finalTrashHashes.Contains(hash))
                    && !finalLocalPresentHashes.Contains(hash))
                .ToList();
            state.LocalProof = normalized.Provider == SyncProvider.OfficialCloud
                && uploadWarning is null
                && !databaseResult.IsPartial
                && !hasUnknownSyncData
                ? await TryBuildLocalProofAsync(
                    state,
                    finalSnapshot,
                    finalSnapshot.LocalMutationRevision,
                    cancellationToken)
                : null;
            await SaveStateAsync(state, cancellationToken);

            if (deltaRun is not null && state.DeltaHead is { } publishedHead)
                TryDeleteTemporaryFile(DeltaOutboxPath(publishedHead.Scope, deviceId));

            string? cleanupWarning = null;
            string? retentionNotice = null;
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
                    cancellationToken,
                    reportRetention: notice => retentionNotice = notice);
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
            return BuildResult(cleanupWarning, retentionNotice);

            S3SyncResult BuildResult(string? cleanupWarning, string? notice = null)
            {
                var warning = string.Join(
                    " ",
                    new[] { uploadWarning, databaseResult.Warning, cleanupWarning, notice }
                        .Where(message => !string.IsNullOrWhiteSpace(message)));
                return new S3SyncResult(
                    remoteSnapshots
                        .Select(snapshot => NormalizeKnownDeviceId(snapshot.DeviceId))
                        .Where(remoteDeviceId => !string.Equals(remoteDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Count(),
                    databaseResult.BooksAdded,
                    databaseResult.FilesDownloaded + restored,
                    databaseResult.AnnotationsApplied,
                    settingsChanged ? 1 : 0,
                    databaseResult.Changed || settingsChanged || restored > 0,
                    warning.Length == 0 ? null : warning)
                {
                    MissingBookIds = missingBookIds,
                    IsPartial = uploadWarning is not null
                        || cleanupWarning is not null
                        || databaseResult.IsPartial
                };
            }
        }
        finally
        {
            _localFilesRequiringVerification = null;
            _trackLocalMutations = false;
            ResetEncryptionSession();
            _syncGate.Release();
        }
    }

    private bool CanSkipUnchangedSync(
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

    private string? GetOwnSnapshotVersion(S3SyncSettings settings,
        IReadOnlyList<SyncObjectMetadata> objects, string deviceId)
    {
        if (settings.Provider == SyncProvider.OfficialCloud) return null;
        var own = objects.Where(item => IsSnapshotKeyForDevice(item.Key, settings, deviceId)).ToArray();
        if (own.Length > 1) throw new InvalidDataException("Ambiguous sync snapshot identity.");
        if (settings.Provider != SyncProvider.S3 || own.Length == 0 || own[0].Key != SnapshotKey(settings, deviceId)
            || ProviderCapabilities(settings) is not { ReliableListing: true, ReliableLastModified: true }) return null;
        return S3SyncObjectStore.StrongSnapshotETag(own[0].ETag) is not null
            ? FingerprintSnapshotObjects(own) : null;
    }

    private string? ComputeRemoteSnapshotsFingerprint(
        IReadOnlyList<SyncObjectMetadata> snapshotObjects,
        S3SyncSettings settings,
        string localDeviceId)
    {
        var capabilities = ProviderCapabilities(settings);
        if (!capabilities.ReliableListing || !capabilities.ReliableLastModified)
            return null;

        return FingerprintSnapshotObjects(snapshotObjects
            .Where(item => !IsSnapshotKeyForDevice(item.Key, settings, localDeviceId))
            .OrderBy(item => item.Key, StringComparer.Ordinal));
    }

    private static string? FingerprintSnapshotObjects(IEnumerable<SyncObjectMetadata> objects)
    {
        var builder = new StringBuilder();
        foreach (var item in objects)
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
        // A local reset or one adopted during merge invalidates the held position.
        // Keep deferring the new position until the reader exits.
        if (previousBaseline is null || snapshot.ReadingDataReset != previousBaseline.ReadingDataReset)
            return;
        var baselineProgress = previousBaseline.Progress.FirstOrDefault(item => item.BookFileId == fileId);
        if (baselineProgress is not null)
            snapshot.Progress.Add(baselineProgress);
    }
}
