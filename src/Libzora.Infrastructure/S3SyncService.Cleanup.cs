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
        CancellationToken cancellationToken)
    {
        // Official cloud bills listing/control traffic. Audit at most daily, but
        // an explicit terminal purge always runs immediately. This is maintenance,
        // never an authorization or a reason to infer a remote deletion.
        if (settings.Provider == SyncProvider.OfficialCloud && state.LastRemoteCleanupAt is { } last
            && DateTimeOffset.UtcNow >= last && DateTimeOffset.UtcNow - last < TimeSpan.FromDays(1)
            && (await ReadPendingTerminalPurgesAsync(cancellationToken)).Count == 0) return null;

        // Unknown data may reference blobs or encode deletion semantics we do
        // not understand. Leave retention/compaction to a reader that does.
        if (HasForwardCompatibleData(localSnapshot)
            || downloadedRemoteSnapshots.Any(HasForwardCompatibleData)) return null;
        // A provider may return a partial listing without failing. Never turn
        // that into snapshot retirement or object deletion.
        if (!ProviderCapabilities(settings).ReliableListing) return null;

        if (client is ISyncRevisionedCleanupStore { SupportsRevisionedCleanup: true } revStore)
        {
            return await CleanupRevisionPinnedRemoteStorageAsync(
                client, revStore, settings, storageIdentity, localDeviceId,
                localSnapshot, state, downloadedRemoteSnapshots, cancellationToken);
        }

        IReadOnlyList<SyncObjectMetadata> deviceObjects;
        try
        {
            deviceObjects = await client.ListObjectsAsync(
                $"{settings.Prefix}/devices/",
                cancellationToken);
        }
        catch (SyncListingUnavailableException)
        {
            return null;
        }

        var snapshotsByDevice = BuildSnapshotsByDevice(downloadedRemoteSnapshots, localDeviceId);
        var localId = NormalizeDeviceId(localDeviceId);
        var deletedSnapshots = new HashSet<string>(StringComparer.Ordinal);
        var cleanupErrors = new List<string>();
        var retiredBefore = DateTimeOffset.UtcNow - RetiredDeviceSnapshotRetention;

        foreach (var remoteObject in deviceObjects
                     .Where(item => item.Key.EndsWith("/snapshot.bin", StringComparison.OrdinalIgnoreCase)
                         && item.LastModified is { } modified
                         && modified <= retiredBefore)
                     .OrderBy(item => item.LastModified))
        {
            cancellationToken.ThrowIfCancellationRequested();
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

            try
            {
                await client.DeleteAsync(remoteObject.Key, cancellationToken);
                deletedSnapshots.Add(remoteObject.Key);
                snapshotsByDevice.Remove(snapshotDeviceId);
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException or AmazonS3Exception or TimeoutException)
            {
                cleanupErrors.Add(exception.Message);
            }
        }

        var retainedSnapshots = snapshotsByDevice.Values.Append(localSnapshot).ToArray();
        await CompactTombstonesIfNeededAsync(client, settings, localSnapshot, state, retainedSnapshots, cancellationToken);

        retainedSnapshots = snapshotsByDevice.Values.Append(localSnapshot).ToArray();
        var referencedBlobKeys = CollectReferencedBlobKeys(settings, retainedSnapshots);

        IReadOnlyList<SyncObjectMetadata> blobObjects;
        try
        {
            var listed = new List<SyncObjectMetadata>();
            foreach (var prefix in BlobPrefixes(settings))
                listed.AddRange(await client.ListObjectsAsync(prefix, cancellationToken));
            blobObjects = listed;
        }
        catch (SyncListingUnavailableException)
        {
            return cleanupErrors.Count == 0
                ? null
                : UiText.Get("已清理部分远端快照，但对象清理失败：{0}", string.Join("; ", cleanupErrors.Distinct()));
        }

        // Persist invalidation before deleting, including an uncertain/partially
        // acknowledged batch, so a later retry can never skip a removed blob.
        var purgeCandidates = CollectReclaimCandidateBlobKeys(settings, await ReadPendingTerminalPurgesAsync(cancellationToken),
            blobObjects, referencedBlobKeys);
        var orphanCutoff = DateTimeOffset.UtcNow - UnreferencedBlobRetention;
        await ForgetUploadedBlobKeysAsync(state, purgeCandidates.Concat(blobObjects.Where(blob =>
            !referencedBlobKeys.Contains(blob.Key) && blob.LastModified <= orphanCutoff).Select(blob => blob.Key)), cancellationToken);

        var immediatelyDeletedKeys = await ReclaimTerminallyPurgedBlobsAsync(
            client, settings, blobObjects, referencedBlobKeys, cleanupErrors, cancellationToken);

        var orphanBefore = DateTimeOffset.UtcNow - UnreferencedBlobRetention;
        foreach (var blob in blobObjects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (immediatelyDeletedKeys.Contains(blob.Key)
                || referencedBlobKeys.Contains(blob.Key)
                || blob.LastModified is not { } modified
                || modified > orphanBefore)
                continue;
            try
            {
                await client.DeleteAsync(blob.Key, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException or AmazonS3Exception or TimeoutException)
            {
                cleanupErrors.Add(exception.Message);
            }
        }

        if (client is S3SyncObjectStore s3Store)
        {
            try
            {
                await s3Store.CleanupIncompleteMultipartUploadsAsync(
                    TimeSpan.FromDays(180),
                    cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException or AmazonS3Exception or TimeoutException)
            {
                cleanupErrors.Add(exception.Message);
            }
        }

        if (cleanupErrors.Count == 0 && settings.Provider == SyncProvider.OfficialCloud)
        {
            state.KnownUploadedBlobKeys.IntersectWith(blobObjects.Select(blob => blob.Key));
            state.LastRemoteCleanupAt = DateTimeOffset.UtcNow;
            await SaveStateAsync(state, cancellationToken);
        }
        return cleanupErrors.Count == 0
            ? null
            : UiText.Get("远端清理未完成：{0}", string.Join("; ", cleanupErrors.Distinct()));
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
        CancellationToken cancellationToken)
    {
        var initialSnapshots = BuildSnapshotsByDevice(downloadedRemoteSnapshots, localDeviceId);
        await CompactTombstonesIfNeededAsync(
            client, settings, localSnapshot, state,
            initialSnapshots.Values.Append(localSnapshot).ToArray(),
            cancellationToken);

        var pendingPurges = await ReadPendingTerminalPurgesAsync(cancellationToken);
        var localId = NormalizeDeviceId(localDeviceId);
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
            if (!HasCandidateRevisionDeletions(settings, localId, localSnapshot, initialSnapshots,
                    deviceObjects, blobObjects, pendingPurges))
            {
                await MarkTerminalPurgesReclaimedIfNoDeletesNeededAsync(
                    settings, pendingPurges, new HashSet<string>(StringComparer.Ordinal), cancellationToken);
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
            EnforceTerminalPurgeFence(freshRemotes, MergeTerminalPurges([localSnapshot], freshRemotes));

            (deviceObjects, blobObjects) = PartitionRevisionedObjects(after.Objects, devicePrefix, blobPrefixes);
            var freshSnapshotsByDevice = BuildSnapshotsByDevice(freshRemotes, localDeviceId);
            initialSnapshots = freshSnapshotsByDevice;

            var retiredSnapshotKeys = FindSubsumedRetiredSnapshotKeys(
                settings, localId, localSnapshot, deviceObjects, freshSnapshotsByDevice);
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
                return null;
            }

            try
            {
                await ForgetUploadedBlobKeysAsync(state, keysToDelete, cancellationToken);
                await revStore.DeleteBatchIfRevisionAsync(keysToDelete, after.Revision, cancellationToken);
                if (pendingPurges.Count > 0)
                    await MarkTerminalPurgesReclaimedAsync(settings, pendingPurges, new HashSet<string>(StringComparer.Ordinal), cancellationToken);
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

    private async Task ForgetUploadedBlobKeysAsync(S3SyncState state, IEnumerable<string> keys, CancellationToken token)
    {
        var changed = false;
        foreach (var key in keys) changed |= state.KnownUploadedBlobKeys.Remove(key);
        if (changed) await SaveStateAsync(state, token);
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
                     .Where(item => item.Key.EndsWith("/snapshot.bin", StringComparison.OrdinalIgnoreCase)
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
        await SaveStateAsync(state, cancellationToken);
        using (await AppDataProcessLock.AcquireAsync(_paths, cancellationToken))
            await ClearRecordedDeletionTimesThroughAsync(compactedWatermark, cancellationToken);
        await UploadSnapshotAsync(client, settings, localSnapshot, cancellationToken);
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
        if (targets.Count == 0) return false;
        if (HasForwardCompatibleData(candidate)) return false;
        var targetLiveRows = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        var tombstoneVersions = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            foreach (var (key, version) in GetSnapshotEntityVersions(target))
                if (!targetLiveRows.TryGetValue(key, out var existing) || version > existing)
                    targetLiveRows[key] = version;
            foreach (var tombstone in target.Tombstones ?? [])
            {
                var key = VersionKey(tombstone.EntityType, tombstone.Key);
                if (!tombstoneVersions.TryGetValue(key, out var existing) || tombstone.DeletedAt > existing)
                    tombstoneVersions[key] = tombstone.DeletedAt;
            }
        }

        foreach (var entity in SyncEntities)
        {
            var byKey = targets.SelectMany(entity.Rows)
                .GroupBy(row => row.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
            foreach (var source in entity.Rows(candidate))
            {
                if (byKey.TryGetValue(source.Key, out var alternatives)
                    && alternatives.Any(target => target.Version >= source.Version
                        && SnapshotRowsEqual(target.Value, source.Value))) continue;
                if (!source.DeletionKeys.Any(key => tombstoneVersions.TryGetValue(key, out var deletedAt)
                    && deletedAt >= source.Version)) return false;
            }
        }

        foreach (var tombstone in candidate.Tombstones ?? [])
        {
            var key = VersionKey(tombstone.EntityType, tombstone.Key);
            if (tombstoneVersions.TryGetValue(key, out var deletedAt) && deletedAt >= tombstone.DeletedAt) continue;
            if (targetLiveRows.TryGetValue(key, out var liveVersion) && liveVersion > tombstone.DeletedAt) continue;
            return false;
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
                DeviceId: NormalizeKnownDeviceId(snapshot.DeviceId),
                tombstone.DeletedAt)))
            .Where(item => item.DeletedAt > existingWatermark)
            .GroupBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (versions.Length == 0) return existingWatermark;

        var commonKeys = versions
            .Where(group => group.Select(item => item.DeviceId).Distinct(StringComparer.OrdinalIgnoreCase).Count() == snapshots.Count
                && snapshots.All(snapshot => !ContainsEntityAtOrBefore(
                    snapshot,
                    group.Key,
                    group.Max(item => item.DeletedAt))))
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
