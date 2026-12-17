using System.Security.Cryptography;
using System.Text.Json;
using Amazon.S3;
using Libzora.Core;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    private static readonly JsonSerializerOptions SyncTrashJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static async Task CaptureTrashAndPurgesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        S3SyncSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var trashItems = new List<S3SyncTrashItem>();
        if (await TableExistsAsync(connection, transaction, "LibraryTrash", cancellationToken))
        {
            var hasCoverHash = await ColumnExistsAsync(connection, transaction, "LibraryTrash", "CoverSha256", cancellationToken);
            var sql = hasCoverHash
                ? """
                  SELECT Id, Kind, BookId, Title, Format, Size, DeletedAt, BookJson, FileJson, BookFileId,
                         TrashPath, OriginalPath, TrashCoverPath, CoverSha256
                  FROM LibraryTrash
                  ORDER BY DeletedAt DESC;
                  """
                : """
                  SELECT Id, Kind, BookId, Title, Format, Size, DeletedAt, BookJson, FileJson, BookFileId,
                         TrashPath, OriginalPath, TrashCoverPath, NULL
                  FROM LibraryTrash
                  ORDER BY DeletedAt DESC;
                  """;
            using var command = CreateCommand(connection, transaction, sql);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!Guid.TryParse(reader.GetString(0), out var id)
                    || !Guid.TryParse(reader.GetString(2), out var bookId)
                    || !Enum.IsDefined(typeof(LibraryTrashItemKind), reader.GetInt32(1)))
                    continue;
                var kind = (LibraryTrashItemKind)reader.GetInt32(1);
                var title = reader.GetString(3);
                var format = NullableString(reader, 4);
                var size = reader.GetInt64(5);
                var deletedAt = ParseTimestamp(reader.GetString(6));
                var bookJson = NullableString(reader, 7);
                var fileJson = NullableString(reader, 8);
                Guid? bookFileId = !reader.IsDBNull(9) && Guid.TryParse(reader.GetString(9), out var parsedFileId) ? parsedFileId : null;
                var trashPath = reader.GetString(10);
                var originalPath = reader.GetString(11);
                var trashCoverPath = NullableString(reader, 12);
                var coverSha256 = NullableString(reader, 13);

                if (kind == LibraryTrashItemKind.Book)
                {
                    var book = JsonSerializer.Deserialize<Book>(bookJson ?? string.Empty, SyncTrashJsonOptions);
                    if (book is null) continue;
                    if (IsSha256(coverSha256) && !string.IsNullOrWhiteSpace(trashCoverPath))
                        snapshot.LocalTrashCoverPaths[id] = trashCoverPath;
                    var syncFiles = new List<S3SyncBookFile>();
                    foreach (var file in book.Files ?? [])
                    {
                        syncFiles.Add(new S3SyncBookFile
                        {
                            Id = file.Id,
                            BookId = book.Id,
                            Format = file.Format,
                            FileName = Path.GetFileName(file.RelativePath.Replace('\\', '/')),
                            Size = file.Size,
                            Sha256 = file.Sha256,
                            ModifiedAt = deletedAt
                        });
                        if (!string.IsNullOrWhiteSpace(trashPath) && !string.IsNullOrWhiteSpace(originalPath))
                        {
                            var relativeInsideBook = Path.GetRelativePath(originalPath, file.RelativePath);
                            if (!relativeInsideBook.StartsWith("..", StringComparison.Ordinal))
                                snapshot.LocalTrashFilePaths[TrashFileMapKey(id, file.Id)] = Path.Combine(trashPath, relativeInsideBook);
                        }
                    }

                    trashItems.Add(new S3SyncTrashItem
                    {
                        Id = id,
                        Kind = kind,
                        BookId = book.Id,
                        Title = title,
                        Size = size,
                        DeletedAt = deletedAt,
                        Book = new S3SyncBook
                        {
                            Id = book.Id,
                            Title = book.Title,
                            Authors = book.Authors,
                            Series = book.Series,
                            SeriesIndex = book.SeriesIndex,
                            Description = book.Description,
                            Publisher = book.Publisher,
                            PublishDate = book.PublishDate,
                            Isbn = book.Isbn,
                            PageCount = book.PageCount,
                            Binding = book.Binding,
                            OnlineRating = book.OnlineRating,
                            OnlineRatingCount = book.OnlineRatingCount,
                            Tags = book.Tags,
                            Category = book.Category,
                            IsFavorite = book.IsFavorite,
                            ReadingStatus = book.ReadingStatus,
                            CreatedAt = book.CreatedAt,
                            UpdatedAt = book.UpdatedAt,
                            CoverHash = IsSha256(coverSha256) ? coverSha256!.ToLowerInvariant() : null,
                            CoverFileName = string.IsNullOrWhiteSpace(book.CoverPath) ? null : Path.GetFileName(book.CoverPath.Replace('\\', '/'))
                        },
                        Files = syncFiles,
                        CollectionIds = (book.CollectionIds ?? []).ToList(),
                        CoverHash = IsSha256(coverSha256) ? coverSha256!.ToLowerInvariant() : null,
                        CoverFileName = string.IsNullOrWhiteSpace(trashCoverPath ?? book.CoverPath)
                            ? null
                            : Path.GetFileName((trashCoverPath ?? book.CoverPath)!.Replace('\\', '/'))
                    });
                }
                else
                {
                    var file = JsonSerializer.Deserialize<BookFile>(fileJson ?? string.Empty, SyncTrashJsonOptions);
                    if (file is null) continue;
                    bookFileId ??= file.Id;
                    if (!string.IsNullOrWhiteSpace(trashPath))
                        snapshot.LocalTrashFilePaths[TrashFileMapKey(id, file.Id)] = trashPath;
                    trashItems.Add(new S3SyncTrashItem
                    {
                        Id = id,
                        Kind = kind,
                        BookId = bookId,
                        BookFileId = bookFileId,
                        Title = title,
                        Format = format ?? file.Format,
                        Size = size,
                        DeletedAt = deletedAt,
                        File = new S3SyncBookFile
                        {
                            Id = file.Id,
                            BookId = file.BookId,
                            Format = file.Format,
                            FileName = Path.GetFileName(file.RelativePath.Replace('\\', '/')),
                            Size = file.Size,
                            Sha256 = file.Sha256,
                            ModifiedAt = deletedAt
                        }
                    });
                }
            }
        }
        snapshot.TrashItems = trashItems.Count == 0 ? null : trashItems.ToArray();

        var purges = new List<S3SyncTerminalPurge>();
        if (await TableExistsAsync(connection, transaction, "TerminalBookPurges", cancellationToken))
        {
            using var command = CreateCommand(connection, transaction, """
                SELECT EntityKey, BookId, BookFileId, PurgedAt, CandidateBlobHashesJson
                FROM TerminalBookPurges
                ORDER BY PurgedAt DESC;
                """);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var entityKey = reader.GetString(0);
                if (string.IsNullOrWhiteSpace(entityKey) || !Guid.TryParse(reader.GetString(1), out var bookId))
                    continue;
                Guid? fileId = !reader.IsDBNull(2) && Guid.TryParse(reader.GetString(2), out var parsedFile) ? parsedFile : null;
                var purgedAt = ParseTimestamp(reader.GetString(3));
                var hashes = JsonSerializer.Deserialize<string[]>(reader.GetString(4)) ?? [];
                purges.Add(new S3SyncTerminalPurge
                {
                    EntityKey = entityKey.ToLowerInvariant(),
                    BookId = bookId,
                    BookFileId = fileId,
                    PurgedAt = purgedAt,
                    CandidateBlobHashes = hashes.Where(IsSha256).Select(h => h.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList()
                });
            }
        }
        snapshot.TerminalPurges = purges.Count == 0 ? null : purges.ToArray();
    }

    private static string TrashFileMapKey(Guid trashId, Guid fileId) => $"{trashId:N}:{fileId:N}";

    private static List<S3SyncTerminalPurge> MergeTerminalPurges(params IEnumerable<S3SyncSnapshot>[] snapshotGroups)
    {
        var merged = new Dictionary<string, S3SyncTerminalPurge>(StringComparer.OrdinalIgnoreCase);
        foreach (var snapshot in snapshotGroups.SelectMany(group => group))
        {
            foreach (var purge in snapshot.TerminalPurges ?? [])
            {
                if (string.IsNullOrWhiteSpace(purge.EntityKey) || purge.BookId == Guid.Empty) continue;
                var normalizedKey = purge.EntityKey.Trim().ToLowerInvariant();
                if (!merged.TryGetValue(normalizedKey, out var existing))
                {
                    merged[normalizedKey] = new S3SyncTerminalPurge
                    {
                        EntityKey = normalizedKey,
                        BookId = purge.BookId,
                        BookFileId = purge.BookFileId,
                        PurgedAt = purge.PurgedAt,
                        CandidateBlobHashes = purge.CandidateBlobHashes
                            .Where(IsSha256).Select(h => h.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList()
                    };
                }
                else
                {
                    if (purge.PurgedAt > existing.PurgedAt) existing.PurgedAt = purge.PurgedAt;
                    existing.BookFileId ??= purge.BookFileId;
                    existing.CandidateBlobHashes = existing.CandidateBlobHashes
                        .Concat(purge.CandidateBlobHashes.Where(IsSha256).Select(h => h.ToLowerInvariant()))
                        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                }
            }
        }
        return merged.Values.OrderBy(item => item.PurgedAt).ToList();
    }

    private static void EnforceTerminalPurgeFence(
        IEnumerable<S3SyncSnapshot> snapshots,
        IReadOnlyCollection<S3SyncTerminalPurge> terminalPurges,
        HashSet<string>? restoredEntityKeys = null)
    {
        if (terminalPurges.Count == 0) return;
        var purgedBooks = terminalPurges
            .Where(item => item.EntityKey.StartsWith("book:", StringComparison.OrdinalIgnoreCase))
            .Select(item => item.BookId)
            .ToHashSet();
        var purgedFiles = terminalPurges
            .Where(item => item.EntityKey.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && item.BookFileId.HasValue)
            .Select(item => item.BookFileId!.Value)
            .ToHashSet();

        if (restoredEntityKeys is not null)
        {
            foreach (var bookId in purgedBooks)
                restoredEntityKeys.Remove(VersionKey("book", bookId));
            foreach (var fileId in purgedFiles)
                restoredEntityKeys.Remove(VersionKey("file", fileId));
        }

        foreach (var snapshot in snapshots)
        {
            if (purgedBooks.Count > 0)
            {
                snapshot.Books.RemoveAll(book => purgedBooks.Contains(book.Id));
                snapshot.CollectionItems.RemoveAll(item => purgedBooks.Contains(item.BookId));
                snapshot.BookReflections.RemoveAll(item => purgedBooks.Contains(item.BookId));
                snapshot.Bookmarks.RemoveAll(item => purgedBooks.Contains(item.BookId));
                snapshot.Progress.RemoveAll(item => purgedBooks.Contains(item.BookId));
                snapshot.Layouts.RemoveAll(item => purgedBooks.Contains(item.BookId));
            }

            if (purgedBooks.Count > 0 || purgedFiles.Count > 0)
            {
                var droppedFiles = snapshot.Files
                    .Where(file => purgedBooks.Contains(file.BookId) || purgedFiles.Contains(file.Id))
                    .Select(file => file.Id)
                    .ToHashSet();
                snapshot.Files.RemoveAll(file => droppedFiles.Contains(file.Id));
                if (droppedFiles.Count > 0)
                {
                    snapshot.Progress.RemoveAll(item => droppedFiles.Contains(item.BookFileId));
                    snapshot.Bookmarks.RemoveAll(item => droppedFiles.Contains(item.BookFileId));
                    snapshot.Layouts.RemoveAll(item => droppedFiles.Contains(item.BookFileId));
                }
                if (snapshot.TrashItems is { Length: > 0 })
                {
                    var remainingTrash = snapshot.TrashItems
                        .Where(item => !purgedBooks.Contains(item.BookId)
                            && (!item.BookFileId.HasValue || !purgedFiles.Contains(item.BookFileId.Value)))
                        .ToArray();
                    snapshot.TrashItems = remainingTrash.Length == 0 ? null : remainingTrash;
                }
            }
        }
    }

    private async Task<bool> ApplyRemoteTrashAndTerminalPurgesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        S3SyncSnapshot currentLocal,
        IReadOnlyCollection<S3SyncTerminalPurge> terminalPurges,
        IReadOnlyList<S3SyncSnapshot> remoteSnapshots,
        IReadOnlyDictionary<string, S3SyncTombstone> tombstoneIndex,
        ISet<string> remoteOnlyFileHashes,
        ICollection<string> pathsToDelete,
        CancellationToken cancellationToken)
    {
        var changed = false;
        await EnsureTerminalPurgesSchemaAsync(connection, transaction, cancellationToken);
        foreach (var purge in terminalPurges)
            changed |= await UpsertTerminalPurgeAsync(connection, transaction, purge, cancellationToken);

        var purgedBooks = terminalPurges
            .Where(item => item.EntityKey.StartsWith("book:", StringComparison.OrdinalIgnoreCase))
            .Select(item => item.BookId)
            .ToHashSet();
        var purgedFiles = terminalPurges
            .Where(item => item.EntityKey.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && item.BookFileId.HasValue)
            .Select(item => item.BookFileId!.Value)
            .ToHashSet();

        if (purgedBooks.Count > 0)
            changed |= await DeletePurgedBooksLocallyAsync(connection, transaction, purgedBooks, pathsToDelete, cancellationToken);
        if (purgedFiles.Count > 0)
            changed |= await DeletePurgedFilesLocallyAsync(connection, transaction, purgedFiles, pathsToDelete, cancellationToken);

        if (await TableExistsAsync(connection, transaction, "LibraryTrash", cancellationToken))
            changed |= await MergeTrashEntriesAsync(connection, transaction, currentLocal, remoteSnapshots,
                purgedBooks, purgedFiles, tombstoneIndex, remoteOnlyFileHashes, pathsToDelete, cancellationToken);

        return changed;
    }

    private async Task<bool> DeletePurgedBooksLocallyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyCollection<Guid> purgedBooks,
        ICollection<string> pathsToDelete,
        CancellationToken cancellationToken)
    {
        var changed = false;
        foreach (var bookId in purgedBooks)
        {
            var idText = bookId.ToString();
            using (var fileQuery = CreateCommand(connection, transaction, "SELECT RelativePath FROM BookFiles WHERE BookId = $bookId;"))
            {
                AddParameter(fileQuery, "$bookId", idText);
                await using var reader = await fileQuery.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    QueueRelativeDelete(reader.GetString(0), pathsToDelete);
            }
            using (var coverQuery = CreateCommand(connection, transaction, "SELECT CoverPath FROM Books WHERE Id = $id;"))
            {
                AddParameter(coverQuery, "$id", idText);
                if (await coverQuery.ExecuteScalarAsync(cancellationToken) is string coverPath)
                    QueueRelativeDelete(coverPath, pathsToDelete);
            }
            using (var trashQuery = CreateCommand(connection, transaction, "SELECT TrashPath, TrashCoverPath FROM LibraryTrash WHERE BookId = $bookId;"))
            {
                AddParameter(trashQuery, "$bookId", idText);
                await using var reader = await trashQuery.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    QueueRelativeDelete(NullableString(reader, 0), pathsToDelete);
                    QueueRelativeDelete(NullableString(reader, 1), pathsToDelete);
                }
            }

            if (await TableExistsAsync(connection, transaction, "ReaderBookReflections", cancellationToken))
                changed |= await ExecuteBookDeleteAsync(connection, transaction, "DELETE FROM ReaderBookReflections WHERE BookId = $id;", idText, cancellationToken);
            changed |= await ExecuteBookDeleteAsync(connection, transaction, "DELETE FROM LibraryTrash WHERE BookId = $id;", idText, cancellationToken);
            changed |= await ExecuteBookDeleteAsync(connection, transaction, "DELETE FROM Books WHERE Id = $id;", idText, cancellationToken);
        }
        return changed;
    }

    private async Task<bool> DeletePurgedFilesLocallyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyCollection<Guid> purgedFiles,
        ICollection<string> pathsToDelete,
        CancellationToken cancellationToken)
    {
        var changed = false;
        foreach (var fileId in purgedFiles)
        {
            var idText = fileId.ToString();
            using (var fileQuery = CreateCommand(connection, transaction, "SELECT RelativePath FROM BookFiles WHERE Id = $id;"))
            {
                AddParameter(fileQuery, "$id", idText);
                if (await fileQuery.ExecuteScalarAsync(cancellationToken) is string relativePath)
                    QueueRelativeDelete(relativePath, pathsToDelete);
            }
            using (var trashQuery = CreateCommand(connection, transaction, "SELECT TrashPath FROM LibraryTrash WHERE BookFileId = $id;"))
            {
                AddParameter(trashQuery, "$id", idText);
                await using var reader = await trashQuery.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    QueueRelativeDelete(NullableString(reader, 0), pathsToDelete);
            }

            if (await TableExistsAsync(connection, transaction, "ReaderAnnotations", cancellationToken))
                changed |= await ExecuteBookDeleteAsync(connection, transaction, "DELETE FROM ReaderAnnotations WHERE BookFileId = $id;", idText, cancellationToken);
            changed |= await ExecuteBookDeleteAsync(connection, transaction, "DELETE FROM LibraryTrash WHERE BookFileId = $id;", idText, cancellationToken);
            changed |= await ExecuteBookDeleteAsync(connection, transaction, "DELETE FROM BookFiles WHERE Id = $id;", idText, cancellationToken);
        }
        return changed;
    }

    private async Task<bool> MergeTrashEntriesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        S3SyncSnapshot currentLocal,
        IReadOnlyList<S3SyncSnapshot> remoteSnapshots,
        IReadOnlySet<Guid> purgedBooks,
        IReadOnlySet<Guid> purgedFiles,
        IReadOnlyDictionary<string, S3SyncTombstone> tombstoneIndex,
        ISet<string> remoteOnlyFileHashes,
        ICollection<string> pathsToDelete,
        CancellationToken cancellationToken)
    {
        var changed = false;
        var liveBooks = new Dictionary<Guid, DateTimeOffset>();
        using (var liveBookCmd = CreateCommand(connection, transaction, "SELECT Id, UpdatedAt FROM Books;"))
        await using (var reader = await liveBookCmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                if (Guid.TryParse(reader.GetString(0), out var id))
                    liveBooks[id] = ParseTimestamp(reader.GetString(1));
        }

        var liveFiles = new Dictionary<Guid, DateTimeOffset>();
        using (var liveFileCmd = CreateCommand(connection, transaction, "SELECT Id, SyncUpdatedAt FROM BookFiles;"))
        await using (var reader = await liveFileCmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                if (Guid.TryParse(reader.GetString(0), out var id))
                    liveFiles[id] = ParseTimestamp(reader.GetString(1));
        }

        var localTrashById = (currentLocal.TrashItems ?? []).ToDictionary(item => item.Id);
        foreach (var localItem in localTrashById.Values)
        {
            var superseded = IsTombstoned(tombstoneIndex, "trash", localItem.Id, localItem.DeletedAt, localItem.SyncVersion)
                || (localItem.Kind == LibraryTrashItemKind.Book && liveBooks.TryGetValue(localItem.BookId, out var bookUpdated) && bookUpdated > localItem.DeletedAt)
                || (localItem.Kind == LibraryTrashItemKind.File && localItem.BookFileId is { } fileId && liveFiles.TryGetValue(fileId, out var fileUpdated) && fileUpdated > localItem.DeletedAt);
            if (!superseded) continue;

            using var readPaths = CreateCommand(connection, transaction, "SELECT TrashPath, TrashCoverPath FROM LibraryTrash WHERE Id = $id;");
            AddParameter(readPaths, "$id", localItem.Id.ToString());
            await using (var reader = await readPaths.ExecuteReaderAsync(cancellationToken))
            {
                if (await reader.ReadAsync(cancellationToken))
                {
                    QueueRelativeDelete(NullableString(reader, 0), pathsToDelete);
                    QueueRelativeDelete(NullableString(reader, 1), pathsToDelete);
                }
            }
            changed |= await ExecuteBookDeleteAsync(connection, transaction, "DELETE FROM LibraryTrash WHERE Id = $id;", localItem.Id.ToString(), cancellationToken);
        }

        var remoteCandidates = remoteSnapshots
            .SelectMany(snapshot => snapshot.TrashItems ?? [])
            .GroupBy(item => item.Id)
            .Select(group => group.OrderByDescending(item => item.DeletedAt).First());

        foreach (var item in remoteCandidates)
        {
            if (item.Id == Guid.Empty || item.BookId == Guid.Empty) continue;
            if (purgedBooks.Contains(item.BookId) || (item.BookFileId.HasValue && purgedFiles.Contains(item.BookFileId.Value))) continue;
            if (IsTombstoned(tombstoneIndex, "trash", item.Id, item.DeletedAt, item.SyncVersion)) continue;
            if (item.Kind == LibraryTrashItemKind.Book && liveBooks.TryGetValue(item.BookId, out var bookUpdated) && bookUpdated >= item.DeletedAt) continue;
            if (item.Kind == LibraryTrashItemKind.File && item.BookFileId is { } fId && liveFiles.TryGetValue(fId, out var fileUpdated) && fileUpdated >= item.DeletedAt) continue;
            if (localTrashById.ContainsKey(item.Id)) continue;

            if (item.Kind == LibraryTrashItemKind.Book)
            {
                if (item.Book is null) continue;
                var files = (item.Files ?? []).Select(file => new BookFile
                {
                    Id = file.Id,
                    BookId = item.Book.Id,
                    Format = file.Format,
                    RelativePath = Path.Combine("library", item.Book.Id.ToString("N"), Path.GetFileName(file.FileName.Replace('\\', '/'))),
                    Size = file.Size,
                    Sha256 = file.Sha256
                }).ToList();
                foreach (var file in files)
                    if (IsSha256(file.Sha256)) remoteOnlyFileHashes.Add(file.Sha256);

                var originalCover = string.IsNullOrWhiteSpace(item.CoverFileName)
                    ? null
                    : Path.Combine("covers", item.Book.Id.ToString("N") + NormalizeCoverExtension(item.CoverFileName));
                var book = new Book
                {
                    Id = item.Book.Id,
                    Title = item.Book.Title,
                    Authors = item.Book.Authors,
                    Series = item.Book.Series,
                    SeriesIndex = item.Book.SeriesIndex,
                    Description = item.Book.Description,
                    Publisher = item.Book.Publisher,
                    PublishDate = item.Book.PublishDate,
                    Isbn = item.Book.Isbn,
                    PageCount = item.Book.PageCount,
                    Binding = item.Book.Binding,
                    OnlineRating = item.Book.OnlineRating,
                    OnlineRatingCount = item.Book.OnlineRatingCount,
                    Tags = item.Book.Tags,
                    Category = item.Book.Category,
                    IsFavorite = item.Book.IsFavorite,
                    ReadingStatus = item.Book.ReadingStatus,
                    CreatedAt = item.Book.CreatedAt,
                    UpdatedAt = item.Book.UpdatedAt,
                    CoverPath = originalCover,
                    Files = files,
                    CollectionIds = (item.CollectionIds ?? []).ToList()
                };
                var insert = CreateCommand(connection, transaction, """
                    INSERT OR IGNORE INTO LibraryTrash
                        (Id, Kind, BookId, Title, Format, Size, DeletedAt, BookJson, FileJson, BookFileId,
                         TrashPath, OriginalPath, TrashCoverPath, OriginalCoverPath, CoverSha256)
                    VALUES
                        ($id, $kind, $bookId, $title, NULL, $size, $deletedAt, $bookJson, NULL, NULL,
                         '', $originalPath, NULL, $originalCoverPath, $coverSha256);
                    """);
                AddParameter(insert, "$id", item.Id.ToString());
                AddParameter(insert, "$kind", (int)LibraryTrashItemKind.Book);
                AddParameter(insert, "$bookId", book.Id.ToString());
                AddParameter(insert, "$title", item.Title);
                AddParameter(insert, "$size", item.Size);
                AddParameter(insert, "$deletedAt", item.DeletedAt.ToString("O"));
                AddParameter(insert, "$bookJson", JsonSerializer.Serialize(book, SyncTrashJsonOptions));
                AddParameter(insert, "$originalPath", Path.Combine("library", book.Id.ToString("N")));
                AddParameter(insert, "$originalCoverPath", (object?)originalCover ?? DBNull.Value);
                AddParameter(insert, "$coverSha256", (object?)item.CoverHash ?? DBNull.Value);
                changed |= await insert.ExecuteNonQueryAsync(cancellationToken) > 0;
            }
            else if (item.File is not null)
            {
                if (IsSha256(item.File.Sha256)) remoteOnlyFileHashes.Add(item.File.Sha256);
                var originalPath = Path.Combine("library", item.BookId.ToString("N"), Path.GetFileName(item.File.FileName.Replace('\\', '/')));
                var file = new BookFile
                {
                    Id = item.File.Id,
                    BookId = item.BookId,
                    Format = item.File.Format,
                    RelativePath = originalPath,
                    Size = item.File.Size,
                    Sha256 = item.File.Sha256
                };
                var insert = CreateCommand(connection, transaction, """
                    INSERT OR IGNORE INTO LibraryTrash
                        (Id, Kind, BookId, Title, Format, Size, DeletedAt, BookJson, FileJson, BookFileId,
                         TrashPath, OriginalPath, TrashCoverPath, OriginalCoverPath, CoverSha256)
                    VALUES
                        ($id, $kind, $bookId, $title, $format, $size, $deletedAt, NULL, $fileJson, $bookFileId,
                         '', $originalPath, NULL, NULL, NULL);
                    """);
                AddParameter(insert, "$id", item.Id.ToString());
                AddParameter(insert, "$kind", (int)LibraryTrashItemKind.File);
                AddParameter(insert, "$bookId", item.BookId.ToString());
                AddParameter(insert, "$title", item.Title);
                AddParameter(insert, "$format", item.Format ?? file.Format);
                AddParameter(insert, "$size", item.Size);
                AddParameter(insert, "$deletedAt", item.DeletedAt.ToString("O"));
                AddParameter(insert, "$fileJson", JsonSerializer.Serialize(file, SyncTrashJsonOptions));
                AddParameter(insert, "$bookFileId", file.Id.ToString());
                AddParameter(insert, "$originalPath", originalPath);
                changed |= await insert.ExecuteNonQueryAsync(cancellationToken) > 0;
            }
        }
        return changed;
    }

    private IEnumerable<string> CollectTrashReferencedBlobKeys(S3SyncSettings settings, IEnumerable<S3SyncSnapshot> snapshots)
    {
        foreach (var snapshot in snapshots)
        {
            foreach (var item in snapshot.TrashItems ?? [])
            {
                if (IsSha256(item.CoverHash))
                    foreach (var key in BlobKeys(settings, item.CoverHash!)) yield return key;
                foreach (var file in item.Files ?? [])
                    if (IsSha256(file.Sha256))
                        foreach (var key in BlobKeys(settings, file.Sha256)) yield return key;
                if (item.File is not null && IsSha256(item.File.Sha256))
                    foreach (var key in BlobKeys(settings, item.File.Sha256)) yield return key;
            }
        }
    }

    private async Task<List<(string EntityKey, List<string> Hashes)>> ReadPendingTerminalPurgesAsync(
        CancellationToken cancellationToken)
    {
        var pendingRows = new List<(string EntityKey, List<string> Hashes)>();
        using (await AppDataProcessLock.AcquireAsync(_paths, cancellationToken))
        await using (var connection = await OpenDatabaseConnectionAsync(cancellationToken))
        {
            if (await TableExistsAsync(connection, null, "TerminalBookPurges", cancellationToken))
            {
                using var read = CreateCommand(connection, null, """
                    SELECT EntityKey, CandidateBlobHashesJson
                    FROM TerminalBookPurges
                    WHERE PhysicallyReclaimedAt IS NULL;
                    """);
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var hashes = (JsonSerializer.Deserialize<string[]>(reader.GetString(1)) ?? [])
                        .Where(IsSha256).Select(h => h.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
                    pendingRows.Add((reader.GetString(0), hashes));
                }
            }
        }
        return pendingRows;
    }

    private HashSet<string> CollectReclaimCandidateBlobKeys(
        S3SyncSettings settings,
        IReadOnlyList<(string EntityKey, List<string> Hashes)> pendingRows,
        IReadOnlyList<SyncObjectMetadata> blobObjects,
        ISet<string> referencedBlobKeys)
    {
        var blobKeySet = blobObjects.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        var candidateKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, hashes) in pendingRows)
        {
            foreach (var hash in hashes)
                foreach (var key in BlobKeys(settings, hash))
                    if (blobKeySet.Contains(key) && !referencedBlobKeys.Contains(key))
                        candidateKeys.Add(key);
        }
        return candidateKeys;
    }

    private async Task MarkTerminalPurgesReclaimedAsync(
        S3SyncSettings settings,
        IReadOnlyList<(string EntityKey, List<string> Hashes)> pendingRows,
        ISet<string> failedKeys,
        CancellationToken cancellationToken)
    {
        var reclaimedEntities = new List<string>();
        foreach (var (entityKey, hashes) in pendingRows)
        {
            var hasFailure = hashes.Any(hash => BlobKeys(settings, hash).Any(failedKeys.Contains));
            if (!hasFailure) reclaimedEntities.Add(entityKey);
        }
        if (reclaimedEntities.Count == 0) return;

        var nowText = DateTimeOffset.UtcNow.ToString("O");
        using (await AppDataProcessLock.AcquireAsync(_paths, cancellationToken))
        await using (var connection = await OpenDatabaseConnectionAsync(cancellationToken))
        {
            foreach (var entityKey in reclaimedEntities)
            {
                using var update = CreateCommand(connection, null, """
                    UPDATE TerminalBookPurges
                    SET PhysicallyReclaimedAt = $reclaimedAt
                    WHERE EntityKey = $key AND PhysicallyReclaimedAt IS NULL;
                    """);
                AddParameter(update, "$reclaimedAt", nowText);
                AddParameter(update, "$key", entityKey);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
        }
    }

    private async Task<HashSet<string>> ReclaimTerminallyPurgedBlobsAsync(
        ISyncObjectStore client,
        S3SyncSettings settings,
        IReadOnlyList<SyncObjectMetadata> blobObjects,
        ISet<string> referencedBlobKeys,
        ICollection<string> cleanupErrors,
        CancellationToken cancellationToken)
    {
        var deletedKeys = new HashSet<string>(StringComparer.Ordinal);
        var pendingRows = await ReadPendingTerminalPurgesAsync(cancellationToken);
        if (pendingRows.Count == 0) return deletedKeys;

        var candidateKeys = CollectReclaimCandidateBlobKeys(settings, pendingRows, blobObjects, referencedBlobKeys);
        var failedKeys = new HashSet<string>(StringComparer.Ordinal);
        if (candidateKeys.Count > 0)
        {
            var toDelete = candidateKeys.OrderBy(item => item, StringComparer.Ordinal).ToArray();
            if (client is ISyncBatchDeleteStore batchStore)
            {
                try
                {
                    await batchStore.DeleteBatchAsync(toDelete, cancellationToken);
                    foreach (var key in toDelete) deletedKeys.Add(key);
                }
                catch (Exception exception) when (exception is IOException or HttpRequestException or AmazonS3Exception or TimeoutException)
                {
                    cleanupErrors.Add(exception.Message);
                    foreach (var key in toDelete) failedKeys.Add(key);
                }
            }
            else
            {
                foreach (var key in toDelete)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        await client.DeleteAsync(key, cancellationToken);
                        deletedKeys.Add(key);
                    }
                    catch (Exception exception) when (exception is IOException or HttpRequestException or AmazonS3Exception or TimeoutException)
                    {
                        cleanupErrors.Add(exception.Message);
                        failedKeys.Add(key);
                    }
                }
            }
        }

        await MarkTerminalPurgesReclaimedAsync(settings, pendingRows, failedKeys, cancellationToken);
        return deletedKeys;
    }

    private void QueueRelativeDelete(string? relativePath, ICollection<string> pathsToDelete)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return;
        var resolved = ResolveDataPath(relativePath);
        if (resolved is null) return;
        if (Directory.Exists(resolved))
        {
            foreach (var file in Directory.EnumerateFiles(resolved, "*", SearchOption.AllDirectories))
                pathsToDelete.Add(file);
        }
        else
        {
            pathsToDelete.Add(resolved);
        }
    }

    private static async Task<bool> ExecuteBookDeleteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        string idText,
        CancellationToken cancellationToken)
    {
        using var command = CreateCommand(connection, transaction, sql);
        AddParameter(command, "$id", idText);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static async Task EnsureTerminalPurgesSchemaAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        using var command = CreateCommand(connection, transaction, """
            CREATE TABLE IF NOT EXISTS TerminalBookPurges (
                EntityKey TEXT PRIMARY KEY,
                BookId TEXT NOT NULL,
                BookFileId TEXT NULL,
                PurgedAt TEXT NOT NULL,
                CandidateBlobHashesJson TEXT NOT NULL DEFAULT '[]',
                PhysicallyReclaimedAt TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_TerminalBookPurges_Reclaimed ON TerminalBookPurges(PhysicallyReclaimedAt);
            """);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> UpsertTerminalPurgeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        S3SyncTerminalPurge purge,
        CancellationToken cancellationToken)
    {
        var hashes = purge.CandidateBlobHashes
            .Where(IsSha256).Select(h => h.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        string? existingJson = null;
        using (var read = CreateCommand(connection, transaction, "SELECT CandidateBlobHashesJson FROM TerminalBookPurges WHERE EntityKey = $key LIMIT 1;"))
        {
            AddParameter(read, "$key", purge.EntityKey);
            existingJson = await read.ExecuteScalarAsync(cancellationToken) as string;
        }
        if (existingJson is not null)
        {
            var existing = JsonSerializer.Deserialize<string[]>(existingJson) ?? [];
            foreach (var h in existing)
                if (IsSha256(h)) hashes.Add(h.ToLowerInvariant());
        }
        var hashesJson = JsonSerializer.Serialize(hashes.OrderBy(h => h, StringComparer.Ordinal).ToArray());
        if (existingJson == hashesJson) return false;
        using var upsert = CreateCommand(connection, transaction, """
            INSERT INTO TerminalBookPurges (EntityKey, BookId, BookFileId, PurgedAt, CandidateBlobHashesJson, PhysicallyReclaimedAt)
            VALUES ($key, $bookId, $fileId, $purgedAt, $hashes, NULL)
            ON CONFLICT(EntityKey) DO UPDATE SET
                PurgedAt = excluded.PurgedAt,
                CandidateBlobHashesJson = excluded.CandidateBlobHashesJson,
                PhysicallyReclaimedAt = CASE
                    WHEN TerminalBookPurges.CandidateBlobHashesJson = excluded.CandidateBlobHashesJson THEN TerminalBookPurges.PhysicallyReclaimedAt
                    ELSE NULL
                END;
            """);
        AddParameter(upsert, "$key", purge.EntityKey);
        AddParameter(upsert, "$bookId", purge.BookId.ToString());
        AddParameter(upsert, "$fileId", (object?)purge.BookFileId?.ToString() ?? DBNull.Value);
        AddParameter(upsert, "$purgedAt", purge.PurgedAt.ToString("O"));
        AddParameter(upsert, "$hashes", hashesJson);
        return await upsert.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static async Task<bool> TableExistsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string tableName,
        CancellationToken cancellationToken)
    {
        using var command = CreateCommand(connection, transaction, "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name);");
        AddParameter(command, "$name", tableName);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) != 0;
    }

    private static async Task<bool> ColumnExistsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string tableName,
        string columnName,
        CancellationToken cancellationToken)
    {
        using var command = CreateCommand(connection, transaction, $"PRAGMA table_info({tableName});");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}
