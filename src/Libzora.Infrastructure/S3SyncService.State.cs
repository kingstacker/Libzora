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
/// Validation, state and baseline persistence.
/// </summary>
public sealed partial class S3SyncService : ISyncService
{
    private S3SyncSettings NormalizeTransferSettings(S3SyncSettings settings)
    {
        // Check before migration: an explicit removed provider must never use
        // credentials left over from a previously configured S3 connection.
        if (settings.Provider == SyncProvider.AccountServer)
            throw new InvalidOperationException(MemberEntitlements.AccountCloudRequirement);
        var normalized = S3SyncSettings.Normalize(settings);
        if (_providers.TryGet(normalized, out var factory))
        {
            if (factory is ISyncProviderValidator validator)
                normalized = validator.Normalize(normalized);
            if (factory is ISyncProviderAccountBinding binding)
                normalized = binding.BindAccount(normalized);
        }
        return normalized;
    }

    private static string? ValidateWithProvider(S3SyncSettings settings, ISyncProviderFactory factory) =>
        settings.Validate() ?? (factory is ISyncProviderValidator validator ? validator.Validate(settings) : null);

    private void ThrowIfInvalid(S3SyncSettings settings)
    {
        var validation = settings.Validate();
        if (validation is not null)
            throw new InvalidOperationException(validation);
        if (!_providers.TryGet(settings, out var factory))
            throw new NotSupportedException(UiText.Get("当前平台不支持此同步方式。"));
        if (factory is ISyncProviderValidator validator && validator.Validate(settings) is { } providerError)
            throw new InvalidOperationException(providerError);
    }

    private static string NormalizeDeviceId(string deviceId) =>
        Guid.TryParse(deviceId, out var parsed)
            ? parsed.ToString("N")
            : Guid.NewGuid().ToString("N");

    private static string NormalizeKnownDeviceId(string? deviceId) =>
        Guid.TryParse(deviceId, out var parsed)
            ? parsed.ToString("N")
            : (deviceId ?? string.Empty).Trim();

    private bool SameRemoteDirectory(S3SyncSettings left, S3SyncSettings right) =>
        left.Provider == right.Provider
        && string.Equals(left.EffectiveProviderId, right.EffectiveProviderId, StringComparison.OrdinalIgnoreCase)
        && left.Prefix == right.Prefix
        && left.AccountRegion == right.AccountRegion
        && _providers.TryGet(left, out var factory)
        && factory.IsSameRemoteDirectory(left, right);

    private string BuildStorageIdentity(S3SyncSettings settings) =>
        (_dataRegion is { } region ? "region:" + AccountRegions.Slug(region) + "|" : "")
        + (_settingsStore.IsAccountScoped ? "account:" + S3SyncSettingsStore.ProfileIdentity(
            settings.AccountRegion, settings.AccountServerUrl, settings.AccountUserId) + "|" : "")
        + _providers.Get(settings).BuildStorageIdentity(settings);

    private SyncProviderCapabilities ProviderCapabilities(S3SyncSettings settings) =>
        _providers.Get(settings).Descriptor.Capabilities;

    private int EffectiveConcurrency(S3SyncSettings settings)
    {
        var requested = Math.Max(1, settings.ConcurrentRequests);
        return ProviderCapabilities(settings).MaxConcurrentRequests is { } limit && limit > 0
            ? Math.Min(requested, limit)
            : requested;
    }

    private int EffectiveDownloadConcurrency(S3SyncSettings settings) =>
        ProviderCapabilities(settings).MaxConcurrentDownloads is { } limit && limit > 0
            ? limit : EffectiveConcurrency(settings);

    private string? _statePartition;
    private string StateDirectory => _statePartition is null ? _paths.Data
        : Path.Combine(_paths.Data, "sync-account-state", _statePartition);
    private string StatePath => Path.Combine(StateDirectory, "s3-sync-state.json");
    private string BaselinePath => Path.Combine(StateDirectory, "s3-sync-baseline.json.gz");

