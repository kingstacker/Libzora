using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>
/// Library trash: move, restore, purge and staging recovery.
/// </summary>
public sealed partial class SqliteBookLibraryService
{
    public async Task<IReadOnlyList<LibraryTrashItem>> GetTrashItemsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Kind, BookId, Title, Format, Size, DeletedAt
            FROM LibraryTrash
            ORDER BY DeletedAt DESC;
            """;
        var items = new List<LibraryTrashItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!Guid.TryParse(reader.GetString(0), out var id)
                || !Guid.TryParse(reader.GetString(2), out var bookId)
                || !Enum.IsDefined(typeof(LibraryTrashItemKind), reader.GetInt32(1)))
                continue;

            items.Add(new LibraryTrashItem(
                id,
                (LibraryTrashItemKind)reader.GetInt32(1),
                bookId,
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt64(5),
                DateTimeOffset.Parse(reader.GetString(6))));
        }
        return items;
    }

    public async Task RestoreTrashItemAsync(
        Guid trashItemId,
        CancellationToken cancellationToken = default)
    {
        using var processLease = await AppDataProcessLock.AcquireAsync(_paths, cancellationToken);
        await _databaseGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            var entry = await ReadTrashEntryAsync(connection, trashItemId, cancellationToken)
                ?? throw new FileNotFoundException("回收站项目不存在，可能已被其他设备处理。");

            if (entry.Kind == LibraryTrashItemKind.Book)
                await RestoreBookFromTrashAsync(connection, entry, cancellationToken);
            else
                await RestoreFileFromTrashAsync(connection, entry, cancellationToken);
            NotifyDataChanged();
        }
        finally { _databaseGate.Release(); }
    }

    public async Task PurgeTrashItemAsync(
        Guid trashItemId,
        CancellationToken cancellationToken = default)
    {
        using var processLease = await AppDataProcessLock.AcquireAsync(_paths, cancellationToken);
        await _databaseGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            var entry = await ReadTrashEntryAsync(connection, trashItemId, cancellationToken)
                ?? throw new FileNotFoundException("回收站项目不存在，可能已被其他设备处理。");

            var stagingDirectory = GetPurgeStagingDirectory(entry.Id);
            if (Directory.Exists(stagingDirectory))
            {
                await RecoverPurgeStagingDirectoryAsync(connection, stagingDirectory, cancellationToken);
                if (Directory.Exists(stagingDirectory))
                    throw new IOException("上一次永久清理的暂存内容无法自动恢复。");
            }

            var hasLocalBody = !string.IsNullOrWhiteSpace(entry.TrashPath);
            var hasLocalCover = !string.IsNullOrWhiteSpace(entry.TrashCoverPath);
            var bodySource = hasLocalBody ? ResolveDataPath(entry.TrashPath) : null;
            var coverSource = hasLocalCover ? ResolveDataPath(entry.TrashCoverPath!) : null;
            var stagedBody = GetPurgeStagedBodyPath(stagingDirectory);
            var stagedCover = coverSource is null ? null : GetPurgeStagedCoverPath(stagingDirectory, coverSource);
            var stagingCreated = false;
            var bodyMoved = false;
            var coverMoved = false;

            if (hasLocalBody || hasLocalCover)
            {
                var manifest = new LibraryTrashPurgeManifest
                {
                    TrashItemId = entry.Id,
                    TrashPath = hasLocalBody ? entry.TrashPath : entry.OriginalPath,
                    TrashCoverPath = entry.TrashCoverPath,
                    CreatedAt = DateTimeOffset.UtcNow
                };
                try
                {
                    Directory.CreateDirectory(stagingDirectory);
                    stagingCreated = true;
                    await WritePurgeManifestAsync(stagingDirectory, manifest, cancellationToken);
                    if (bodySource is not null)
                        bodyMoved = MovePath(bodySource, stagedBody);
                    if (coverSource is not null && stagedCover is not null)
                        coverMoved = MovePath(coverSource, stagedCover);
                }
                catch
                {
                    if (coverSource is not null)
                        RestoreStagedPurgePath(stagedCover, coverSource, "封面", coverMoved);
                    if (bodySource is not null)
                        RestoreStagedPurgePath(stagedBody, bodySource, "书籍内容", bodyMoved);
                    if (stagingCreated)
                        TryDeletePurgeStagingDirectory(stagingDirectory, "准备永久清理失败后的回滚");
                    throw;
                }
            }

            using var pruning = new TrashFilePruning(_paths);
            try
            {
                await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
                try
                {
                    if (entry.Kind == LibraryTrashItemKind.Book)
                    {
                        if (ShouldDeleteAnnotationsWhenDeletingBook()
                            && await TableExistsAsync(connection, transaction, "ReaderAnnotations", cancellationToken))
                            await DeletePurgeReaderRowsAsync(
                                connection,
                                transaction,
                                "DELETE FROM ReaderAnnotations WHERE BookId = $bookId; DELETE FROM ReaderPageTabs WHERE BookId = $bookId;",
                                "$bookId",
                                entry.BookId,
                                cancellationToken);
                        if (await TableExistsAsync(connection, transaction, "ReaderBookReflections", cancellationToken))
                            await DeletePurgeReaderRowsAsync(
                                connection,
                                transaction,
                                "DELETE FROM ReaderBookReflections WHERE BookId = $bookId;",
                                "$bookId",
                                entry.BookId,
                                cancellationToken);
                    }
                    else if (entry.BookFileId is { } purgedFileId
                        && await TableExistsAsync(connection, transaction, "ReaderAnnotations", cancellationToken))
                    {
                        await DeletePurgeReaderRowsAsync(
                            connection,
                            transaction,
                            "DELETE FROM ReaderAnnotations WHERE BookFileId = $bookFileId; DELETE FROM ReaderPageTabs WHERE BookFileId = $bookFileId;",
                            "$bookFileId",
                            purgedFileId,
                            cancellationToken);
                    }

                    await RecordTerminalPurgeAsync(connection, transaction, entry, cancellationToken);
                    if (entry.Kind == LibraryTrashItemKind.File && entry.BookFileId is { } fileId)
                        await pruning.ApplyAsync(connection, transaction, new HashSet<Guid> { fileId }, cancellationToken);
                    await RecordTrashSyncDeletionAsync(connection, transaction, entry.Id, cancellationToken);

                    var delete = connection.CreateCommand();
                    delete.Transaction = transaction;
                    delete.CommandText = "DELETE FROM LibraryTrash WHERE Id = $id;";
                    delete.Parameters.AddWithValue("$id", trashItemId.ToString());
                    await delete.ExecuteNonQueryAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    pruning.Commit();
                }
                catch
                {
                    try
                    {
                        await transaction.RollbackAsync(CancellationToken.None);
                    }
                    catch (Exception rollbackException)
                    {
                        LogLibraryTrashRecovery("永久清理数据库回滚失败。", rollbackException);
                    }
                    throw;
                }
            }
            catch
            {
                var coverRestored = coverSource is null || RestoreStagedPurgePath(stagedCover, coverSource, "封面", coverMoved);
                var bodyRestored = bodySource is null || RestoreStagedPurgePath(stagedBody, bodySource, "书籍内容", bodyMoved);
                if (stagingCreated && coverRestored && bodyRestored)
                    TryDeletePurgeStagingDirectory(stagingDirectory, "永久清理失败后的回滚");
                throw;
            }

            if (stagingCreated)
                TryDeletePurgeStagingDirectory(stagingDirectory, "永久清理完成后的清理");
            NotifyDataChanged();
        }
        finally { _databaseGate.Release(); }
    }

    public async Task<int> GetPendingCloudPurgeCountAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        using var exists = connection.CreateCommand();
        exists.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'TerminalBookPurges');";
        if (Convert.ToInt64(await exists.ExecuteScalarAsync(cancellationToken)) == 0) return 0;
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM TerminalBookPurges
            WHERE PhysicallyReclaimedAt IS NULL
              AND CandidateBlobHashesJson <> '[]'
              AND CandidateBlobHashesJson <> '';
            """;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    private async Task MoveBookToTrashAsync(
        SqliteConnection connection,
        Book book,
        CancellationToken cancellationToken,
        BookDeletionMode mode = BookDeletionMode.PreserveReadingMaterials)
    {
        var deleteAllRelatedData = mode == BookDeletionMode.DeleteAllRelatedData;
        var trashId = Guid.NewGuid();
        var retainedCoverPath = deleteAllRelatedData ? null : PreserveReadingMaterialCover(book.Id, book.CoverPath);
        var trashDirectory = Path.Combine(_paths.Trash, "books", trashId.ToString("N"));
        var originalDirectory = Path.Combine(_paths.Library, book.Id.ToString("N"));
        var trashPath = Path.GetRelativePath(_paths.Data, trashDirectory);
        var originalPath = Path.GetRelativePath(_paths.Data, originalDirectory);
        var trashCoverPath = string.IsNullOrWhiteSpace(book.CoverPath)
            ? null
            : Path.GetRelativePath(
                _paths.Data,
                Path.Combine(_paths.Trash, "covers", trashId.ToString("N"), "cover" + Path.GetExtension(book.CoverPath)));
        var originalCoverPath = book.CoverPath;
        var coverSha256 = string.IsNullOrWhiteSpace(originalCoverPath)
            ? null
            : await ComputeFileSha256LowerAsync(ResolveDataPath(originalCoverPath), cancellationToken);

        try
        {
            MovePath(originalDirectory, trashDirectory);
            if (!string.IsNullOrWhiteSpace(originalCoverPath))
            {
                var originalCover = ResolveDataPath(originalCoverPath);
                var movedCover = ResolveDataPath(trashCoverPath!);
                MovePath(originalCover, movedCover);
            }
        }
        catch
        {
            MovePathBack(trashDirectory, originalDirectory);
            if (!string.IsNullOrWhiteSpace(trashCoverPath))
                MovePathBack(ResolveDataPath(trashCoverPath), ResolveDataPath(originalCoverPath!));
            throw;
        }

        var entry = new TrashEntry
        {
            Id = trashId,
            Kind = LibraryTrashItemKind.Book,
            BookId = book.Id,
            Title = book.Title,
            Format = null,
            Size = book.Files.Sum(file => Math.Max(0, file.Size)),
            DeletedAt = DateTimeOffset.UtcNow,
            BookJson = JsonSerializer.Serialize(book, TrashJsonOptions),
            TrashPath = Directory.Exists(trashDirectory) ? trashPath : string.Empty,
            OriginalPath = originalPath,
            TrashCoverPath = trashCoverPath is not null && File.Exists(ResolveDataPath(trashCoverPath)) ? trashCoverPath : null,
            OriginalCoverPath = originalCoverPath,
            CoverSha256 = coverSha256
        };

        try
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            try
            {
                await InsertTrashEntryAsync(connection, transaction, entry, cancellationToken);
                if (ShouldDeleteAnnotationsWhenDeletingBook()
                    && await TableExistsAsync(connection, transaction, "ReaderAnnotations", cancellationToken))
                {
                    var annotations = connection.CreateCommand();
                    annotations.Transaction = transaction;
                    annotations.CommandText = "DELETE FROM ReaderAnnotations WHERE BookId = $id; DELETE FROM ReaderPageTabs WHERE BookId = $id;";
                    annotations.Parameters.AddWithValue("$id", book.Id.ToString());
                    await annotations.ExecuteNonQueryAsync(cancellationToken);
                }

                var delete = connection.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM Books WHERE Id = $id;";
                delete.Parameters.AddWithValue("$id", book.Id.ToString());
                await delete.ExecuteNonQueryAsync(cancellationToken);
                using var retainedCover = connection.CreateCommand();
                retainedCover.Transaction = transaction;
                retainedCover.CommandText = "UPDATE ReadingMaterialBooks SET CoverPath=$cover WHERE Id=$id;";
                retainedCover.Parameters.AddWithValue("$id", book.Id.ToString());
                retainedCover.Parameters.AddWithValue("$cover", (object?)retainedCoverPath ?? DBNull.Value);
                await retainedCover.ExecuteNonQueryAsync(cancellationToken);
                if (deleteAllRelatedData)
                    await DeleteAllRelatedBookDataAsync(connection, transaction, book.Id, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }
        }
        catch
        {
            MovePathBack(trashDirectory, originalDirectory);
            if (!string.IsNullOrWhiteSpace(trashCoverPath))
                MovePathBack(ResolveDataPath(trashCoverPath), ResolveDataPath(originalCoverPath!));
            throw;
        }
    }

