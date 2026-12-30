using System.Text.Json;
using Libzora.Core;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

public sealed partial class SqliteBookLibraryService
{
    // A format and a whole book can be trashed independently on different devices.
    // Remove only the matching file IDs. The remaining book still owns its cover,
    // collections and reading materials, even when the two entries share a book ID.
    internal sealed class TrashFilePruning(AppPaths paths) : IDisposable
    {
        private readonly List<(string Source, string Staged)> _moves = [];

        internal async Task<bool> ApplyAsync(SqliteConnection connection, SqliteTransaction transaction,
            IReadOnlySet<Guid> purgedFiles, CancellationToken token)
        {
            using var read = connection.CreateCommand();
            read.Transaction = transaction;
            read.CommandText = """
                SELECT Id, BookJson, TrashPath, OriginalPath, TrashCoverPath FROM LibraryTrash
                WHERE Kind = $kind AND BookId IN (
                    SELECT BookId FROM TerminalBookPurges WHERE BookFileId IS NOT NULL);
                """;
            read.Parameters.AddWithValue("$kind", (int)LibraryTrashItemKind.Book);
            var updates = new List<(Guid Id, Book Book)>();
            await using (var rows = await read.ExecuteReaderAsync(token))
            {
                while (await rows.ReadAsync(token))
                {
                    if (!Guid.TryParse(rows.GetString(0), out var id) || rows.IsDBNull(1)) continue;
                    var book = JsonSerializer.Deserialize<Book>(rows.GetString(1), TrashJsonOptions);
                    if (book?.Files is not { Count: > 0 }) continue;
                    if (!Filter(book, purgedFiles, id, rows.GetString(2), rows.GetString(3))) continue;
                    if (book.Files.Count == 0 && !rows.IsDBNull(4))
                        Stage(id, "covers", rows.GetString(4));
                    updates.Add((id, book));
                }
            }
            foreach (var (id, book) in updates)
            {
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.Parameters.AddWithValue("$id", id.ToString());
                if (book.Files.Count == 0)
                    update.CommandText = "DELETE FROM LibraryTrash WHERE Id = $id;";
                else
                {
                    update.CommandText = "UPDATE LibraryTrash SET BookJson = $json, Size = $size WHERE Id = $id;";
                    update.Parameters.AddWithValue("$json", JsonSerializer.Serialize(book, TrashJsonOptions));
                    update.Parameters.AddWithValue("$size", book.Files.Sum(file => Math.Max(0, file.Size)));
                }
                await update.ExecuteNonQueryAsync(token);
            }
            return updates.Count != 0;
        }

        internal bool Filter(Book book, IReadOnlySet<Guid> purgedFiles, Guid id, string trashPath, string originalPath)
        {
            var removed = book.Files.Where(file => purgedFiles.Contains(file.Id)).ToArray();
            if (removed.Length == 0) return false;
            book.Files.RemoveAll(file => purgedFiles.Contains(file.Id));
            if (string.IsNullOrWhiteSpace(trashPath)) return true; // Remote-only entry.
            var retained = book.Files.Select(file => file.RelativePath.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in removed)
            {
                var relative = file.RelativePath.Replace('\\', '/');
                if (retained.Contains(relative)) continue;
                var inside = Path.GetRelativePath(originalPath.Replace('\\', '/'), relative);
                Stage(id, "books", Path.Combine(trashPath, inside));
            }
            return true;
        }

        private void Stage(Guid id, string kind, string relative)
        {
            // The cleanup queue treats every child of a retained TrashPath as
            // referenced. Stage outside that directory so cleanup can retry and
            // a concurrent restore cannot move the removed bytes into the library.
            var source = Path.GetFullPath(Path.Combine(paths.Data, relative.Replace('\\', '/')));
            var root = Path.GetFullPath(Path.Combine(paths.Trash, kind, id.ToString("N"))) + Path.DirectorySeparatorChar;
            if (!source.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException("Invalid trash file path.");
            if (!File.Exists(source)) return;
            for (var path = source; path is not null && path != paths.Data; path = Path.GetDirectoryName(path))
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Refusing to follow a reparse point during trash cleanup.");
            var staged = Path.Combine(paths.Trash, $"purged-{Guid.NewGuid():N}.tmp");
            File.Move(source, staged);
            _moves.Add((source, staged));
        }

        internal IEnumerable<string> StagedPaths => _moves.Select(move => move.Staged);

        internal void Commit(bool queued = false)
        {
            if (!queued)
                foreach (var move in _moves) TryDeleteFile(move.Staged);
            _moves.Clear();
        }

        public void Dispose()
        {
            foreach (var move in _moves) MovePathBack(move.Staged, move.Source);
        }
    }
}
