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
/// Remote storage cleanup and retention.
/// </summary>
public sealed partial class S3SyncService : ISyncService
{
    private const int MaxRevisionCleanupAttempts = 2;

    private async Task<string?> CleanupRemoteStorageAsync(
        ISyncObjectStore client,
        S3SyncSettings settings,
        string storageIdentity,
        string localDeviceId,
        S3SyncSnapshot localSnapshot,
        S3SyncState state,
        IReadOnlyList<S3SyncSnapshot> downloadedRemoteSnapshots,
        CancellationToken cancellationToken,
        bool metadataFirst = false,
        Action<string>? reportRetention = null)
    {
        async Task<string?> RetainedFilesAsync()
        {
            if ((await ReadPendingTerminalPurgesAsync(cancellationToken)).Count == 0) return null;
            var notice = UiText.Get("当前云存储不支持安全回收，已保留远端文件；清空回收站不会释放这部分云端空间。");
            // S3 and WebDAV have completed the logical deletion. Retrying cannot
            // add atomic reclamation support to the store.
            if (reportRetention is null || settings.Provider is not (SyncProvider.S3 or SyncProvider.WebDav))
                return notice;
            reportRetention(notice);
            return null;
        }

        // Unknown data may reference blobs or encode deletion semantics we do
        // not understand. Leave retention/compaction to a reader that does.
        if (HasForwardCompatibleData(localSnapshot)
            || downloadedRemoteSnapshots.Any(HasForwardCompatibleData)) return null;
        // A provider may return a partial listing without failing. Never turn
        // that into snapshot retirement or object deletion.
        if (!ProviderCapabilities(settings).ReliableListing)
            return await RetainedFilesAsync();

        if (client is ISyncRevisionedCleanupStore { SupportsRevisionedCleanup: true } revStore)
        {
            return await CleanupRevisionPinnedRemoteStorageAsync(
                client, revStore, settings, storageIdentity, localDeviceId,
                localSnapshot, state, downloadedRemoteSnapshots, cancellationToken, metadataFirst);
        }

        // An individual object's ETag cannot guard references in other objects.
        // Even a second LIST leaves a publish/delete race. Keep logical purges,
        // but never retire snapshots or delete shared blobs without atomic CAS.
        if (settings.Provider == SyncProvider.OfficialCloud)
        {
            var now = DateTimeOffset.UtcNow;
            if (state.LastRemoteCleanupAt is { } last && now >= last && now - last < TimeSpan.FromDays(1))
                return null;
            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var prefix in BlobPrefixes(settings))
                    present.UnionWith((await client.ListObjectsAsync(prefix, cancellationToken)).Select(item => item.Key));
            }
            catch (SyncListingUnavailableException) { return null; }
            state.KnownUploadedBlobKeys.IntersectWith(present);
            state.LastRemoteCleanupAt = now;
            await SaveStateMetadataOnlyAsync(state, cancellationToken);
        }
        if (client is ISyncMultipartCleanupStore { SupportsMultipartCleanup: true } multipart)
            await multipart.CleanupIncompleteMultipartUploadsAsync($"{settings.Prefix}/", TimeSpan.FromDays(180), cancellationToken);
        return await RetainedFilesAsync();
    }

    private async Task<string?> CleanupRevisionPinnedRemoteStorageAsync(
        ISyncObjectStore client,
        ISyncRevisionedCleanupStore revStore,
        S3SyncSettings settings,
        string storageIdentity,
        string localDeviceId,
        S3SyncSnapshot localSnapshot,
        S3SyncState state,
        IReadOnlyList<S3SyncSnapshot> downloadedRemoteSnapshots,
        CancellationToken cancellationToken,
        bool metadataFirst = false)
    {
        var initialSnapshots = BuildSnapshotsByDevice(downloadedRemoteSnapshots, localDeviceId);
        var pendingPurges = await ReadPendingTerminalPurgesAsync(cancellationToken);
        var localId = NormalizeDeviceId(localDeviceId);
        if (!metadataFirst)
        {
            var now = DateTimeOffset.UtcNow;
            var retentionCutoff = now - TimeSpan.FromDays(365);
            var retainedSnapshots = initialSnapshots.Values.Append(localSnapshot).ToArray();
            var existingWatermark = retainedSnapshots
                .Select(snapshot => snapshot.TombstonesPrunedBefore ?? DateTimeOffset.MinValue)
                .DefaultIfEmpty(DateTimeOffset.MinValue)
                .Max();
            var hasCompactionCandidate = retainedSnapshots.Any(snapshot =>
                (snapshot.Tombstones ?? []).Any(tombstone =>
                    tombstone.DeletedAt > existingWatermark && tombstone.DeletedAt <= retentionCutoff));
            if (!IsRemoteCleanupDue(state, now) && pendingPurges.Count == 0 && !hasCompactionCandidate)
                return null;
            await CompactTombstonesIfNeededAsync(
                client, settings, localSnapshot, state,
                retainedSnapshots,
                cancellationToken);
        }
        var rootPrefix = $"{settings.Prefix}/";
        var devicePrefix = $"{settings.Prefix}/devices/";
        var blobPrefixes = BlobPrefixes(settings).ToArray();

        for (var attempt = 0; attempt < MaxRevisionCleanupAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SyncVersionedListing before;
            try
            {
                before = await revStore.ListObjectsWithRevisionAsync(rootPrefix, cancellationToken);
            }
            catch (SyncListingUnavailableException)
            {
                return null;
            }

            var (deviceObjects, blobObjects) = PartitionRevisionedObjects(before.Objects, devicePrefix, blobPrefixes);
            var needsPeerRead = metadataFirst
                && (deviceObjects.Any(item => !IsSnapshotKeyForDevice(item.Key, settings, localId)
                        && item.LastModified <= DateTimeOffset.UtcNow - RetiredDeviceSnapshotRetention)
                    || (localSnapshot.Tombstones ?? []).Any(item =>
                        item.DeletedAt <= DateTimeOffset.UtcNow - TimeSpan.FromDays(365)));
            if (!needsPeerRead && !HasCandidateRevisionDeletions(settings, localId, localSnapshot, initialSnapshots,
                    deviceObjects, blobObjects, pendingPurges))
            {
                await MarkTerminalPurgesReclaimedIfNoDeletesNeededAsync(
                    settings, pendingPurges, new HashSet<string>(StringComparer.Ordinal), cancellationToken);
                await StampRemoteCleanupCompletedAsync(state, cancellationToken);
                return null;
            }

            IReadOnlyList<S3SyncSnapshot> freshRemotes;
            SyncVersionedListing after;
            try
            {
                // Always bypass the timestamp cache so sub-second updates on another device cannot look cached.
                freshRemotes = await DownloadRemoteSnapshotsAsync(
                    client, settings, deviceObjects, storageIdentity, localDeviceId,
                    skipOwnSnapshot: true, progress: null, cancellationToken, bypassSnapshotCache: true);
                after = await revStore.ListObjectsWithRevisionAsync(rootPrefix, cancellationToken);
            }
            catch (SyncListingUnavailableException)
            {
                return null;
            }

            if (!string.Equals(before.Revision, after.Revision, StringComparison.Ordinal))
                continue;
            if (freshRemotes.Any(HasForwardCompatibleData))
                return null;
            InitializeBlobNamingSession(settings, state, freshRemotes, createIfMissing: false);
            if (metadataFirst)
            {
                var previousWatermark = localSnapshot.TombstonesPrunedBefore;
                await CompactTombstonesIfNeededAsync(client, settings, localSnapshot, state,
                    freshRemotes.Append(localSnapshot).ToArray(), cancellationToken);
                // Compaction publishes a mutable snapshot and advances the
                // remote revision. Re-pin before any destructive operation.
                if (previousWatermark != localSnapshot.TombstonesPrunedBefore) continue;
            }
            var purges = MergeTerminalPurges([localSnapshot], freshRemotes);
            var purgeBookIds = purges.Select(purge => purge.BookId).ToHashSet();
            var wholeBookPurgeIds = purges
                .Where(purge => purge.BookFileId is null)
                .Select(purge => purge.BookId)
                .ToHashSet();
            var purgeFileIds = purges
                .Where(purge => purge.BookFileId is not null)
                .Select(purge => purge.BookFileId!.Value)
                .ToHashSet();
            (deviceObjects, blobObjects) = PartitionRevisionedObjects(after.Objects, devicePrefix, blobPrefixes);
            // The purge fence mutates snapshots in place. Keep pinned heads intact for
            // reference accounting and never force an archive by correcting them.
            var protectedDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in deviceObjects)
                if (item.Protected && TryReadSnapshotDeviceId(settings, item.Key, out var protectedId))
                    protectedDevices.Add(protectedId);
            var mutablePeers = freshRemotes.Where(snapshot => !protectedDevices.Contains(snapshot.DeviceId)).ToArray();
            var affectedPeers = mutablePeers.Where(snapshot =>
                snapshot.Books.Any(book => purgeBookIds.Contains(book.Id))
                || snapshot.Files.Any(file => purgeBookIds.Contains(file.BookId)
                    && (wholeBookPurgeIds.Contains(file.BookId) || purgeFileIds.Contains(file.Id)))
                || (snapshot.TrashItems ?? []).Any(item => purgeBookIds.Contains(item.BookId)))
                .Select(snapshot => NormalizeKnownDeviceId(snapshot.DeviceId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var oldReferences = mutablePeers.ToDictionary(snapshot => snapshot.DeviceId,
                snapshot => CollectReferencedBlobKeys(settings, [snapshot]), StringComparer.OrdinalIgnoreCase);
            EnforceTerminalPurgeFence(mutablePeers, purges);
            if (client is ISyncSnapshotReferencesStore { SupportsSnapshotReferences: true })
            {
                // Re-encrypt the authenticated peer snapshot with only the terminal-purged
                // rows removed. Keep every unrelated row and field. Its own ETag condition
                // rejects a concurrently published restore/new book; a new list pins the result.
                var corrected = false;
                foreach (var remote in mutablePeers)
                    if (!oldReferences[remote.DeviceId].SetEquals(CollectReferencedBlobKeys(settings, [remote])))
                    {
                        remote.TerminalPurges = purges.ToArray();
                        await UploadSnapshotAsync(client, settings, remote, cancellationToken);
                        corrected = true;
                    }
                if (corrected) continue;
            }

            var freshSnapshotsByDevice = BuildSnapshotsByDevice(freshRemotes, localDeviceId);
            initialSnapshots = freshSnapshotsByDevice;

            var retiredSnapshotKeys = FindSubsumedRetiredSnapshotKeys(
                settings, localId, localSnapshot, deviceObjects, freshSnapshotsByDevice);
            // The newly published local snapshot carries the complete terminal-purge fence.
            // Retire a fully subsumed affected peer atomically, even if that peer is offline.
            foreach (var id in affectedPeers.Where(id => freshSnapshotsByDevice.ContainsKey(id)).ToArray())
                if (SnapshotIsSubsumed(freshSnapshotsByDevice[id], [localSnapshot]))
                {
                    retiredSnapshotKeys.Add(SnapshotKey(settings, id));
                    freshSnapshotsByDevice.Remove(id);
                }
            var retainedSnapshots = freshSnapshotsByDevice.Values.Append(localSnapshot).ToArray();
            var referencedBlobKeys = CollectReferencedBlobKeys(settings, retainedSnapshots);
            var purgedBlobKeys = CollectReclaimCandidateBlobKeys(settings, pendingPurges, blobObjects, referencedBlobKeys);
            var orphanBefore = DateTimeOffset.UtcNow - UnreferencedBlobRetention;
            var orphanBlobKeys = blobObjects
                .Where(blob => !referencedBlobKeys.Contains(blob.Key)
                    && !purgedBlobKeys.Contains(blob.Key)
                    && blob.LastModified is { } modified
                    && modified <= orphanBefore)
                .Select(blob => blob.Key)
                .ToArray();

            var keysToDelete = retiredSnapshotKeys
                .Concat(purgedBlobKeys)
                .Concat(orphanBlobKeys)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(key => key, StringComparer.Ordinal)
                .ToArray();

            if (keysToDelete.Length == 0)
            {
                await MarkTerminalPurgesReclaimedIfNoDeletesNeededAsync(
                    settings, pendingPurges, purgedBlobKeys, cancellationToken);
                await StampRemoteCleanupCompletedAsync(state, cancellationToken);
                return null;
            }

            try
            {
                await ForgetUploadedBlobKeysAsync(state, keysToDelete, cancellationToken);
                if (settings.Provider == SyncProvider.OfficialCloud)
                {
                    // Retire covered heads before releasing their exclusive blobs.
                    // Each conditional delete returns the revision for the next batch.
                    var revision = after.Revision;
                    var retiring = retiredSnapshotKeys.ToHashSet(StringComparer.Ordinal);
                    foreach (var batch in keysToDelete.OrderByDescending(retiring.Contains).Chunk(10_000))
                        revision = await revStore.DeleteBatchIfRevisionAsync(batch, revision, cancellationToken);
                }
                else await revStore.DeleteBatchIfRevisionAsync(keysToDelete, after.Revision, cancellationToken);
                if (pendingPurges.Count > 0)
                    await MarkTerminalPurgesReclaimedAsync(settings, pendingPurges, new HashSet<string>(StringComparer.Ordinal), cancellationToken);
                await StampRemoteCleanupCompletedAsync(state, cancellationToken);
                return null;
            }
            catch (SyncConflictException)
            {
                // Concurrent write changed the manifest revision; re-read snapshots on next attempt/sync without marking reclaimed.
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException or AmazonS3Exception or TimeoutException)
            {
                return UiText.Get("远端清理未完成：{0}", exception.Message);
            }
        }

        return null;
    }

    private async Task StampRemoteCleanupCompletedAsync(
        S3SyncState state,
        CancellationToken cancellationToken)
    {
        state.LastRemoteCleanupAt = DateTimeOffset.UtcNow;
        await SaveStateMetadataOnlyAsync(state, cancellationToken);
    }

    private async Task ForgetUploadedBlobKeysAsync(S3SyncState state, IEnumerable<string> keys, CancellationToken token)
    {
        var changed = false;
        foreach (var key in keys) changed |= state.KnownUploadedBlobKeys.Remove(key);
        if (changed) await SaveStateMetadataOnlyAsync(state, token);
    }

    private static (List<SyncObjectMetadata> DeviceObjects, List<SyncObjectMetadata> BlobObjects) PartitionRevisionedObjects(
        IReadOnlyList<SyncObjectMetadata> objects,
        string devicePrefix,
        string[] blobPrefixes)
    {
        var deviceObjects = new List<SyncObjectMetadata>();
        var blobObjects = new List<SyncObjectMetadata>();
        foreach (var item in objects)
        {
            if (item.Key.StartsWith(devicePrefix, StringComparison.Ordinal))
                deviceObjects.Add(item);
            else if (blobPrefixes.Any(prefix => item.Key.StartsWith(prefix, StringComparison.Ordinal)))
                blobObjects.Add(item);
        }
        return (deviceObjects, blobObjects);
    }

    private bool HasCandidateRevisionDeletions(
        S3SyncSettings settings,
        string localId,
        S3SyncSnapshot localSnapshot,
        Dictionary<string, S3SyncSnapshot> snapshotsByDevice,
        IReadOnlyList<SyncObjectMetadata> deviceObjects,
        IReadOnlyList<SyncObjectMetadata> blobObjects,
        IReadOnlyList<(string EntityKey, List<string> Hashes)> pendingPurges)
    {
        if (pendingPurges.Count > 0) return true;
        var workingSnapshots = new Dictionary<string, S3SyncSnapshot>(snapshotsByDevice, StringComparer.OrdinalIgnoreCase);
        if (FindSubsumedRetiredSnapshotKeys(settings, localId, localSnapshot, deviceObjects, workingSnapshots).Count > 0)
            return true;
        var referenced = CollectReferencedBlobKeys(settings, workingSnapshots.Values.Append(localSnapshot));
        if (CollectReclaimCandidateBlobKeys(settings, pendingPurges, blobObjects, referenced).Count > 0)
            return true;
        var orphanBefore = DateTimeOffset.UtcNow - UnreferencedBlobRetention;
        return blobObjects.Any(blob => !referenced.Contains(blob.Key) && blob.LastModified is { } modified && modified <= orphanBefore);
    }

    private Task MarkTerminalPurgesReclaimedIfNoDeletesNeededAsync(
        S3SyncSettings settings,
        IReadOnlyList<(string EntityKey, List<string> Hashes)> pendingPurges,
        ISet<string> skippedKeys,
        CancellationToken cancellationToken) =>
        pendingPurges.Count == 0
            ? Task.CompletedTask
            : MarkTerminalPurgesReclaimedAsync(settings, pendingPurges, skippedKeys, cancellationToken);

    private static Dictionary<string, S3SyncSnapshot> BuildSnapshotsByDevice(
        IReadOnlyList<S3SyncSnapshot> downloadedRemoteSnapshots,
        string localDeviceId) =>
        downloadedRemoteSnapshots
            .Where(snapshot => !string.Equals(
                NormalizeKnownDeviceId(snapshot.DeviceId),
                NormalizeDeviceId(localDeviceId),
                StringComparison.OrdinalIgnoreCase))
            .GroupBy(snapshot => NormalizeKnownDeviceId(snapshot.DeviceId), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(item => item.CreatedAt).First(), StringComparer.OrdinalIgnoreCase);

    private List<string> FindSubsumedRetiredSnapshotKeys(
        S3SyncSettings settings,
        string localId,
        S3SyncSnapshot localSnapshot,
        IReadOnlyList<SyncObjectMetadata> deviceObjects,
        Dictionary<string, S3SyncSnapshot> snapshotsByDevice)
    {
        var retiredBefore = DateTimeOffset.UtcNow - RetiredDeviceSnapshotRetention;
        var deletedSnapshots = new HashSet<string>(StringComparer.Ordinal);
        var retiredKeys = new List<string>();
        foreach (var remoteObject in deviceObjects
                     .Where(item => !item.Protected && item.Key.EndsWith("/snapshot.bin", StringComparison.OrdinalIgnoreCase)
                         && item.LastModified is { } modified
                         && modified <= retiredBefore)
                     .OrderBy(item => item.LastModified))
        {
            if (!TryReadSnapshotDeviceId(settings, remoteObject.Key, out var snapshotDeviceId)
                || string.Equals(snapshotDeviceId, localId, StringComparison.OrdinalIgnoreCase)
                || !snapshotsByDevice.TryGetValue(snapshotDeviceId, out var candidate))
                continue;

            var targets = snapshotsByDevice
                .Where(pair => !string.Equals(pair.Key, snapshotDeviceId, StringComparison.OrdinalIgnoreCase)
                    && !deletedSnapshots.Contains(SnapshotKey(settings, pair.Key)))
                .Select(pair => pair.Value)
                .Append(localSnapshot)
                .ToArray();
            if (!SnapshotIsSubsumed(candidate, targets)) continue;

            deletedSnapshots.Add(remoteObject.Key);
            snapshotsByDevice.Remove(snapshotDeviceId);
            retiredKeys.Add(remoteObject.Key);
        }
        return retiredKeys;
    }

    private HashSet<string> CollectReferencedBlobKeys(
        S3SyncSettings settings,
        IEnumerable<S3SyncSnapshot> retainedSnapshots)
    {
        var list = retainedSnapshots as IReadOnlyList<S3SyncSnapshot> ?? retainedSnapshots.ToArray();
        var referencedBlobKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var snapshot in list)
        {
            if (snapshot.PublishedDeltaHead is { } head)
                referencedBlobKeys.UnionWith(head.Segments.Select(segment => segment.Key));
            foreach (var hash in SyncEntities.SelectMany(entity => entity.Rows(snapshot))
                         .Select(row => row.BlobHash).Where(IsSha256))
                referencedBlobKeys.UnionWith(BlobKeys(settings, hash!));
        }
        referencedBlobKeys.UnionWith(CollectTrashReferencedBlobKeys(settings, list));
        return referencedBlobKeys;
    }

    private async Task CompactTombstonesIfNeededAsync(
        ISyncObjectStore client,
        S3SyncSettings settings,
        S3SyncSnapshot localSnapshot,
        S3SyncState state,
        IReadOnlyList<S3SyncSnapshot> retainedSnapshots,
        CancellationToken cancellationToken)
    {
        var compactedWatermark = GetTombstoneCompactionWatermark(retainedSnapshots);
        var existingWatermark = retainedSnapshots
            .Select(snapshot => snapshot.TombstonesPrunedBefore ?? DateTimeOffset.MinValue)
            .DefaultIfEmpty(DateTimeOffset.MinValue)
            .Max();
        if (compactedWatermark <= existingWatermark) return;

        localSnapshot.Tombstones = (localSnapshot.Tombstones ?? [])
            .Where(tombstone => tombstone.DeletedAt > compactedWatermark)
            .ToList();
        localSnapshot.TombstonesPrunedBefore = compactedWatermark;
        state.LastUploadedSnapshot = localSnapshot;
        state.Tombstones = localSnapshot.Tombstones;
        state.LocalProof = null;
        await SaveStateAsync(state, cancellationToken);
        using (await AppDataProcessLock.AcquireAsync(_paths, cancellationToken))
            await ClearRecordedDeletionTimesThroughAsync(compactedWatermark, cancellationToken);
        await UploadSnapshotAsync(client, settings, localSnapshot, cancellationToken);
        if (localSnapshot.PublishedDeltaHead is { } compacted)
        {
            RememberDeltaHead(state, compacted, settings, client);
            state.LastSnapshotContentHash = compacted.ContentHash;
            state.LastSnapshotUploadAt = DateTimeOffset.UtcNow;
            await SaveStateMetadataOnlyAsync(state, cancellationToken);
        }
    }

    private static bool TryReadSnapshotDeviceId(
        S3SyncSettings settings,
        string key,
        out string deviceId)
    {
        deviceId = string.Empty;
        var marker = $"{settings.Prefix}/devices/";
        const string suffix = "/snapshot.bin";
        if (!key.StartsWith(marker, StringComparison.OrdinalIgnoreCase)
            || !key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return false;
        var candidate = key[marker.Length..^suffix.Length];
        if (!Guid.TryParse(candidate, out var parsed)) return false;
        deviceId = parsed.ToString("N");
        return true;
    }

    private static bool SnapshotIsSubsumed(
        S3SyncSnapshot candidate,
        IReadOnlyList<S3SyncSnapshot> targets)
    {
        if (HasForwardCompatibleData(candidate) || targets.Any(HasForwardCompatibleData)) return false;
        // A stale device cannot acknowledge a reset, its live rows or its deletions.
        if (candidate.ReadingDataReset is not null || candidate.Progress.Count != 0 || candidate.ReadingStats.Count != 0
            || (candidate.Tombstones ?? []).Any(item => IsResetReadingEntity(item.EntityType)))
            targets = targets.Where(target => target.ReadingDataReset == candidate.ReadingDataReset).ToArray();
        if (targets.Count == 0) return false;
        if (candidate.TombstonesPrunedBefore is { } floor
            && !targets.Any(target => target.TombstonesPrunedBefore >= floor)) return false;
        if ((candidate.BlobNamingSalts ?? []).Except(targets.SelectMany(target => target.BlobNamingSalts ?? []),
                StringComparer.OrdinalIgnoreCase).Any() || !SettingsAreSubsumed(candidate, targets)) return false;

        var tombstones = BuildTombstoneIndex(targets.SelectMany(target =>
            FilterReadingTombstones(target.Tombstones ?? [], target.ReadingDataReset)));
        if (!TrashAndPurgesAreSubsumed(candidate, targets, tombstones)) return false;
        var targetLiveRows = new Dictionary<string, SyncEntityRow[]>(StringComparer.OrdinalIgnoreCase);

        foreach (var entity in SyncEntities)
        {
            var byKey = targets.SelectMany(entity.Rows)
                .GroupBy(row => row.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
            if (entity.TrackDeletion && candidate.Tombstones is { Count: > 0 })
                foreach (var (key, rows) in byKey) targetLiveRows[VersionKey(entity.Type, key)] = rows;
            foreach (var source in entity.Rows(candidate))
            {
                if (byKey.TryGetValue(source.Key, out var alternatives)
                    && alternatives.Any(target => target.Version >= source.Version
                        && SnapshotRowsEqual(target.Value, source.Value))) continue;
                if (!source.DeletionKeys.Any(key => tombstones.TryGetValue(key, out var deletion)
                    && deletion.DeletedAt >= source.Version && S3SyncVersion.Compare(deletion.SyncVersion, deletion.DeletedAt,
                        ((S3SyncVersionedData)source.Value).SyncVersion, source.Version) >= 0)) return false;
            }
        }

        foreach (var tombstone in candidate.Tombstones ?? [])
        {
            if (IsResetReadingEntity(tombstone.EntityType) && tombstone.ReadingDataResetId != candidate.ReadingDataReset?.Id)
                return false;
            var key = VersionKey(tombstone.EntityType, NormalizeTombstoneKey(tombstone.EntityType, tombstone.Key));
            if (tombstones.TryGetValue(key, out var deletion) && deletion.DeletedAt >= tombstone.DeletedAt
                && S3SyncVersion.Compare(deletion.SyncVersion, deletion.DeletedAt, tombstone.SyncVersion, tombstone.DeletedAt) >= 0) continue;
            if (targetLiveRows.TryGetValue(key, out var rows) && rows.Any(row => row.Version > tombstone.DeletedAt
                && S3SyncVersion.IsNewer(((S3SyncVersionedData)row.Value).SyncVersion, row.Version,
                    tombstone.SyncVersion, tombstone.DeletedAt))) continue;
            return false;
        }
        return true;
    }

    private static bool TrashAndPurgesAreSubsumed(S3SyncSnapshot candidate, IReadOnlyList<S3SyncSnapshot> targets,
        IReadOnlyDictionary<string, S3SyncTombstone> tombstones)
    {
        if (candidate.TerminalPurges is not { Length: > 0 } && candidate.TrashItems is not { Length: > 0 }) return true;
        var purges = targets.SelectMany(target => target.TerminalPurges ?? [])
            .ToLookup(item => item.EntityKey, StringComparer.OrdinalIgnoreCase);
        foreach (var purge in candidate.TerminalPurges ?? [])
        {
            // A normal tombstone is not a permanent fence. Retain the complete
            // set of reclamation candidates even when a newer purge exists.
            var matches = purges[purge.EntityKey].Where(item => item.BookId == purge.BookId
                && item.BookFileId == purge.BookFileId).ToArray();
            if (!matches.Any(item => item.PurgedAt >= purge.PurgedAt)
                || purge.CandidateBlobHashes.Except(matches.SelectMany(item => item.CandidateBlobHashes),
                    StringComparer.OrdinalIgnoreCase).Any()) return false;
        }

        var trash = targets.SelectMany(target => target.TrashItems ?? []).ToLookup(item => item.Id);
        foreach (var item in candidate.TrashItems ?? [])
        {
            // Moving a book to trash also emits a book tombstone. That alone
            // cannot cover the last copy of its restorable files and metadata.
            if (trash[item.Id].Any(other => SnapshotRowsEqual(item, other))
                || IsTombstoned(tombstones, "trash", item.Id, item.DeletedAt, item.SyncVersion)
                || purges[VersionKey("book", item.BookId)].Any(p => p.BookId == item.BookId && p.BookFileId is null)
                || item.BookFileId is { } fileId && purges[VersionKey("file", fileId)]
                    .Any(p => p.BookId == item.BookId && p.BookFileId == fileId)) continue;
            return false;
        }
        return true;
    }

    private static bool SettingsAreSubsumed(S3SyncSnapshot candidate, IReadOnlyList<S3SyncSnapshot> targets)
    {
        if (candidate.Settings is not { } source) return true;
        if (!targets.Any(target => target.Settings is { } settings
                && (settings.AppUpdatedAt ?? settings.UpdatedAt) >= (source.AppUpdatedAt ?? source.UpdatedAt))) return false;
        // Decoded but no longer emitted: do not discard a peer's unique legacy configuration.
        if (source.Ai is not null && !targets.Any(target => target.Settings is { Ai: not null } settings
                && (settings.AiUpdatedAt ?? settings.UpdatedAt) >= (source.AiUpdatedAt ?? source.UpdatedAt)
                && SnapshotRowsEqual(source.Ai, settings.Ai))) return false;
        if (source.KindleEmail is not null && !targets.Any(target => target.Settings is { KindleEmail: not null } settings
                && (settings.KindleEmailUpdatedAt ?? settings.UpdatedAt) >= (source.KindleEmailUpdatedAt ?? source.UpdatedAt)
                && SnapshotRowsEqual(source.KindleEmail, settings.KindleEmail))) return false;

        // Aggregate timestamps can advance on unrelated edits. Compare each
        // complete portable group with the same value-bound clock used by merge.
        foreach (var group in PreferenceGroups)
        {
            if (group.Digest(source.App) is not { } digest)
            {
                if (source.AppFieldVersions?.ContainsKey(group.Name) == true) return false;
                continue;
            }
            var stamp = ReadStamp(source, group.Name, digest, candidate.DeviceId);
            if (!targets.Any(target =>
            {
                if (target.Settings is not { } settings || group.Digest(settings.App) is not { } other) return false;
                var current = ReadStamp(settings, group.Name, other, target.DeviceId);
                // Defaults at the clock floor are not edits; the originating
                // device may differ even when every portable value agrees.
                if (S3SyncVersion.PhysicalTicks(current.Version, default) == 0)
                    return other == digest && S3SyncVersion.PhysicalTicks(stamp.Version, default) == 0;
                return current == stamp || string.CompareOrdinal(current.Version, stamp.Version) > 0;
            })) return false;
        }
        return true;
    }

    private static DateTimeOffset GetTombstoneCompactionWatermark(
        IReadOnlyList<S3SyncSnapshot> snapshots)
    {
        var existingWatermark = snapshots
            .Select(snapshot => snapshot.TombstonesPrunedBefore ?? DateTimeOffset.MinValue)
            .DefaultIfEmpty(DateTimeOffset.MinValue)
            .Max();
        var retentionCutoff = DateTimeOffset.UtcNow - TimeSpan.FromDays(365);
        var versions = snapshots
            .SelectMany(snapshot => (snapshot.Tombstones ?? []).Select(tombstone => (
                Key: VersionKey(tombstone.EntityType, tombstone.Key),
                ResetId: IsResetReadingEntity(tombstone.EntityType) ? tombstone.ReadingDataResetId : null,
                DeviceId: NormalizeKnownDeviceId(snapshot.DeviceId),
                tombstone.DeletedAt)))
            .Where(item => item.DeletedAt > existingWatermark)
            .GroupBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (versions.Length == 0) return existingWatermark;

        var versionIndices = snapshots.Select(SnapshotEntityVersionIndex.Build).ToArray();
        var commonKeys = versions
            .Where(group =>
            {
                // The watermark is global. A mixed-generation key must keep
                // every deletion until the retained heads agree on its reset.
                var resetId = group.First().ResetId;
                if (group.Any(item => item.ResetId != resetId)
                    || group.Select(item => item.DeviceId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != snapshots.Count)
                    return false;
                var deletedAt = group.Max(item => item.DeletedAt);
                return versionIndices.All(index => !index.ContainsEntityAtOrBefore(group.Key, deletedAt));
            })
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var oldestUnreplicated = versions
            .Where(group => !commonKeys.Contains(group.Key))
            .Select(group => group.Min(item => item.DeletedAt))
            .Where(date => date <= retentionCutoff)
            .DefaultIfEmpty(retentionCutoff.AddTicks(1))
            .Min();
        var upperBound = oldestUnreplicated <= retentionCutoff
            ? oldestUnreplicated.AddTicks(-1)
            : retentionCutoff;
        var safeCommonVersions = versions
            .Where(group => commonKeys.Contains(group.Key))
            .Select(group => group.Max(item => item.DeletedAt))
            .Where(date => date <= upperBound)
            .ToArray();
        if (safeCommonVersions.Length == 0) return existingWatermark;
        return Max(existingWatermark, safeCommonVersions.Max());
    }
}
