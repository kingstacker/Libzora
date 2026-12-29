using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    // The journal remains the durable source of truth. This extra sealed spool
    // keeps an immutable object key and commit ID stable across interrupted PUTs.
    private sealed record DeltaOutbox(string? Parent, CloudDeltaHead Head, long? Revision, string? Epoch, string? Peers);

    private string DeltaOutboxPath(string scope, string device) =>
        Path.Combine(SnapshotCacheDirectory, SnapshotCacheStem(scope, device) + "-outbox.bin");

    private async Task UploadSnapshotWithCommitRetryAsync(ISyncObjectStore store, S3SyncSettings settings,
        S3SyncSnapshot snapshot, S3SyncState state, bool allowReclamation, CancellationToken token)
    {
        try
        {
            await UploadSnapshotAsync(store, settings, snapshot, token, allowReclamation, state);
        }
        catch (SyncConflictException error) when (settings.Provider == SyncProvider.OfficialCloud
            && error.InnerException is OfficialCloudQaObjectStore.DeltaCommitAlreadyUsedException)
        {
            // The encrypted segment authenticates the ID. Rebuild it and its
            // references exactly once, retaining the store's original ETag fence.
            File.Delete(DeltaOutboxPath(DeltaScope(settings), snapshot.DeviceId));
            snapshot.PublishedDeltaHead = null;
            await UploadSnapshotAsync(store, settings, snapshot, token, allowReclamation, state);
        }
    }

    private async Task SaveDeltaOutboxAsync(string path, string? parent, CloudDeltaHead head,
        byte[] ciphertext, string encryptionKey, S3SyncSnapshot current, string? peers, CancellationToken token)
    {
        var header = ProtectPayloadForSync(JsonSerializer.SerializeToUtf8Bytes(new DeltaOutbox(parent, head, current.LocalMutationRevision, current.LocalMutationEpoch, peers), JsonOptions), encryptionKey);
        var length = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, header.Length);
        Directory.CreateDirectory(SnapshotCacheDirectory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 128 * 1024, useAsync: true))
            {
                await output.WriteAsync(length, token);
                await output.WriteAsync(header, token);
                await output.WriteAsync(ciphertext, token);
                await output.FlushAsync(token);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { TryDeleteTemporaryFile(temp); }
    }

    private async Task<CloudDeltaHead?> ResumeDeltaOutboxAsync(ISyncObjectStore store, S3SyncSettings settings,
        string path, CloudDeltaHead? parent, S3SyncSnapshot? baseline, S3SyncSnapshot current, string? peers, CancellationToken token)
    {
        if (!File.Exists(path)) return null;
        CloudDeltaHead head;
        byte[] data;
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                128 * 1024, useAsync: true);
            var length = new byte[sizeof(int)];
            await file.ReadExactlyAsync(length, token);
            var size = BinaryPrimitives.ReadInt32LittleEndian(length);
            if (size is < 48 or > 65536) return null;
            var header = new byte[size];
            await file.ReadExactlyAsync(header, token);
            var pending = JsonSerializer.Deserialize<DeltaOutbox>(UnprotectPayloadWithCache(header, settings.EncryptionKey), JsonOptions);
            if (pending?.Head is null || pending.Parent != parent?.Segments[^1].Id) return null;
            head = pending.Head;
            ValidateDeltaHead(head, settings, current.DeviceId);
            var last = head.Segments[^1];
            if (file.Length - file.Position != last.Bytes
                || BlobKey(settings, last.CipherHash) != last.Key) return null;
            data = new byte[last.Bytes];
            await file.ReadExactlyAsync(data, token);
            if (Convert.ToHexString(SHA256.HashData(data)) != last.CipherHash) return null;
            if (head.ContentHash != SnapshotContentHash(current))
            {
                // Retrying the same durable edit reassigns its logical clock.
                // Recover those stamps only when both inputs are unchanged and
                // the resulting entire document matches the sealed commit.
                if (pending.Revision is null || pending.Revision != current.LocalMutationRevision
                    || pending.Epoch != current.LocalMutationEpoch || pending.Peers is null || pending.Peers != peers)
                    return null;
                var previous = head.Segments.Length == 1 ? null : baseline;
                if (head.Segments.Length > 1 && (previous is null || parent is null
                    || !head.Segments.AsSpan(0, head.Segments.Length - 1).SequenceEqual(parent.Segments))) return null;
                var time = previous?.CreatedAt;
                S3SyncSnapshot staged;
                try
                {
                    if (previous is not null) previous.CreatedAt = parent!.CreatedAt;
                    staged = DecodeCloudDelta(previous, data, settings.EncryptionKey, head.Scope, current.DeviceId,
                        previous is null ? "" : parent!.Segments[^1].Id, last.Id);
                }
                finally { if (previous is not null) previous.CreatedAt = time!.Value; }
                if (!RestoreStagedVersions(current, staged, head.ContentHash)) return null;
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or CryptographicException)
        {
            // Only the disposable local spool is recoverable. Remote errors
            // below must propagate without advancing state or changing IDs.
            return null;
        }
        using var stream = new MemoryStream(data, writable: false);
        await store.PutAsync(head.Segments[^1].Key, stream, "application/octet-stream", token);
        return head;
    }

    private bool RestoreStagedVersions(S3SyncSnapshot current, S3SyncSnapshot staged, string expected)
    {
        var undo = new List<(ISyncVersionedRow Row, string? Version)>();
        var match = false;
        try
        {
            foreach (var entity in SyncEntities)
            {
                var versions = entity.Rows(staged).ToDictionary(row => row.Key,
                    row => (row.Value as ISyncVersionedRow)?.SyncVersion, StringComparer.Ordinal);
                foreach (var row in entity.Rows(current))
                    if (row.Value is ISyncVersionedRow value && versions.TryGetValue(row.Key, out var version)
                        && version != value.SyncVersion)
                    {
                        undo.Add((value, value.SyncVersion));
                        value.SyncVersion = version;
                    }
            }
            match = SnapshotContentHash(current) == expected;
            return match;
        }
        finally
        {
            if (!match) foreach (var (row, version) in undo) row.SyncVersion = version;
        }
    }
}
