using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Amazon.S3;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    private const int LocalProofVersion = 2;
    public ILocalFileChangeStampSource? LocalFileChangeStamps { get; init; }
    private HashSet<string>? _localFilesRequiringVerification;
    private readonly ConcurrentDictionary<string, S3SyncLocalFileProof> _localFileObservations = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    internal int LocalSnapshotCaptureCount { get; private set; }
    internal int SnapshotContentHashCount { get; private set; }
    private long _localFileHashCount, _localFileReadBytes;
    internal long LocalFileHashCount => Interlocked.Read(ref _localFileHashCount);
    internal long LocalFileReadBytes => Interlocked.Read(ref _localFileReadBytes);
    private enum LocalProofCheck { Unavailable, Verified, Changed }
    private sealed record LocalFileTarget(string Kind, string Key, string RelativePath,
        string AbsolutePath, string? ExpectedHash, bool AllowMissing);
    private static readonly StringComparer LocalFilePathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static string ComputeSyncedSettingsDigest(S3SyncAppSettings app) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(app, JsonOptions))).ToLowerInvariant();

    private async Task<string?> TryReadCurrentSettingsDigestAsync(CancellationToken token)
    {
        try
        {
            using var lease = await SettingsWriteLock.AcquireAsync(_paths, token);
            return ComputeSyncedSettingsDigest(ProjectAppSettings(AppSettings.Normalize(await _appSettingsStore.LoadAsync(token))));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private async Task<LocalProofCheck> VerifyLocalStateProofAsync(S3SyncState state,
        LocalSyncPreflight preflight, CancellationToken token)
    {
        if (state.LocalProof is not { } proof || state.LastUploadedSnapshot is not { } baseline
            || proof.Version != LocalProofVersion || proof.Files is null
            || proof.DeviceId != state.DeviceId || proof.StorageIdentity != state.StorageIdentity
            || string.IsNullOrEmpty(proof.BaselineHash) || proof.BaselineHash != state.BaselineHash
            || string.IsNullOrEmpty(proof.SnapshotContentHash) || proof.SnapshotContentHash != state.LastSnapshotContentHash
            || baseline.Layouts.Any(row => row.NeedsTypographyCapture)
            || baseline.Settings?.App is null || HasForwardCompatibleData(baseline))
        {
            if (state.LastUploadedSnapshot is not { } savedBaseline) return LocalProofCheck.Unavailable;
            var fallbackTargets = BuildLocalFileTargets(savedBaseline, state);
            if (fallbackTargets is null) return LocalProofCheck.Unavailable;
            var fallbackFiles = await ObserveLocalFilesAsync(fallbackTargets, state.LocalProof?.Files ?? [], token);
            return fallbackFiles is not null && LocalFilesMatchTargets(fallbackTargets, fallbackFiles)
                ? LocalProofCheck.Unavailable : LocalProofCheck.Changed;
        }
        var changed = proof.DatabaseRevision != preflight.DatabaseRevision || proof.DatabaseEpoch != preflight.DatabaseEpoch
            || proof.SettingsDigest != await TryReadCurrentSettingsDigestAsync(token);
        var targets = BuildLocalFileTargets(baseline, state);
        if (targets is null) return LocalProofCheck.Unavailable;
        var observed = await ObserveLocalFilesAsync(targets, proof.Files, token);
        if (observed is null || !LocalFilesMatchTargets(targets, observed) || !LocalFileProofsEqual(proof.Files, observed))
            changed = true;
        // Fence writes that commit during file/stat checks, including delayed
        // progress. A later write remains outside this checkpoint for next pass.
        var after = await ReadLocalSyncPreflightAsync(token);
        changed |= after.DatabaseRevision != proof.DatabaseRevision || after.DatabaseEpoch != proof.DatabaseEpoch
            || after.PendingLocalCleanup > 0 || proof.SettingsDigest != await TryReadCurrentSettingsDigestAsync(token);
        // Keep the old file proofs even when DB/settings changed: they remain
        // useful content-cache evidence, not permission to skip the new rows.
        return changed ? LocalProofCheck.Changed : LocalProofCheck.Verified;
    }

    private async Task<S3SyncLocalProof?> TryBuildLocalProofAsync(S3SyncState state,
        S3SyncSnapshot snapshot, long? revision, CancellationToken token)
    {
        if (revision is not { } captured || snapshot.Settings?.App is null || HasForwardCompatibleData(snapshot)
            || state.PendingBlobNamingSalts is { Length: > 0 } || state.PendingAppVersions is { Count: > 0 }
            || string.IsNullOrEmpty(state.LastSnapshotContentHash)) return null;
        var settings = ComputeSyncedSettingsDigest(snapshot.Settings.App);
        if (settings != await TryReadCurrentSettingsDigestAsync(token)) return null;
        var targets = BuildLocalFileTargets(snapshot, state);
        if (targets is null) return null;
        var observed = await ObserveLocalFilesAsync(targets, state.LocalProof?.Files ?? [], token);
        if (observed is null || !LocalFilesMatchTargets(targets, observed)) return null;
        var after = await ReadLocalSyncPreflightAsync(token);
        if (after.DatabaseRevision != captured || after.DatabaseEpoch != snapshot.LocalMutationEpoch
            || after.PendingLocalCleanup > 0 || settings != await TryReadCurrentSettingsDigestAsync(token)) return null;
        return new() { Version = LocalProofVersion, DeviceId = state.DeviceId, StorageIdentity = state.StorageIdentity,
            DatabaseRevision = captured, DatabaseEpoch = after.DatabaseEpoch, SettingsDigest = settings,
            SnapshotContentHash = state.LastSnapshotContentHash!, Files = observed, BindBaselineOnSave = true };
    }

    private List<LocalFileTarget>? BuildLocalFileTargets(S3SyncSnapshot snapshot, S3SyncState state)
    {
        var targets = new List<LocalFileTarget>();
        var remoteOnly = state.RemoteOnlyFileHashes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Add(string kind, string key, string? relative, string? hash, bool missing)
        {
            if (string.IsNullOrWhiteSpace(relative)) return string.IsNullOrWhiteSpace(hash)
                || (kind.StartsWith("trash-", StringComparison.Ordinal) && missing && IsSha256(hash));
            var absolute = ResolveDataPath(relative); if (absolute is null) return false;
            targets.Add(new(kind, key, relative.Replace('\\', '/'), Path.GetFullPath(absolute), hash, missing)); return true;
        }
        foreach (var file in snapshot.Files)
            if (!Add("file", file.Id.ToString("N"), snapshot.LocalFilePaths.GetValueOrDefault(file.Id)
                ?? state.LocalFilePaths.GetValueOrDefault(file.Id) ?? Path.Combine("library", file.BookId.ToString("N"), file.FileName),
                file.Sha256, remoteOnly.Contains(file.Sha256))) return null;
        foreach (var book in snapshot.Books)
            if (!Add("cover", book.Id.ToString("N"), book.LocalCoverPath ?? snapshot.LocalCoverPaths.GetValueOrDefault(book.Id)
                ?? state.LocalCoverPaths.GetValueOrDefault(book.Id)
                ?? (string.IsNullOrWhiteSpace(book.CoverFileName) ? null : Path.Combine("covers", book.CoverFileName)),
                book.CoverHash, string.IsNullOrWhiteSpace(book.CoverHash))) return null;
        foreach (var book in snapshot.ReadingMaterialBooks)
            if (!Add("archive-cover", book.Id.ToString("N"), book.LocalCoverPath
                ?? state.LocalReadingMaterialCoverPaths.GetValueOrDefault(book.Id), book.CoverHash,
                string.IsNullOrWhiteSpace(book.CoverHash))) return null;
        // Trash bodies/covers are optional local caches. A proof is built only
        // after a successful snapshot publication (official references still
        // enforce remote presence), so lazy/missing trash bytes are not pending
        // uploads. Future materialization/path edits are tracked by their stamp
        // or the LibraryTrash journal; ciphertext references remain unchanged.
        foreach (var trash in snapshot.TrashItems ?? [])
        {
            foreach (var file in (IEnumerable<S3SyncBookFile>?)trash.Files ?? (trash.File is null ? [] : [trash.File]))
            {
                var key = TrashFileMapKey(trash.Id, file.Id);
                if (!Add("trash-file", key, snapshot.LocalTrashFilePaths.GetValueOrDefault(key)
                    ?? state.LocalTrashFilePaths.GetValueOrDefault(key), file.Sha256, missing: true)) return null;
            }
            if (!Add("trash-cover", trash.Id.ToString("N"), snapshot.LocalTrashCoverPaths.GetValueOrDefault(trash.Id)
                ?? state.LocalTrashCoverPaths.GetValueOrDefault(trash.Id), trash.CoverHash,
                missing: true)) return null;
        }
        return targets.OrderBy(item => item.Kind, StringComparer.Ordinal).ThenBy(item => item.Key, StringComparer.Ordinal).ToList();
    }

    private async Task<List<S3SyncLocalFileProof>?> ObserveLocalFilesAsync(IReadOnlyList<LocalFileTarget> targets,
        IReadOnlyList<S3SyncLocalFileProof> previous, CancellationToken token)
    {
        var saved = previous.Where(item => item is not null).GroupBy(item => item.RelativePath, LocalFilePathComparer)
            .ToDictionary(group => group.Key, group => group.First(), LocalFilePathComparer);
        var result = new ConcurrentDictionary<string, S3SyncLocalFileProof>(); var failed = 0;
        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
            async (target, cancellation) =>
            {
                try
                {
                    var stamp = LocalFileChangeStamps?.Read(target.AbsolutePath);
                    _localFileObservations.TryGetValue(target.AbsolutePath, out var cached);
                    cached ??= saved.GetValueOrDefault(target.RelativePath);
                    S3SyncLocalFileProof actual;
                    if (stamp is not null && cached?.ChangeStamp == stamp.Token && cached.Exists == stamp.Exists
                        && cached.Size == stamp.Length)
                        actual = cached;
                    else if (stamp is { Exists: false } || stamp is null && !File.Exists(target.AbsolutePath))
                        actual = new() { Exists = false, ChangeStamp = stamp?.Token };
                    else
                    {
                        var before = new FileInfo(target.AbsolutePath); var size = before.Length;
                        var modified = before.LastWriteTimeUtc; var created = before.CreationTimeUtc;
                        var hash = await HashLocalFileAsync(target.AbsolutePath, cancellation);
                        var after = LocalFileChangeStamps?.Read(target.AbsolutePath); var info = new FileInfo(target.AbsolutePath);
                        if (stamp is not null ? after != stamp : !info.Exists || info.Length != size
                            || info.LastWriteTimeUtc != modified || info.CreationTimeUtc != created)
                            throw new IOException("Local sync file changed during verification.");
                        actual = new() { Exists = true, Size = size, Sha256 = hash, ChangeStamp = stamp?.Token };
                    }
                    // Metadata stamps are only cache evidence. Always bind the
                    // observed hash to this target's expected content and path.
                    var observation = new S3SyncLocalFileProof { Kind = target.Kind, Key = target.Key,
                        RelativePath = target.RelativePath, Exists = actual.Exists, Size = actual.Size,
                        Sha256 = actual.Sha256, ChangeStamp = actual.ChangeStamp };
                    if ((cached is not null && !SameFileContent(cached, observation))
                        || (observation.Exists ? !string.Equals(observation.Sha256, target.ExpectedHash, StringComparison.OrdinalIgnoreCase)
                            : !target.AllowMissing)) MarkFileForVerification(target.AbsolutePath);
                    _localFileObservations[target.AbsolutePath] = observation;
                    result[target.Kind + "|" + target.Key] = observation;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    MarkFileForVerification(target.AbsolutePath); Interlocked.Exchange(ref failed, 1);
                }
            });
        return failed == 0 ? result.Values.OrderBy(item => item.Kind, StringComparer.Ordinal)
            .ThenBy(item => item.Key, StringComparer.Ordinal).ToList() : null;
    }

    private async Task<string> HashLocalFileAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, true);
        return await HashLocalStreamAsync(stream, token);
    }
    private async Task<string> HashLocalStreamAsync(Stream stream, CancellationToken token)
    {
        Interlocked.Increment(ref _localFileHashCount);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(), token)) > 0)
            { Interlocked.Add(ref _localFileReadBytes, read); hash.AppendData(buffer, 0, read); }
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }
    private static bool SameFileContent(S3SyncLocalFileProof a, S3SyncLocalFileProof b) =>
        a.Exists == b.Exists && a.Size == b.Size && string.Equals(a.Sha256, b.Sha256, StringComparison.OrdinalIgnoreCase);
    private static bool LocalFileProofsEqual(IReadOnlyList<S3SyncLocalFileProof> expected, IReadOnlyList<S3SyncLocalFileProof> actual) =>
        expected.Count == actual.Count && expected.Zip(actual).All(pair => pair.First.Kind == pair.Second.Kind
            && pair.First.Key == pair.Second.Key && pair.First.RelativePath == pair.Second.RelativePath
            && SameFileContent(pair.First, pair.Second));
    private static bool LocalFilesMatchTargets(IReadOnlyList<LocalFileTarget> targets, IReadOnlyList<S3SyncLocalFileProof> actual) =>
        targets.Count == actual.Count && targets.Zip(actual).All(pair => pair.Second.Exists
            ? IsSha256(pair.First.ExpectedHash) && string.Equals(pair.Second.Sha256, pair.First.ExpectedHash, StringComparison.OrdinalIgnoreCase)
            : pair.First.AllowMissing);
    private void MarkFileForVerification(string path)
    {
        lock (_localFileObservations)
        {
            (_localFilesRequiringVerification ??= new(LocalFilePathComparer)).Add(path);
            _fileHashCache.TryRemove(path, out _);
        }
    }
    private bool RequiresLocalFileVerification(string path) => _localFilesRequiringVerification?.Contains(Path.GetFullPath(path)) == true;

    private async Task SaveUnchangedCaptureProofAsync(S3SyncState state, S3SyncSnapshot local, CancellationToken token)
    {
        state.DeferredProgressBookFileId = null;
        state.LocalSnapshotRevision = local.LocalMutationRevision;
        state.LocalSnapshotEpoch = local.LocalMutationEpoch;
        state.LocalFilePaths = new(local.LocalFilePaths);
        state.LocalCoverPaths = new(local.LocalCoverPaths);
        state.LocalReadingMaterialCoverPaths = local.ReadingMaterialBooks.Where(book => book.LocalCoverPath is not null)
            .ToDictionary(book => book.Id, book => book.LocalCoverPath!);
        state.LocalTrashFilePaths = new(local.LocalTrashFilePaths);
        state.LocalTrashCoverPaths = new(local.LocalTrashCoverPaths);
        state.LocalProof = await TryBuildLocalProofAsync(state, local, local.LocalMutationRevision, token);
        await SaveStateMetadataOnlyAsync(state, token);
    }

    private bool CanReusePeerMerge(S3SyncSettings settings, S3SyncState state, S3SyncSnapshot local,
        bool ownPresent, string? fingerprint, int deletions)
    {
        if (!local.OnlyProgressChanged || local.LocalMutationRevision is null
            || state.LocalProof is not { } proof || state.LastUploadedSnapshot is not { } baseline
            || proof.DeviceId != state.DeviceId || proof.StorageIdentity != state.StorageIdentity
            || string.IsNullOrEmpty(proof.BaselineHash) || string.IsNullOrEmpty(proof.DatabaseEpoch)
            || state.DeferredProgressBookFileId is not null || proof.Version != LocalProofVersion
            || proof.BaselineHash != state.BaselineHash || proof.SnapshotContentHash != state.LastSnapshotContentHash
            || proof.DatabaseEpoch != local.LocalMutationEpoch || proof.DatabaseRevision > local.LocalMutationRevision
            || local.Progress.Count == 0 || local.Progress.Count < baseline.Progress.Count
            || local.TerminalPurges is { Length: > 0 } || baseline.TerminalPurges is { Length: > 0 })
            return false;

        // Replacing just the positions must reproduce the previously published
        // bytes exactly. This also fences off resets, settings, annotations,
        // deletion markers and metadata changes without relying on wall time.
        var positions = local.Progress;
        try
        {
            local.Progress = baseline.Progress;
            return CanSkipUnchangedSync(settings, state, local, ownPresent, fingerprint, deletions);
        }
        finally { local.Progress = positions; }
    }

    private bool CanUseUnchangedOfficialCloudFastPath(S3SyncState state, LocalProofCheck check,
        LocalSyncPreflight preflight, bool ownPresent, string? fingerprint, Guid? deferred)
    {
        if (check != LocalProofCheck.Verified || deferred is not null || state.DeferredProgressBookFileId is not null
            || preflight.PendingLocalCleanup > 0
            || !ownPresent || string.IsNullOrEmpty(fingerprint) || state.LastUploadedSnapshot is not { } baseline
            || state.LastSnapshotUploadAt is not { } published || state.PendingBlobNamingSalts is { Length: > 0 }
            || state.PendingAppVersions is { Count: > 0 } || state.LastRemoteSnapshotsFingerprint != fingerprint
            || HasForwardCompatibleData(baseline)) return false;
        var now = DateTimeOffset.UtcNow; return now >= published && now - published < SnapshotRepublishInterval;
    }

    private async Task<S3SyncResult> CompleteUnchangedOfficialCloudSyncAsync(ISyncObjectStore client,
        S3SyncSettings settings, string storageIdentity, string deviceId, IReadOnlyList<SyncObjectMetadata> objects,
        S3SyncState state, LocalSyncPreflight preflight, IProgress<string>? progress, CancellationToken token)
    {
        var devices = objects.Where(item => !IsSnapshotKeyForDevice(item.Key, settings, deviceId)).Select(item => item.Key).Distinct().Count();
        if (preflight.PendingTerminalPurges == 0 && !IsRemoteCleanupDue(state, DateTimeOffset.UtcNow))
            return new(devices, 0, 0, 0, 0, false, null);
        progress?.Report(UiText.Get("正在检查云端清理…"));
        var metadataFirst = client is ISyncRevisionedCleanupStore { SupportsRevisionedCleanup: true };
        IReadOnlyList<S3SyncSnapshot> remotes = metadataFirst ? [] : await DownloadRemoteSnapshotsAsync(
            client, settings, objects, storageIdentity, deviceId, true, null, token);
        InitializeBlobNamingSession(settings, state, remotes, false);
        string? warning;
        try { warning = await CleanupRemoteStorageAsync(client, settings, storageIdentity, deviceId,
            state.LastUploadedSnapshot!, state, remotes, token, metadataFirst); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is IOException or HttpRequestException or AmazonS3Exception or TimeoutException)
        { warning = UiText.Get("远端清理未完成：{0}", UiText.Localize(error.Message)); }
        var after = await ReadLocalSyncPreflightAsync(token);
        if (state.LocalProof is { } proof && (after.DatabaseRevision != proof.DatabaseRevision
            || after.DatabaseEpoch != proof.DatabaseEpoch || state.BaselineHash != proof.BaselineHash))
        { state.LocalProof = null; await SaveStateMetadataOnlyAsync(state, token); }
        return new(devices, 0, 0, 0, 0, false, warning) { IsPartial = warning is not null };
    }
    private static bool IsRemoteCleanupDue(S3SyncState state, DateTimeOffset now) =>
        state.LastRemoteCleanupAt is not { } last || now < last || now - last >= TimeSpan.FromDays(1);
}
