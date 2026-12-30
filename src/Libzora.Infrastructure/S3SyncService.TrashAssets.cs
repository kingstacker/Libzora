using System.Security.Cryptography;
using System.Text.Json;
using Libzora.Core;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    private static void FilterPurgedTrash(S3SyncSnapshot snapshot, IReadOnlySet<Guid> purgedBooks,
        IReadOnlySet<Guid> purgedFiles)
    {
        if (snapshot.TrashItems is not { Length: > 0 } items) return;
        var remaining = new List<S3SyncTrashItem>(items.Length);
        foreach (var item in items)
        {
            if (purgedBooks.Contains(item.BookId)
                || (item.BookFileId is { } fileId && purgedFiles.Contains(fileId))
                || (item.File is { } file && purgedFiles.Contains(file.Id)))
            {
                snapshot.LocalTrashCoverPaths.Remove(item.Id);
                foreach (var child in item.Files ?? [])
                    snapshot.LocalTrashFilePaths.Remove(TrashFileMapKey(item.Id, child.Id));
                if (item.File is { } single)
                    snapshot.LocalTrashFilePaths.Remove(TrashFileMapKey(item.Id, single.Id));
                continue;
            }
            if (item.Files is not { Count: > 0 } files || !files.Any(f => purgedFiles.Contains(f.Id)))
            {
                remaining.Add(item);
                continue;
            }
            foreach (var removed in files.Where(f => purgedFiles.Contains(f.Id)))
                snapshot.LocalTrashFilePaths.Remove(TrashFileMapKey(item.Id, removed.Id));
            // Incremental capture shares unchanged rows with the previous upload.
            // Copy only affected rows so delta generation can see the removal.
            var filtered = JsonSerializer.Deserialize<S3SyncTrashItem>(JsonSerializer.SerializeToUtf8Bytes(item))!;
            filtered.Files!.RemoveAll(f => purgedFiles.Contains(f.Id));
            if (filtered.Files.Count == 0)
            {
                snapshot.LocalTrashCoverPaths.Remove(item.Id);
                continue;
            }
            filtered.Size = filtered.Files.Sum(f => Math.Max(0, f.Size));
            remaining.Add(filtered);
        }
        snapshot.TrashItems = remaining.Count == 0 ? null : remaining.ToArray();
    }

    private static string? TrashCoverHash(S3SyncTrashItem item) =>
        IsSha256(item.CoverHash) ? item.CoverHash!.ToLowerInvariant()
        : IsSha256(item.Book?.CoverHash) ? item.Book!.CoverHash!.ToLowerInvariant() : null;

    private static string TrashOriginalCoverPath(S3SyncTrashItem item) => Path.Combine("covers",
        item.BookId.ToString("N") + NormalizeCoverExtension(item.CoverFileName ?? item.Book?.CoverFileName));

    private static IEnumerable<S3SyncTrashItem> TrashCandidates(IEnumerable<S3SyncSnapshot> snapshots) => snapshots
        .SelectMany(snapshot => snapshot.TrashItems ?? [])
        .GroupBy(item => item.Id)
        .Select(group => group.OrderByDescending(item => item.DeletedAt)
            .ThenByDescending(item => TrashCoverHash(item) is not null).First());

    private sealed record TrashCoverDownload(S3SyncTrashItem Item, string Hash, string Target, string Staged);

    private sealed class TrashCoverDownloads : IDisposable
    {
        internal List<TrashCoverDownload> Covers { get; } = [];
        public void Dispose()
        {
            foreach (var cover in Covers) TryDeleteSyncPartialFile(cover.Staged);
        }
    }

    private async Task PrepareTrashCoversAsync(ISyncObjectStore client, S3SyncSettings settings,
        S3SyncSnapshot local, IEnumerable<S3SyncSnapshot> snapshots,
        IReadOnlyDictionary<string, S3SyncTombstone> tombstones, TrashCoverDownloads downloads,
        ICollection<string> warnings, CancellationToken token)
    {
        // A previous merge may already have imported the metadata without any
        // cover bytes. Include those rows in retries even if the source is gone.
        var candidates = TrashCandidates(snapshots.Prepend(local)).Where(item =>
            item.Kind == LibraryTrashItemKind.Book && item.Book?.Id == item.BookId && item.Id != Guid.Empty
            && item.BookId != Guid.Empty && TrashCoverHash(item) is not null
            && !IsTombstoned(tombstones, "trash", item.Id, item.DeletedAt, item.SyncVersion));
        await Parallel.ForEachAsync(candidates, new ParallelOptions
        {
            MaxDegreeOfParallelism = EffectiveDownloadConcurrency(settings), CancellationToken = token
        }, async (item, ct) =>
        {
            var hash = TrashCoverHash(item)!;
            if (local.LocalTrashCoverPaths.TryGetValue(item.Id, out var existing)
                && ResolveDataPath(existing) is { } current && File.Exists(current)
                && string.Equals(await GetCachedFileHashAsync(current, ct), hash, StringComparison.OrdinalIgnoreCase))
                return;
            var target = ResolveCleanupPath(Path.Combine("trash", "covers", item.Id.ToString("N"),
                "cover" + Path.GetExtension(TrashOriginalCoverPath(item))));
            try
            {
                var staged = await DownloadBlobToStagingAsync(client, settings, hash, target, ct,
                    retainCiphertext: false);
                lock (downloads) downloads.Covers.Add(new(item, hash, target, staged.Path));
            }
            catch (SyncObjectNotFoundException)
            {
                lock (downloads) warnings.Add(UiText.Get("有封面对象不存在，已跳过封面同步。"));
            }
            catch (Exception exception) when (exception is InvalidDataException or CryptographicException)
            {
                lock (downloads) warnings.Add(UiText.Get("有封面对象校验失败，已跳过封面同步。"));
            }
        });
    }

    private async Task<bool> AttachTrashCoversAsync(SqliteConnection connection, SqliteTransaction transaction,
        TrashCoverDownloads downloads, ICollection<SynchronizedFileMove> moves, CancellationToken token)
    {
        var changed = false;
        foreach (var cover in downloads.Covers)
        {
            // The user may have restored or purged the item during the download.
            // Publish only for the surviving row and its exact content identity.
            using var update = CreateCommand(connection, transaction, """
                UPDATE LibraryTrash SET TrashCoverPath = $path,
                    OriginalCoverPath = COALESCE(OriginalCoverPath, $original)
                WHERE Id = $id AND Kind = $kind AND BookId = $book AND lower(CoverSha256) = $hash;
                """);
            AddParameter(update, "$id", cover.Item.Id.ToString());
            AddParameter(update, "$kind", (int)LibraryTrashItemKind.Book);
            AddParameter(update, "$book", cover.Item.BookId.ToString());
            AddParameter(update, "$hash", cover.Hash);
            AddParameter(update, "$path", Path.GetRelativePath(_paths.Data, cover.Target));
            AddParameter(update, "$original", TrashOriginalCoverPath(cover.Item));
            if (await update.ExecuteNonQueryAsync(token) == 0) continue;
            var isNew = !File.Exists(cover.Target);
            PublishStagedSyncBlob(cover.Staged, cover.Target);
            if (isNew)
                moves.Add(new SynchronizedFileMove(cover.Staged, cover.Target, cover.Staged) { TargetMoved = true });
            changed = true;
        }
        return changed;
    }
}