    // All callers hold the sync gate. Baselines, tombstones and badge caches
    // must not follow a different account, even for the same S3/WebDAV target.
    private void SelectStatePartition(string storageIdentity)
    {
        var partition = _settingsStore.IsAccountScoped && storageIdentity.Length > 0
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(storageIdentity))).ToLowerInvariant() : null;
        if (_statePartition == partition) return;
        _statePartition = partition;
        _baselineHash = null;
        _savedBaselineSnapshot = null;
        _badgeState = null;
        _badgeIndex = null;
        _baselineDocument = null;
        lock (_replayBases) _replayBases.Clear();
    }
    private sealed record BaselineDocument(string Path, string Hash, LocalFileChangeStamp Stamp, byte[] Json);
    private BaselineDocument? _baselineDocument;
    internal int BaselineCacheHits { get; private set; }
    private string? _baselineHash;
    private S3SyncSnapshot? _savedBaselineSnapshot;
    internal int BaselineSerializationCount { get; private set; }
    internal int StateWriteCount { get; private set; }

    private sealed class BadgeIndex(S3SyncState state, string deviceId, string storageIdentity)
    {
        public S3SyncState State { get; } = state;
        public string DeviceId { get; } = deviceId;
        public string StorageIdentity { get; } = storageIdentity;
        public Dictionary<Guid, S3SyncBook> Books { get; } = state.LastUploadedSnapshot!.Books.ToDictionary(book => book.Id);
        public ILookup<Guid, S3SyncBookFile> Files { get; } = state.LastUploadedSnapshot!.Files.ToLookup(file => file.BookId);
        public HashSet<Guid> RemoteBooks { get; } = (state.RemoteBookIds ?? [])
            .Select(id => Guid.TryParse(id, out var parsed) ? parsed : (Guid?)null)
            .Where(id => id is not null).Select(id => id!.Value).ToHashSet();
        public HashSet<string> RemoteHashes { get; } = (state.RemoteOnlyFileHashes ?? [])
            .Where(IsSha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
    private volatile BadgeIndex? _badgeIndex;

    private (string Device, string Storage, long StateLength, long StateModified,
        long BaselineLength, long BaselineModified, S3SyncState State)? _badgeState;

    private async Task<S3SyncState> LoadBadgeStateAsync(string deviceId, string storageIdentity, CancellationToken token)
    {
        SelectStatePartition(storageIdentity);
        var stateInfo = new FileInfo(StatePath);
        var baselineInfo = new FileInfo(BaselinePath);
        var stateLength = stateInfo.Exists ? stateInfo.Length : -1;
        var stateModified = stateInfo.Exists ? stateInfo.LastWriteTimeUtc.Ticks : 0;
        var baselineLength = baselineInfo.Exists ? baselineInfo.Length : -1;
        var baselineModified = baselineInfo.Exists ? baselineInfo.LastWriteTimeUtc.Ticks : 0;
        if (_badgeState is { } cache && cache.Device == deviceId && cache.Storage == storageIdentity
            && cache.StateLength == stateLength && cache.StateModified == stateModified
            && cache.BaselineLength == baselineLength && cache.BaselineModified == baselineModified)
            return cache.State;
        var state = await LoadStateAsync(deviceId, storageIdentity, token);
        _badgeState = (deviceId, storageIdentity,
            stateLength, stateModified, baselineLength, baselineModified, state);
        return state;
    }

    private async Task<S3SyncState> LoadStateAsync(
        string deviceId,
        string storageIdentity,
        CancellationToken cancellationToken)
    {
        SelectStatePartition(storageIdentity);
        var statePath = StatePath;
        var baselinePath = BaselinePath;
        var expectedIdentity = storageIdentity;
        if (!File.Exists(statePath) && _settingsStore.IsAccountScoped)
        {
            var legacy = (await _settingsStore.LoadLegacyAsync(cancellationToken)).Settings;
            // Read an old baseline only with a complete original owner binding
            // and this exact provider/target. Never claim an unbound history.
            if (legacy.AccountUserId != Guid.Empty && legacy.AccountServerUrl.Length > 0
                && _providers.TryGet(legacy, out var factory) && BuildStorageIdentity(legacy) == storageIdentity)
            {
                statePath = Path.Combine(_paths.Data, "s3-sync-state.json");
                baselinePath = Path.Combine(_paths.Data, "s3-sync-baseline.json.gz");
                expectedIdentity = (_dataRegion is { } region ? "region:" + AccountRegions.Slug(region) + "|" : "")
                    + factory.BuildStorageIdentity(legacy);
            }
        }
        if (!File.Exists(statePath))
            return new S3SyncState { DeviceId = deviceId, StorageIdentity = storageIdentity };

        try
        {
            await using var stream = new FileStream(
                statePath,
                FileMode.Open,
                FileAccess.Read,
                // Allow an in-flight SaveStateAsync replacement on Windows.
                FileShare.Read | FileShare.Delete,
                81920,
                useAsync: true);
            var state = await JsonSerializer.DeserializeAsync<S3SyncState>(stream, JsonOptions, cancellationToken)
                ?? new S3SyncState();
            if (!string.Equals(state.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(state.StorageIdentity, expectedIdentity, StringComparison.Ordinal))
            {
                return new S3SyncState { DeviceId = deviceId, StorageIdentity = storageIdentity };
            }

            state.StorageIdentity = storageIdentity;
            state.KnownUploadedBlobKeys = new(state.KnownUploadedBlobKeys ?? [], StringComparer.OrdinalIgnoreCase);
            state.Tombstones ??= [];
            state.RemoteBookIds ??= [];
            state.RemoteOnlyFileHashes ??= [];
            state.LocalFilePaths ??= [];
            state.LocalCoverPaths ??= [];
            state.LocalDeletionTimes ??= [];
            state.LocalReadingMaterialCoverPaths ??= [];
            state.LocalTrashFilePaths ??= [];
            state.LocalTrashCoverPaths ??= [];
            _baselineHash = null;
            _savedBaselineSnapshot = null;
            // The baseline is stored separately so the frequently rewritten
            // state file stays small. Older state files still carry the
            // snapshot inline; keep that as a fallback.
            if (state.LastUploadedSnapshot is null)
                state.LastUploadedSnapshot = await LoadBaselineAsync(state.BaselineHash, cancellationToken, baselinePath);
            if (state.LastUploadedSnapshot is null)
                state.SnapshotWatermark = null;
            if (state.LastUploadedSnapshot is { } previous)
            {
                previous.PublishedDeltaHead = state.DeltaHead;
                previous.LocalMutationRevision = state.LocalSnapshotRevision;
                previous.LocalMutationEpoch = state.LocalSnapshotEpoch;
                previous.DeferredProgressBookFileId = state.DeferredProgressBookFileId;
                foreach (var book in previous.ReadingMaterialBooks)
                    book.LocalCoverPath = state.LocalReadingMaterialCoverPaths.GetValueOrDefault(book.Id);
                foreach (var (key, path) in state.LocalTrashFilePaths) previous.LocalTrashFilePaths[key] = path;
                foreach (var (key, path) in state.LocalTrashCoverPaths) previous.LocalTrashCoverPaths[key] = path;
                previous.LocalFilePaths.Clear();
                foreach (var (id, path) in state.LocalFilePaths)
                    previous.LocalFilePaths[id] = path;
                previous.LocalCoverPaths.Clear();
                foreach (var (id, path) in state.LocalCoverPaths)
                    previous.LocalCoverPaths[id] = path;
                previous.LocalDeletionTimes = new Dictionary<string, DateTimeOffset>(
                    state.LocalDeletionTimes, StringComparer.OrdinalIgnoreCase);
            }
            return state;
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidDataException)
        {
            return new S3SyncState { DeviceId = deviceId, StorageIdentity = storageIdentity };
        }
    }

    private async Task<S3SyncSnapshot?> LoadBaselineAsync(string? expectedHash, CancellationToken cancellationToken, string baselinePath)
    {
        if (!File.Exists(baselinePath)) return null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stamp = LocalFileChangeStamps?.Read(baselinePath);
            byte[] json;
            if (stamp is { Exists: true } && _baselineDocument is { } cached
                && cached.Path == baselinePath && cached.Stamp == stamp && cached.Hash == expectedHash)
            {
                // Never hand out mutable instances across separate merge passes.
                json = cached.Json;
                BaselineCacheHits++;
            }
            else
            {
                await using var file = new FileStream(baselinePath, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, 81920, useAsync: true);
                await using var gzip = new GZipStream(file, CompressionMode.Decompress);
                await using var limited = new SnapshotReadLimitStream(gzip, MaxSnapshotBytes);
                using var buffer = new MemoryStream();
                await limited.CopyToAsync(buffer, cancellationToken);
                json = buffer.ToArray();
                // State and baseline are replaced separately; reject a torn pair.
                if (Convert.ToHexString(SHA256.HashData(json)) != expectedHash) return null;
                _baselineDocument = stamp is { Exists: true } && json.Length <= MaxReplayCacheBytes
                    && stamp == LocalFileChangeStamps?.Read(baselinePath)
                    ? new(baselinePath, expectedHash, stamp, json) : null;
            }
            var snapshot = JsonSerializer.Deserialize<S3SyncSnapshot>(json, JsonOptions);
            if (snapshot is not null)
            {
                AdoptLegacyRatingFields(snapshot);
                _baselineHash = expectedHash;
                _savedBaselineSnapshot = snapshot;
            }
            return snapshot;
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidDataException)
        {
            return null;
        }
    }

    private Task SaveStateAsync(S3SyncState state, CancellationToken cancellationToken) =>
        SaveStateCoreAsync(state, cancellationToken, baselineUnchanged: false);

    private Task SaveStateMetadataOnlyAsync(S3SyncState state, CancellationToken cancellationToken) =>
        SaveStateCoreAsync(state, cancellationToken, baselineUnchanged: true);

    private async Task SaveStateCoreAsync(
        S3SyncState state,
        CancellationToken cancellationToken,
        bool baselineUnchanged)
    {
        _paths.EnsureDirectories();
        SelectStatePartition(state.StorageIdentity);
        Directory.CreateDirectory(StateDirectory);
        var snapshot = state.LastUploadedSnapshot;
        state.BaselineHash = await SaveBaselineAsync(
            snapshot, state.BaselineHash, baselineUnchanged, cancellationToken);
        if (state.LocalProof is { BindBaselineOnSave: true } proof)
        {
            proof.BaselineHash = state.BaselineHash ?? string.Empty;
            proof.BindBaselineOnSave = false;
        }
        if (snapshot is null) state.LocalProof = null;

        // Keep the frequently rewritten state file small; the full baseline
        // lives in its own gzipped file and is restored by LoadStateAsync.
        state.LastUploadedSnapshot = null;
        try
        {
            StateWriteCount++;
            var temporaryPath = StatePath + ".tmp";
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                81920,
                useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, state, JsonOptions, cancellationToken);
            }
            await MoveFileWithRetryAsync(temporaryPath, StatePath, cancellationToken);
        }
        finally
        {
            state.LastUploadedSnapshot = snapshot;
        }
        _badgeState = null;
        _badgeIndex = snapshot is not null
            ? new BadgeIndex(state, state.DeviceId, state.StorageIdentity)
            : null;
    }

    private async Task<string?> SaveBaselineAsync(
        S3SyncSnapshot? snapshot,
        string? expectedHash,
        bool baselineUnchanged,
        CancellationToken cancellationToken)
    {
        if (snapshot is null)
        {
            TryDeleteBaseline();
            _baselineHash = null;
            _savedBaselineSnapshot = null;
            return null;
        }

        if (baselineUnchanged
            && expectedHash is not null
            && string.Equals(expectedHash, _baselineHash, StringComparison.Ordinal)
            && ReferenceEquals(snapshot, _savedBaselineSnapshot)
            && File.Exists(BaselinePath))
            return expectedHash;

        BaselineSerializationCount++;
        var json = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
        var hash = Convert.ToHexString(SHA256.HashData(json));
        if (string.Equals(_baselineHash, hash, StringComparison.Ordinal) && File.Exists(BaselinePath))
        {
            _savedBaselineSnapshot = snapshot;
            return hash;
        }

        var temporaryPath = BaselinePath + ".tmp";
        await using (var file = new FileStream(
            temporaryPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            81920,
            useAsync: true))
        await using (var gzip = new GZipStream(file, CompressionLevel.Optimal, leaveOpen: true))
        {
            await gzip.WriteAsync(json, cancellationToken);
        }
        await MoveFileWithRetryAsync(temporaryPath, BaselinePath, cancellationToken);
        _baselineHash = hash;
        _savedBaselineSnapshot = snapshot;
        return hash;
    }

    private void TryDeleteBaseline()
    {
        _baselineDocument = null;
        try
        {
            if (File.Exists(BaselinePath)) File.Delete(BaselinePath);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        _savedBaselineSnapshot = null;
    }
}
