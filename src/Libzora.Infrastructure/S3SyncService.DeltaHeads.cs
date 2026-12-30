using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

internal sealed record CloudDeltaSegment(string Id, string Key, string CipherHash, int Bytes);
internal sealed record CloudDeltaHead(string Scope, string Device, DateTimeOffset CreatedAt,
    string ContentHash, CloudDeltaSegment[] Segments, long Epoch = 0);

public sealed partial class S3SyncService
{
    private const string DeltaHeadField = "libzoraDeltaHead";
    private const int MaxDeltaSegments = 16;
    private const int MaxDeltaReplayBytes = 16 * 1024 * 1024;
    private sealed record ReplayBase(CloudDeltaSegment[] Prefix, byte[] SealedSnapshot);
    private readonly Dictionary<(string Scope, string Device), ReplayBase> _replayBases = new();
    private const int MaxReplayCacheBytes = 16 * 1024 * 1024;
    private long _segmentsDecoded;
    internal long DeltaSegmentsDecoded => Interlocked.Read(ref _segmentsDecoded);

    private static string DeltaScope(S3SyncSettings settings)
    {
        if (settings.Provider != SyncProvider.OfficialCloud || settings.AccountRegion != AccountRegion.International
            || settings.AccountUserId == Guid.Empty || string.IsNullOrEmpty(settings.AccountServerUrl)
            || string.IsNullOrWhiteSpace(settings.EncryptionKey))
            throw new InvalidDataException("Invalid cloud delta scope.");
        // Unlike the local state partition, the scope must be identical on all
        // devices, including a read-only export into an isolated library.
        var binding = FormattableString.Invariant($"libzora/v7/international/{settings.AccountServerUrl.TrimEnd('/')}/{settings.AccountUserId:N}/{settings.OfficialCloudGeneration}/{settings.Prefix}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(binding)));
    }

    private static void ValidateDeltaHead(CloudDeltaHead head, S3SyncSettings settings, string device)
    {
        if (head.Epoch < 0 || head.Scope != DeltaScope(settings) || head.Device != device || !IsSha256(head.ContentHash)
            || head.Segments is not { Length: > 0 and <= MaxDeltaSegments })
            throw new InvalidDataException("Invalid encrypted device manifest.");
        var prefix = settings.Prefix + "/objects/encrypted/";
        var ids = new HashSet<string>(StringComparer.Ordinal);
        long bytes = 0;
        foreach (var segment in head.Segments)
        {
            if (segment is null || segment.Id is not { Length: 32 } || !Guid.TryParseExact(segment.Id, "N", out _)
                || !ids.Add(segment.Id) || !IsSha256(segment.CipherHash) || segment.Bytes is < 48 or > (int)MaxSnapshotBytes
                || segment.Key is null || !segment.Key.StartsWith(prefix, StringComparison.Ordinal)
                || segment.Key[prefix.Length..].Split('/') is not [var ns, var name] || !IsSha256(ns) || !IsSha256(name))
                throw new InvalidDataException("Invalid encrypted segment reference.");
            bytes += segment.Bytes;
        }
        if (bytes > MaxSnapshotBytes + MaxDeltaReplayBytes) throw new InvalidDataException("Cloud delta replay exceeds limit.");
    }

    private static IOfficialCloudDeltaStore RequireCloudDeltaStore(ISyncObjectStore store) =>
        store is IOfficialCloudDeltaStore { DeltaProtocol: 7 } delta ? delta
            : throw new InvalidDataException(UiText.Get("官方云服务未提供同步协议 v7，已停止同步。"));

    private static InvalidDataException InvalidCloudManifest(Exception? cause = null) =>
        new(UiText.Get("云端设备快照缺少有效的 v7 清单，已停止同步。"), cause);

    private async Task<S3SyncSnapshot> ResolveCloudHeadAsync(ISyncObjectStore store, S3SyncSettings settings,
        string key, S3SyncSnapshot envelope, CancellationToken token, bool historical = false)
    {
        if (settings.Provider != SyncProvider.OfficialCloud) return envelope;
        var delta = RequireCloudDeltaStore(store);
        if (envelope.Version != 7)
            throw new InvalidDataException(UiText.Get("云端存在不受支持的设备快照版本，已停止同步。官方云仅支持 v7 快照。"));
        if (envelope.MinimumReaderVersion != 7 || envelope.ExtensionData is not { Count: 1 }
            || !envelope.ExtensionData.TryGetValue(DeltaHeadField, out var manifest)
            || !TryReadSnapshotDeviceId(settings, key, out var device) || device != envelope.DeviceId)
            throw InvalidCloudManifest();
        CloudDeltaHead head;
        try
        {
            head = manifest.Deserialize<CloudDeltaHead>(JsonOptions) ?? throw new InvalidDataException();
            ValidateDeltaHead(head, settings, device);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            throw InvalidCloudManifest(error);
        }
        if (!historical && head.Epoch != delta.RestoreEpoch)
            throw new InvalidDataException("Cloud restore epoch does not match the authenticated head.");
        // Reuse only an exact prefix of this authenticated chain. The cached
        // bytes are sealed under the sync key and yield a fresh mutable object.
        ReplayBase? cached;
        lock (_replayBases) _replayBases.TryGetValue((head.Scope, device), out cached);
        S3SyncSnapshot? snapshot = null;
        var start = 0;
        if (cached is not null && head.Segments.AsSpan().StartsWith(cached.Prefix))
        {
            try
            {
                snapshot = await DecodeSnapshotAsync(cached.SealedSnapshot, settings.EncryptionKey, token);
                start = cached.Prefix.Length;
            }
            catch (InvalidDataException) { /* Key rotation: revalidate the chain from its checkpoint. */ }
        }
        var parent = start == 0 ? string.Empty : head.Segments[start - 1].Id;
        foreach (var segment in head.Segments.Skip(start))
        {
            token.ThrowIfCancellationRequested();
            var bytes = await ReadDeltaSegmentAsync(store, head.Scope, segment, token);
            snapshot = DecodeCloudDelta(snapshot, bytes, settings.EncryptionKey, head.Scope, device, parent, segment.Id);
            Interlocked.Increment(ref _segmentsDecoded);
            ValidateSnapshotCompatibility(snapshot);
            ReaderReadingDataReset.Validate(snapshot.ReadingDataReset);
            parent = segment.Id;
        }
        if (snapshot is null || snapshot.DeviceId != device || snapshot.CreatedAt != head.CreatedAt
            || SnapshotContentHash(snapshot) != head.ContentHash)
            throw new InvalidDataException("Cloud delta chain does not match the authenticated head.");
        if (start != head.Segments.Length)
        {
            var compressed = await CompressSnapshotAsync(snapshot, token);
            if (compressed.Length < MaxReplayCacheBytes / 2)
            {
                var sealedSnapshot = ProtectPayloadForSync(compressed, settings.EncryptionKey);
                lock (_replayBases)
                {
                    var slot = (head.Scope, device);
                    _replayBases.Remove(slot);
                    while (_replayBases.Count >= 8 || _replayBases.Values.Sum(entry => entry.SealedSnapshot.Length)
                           + sealedSnapshot.Length > MaxReplayCacheBytes)
                        _replayBases.Remove(_replayBases.Keys.First());
                    _replayBases[slot] = new(head.Segments.ToArray(), sealedSnapshot);
                }
            }
        }
        snapshot.PublishedDeltaHead = head;
        return snapshot;
    }

    // Cache only sealed immutable segments. A cache hit never bypasses the
    // authenticated head, ciphertext digest, chain or scope checks.
    private async Task<byte[]> ReadDeltaSegmentAsync(ISyncObjectStore store, string scope,
        CloudDeltaSegment segment, CancellationToken token)
    {
        var path = Path.Combine(SnapshotCacheDirectory, SnapshotCacheStem(scope, segment.Key) + "-delta.bin");
        bool Valid(byte[] bytes) => bytes.Length == segment.Bytes && Convert.ToHexString(SHA256.HashData(bytes)) == segment.CipherHash;
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length == segment.Bytes)
            {
                var cached = await File.ReadAllBytesAsync(path, token);
                if (Valid(cached)) return cached;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var data = await DownloadObjectBytesAsync(store, segment.Key, token);
        if (!Valid(data)) throw new InvalidDataException("Cloud delta segment is missing or corrupt.");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(SnapshotCacheDirectory);
            await File.WriteAllBytesAsync(temp, data, token);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        finally { TryDeleteTemporaryFile(temp); }
        return data;
    }

    private async Task<CloudDeltaHead> StageDeltaHeadAsync(ISyncObjectStore store, S3SyncSettings settings,
        S3SyncSnapshot snapshot, S3SyncState? state, CancellationToken token)
    {
        var scope = DeltaScope(settings);
        var parent = state?.DeltaHead;
        S3SyncSnapshot? previous = null;
        if (parent is not null && parent.Epoch == ((IOfficialCloudDeltaStore)store).WriteEpoch && parent.Segments.Length < MaxDeltaSegments
            && parent.Segments.Skip(1).Sum(x => (long)x.Bytes) < MaxDeltaReplayBytes
            && state!.LastUploadedSnapshot is { } baseline && parent.ContentHash == state.LastSnapshotContentHash
            && !HasForwardCompatibleData(baseline) && !HasForwardCompatibleData(snapshot))
        {
            ValidateDeltaHead(parent, settings, snapshot.DeviceId);
            // SQLite capture may reuse row instances. Never diff against a
            // mutated view or a synthetic timestamp from a no-upload pass.
            if (SnapshotContentHash(baseline) == parent.ContentHash)
            {
                previous = baseline;
            }
        }
        var pendingPath = DeltaOutboxPath(scope, snapshot.DeviceId);
        var anchor = parent?.Segments[^1].Id;
        if (state is not null && await ResumeDeltaOutboxAsync(store, settings, pendingPath, parent, previous, snapshot, state.LastRemoteSnapshotsFingerprint, token) is { } pending)
            return pending;
        var id = Guid.NewGuid().ToString("N");
        var savedTime = previous?.CreatedAt;
        byte[] data;
        try
        {
            if (previous is not null) previous.CreatedAt = parent!.CreatedAt;
            data = EncodeCloudDelta(previous, snapshot, settings.EncryptionKey, scope,
                previous is null ? "" : parent!.Segments[^1].Id, id);
        }
        finally { if (previous is not null) previous.CreatedAt = savedTime!.Value; }
        if (previous is not null && parent!.Segments.Skip(1).Sum(x => (long)x.Bytes) + data.Length > MaxDeltaReplayBytes)
        {
            previous = null;
            data = EncodeCloudDelta(null, snapshot, settings.EncryptionKey, scope, "", id);
        }
        EnsureSnapshotSize(data.Length);
        var digest = Convert.ToHexString(SHA256.HashData(data));
        var segment = new CloudDeltaSegment(id, BlobKey(settings, digest), digest, data.Length);
        var head = new CloudDeltaHead(scope, snapshot.DeviceId, snapshot.CreatedAt, SnapshotContentHash(snapshot),
            previous is null ? [segment] : [.. parent!.Segments, segment], ((IOfficialCloudDeltaStore)store).WriteEpoch);
        ValidateDeltaHead(head, settings, snapshot.DeviceId);
        if (state is not null)
            await SaveDeltaOutboxAsync(pendingPath, anchor, head, data, settings.EncryptionKey, snapshot, state.LastRemoteSnapshotsFingerprint, token);
        using var stream = new MemoryStream(data, writable: false);
        await store.PutAsync(segment.Key, stream, "application/octet-stream", token);
        return head;
    }

    private static S3SyncSnapshot DeltaEnvelope(CloudDeltaHead head) => new()
    {
        Version = 7, MinimumReaderVersion = 7, DeviceId = head.Device, CreatedAt = head.CreatedAt,
        ExtensionData = new() { [DeltaHeadField] = JsonSerializer.SerializeToElement(head, JsonOptions) }
    };
}
