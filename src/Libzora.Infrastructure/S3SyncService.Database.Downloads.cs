using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    private async Task DecryptAndVerifyDownloadAsync(string ciphertext, string output,
        string key, string hash, CancellationToken token)
    {
        // A hard shutdown may have interrupted a previous CreateNew output.
        // Never use its bytes as evidence of a successful decryption.
        TryDeleteSyncPartialFile(output);
        try
        {
            await using var input = new FileStream(ciphertext, FileMode.Open, FileAccess.Read,
                FileShare.Read, 128 * 1024, useAsync: true);
            await DecryptBlobToPathAsync(input, output, key, token);
            if (!(await Hashing.Sha256Async(output, token)).Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("下载后的同步文件校验值不匹配。");
        }
        catch
        {
            TryDeleteSyncPartialFile(output);
            throw;
        }
    }

    private sealed class StagedBookDownloads : Dictionary<Guid, StagedSyncBlob>, IDisposable
    {
        public void Commit()
        {
            foreach (var staged in Values)
                if (staged.VerifiedCiphertext is { } ciphertext) TryDeleteSyncPartialFile(ciphertext);
            Clear();
        }

        public void Dispose()
        {
            // Keep only the original transfer bytes for retry. Plain stores
            // already use their resumable .part as the staged book itself.
            foreach (var staged in Values)
                if (staged.VerifiedCiphertext is not null) TryDeleteSyncPartialFile(staged.Path);
        }
    }

    private async Task<StagedSyncBlob?> StageBookDownloadAsync(
        ISyncObjectStore client,
        S3SyncSettings settings,
        PreparedSyncFile file,
        LocalFileIdentity? existing,
        string targetPath,
        CancellationToken token,
        Action<long, long>? onDownloadProgress)
    {
        if (File.Exists(targetPath))
        {
            // A new file may have appeared since path planning. Only a live
            // library row can establish ownership of an existing destination.
            if (existing is null || ResolveDataPath(existing.RelativePath) is not { } original
                || !PathsEqual(original, targetPath))
                throw DownloadTargetChanged(file);
            var hash = await GetCachedFileHashAsync(targetPath, token);
            if (!hash.Equals(file.Source.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("下载后的同步文件校验值不匹配。");
            return null;
        }

        return await DownloadBlobToStagingAsync(client, settings, file.Source.Sha256,
            targetPath, token, onDownloadProgress, retainCiphertext: true);
    }

    // Recheck under the library writer lease after tombstones have been rebased.
    // Use the same rollback journal as synchronized renames, so a cancelled SQL
    // transaction returns each published file to its reusable cache location.
    private void PublishBookDownloads(
        IReadOnlyDictionary<Guid, StagedSyncBlob> stagedDownloads,
        IReadOnlyDictionary<Guid, PreparedSyncFile> preparedFiles,
        LocalDatabaseIdentity original,
        S3SyncSnapshot current,
        IReadOnlyDictionary<Guid, S3SyncBookFile> currentFiles,
        ICollection<SynchronizedFileMove> moves,
        CancellationToken token)
    {
        if (stagedDownloads.Count == 0) return;
        var owners = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, path) in current.LocalFilePaths)
            if (ResolveDataPath(path) is { } absolute && !owners.TryAdd(absolute, id))
                owners[absolute] = Guid.Empty;

        foreach (var (id, staged) in stagedDownloads)
        {
            token.ThrowIfCancellationRequested();
            var file = preparedFiles[id];
            var target = ResolveDataPath(file.RelativePath);
            var prior = original.FilesById.GetValueOrDefault(id);
            var live = currentFiles.GetValueOrDefault(id);
            if (target is null || new FileInfo(staged.Path).LinkTarget is not null
                || (prior is null) != (live is null)
                || (live is not null && (live.BookId != file.LocalBookId
                    || !string.Equals(live.Sha256, file.Source.Sha256, StringComparison.OrdinalIgnoreCase)
                    || current.LocalFilePaths.GetValueOrDefault(id) != prior!.RelativePath))
                || (owners.TryGetValue(target, out var owner) && owner != id))
                throw DownloadTargetChanged(file);

            PublishStagedSyncBlob(staged.Path, target, overwrite: false);
            moves.Add(new SynchronizedFileMove(staged.Path, target, staged.Path) { TargetMoved = true });
        }
    }

    private static SyncedBookFileChangedException DownloadTargetChanged(PreparedSyncFile file) =>
        new("该书籍格式已在下载期间被删除或更改，已取消写入。", file.RelativePath);
}