    private async Task MoveFileToTrashAsync(
        SqliteConnection connection,
        Book book,
        BookFile file,
        CancellationToken cancellationToken)
    {
        var trashId = Guid.NewGuid();
        var originalPath = file.RelativePath;
        var sourcePath = ResolveDataPath(originalPath);
        var trashDirectory = Path.Combine(_paths.Trash, "files", trashId.ToString("N"));
        var trashFilePath = Path.Combine(trashDirectory, SanitizeFileName(Path.GetFileName(originalPath)));
        var trashPath = Path.GetRelativePath(_paths.Data, trashFilePath);
        var movedFile = MovePath(sourcePath, trashFilePath);

        var entry = new TrashEntry
        {
            Id = trashId,
            Kind = LibraryTrashItemKind.File,
            BookId = book.Id,
            BookFileId = file.Id,
            Title = book.Title,
            Format = file.Format,
            Size = file.Size,
            DeletedAt = DateTimeOffset.UtcNow,
            FileJson = JsonSerializer.Serialize(file, TrashJsonOptions),
            TrashPath = movedFile ? trashPath : string.Empty,
            OriginalPath = originalPath
        };

        try
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            try
            {
                await InsertTrashEntryAsync(connection, transaction, entry, cancellationToken);
                var delete = connection.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM BookFiles WHERE Id = $id AND BookId = $bookId;";
                delete.Parameters.AddWithValue("$id", file.Id.ToString());
                delete.Parameters.AddWithValue("$bookId", book.Id.ToString());
                await delete.ExecuteNonQueryAsync(cancellationToken);

                var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = "UPDATE Books SET UpdatedAt = $updatedAt WHERE Id = $bookId;";
                update.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
                update.Parameters.AddWithValue("$bookId", book.Id.ToString());
                await update.ExecuteNonQueryAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }
        }
        catch
        {
            MovePathBack(trashFilePath, sourcePath);
            throw;
        }
    }

    private async Task RestoreBookFromTrashAsync(
        SqliteConnection connection,
        TrashEntry entry,
        CancellationToken cancellationToken)
    {
        var book = JsonSerializer.Deserialize<Book>(entry.BookJson ?? string.Empty, TrashJsonOptions)
            ?? throw new InvalidDataException("回收站中的书籍记录无法读取。");
        book.Files ??= [];
        book.CollectionIds ??= [];
        if (await IsEntityTerminallyPurgedAsync(connection, "book", book.Id, cancellationToken))
            throw new InvalidOperationException("该书籍已被永久清理，无法恢复。");
        if (await BookExistsAsync(connection, book.Id, cancellationToken))
            throw new InvalidOperationException("同 ID 的书籍已经存在，无法恢复。");
        // Older clients could persist a whole-book entry alongside a file purge.
        // Recheck before moving the entire directory, even without another sync.
        var purgedFiles = new HashSet<Guid>();
        foreach (var file in book.Files)
            if (await IsEntityTerminallyPurgedAsync(connection, "file", file.Id, cancellationToken))
                purgedFiles.Add(file.Id);
        using var pruning = new TrashFilePruning(_paths);
        if (pruning.Filter(book, purgedFiles, entry.Id, entry.TrashPath, entry.OriginalPath) && book.Files.Count == 0)
            throw new InvalidOperationException("该书籍或格式已被永久清理，无法恢复。");
        foreach (var file in book.Files)
        {
            if (await FindFileByHashAsync(connection, file.Sha256, cancellationToken) is not null)
                throw new InvalidOperationException($"恢复失败：文件 {file.Format.ToUpperInvariant()} 已存在于书库中。");
        }

        var sourceDirectory = string.IsNullOrWhiteSpace(entry.TrashPath) ? null : ResolveDataPath(entry.TrashPath);
        var targetDirectory = ResolveDataPath(entry.OriginalPath);
        var targetCover = string.IsNullOrWhiteSpace(entry.OriginalCoverPath)
            ? null
            : ResolveDataPath(entry.OriginalCoverPath);
        var sourceCover = string.IsNullOrWhiteSpace(entry.TrashCoverPath)
            ? null
            : ResolveDataPath(entry.TrashCoverPath);
        EnsureMoveTargetAvailable(targetDirectory);
        if (IsValidSha256Hex(entry.CoverSha256) && (sourceCover is null || targetCover is null
            || !string.Equals(await ComputeFileSha256LowerAsync(sourceCover, cancellationToken), entry.CoverSha256, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException(UiText.Get("回收站中的封面尚未下载或校验失败，请同步后重试。"));
        if (targetCover is not null) EnsureMoveTargetAvailable(targetCover);

        var directoryMoved = false;
        var coverMoved = false;
        try
        {
            if (sourceDirectory is not null && Directory.Exists(sourceDirectory))
                directoryMoved = MovePath(sourceDirectory, targetDirectory);
            if (sourceCover is not null && targetCover is not null && File.Exists(sourceCover))
            {
                coverMoved = MovePath(sourceCover, targetCover);
                book.CoverPath = entry.OriginalCoverPath;
            }
            else if (targetCover is not null && !File.Exists(targetCover))
                book.CoverPath = null;
            book.UpdatedAt = DateTimeOffset.UtcNow;

            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            try
            {
                await InsertBookAsync(connection, book, cancellationToken, transaction);
                foreach (var file in book.Files)
                    await InsertFileAsync(connection, file, cancellationToken, transaction);
                foreach (var collectionId in book.CollectionIds)
                    await RestoreCollectionMembershipAsync(connection, transaction, collectionId, book.Id, cancellationToken);
                if (await GetCollectionIdByNameAsync(
                        connection,
                        BookLibraryDefaults.UncollectedCollectionName,
                        cancellationToken,
                        transaction) is { } uncollectedId)
                {
                    await NormalizeBookCollectionMembershipAsync(
                        connection,
                        transaction,
                        uncollectedId,
                        book.Id,
                        cancellationToken);
                }
                await RecordTrashSyncDeletionAsync(connection, transaction, entry.Id, cancellationToken);
                await DeleteTrashEntryAsync(connection, transaction, entry.Id, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                pruning.Commit();
            }
            catch
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch (Exception rollbackException)
                {
                    LogLibraryTrashRecovery("恢复书籍的数据库回滚失败。", rollbackException);
                }
                throw;
            }
        }
        catch
        {
            if (targetCover is not null && sourceCover is not null)
                RollbackMovedPath(targetCover, sourceCover, coverMoved, "恢复书籍封面");
            if (sourceDirectory is not null)
                RollbackMovedPath(targetDirectory, sourceDirectory, directoryMoved, "恢复书籍内容");
            throw;
        }
    }

    private async Task RestoreFileFromTrashAsync(
        SqliteConnection connection,
        TrashEntry entry,
        CancellationToken cancellationToken)
    {
        var file = JsonSerializer.Deserialize<BookFile>(entry.FileJson ?? string.Empty, TrashJsonOptions)
            ?? throw new InvalidDataException("回收站中的文件记录无法读取。");
        if (await IsEntityTerminallyPurgedAsync(connection, "book", file.BookId, cancellationToken)
            || await IsEntityTerminallyPurgedAsync(connection, "file", file.Id, cancellationToken))
            throw new InvalidOperationException("该书籍或格式已被永久清理，无法恢复。");
        if (!await BookExistsAsync(connection, file.BookId, cancellationToken))
            throw new InvalidOperationException("原书籍已经不存在，无法恢复此格式。");
        if (await FindFileByHashAsync(connection, file.Sha256, cancellationToken) is not null)
            throw new InvalidOperationException("相同文件已经在书库中，无法重复恢复。");

        var sourcePath = string.IsNullOrWhiteSpace(entry.TrashPath) ? null : ResolveDataPath(entry.TrashPath);
        var targetPath = ResolveDataPath(entry.OriginalPath);
        EnsureMoveTargetAvailable(targetPath);
        var fileMoved = false;

        try
        {
            if (sourcePath is not null && File.Exists(sourcePath))
                fileMoved = MovePath(sourcePath, targetPath);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            try
            {
                await InsertFileAsync(connection, file, cancellationToken, transaction);
                var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = "UPDATE Books SET UpdatedAt = $updatedAt WHERE Id = $bookId;";
                update.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
                update.Parameters.AddWithValue("$bookId", file.BookId.ToString());
                await update.ExecuteNonQueryAsync(cancellationToken);
                await RecordTrashSyncDeletionAsync(connection, transaction, entry.Id, cancellationToken);
                await DeleteTrashEntryAsync(connection, transaction, entry.Id, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch (Exception rollbackException)
                {
                    LogLibraryTrashRecovery("恢复格式文件的数据库回滚失败。", rollbackException);
                }
                throw;
            }
        }
        catch
        {
            if (sourcePath is not null)
                RollbackMovedPath(targetPath, sourcePath, fileMoved, "恢复格式文件");
            throw;
        }
    }

    private static async Task<string?> ComputeFileSha256LowerAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return null;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
    }

    private static async Task<bool> IsEntityTerminallyPurgedAsync(
        SqliteConnection connection,
        string entityType,
        Guid id,
        CancellationToken cancellationToken)
    {
        using var exists = connection.CreateCommand();
        exists.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'TerminalBookPurges');";
        if (Convert.ToInt64(await exists.ExecuteScalarAsync(cancellationToken)) == 0) return false;
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM TerminalBookPurges WHERE EntityKey = $key LIMIT 1;";
        command.Parameters.AddWithValue("$key", $"{entityType}:{id:N}");
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task RecordTerminalPurgeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        TrashEntry entry,
        CancellationToken cancellationToken)
    {
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string entityKey;
        Guid? fileId = entry.BookFileId;
        if (entry.Kind == LibraryTrashItemKind.Book)
        {
            entityKey = $"book:{entry.BookId:N}";
            var book = JsonSerializer.Deserialize<Book>(entry.BookJson ?? string.Empty, TrashJsonOptions);
            if (book?.Files is not null)
                foreach (var file in book.Files)
                    if (IsValidSha256Hex(file.Sha256))
                        hashes.Add(file.Sha256.ToLowerInvariant());
            if (IsValidSha256Hex(entry.CoverSha256))
                hashes.Add(entry.CoverSha256!.ToLowerInvariant());
        }
        else
        {
            var file = JsonSerializer.Deserialize<BookFile>(entry.FileJson ?? string.Empty, TrashJsonOptions);
            fileId ??= file?.Id;
            if (file is not null && IsValidSha256Hex(file.Sha256))
                hashes.Add(file.Sha256.ToLowerInvariant());
            entityKey = $"file:{(fileId ?? entry.Id):N}";
        }

        using var existingCommand = connection.CreateCommand();
        existingCommand.Transaction = transaction;
        existingCommand.CommandText = "SELECT CandidateBlobHashesJson FROM TerminalBookPurges WHERE EntityKey = $key LIMIT 1;";
        existingCommand.Parameters.AddWithValue("$key", entityKey);
        if (await existingCommand.ExecuteScalarAsync(cancellationToken) is string existingJson)
        {
            var existing = JsonSerializer.Deserialize<string[]>(existingJson);
            if (existing is not null)
                foreach (var hash in existing)
                    if (IsValidSha256Hex(hash))
                        hashes.Add(hash.ToLowerInvariant());
        }

        var hashesJson = JsonSerializer.Serialize(hashes.OrderBy(item => item, StringComparer.Ordinal).ToArray());
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO TerminalBookPurges (EntityKey, BookId, BookFileId, PurgedAt, CandidateBlobHashesJson, PhysicallyReclaimedAt)
            VALUES ($key, $bookId, $fileId, $purgedAt, $hashes, NULL)
            ON CONFLICT(EntityKey) DO UPDATE SET
                PurgedAt = excluded.PurgedAt,
                CandidateBlobHashesJson = excluded.CandidateBlobHashesJson,
                PhysicallyReclaimedAt = NULL;
            """;
        command.Parameters.AddWithValue("$key", entityKey);
        command.Parameters.AddWithValue("$bookId", entry.BookId.ToString());
        command.Parameters.AddWithValue("$fileId", (object?)fileId?.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("$purgedAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$hashes", hashesJson);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task RecordTrashSyncDeletionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid trashId,
        CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, transaction, "S3SyncDeletionLog", cancellationToken)) return;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO S3SyncDeletionLog (EntityType, EntityKey, DeletedAt)
            VALUES ('trash', $key, $deletedAt)
            ON CONFLICT(EntityType, EntityKey) DO UPDATE SET
                DeletedAt = excluded.DeletedAt
            WHERE julianday(excluded.DeletedAt) > julianday(S3SyncDeletionLog.DeletedAt);
            """;
        command.Parameters.AddWithValue("$key", trashId.ToString());
        command.Parameters.AddWithValue("$deletedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static bool IsValidSha256Hex(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    private static async Task RestoreCollectionMembershipAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid collectionId,
        Guid bookId,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO BookCollectionItems (CollectionId, BookId, AddedAt)
            SELECT $collectionId, $bookId, $addedAt
            WHERE EXISTS(SELECT 1 FROM BookCollections WHERE Id = $collectionId);
            """;
        command.Parameters.AddWithValue("$collectionId", collectionId.ToString());
        command.Parameters.AddWithValue("$bookId", bookId.ToString());
        command.Parameters.AddWithValue("$addedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<int> NormalizeBookCollectionMembershipAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid uncollectedCollectionId,
        Guid bookId,
        CancellationToken cancellationToken)
    {
        var changed = 0;
        var removeStaleUncollected = connection.CreateCommand();
        removeStaleUncollected.Transaction = transaction;
        removeStaleUncollected.CommandText = """
            DELETE FROM BookCollectionItems
            WHERE CollectionId = $uncollectedCollectionId
              AND BookId = $bookId
              AND EXISTS (
                  SELECT 1
                  FROM BookCollectionItems custom
                  WHERE custom.BookId = $bookId
                    AND custom.CollectionId <> $uncollectedCollectionId
              );
            """;
        removeStaleUncollected.Parameters.AddWithValue("$uncollectedCollectionId", uncollectedCollectionId.ToString());
        removeStaleUncollected.Parameters.AddWithValue("$bookId", bookId.ToString());
        changed += await removeStaleUncollected.ExecuteNonQueryAsync(cancellationToken);

        var addUncollected = connection.CreateCommand();
        addUncollected.Transaction = transaction;
        addUncollected.CommandText = """
            INSERT OR IGNORE INTO BookCollectionItems (CollectionId, BookId, AddedAt)
            SELECT $uncollectedCollectionId, $bookId, $addedAt
            WHERE EXISTS(SELECT 1 FROM Books WHERE Id = $bookId)
              AND NOT EXISTS (
                  SELECT 1
                  FROM BookCollectionItems custom
                  WHERE custom.BookId = $bookId
                    AND custom.CollectionId <> $uncollectedCollectionId
              );
            """;
        addUncollected.Parameters.AddWithValue("$uncollectedCollectionId", uncollectedCollectionId.ToString());
        addUncollected.Parameters.AddWithValue("$bookId", bookId.ToString());
        addUncollected.Parameters.AddWithValue("$addedAt", DateTimeOffset.UtcNow.ToString("O"));
        changed += await addUncollected.ExecuteNonQueryAsync(cancellationToken);
        return changed;
    }
}
