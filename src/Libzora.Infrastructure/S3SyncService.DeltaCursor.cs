using System.Security.Cryptography;
using System.Text.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    private sealed record DeltaRun(long Cursor, bool NeedsCheckpoint, bool ReadOwn,
        Dictionary<string, CloudDeltaChange> Latest);

    private static byte[] DeltaAnchor(CloudDeltaHead head) => SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { Domain = "libzora-v7-local-head", Head = head }, JsonOptions));

    private void RememberDeltaHead(S3SyncState state, CloudDeltaHead head, S3SyncSettings settings, ISyncObjectStore store)
    {
        state.DeltaHead = head;
        state.DeltaHeadETag = ((IOfficialCloudDeltaStore)store).SnapshotVersionTag(SnapshotKey(settings, head.Device));
        state.DeltaHeadSeal = ProtectPayloadForSync(DeltaAnchor(head), settings.EncryptionKey);
    }

    private async Task<DeltaRun> BeginDeltaRunAsync(ISyncObjectStore store, S3SyncSettings settings,
        S3SyncState state, IReadOnlyList<SyncObjectMetadata> objects, bool ownPresent, CancellationToken token)
    {
        if (store is not IOfficialCloudDeltaStore { DeltaProtocol: 7 } delta)
            throw new InvalidDataException("Official cloud requires protocol 7.");
        if (store is not ISyncSnapshotReferencesStore { SupportsSnapshotReferences: true }
            || delta.DeltaCursor < 0 || state.DeltaCursor > delta.DeltaCursor)
            throw new InvalidDataException("Cloud delta state is unavailable or has regressed.");
        if (delta.RestoreEpoch != await ReadLibraryEpochAsync(DeltaScope(settings), token))
            throw new InvalidOperationException(UiText.Get("云端书库已恢复，请在历史快照中应用云端版本。"));
        var cursor = delta.DeltaCursor;
        var latest = new Dictionary<string, CloudDeltaChange>(StringComparer.OrdinalIgnoreCase);
        var reset = state.DeltaCursor is null || state.LastUploadedSnapshot is null;
        var after = state.DeltaCursor ?? 0;
        while (!reset && after < cursor)
        {
            var page = await delta.ReadDeltaChangesAsync(after, token);
            // Never attach a newer feed to an older listing. A concurrent commit
            // invalidates this run; the next authorized pass obtains a fresh pair.
            if (page.Cursor <= after || page.Cursor > cursor || (page.ResetRequired && page.Cursor != cursor)) throw new SyncConflictException(UiText.Get("云端引用或上传已变化，请重新同步后再回收。"));
            reset = page.ResetRequired;
            if (reset) latest.Clear();
            if (!reset)
            {
                var sequence = after;
                foreach (var change in page.Changes)
                {
                    if (change.Sequence != ++sequence) throw new InvalidDataException("Invalid cloud change sequence.");
                    if (change.Deleted && !change.Key.StartsWith(settings.Prefix + "/devices/", StringComparison.Ordinal))
                    {
                        // The server also journals reclaimed objects, not only heads.
                        state.KnownUploadedBlobKeys.Remove(change.Key);
                        continue;
                    }
                    if (!TryReadSnapshotDeviceId(settings, change.Key, out var device)
                        || (!change.Deleted && !Guid.TryParseExact(change.CommitId, "N", out _)))
                        throw new InvalidDataException("Invalid cloud change sequence.");
                    latest[device] = change;
                }
                if (sequence != page.Cursor) throw new InvalidDataException("Incomplete cloud change sequence.");
                after = page.Cursor;
                if (after < cursor) continue;
                foreach (var (device, change) in latest)
                {
                    var present = device == state.DeviceId ? ownPresent : objects.Any(item => item.Key == change.Key);
                    if (present == change.Deleted) throw new SyncConflictException(UiText.Get("云端引用或上传已变化，请重新同步后再回收。"));
                }
            }
        }
        var localHead = state.DeltaHead;
        if (localHead is not null)
        {
            ValidateDeltaHead(localHead, settings, state.DeviceId);
            // Do not append a new-key segment to an old-key chain, even when
            // this device is the only peer and no peer download would run.
            if (state.DeltaHeadSeal is not { Length: > 0 and < 1024 } seal
                || !CryptographicOperations.FixedTimeEquals(UnprotectPayloadWithCache(seal, settings.EncryptionKey), DeltaAnchor(localHead)))
                throw new InvalidDataException("Cloud delta baseline authentication failed.");
        }
        var ownKey = SnapshotKey(settings, state.DeviceId);
        var observedTag = objects.FirstOrDefault(item => item.Key == ownKey)?.ETag ?? delta.SnapshotVersionTag(ownKey);
        // Listing and feed are separate reads. A newer self head must be
        // merged even if its publication has not appeared in this feed yet.
        var ownChanged = ownPresent && (string.IsNullOrEmpty(observedTag)
                || observedTag.StartsWith("W/", StringComparison.OrdinalIgnoreCase) || state.DeltaHeadETag != observedTag)
            || latest.TryGetValue(state.DeviceId, out var own)
            && (own.Deleted || own.CommitId != localHead?.Segments[^1].Id);
        // An interrupted publication, remote purge or feed expiry can put the
        // device's cloud head ahead of its disk baseline. Merge it before writing.
        var readOwn = ownPresent && (reset || ownChanged || localHead is null);
        var checkpoint = reset || ownChanged || !ownPresent || localHead is null;
        if (checkpoint)
        {
            state.DeltaHead = null;
            state.DeltaHeadETag = null;
            state.DeltaHeadSeal = null;
            state.LocalProof = null;
            // An expired cursor cannot prove that remote files still exist.
            // Rebuild presence evidence before publishing another checkpoint.
            if (reset && state.DeltaCursor is not null) state.KnownUploadedBlobKeys.Clear();
        }
        if (checkpoint || latest.Keys.Any(device => device != state.DeviceId))
            state.LastRemoteSnapshotsFingerprint = null;
        return new(cursor, checkpoint, readOwn, latest);
    }

    private static void ValidateDeltaFeed(DeltaRun? run, IReadOnlyList<S3SyncSnapshot> snapshots, string deviceId)
    {
        if (run is null) return;
        foreach (var (device, change) in run.Latest)
        {
            if (change.Deleted || (device == deviceId && !run.ReadOwn)) continue;
            if (!snapshots.Any(snapshot => snapshot.DeviceId == device
                    && snapshot.PublishedDeltaHead?.Segments[^1].Id == change.CommitId))
                throw new InvalidDataException("Cloud head does not match the change feed.");
        }
    }

    private async Task ConfirmIdleDeltaAsync(S3SyncState state, DeltaRun? run, CancellationToken token)
    {
        if (run is null) return;
        if (state.DeltaCursor != run.Cursor)
        {
            state.DeltaCursor = run.Cursor;
            await SaveStateMetadataOnlyAsync(state, token);
        }
    }
}
