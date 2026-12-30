using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    internal async Task PreflightCloudReferencesAsync(ISyncObjectStore client, S3SyncSettings settings,
        S3SyncSnapshot snapshot, CancellationToken token)
    {
        // Every v7 publication needs at least one sealed segment. A checkpoint
        // can replace the whole chain, so reserving all 16 here would reject
        // valid libraries. The registry checks the actual chain before publish.
        const int segment = 1;
        const int limit = OfficialCloudQaObjectStore.MaxSnapshotReferences;
        var namespaces = Math.Max(1, _blobNamingSession?.Materials.Count ?? 0);
        long rows = (long)snapshot.Files.Count + snapshot.Books.Count + snapshot.ReadingMaterialBooks.Count;
        foreach (var item in snapshot.TrashItems ?? [])
            rows += 1L + (item.Files?.Count ?? 0) + (item.File is null ? 0 : 1);
        if (rows * namespaces + segment <= limit) return;

        // These match the mandatory groups passed to SetSnapshotReferencesAsync:
        // one existing alias suffices even for on-demand and trashed files.
        var required = snapshot.Files.Concat((snapshot.TrashItems ?? []).SelectMany(item =>
                item.Files ?? (item.File is null ? [] : [item.File])))
            .Select(file => file.Sha256).Where(IsSha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var minimum = required.Count + segment;
        OfficialCloudQaObjectStore.CheckSnapshotReferenceCount(minimum);

        // Missing covers are optional, not one guaranteed object per book.
        // Remember the first available source, as UploadLocalObjectsAsync does.
        var optional = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        void AddOptional(string? hash, string? relative)
        {
            if (!IsSha256(hash) || required.Contains(hash!)) return;
            if (optional.TryGetValue(hash!, out var existing) && existing is not null) return;
            var path = ResolveDataPath(relative);
            optional[hash!] = File.Exists(path) ? path : null;
        }
        foreach (var book in snapshot.Books.Concat(snapshot.ReadingMaterialBooks))
            AddOptional(book.CoverHash, string.IsNullOrWhiteSpace(book.CoverFileName) ? null : book.LocalCoverPath
                ?? snapshot.LocalCoverPaths.GetValueOrDefault(book.Id) ?? Path.Combine("covers", book.CoverFileName));
        foreach (var item in snapshot.TrashItems ?? [])
        {
            AddOptional(item.CoverHash, snapshot.LocalTrashCoverPaths.GetValueOrDefault(item.Id));
            // The registry also retains a legacy single-file reference if both
            // representations are present, but only Files is required then.
            if (item.Files is not null) AddOptional(item.File?.Sha256, null);
        }
        if (((long)required.Count + optional.Count) * namespaces + segment <= limit) return;

        // Count only aliases actually present, never the salt cross-product or
        // stale local hints. This extra listing is only needed near the cap.
        var existingKeys = (await client.ListKeysAsync(settings.Prefix + "/objects/", token)).ToHashSet(StringComparer.Ordinal);
        int Present(string hash) => existingKeys.Count == 0 ? 0 : BlobKeys(settings, hash).Count(existingKeys.Contains);
        if (namespaces > 1)
        {
            foreach (var hash in required)
            {
                token.ThrowIfCancellationRequested();
                minimum += Math.Max(0, Present(hash) - 1);
                OfficialCloudQaObjectStore.CheckSnapshotReferenceCount(minimum);
            }
        }
        var localOnly = new List<(string Hash, string Path)>();
        foreach (var (hash, path) in optional)
        {
            token.ThrowIfCancellationRequested();
            var copies = Present(hash);
            minimum += copies;
            OfficialCloudQaObjectStore.CheckSnapshotReferenceCount(minimum);
            if (copies == 0 && path is not null) localOnly.Add((hash, path));
        }
        // An invalid local cover will be skipped, not published. Verify bytes
        // only if counting these remaining candidates could change the result.
        if (minimum + localOnly.Count <= limit) return;
        foreach (var (hash, path) in localOnly)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (string.Equals(hash, await HashLocalFileAsync(path, token), StringComparison.OrdinalIgnoreCase))
                    OfficialCloudQaObjectStore.CheckSnapshotReferenceCount(++minimum);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
