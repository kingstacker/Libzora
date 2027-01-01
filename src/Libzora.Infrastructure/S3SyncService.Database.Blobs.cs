using System.Globalization;
using System.Security.Cryptography;
using Libzora.Core;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

/// <summary>
/// Blob staging, download and local file checks.
/// </summary>
public sealed partial class S3SyncService
{
    private static async Task<List<LocalDuplicateFile>> ReadLocalDuplicateFilesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid bookId,
        SqliteCommandCache commandCache,
        CancellationToken cancellationToken)
    {
        var files = new List<LocalDuplicateFile>();
        var command = commandCache.Get(
            "SELECT Id, RelativePath, Sha256 FROM BookFiles WHERE BookId = $bookId;");
        AddParameter(command, "$bookId", bookId.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            files.Add(new LocalDuplicateFile(
                ParseGuid(reader.GetString(0), "BookFiles.Id"),
                reader.GetString(1),
                reader.GetString(2)));
        }
        return files;
    }

    private static async Task MergeDuplicateFileRowsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid sourceFileId,
        Guid targetFileId,
        Guid canonicalBookId,
        SqliteCommandCache commandCache,
        CancellationToken cancellationToken)
    {
        await ReaderReadingHistory.MergeFilesAsync(connection, transaction, sourceFileId, targetFileId, canonicalBookId, cancellationToken);
        await ReadingTimeSyncTracker.MergeFilesAsync(connection, transaction, sourceFileId, targetFileId, cancellationToken);
        var moveAnnotations = commandCache.Get(
            """
            UPDATE ReaderAnnotations
            SET BookId = $canonical, BookFileId = $target
            WHERE BookFileId = $source;
            UPDATE ReaderPageTabs
            SET BookId = $canonical, BookFileId = $target
            WHERE BookFileId = $source;
            """);
        AddParameter(moveAnnotations, "$canonical", canonicalBookId.ToString());
        AddParameter(moveAnnotations, "$target", targetFileId.ToString());
        AddParameter(moveAnnotations, "$source", sourceFileId.ToString());
        await moveAnnotations.ExecuteNonQueryAsync(cancellationToken);

        var moveBookmarks = commandCache.Get(
            """
            UPDATE ReaderBookmarks
            SET BookId = $canonical, BookFileId = $target
            WHERE BookFileId = $source;
            """);
        AddParameter(moveBookmarks, "$canonical", canonicalBookId.ToString());
        AddParameter(moveBookmarks, "$target", targetFileId.ToString());
        AddParameter(moveBookmarks, "$source", sourceFileId.ToString());
        await moveBookmarks.ExecuteNonQueryAsync(cancellationToken);

        await MergeVersionedFileRowAsync(
            connection,
            transaction,
            "ReaderProgress",
            sourceFileId,
            targetFileId,
            canonicalBookId,
            commandCache,
            cancellationToken,
            "ChapterPath",
            "Fragment",
            "ChapterIndex",
            "ScrollPosition",
            "ProgressPercent",
            "FlowMode",
            "ContentPositionJson",
            "UpdatedAt");
        var moveSyncedMarkers = commandCache.Get(
            """
            UPDATE OR IGNORE ReaderSyncedPositionMarkers
            SET BookId = $canonical, BookFileId = $target
            WHERE BookFileId = $source;
            DELETE FROM ReaderSyncedPositionMarkers
            WHERE BookFileId = $source;
            """);
        AddParameter(moveSyncedMarkers, "$canonical", canonicalBookId.ToString());
        AddParameter(moveSyncedMarkers, "$target", targetFileId.ToString());
        AddParameter(moveSyncedMarkers, "$source", sourceFileId.ToString());
        await moveSyncedMarkers.ExecuteNonQueryAsync(cancellationToken);
        await MergeDuplicateLayoutAsync(sourceFileId, targetFileId, canonicalBookId, commandCache, cancellationToken);
        var preserveCompletion = commandCache.Get("""
            UPDATE ReaderReadingStats SET HasFinished=MAX(HasFinished,COALESCE(
                (SELECT HasFinished FROM ReaderReadingStats WHERE BookFileId=$source),0))
            WHERE BookFileId=$target;
            """);
        AddParameter(preserveCompletion, "$source", sourceFileId.ToString());
        AddParameter(preserveCompletion, "$target", targetFileId.ToString());
        await preserveCompletion.ExecuteNonQueryAsync(cancellationToken);
        await MergeVersionedFileRowAsync(
            connection,
            transaction,
            "ReaderReadingStats",
            sourceFileId,
            targetFileId,
            canonicalBookId,
            commandCache,
            cancellationToken,
            "CumulativeSeconds",
            "ListeningSeconds",
            "HasFinished",
            "ProgressPercent",
            "CompletedChapters",
            "TotalChapters",
            "UpdatedAt");
        await ReadingTimeSyncTracker.RecordCurrentTotalAsync(connection, transaction, targetFileId, cancellationToken);

        var moveSessions = commandCache.Get(
            """
            UPDATE ReaderReadingSessions
            SET BookId = $canonical, BookFileId = $target
            WHERE BookFileId = $source;
            """);
        AddParameter(moveSessions, "$canonical", canonicalBookId.ToString());
        AddParameter(moveSessions, "$target", targetFileId.ToString());
        AddParameter(moveSessions, "$source", sourceFileId.ToString());
        await moveSessions.ExecuteNonQueryAsync(cancellationToken);

        // Parsed content is a rebuildable cache. Dropping the duplicate file's
        // chunks avoids violating the unique position index on the retained ID.
        var deleteChunks = commandCache.Get(
            "DELETE FROM BookContentChunks WHERE BookFileId = $source;");
        AddParameter(deleteChunks, "$source", sourceFileId.ToString());
        await deleteChunks.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MergeDuplicateLayoutAsync(
        Guid sourceFileId, Guid targetFileId, Guid canonicalBookId,
        SqliteCommandCache commandCache, CancellationToken cancellationToken)
    {
        var read = commandCache.Get(SelectLayoutRows + " WHERE BookFileId IN ($source, $target);");
        AddParameter(read, "$source", sourceFileId.ToString());
        AddParameter(read, "$target", targetFileId.ToString());
        S3SyncLayout? source = null, target = null;
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = ReadSnapshotLayout(reader);
                if (row.BookFileId == sourceFileId) source = row;
                else target = row;
            }
        }
        if (source is null) return;

        // Move a lone row intact. When both exist, copy each winning group
        // directly in SQLite without normalizing or rounding the saved values.
        SqliteCommand merge;
        if (target is null)
            merge = commandCache.Get("UPDATE ReaderLayoutSettings SET BookId=$canonical, BookFileId=$target WHERE BookFileId=$source;");
        else
        {
            const string layoutColumns = "FontScale, LineHeight, MaxWidth, BodyPadding, FontFamily, FlowMode, " +
                "VerticalWriting, TwoPageMode, ParagraphIndent, TypographyMode, ParagraphSpacing, AlignLeft";
            const string profileColumns = "UseBookOverride, AppearanceTheme, AppearancePaperEnabled, " +
                "AppearancePaperStrength, AppearanceFibersEnabled, ProfileUpdatedAt";
            var layout = NewerLayoutPart(source, target) ? source : target;
            var profile = NewerProfilePart(source, target) ? source : target;
            merge = commandCache.Get($"""
                UPDATE ReaderLayoutSettings SET BookId=$canonical,
                    ({layoutColumns})=(SELECT {layoutColumns} FROM ReaderLayoutSettings WHERE BookFileId=$layout),
                    ({profileColumns})=(SELECT {profileColumns} FROM ReaderLayoutSettings WHERE BookFileId=$profile),
                    LayoutUpdatedAt=$layoutTime, UpdatedAt=$updatedAt
                WHERE BookFileId=$target;
                DELETE FROM ReaderLayoutSettings WHERE BookFileId=$source;
                """);
            AddParameter(merge, "$layout", layout.BookFileId.ToString());
            AddParameter(merge, "$profile", profile.BookFileId.ToString());
            AddParameter(merge, "$layoutTime", LayoutPartTime(layout).ToString("O"));
            AddParameter(merge, "$updatedAt", Latest(LayoutSyncVersion(source), LayoutSyncVersion(target)).ToString("O"));
        }
        AddParameter(merge, "$canonical", canonicalBookId.ToString());
        AddParameter(merge, "$source", sourceFileId.ToString());
        AddParameter(merge, "$target", targetFileId.ToString());
        await merge.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MergeVersionedFileRowAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        Guid sourceFileId,
        Guid targetFileId,
        Guid canonicalBookId,
        SqliteCommandCache commandCache,
        CancellationToken cancellationToken,
        params string[] columns)
    {
        var columnList = string.Join(", ", columns);
        var assignments = string.Join(
            ", ",
            columns.Select(column => column == "HasFinished"
                ? $"HasFinished = MAX(HasFinished,(SELECT HasFinished FROM {table} WHERE BookFileId=$source))"
                : $"{column} = (SELECT {column} FROM {table} WHERE BookFileId = $source)"));

        var copy = commandCache.Get(
            $"""
            INSERT OR IGNORE INTO {table} (BookFileId, BookId, {columnList})
            SELECT $target, $canonical, {columnList}
            FROM {table}
            WHERE BookFileId = $source;
            """);
        AddParameter(copy, "$target", targetFileId.ToString());
        AddParameter(copy, "$canonical", canonicalBookId.ToString());
        AddParameter(copy, "$source", sourceFileId.ToString());
        await copy.ExecuteNonQueryAsync(cancellationToken);

        var update = commandCache.Get(
            $"""
            UPDATE {table}
            SET BookId = $canonical, {assignments}
            WHERE BookFileId = $target
              AND EXISTS (SELECT 1 FROM {table} WHERE BookFileId = $source)
              AND julianday((SELECT UpdatedAt FROM {table} WHERE BookFileId = $source))
                  > julianday(UpdatedAt);
            """);
        AddParameter(update, "$target", targetFileId.ToString());
        AddParameter(update, "$canonical", canonicalBookId.ToString());
        AddParameter(update, "$source", sourceFileId.ToString());
        await update.ExecuteNonQueryAsync(cancellationToken);

        var delete = commandCache.Get(
            $"DELETE FROM {table} WHERE BookFileId = $source;");
        AddParameter(delete, "$source", sourceFileId.ToString());
        await delete.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpdateFileBookReferencesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid fileId,
        Guid bookId,
        SqliteCommandCache commandCache,
        CancellationToken cancellationToken)
    {
        foreach (var statement in new[]
        {
            "UPDATE ReaderAnnotations SET BookId = $bookId WHERE BookFileId = $fileId;",
            "UPDATE ReaderPageTabs SET BookId = $bookId WHERE BookFileId = $fileId;",
            "UPDATE ReaderProgress SET BookId = $bookId WHERE BookFileId = $fileId;",
            "UPDATE ReaderSyncedPositionMarkers SET BookId = $bookId WHERE BookFileId = $fileId;",
            "UPDATE ReaderBookmarks SET BookId = $bookId WHERE BookFileId = $fileId;",
            "UPDATE ReaderLayoutSettings SET BookId = $bookId WHERE BookFileId = $fileId;",
            "UPDATE ReaderReadingStats SET BookId = $bookId WHERE BookFileId = $fileId;",
            "UPDATE ReaderReadingSessions SET BookId = $bookId WHERE BookFileId = $fileId;",
            "UPDATE BookContentChunks SET BookId = $bookId WHERE BookFileId = $fileId;"
        })
        {
            var command = commandCache.Get(statement);
            AddParameter(command, "$bookId", bookId.ToString());
            AddParameter(command, "$fileId", fileId.ToString());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task<bool> IsRelativeDataPathReferencedAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string relativePath,
        CancellationToken cancellationToken)
    {
        using var command = CreateCommand(connection, transaction,
            """
            SELECT EXISTS(
                SELECT 1 FROM BookFiles
                WHERE lower(replace(RelativePath, '\', '/')) = lower(replace($path, '\', '/'))
                UNION ALL
                SELECT 1 FROM Books
                WHERE lower(replace(CoverPath, '\', '/')) = lower(replace($path, '\', '/'))
                UNION ALL SELECT 1 FROM ReadingMaterialBooks
                WHERE lower(replace(CoverPath, '\', '/')) = lower(replace($path, '\', '/'))
                UNION ALL SELECT 1 FROM LibraryTrash
                WHERE (TrashPath <> '' AND (lower(replace($path, '\', '/')) = lower(replace(TrashPath, '\', '/'))
                    OR lower(replace($path, '\', '/')) LIKE lower(replace(TrashPath, '\', '/')) || '/%'))
                    OR (TrashCoverPath IS NOT NULL AND lower(replace(TrashCoverPath, '\', '/')) = lower(replace($path, '\', '/'))));
            """);
        AddParameter(command, "$path", relativePath);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) != 0;
    }

    private async Task RemoveReferencedScheduledPathsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ICollection<string> paths,
        CancellationToken cancellationToken)
    {
        var candidates = paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (candidates.Length == 0) return;

        using var command = CreateCommand(connection, transaction,
            """
            SELECT EXISTS(
                SELECT 1 FROM BookFiles
                WHERE lower(replace(RelativePath, '\', '/')) = lower(replace($path, '\', '/'))
                UNION ALL
                SELECT 1 FROM Books
                WHERE lower(replace(CoverPath, '\', '/')) = lower(replace($path, '\', '/')));
            """);
        var unreferenced = new List<string>(candidates.Length);
        foreach (var path in candidates)
        {
            var relative = Path.GetRelativePath(_paths.Data, path);
            AddParameter(command, "$path", relative);
            if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) == 0)
                unreferenced.Add(path);
        }
        paths.Clear();
        foreach (var path in unreferenced)
            paths.Add(path);
    }

    private void TryDeleteEmptyParentDirectories(string filePath)
    {
        var libraryRoot = Path.GetFullPath(_paths.Library)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var coversRoot = Path.GetFullPath(_paths.Covers)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
        while (!string.IsNullOrWhiteSpace(directory)
            && !string.Equals(directory, libraryRoot, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(directory, coversRoot, StringComparison.OrdinalIgnoreCase))
        {
            var normalized = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!normalized.StartsWith(libraryRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && !normalized.StartsWith(coversRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                break;
            try
            {
                if (Directory.Exists(directory)
                    && !Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
                else
                    break;
            }
            catch (IOException)
            {
                break;
            }
            catch (UnauthorizedAccessException)
            {
                break;
            }
            directory = Path.GetDirectoryName(directory);
        }
    }

    private string GetAvailableFileName(
        string? sourceName,
        string? hash,
        string? format,
        Guid bookId,
        IReadOnlySet<string> plannedRelativePaths)
    {
        var name = SanitizeFileName(sourceName);
        if (name.Length == 0)
            name = SanitizeFileName($"{(IsSha256(hash) ? hash![..12] : Guid.NewGuid().ToString("N"))}.{SanitizeFileName(format ?? "bin").TrimStart('.')}");

        var relative = Path.Combine("library", bookId.ToString("N"), name);
        var path = ResolveDataPath(relative);
        var planned = plannedRelativePaths.Contains(relative);
        if (path is null || (!File.Exists(path) && !Directory.Exists(path) && !planned)) return name;

        var extension = Path.GetExtension(name);
        var stem = Path.GetFileNameWithoutExtension(name);
        var suffix = IsSha256(hash) ? hash![..12] : Guid.NewGuid().ToString("N")[..12];
        var candidate = $"{stem}-{suffix}{extension}";
        var attempt = 1;
        while (true)
        {
            var candidateRelative = Path.Combine("library", bookId.ToString("N"), candidate);
            var candidatePath = ResolveDataPath(candidateRelative);
            if (candidatePath is not null
                && !File.Exists(candidatePath)
                && !Directory.Exists(candidatePath)
                && !plannedRelativePaths.Contains(candidateRelative))
                return candidate;
            candidate = $"{stem}-{suffix}-{attempt++}{extension}";
        }
    }

    private static string SanitizeFileName(string? sourceName)
    {
        var name = Path.GetFileName((sourceName ?? string.Empty).Replace('/', Path.DirectorySeparatorChar));
        if (name.Length == 0 || name is "." or "..") return string.Empty;
        foreach (var invalid in Path.GetInvalidFileNameChars())
            name = name.Replace(invalid, '_');
        name = name.Trim().TrimEnd('.');
        // Leave room for a collision suffix on filesystems with a 255-byte limit.
        // Retain the extension and never split a UTF-16 surrogate pair.
        const int maxBytes = 230;
        if (name.Length <= 180 && System.Text.Encoding.UTF8.GetByteCount(name) <= maxBytes) return name;
        var extension = Path.GetExtension(name);
        if (extension.Length > 32 || extension.Length == name.Length) extension = string.Empty;
        var bytes = System.Text.Encoding.UTF8.GetByteCount(extension);
        var length = 0;
        foreach (var rune in name.AsSpan(0, name.Length - extension.Length).EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > maxBytes || length + rune.Utf16SequenceLength + extension.Length > 180) break;
            length += rune.Utf16SequenceLength;
        }
        return name[..length].TrimEnd(' ', '.') + extension;
    }

    private static string NormalizeCoverExtension(string? fileName)
    {
        var extension = Path.GetExtension(fileName ?? string.Empty).Trim().ToLowerInvariant();
        return extension is ".png" or ".webp" or ".gif" or ".jpeg" or ".jpg" ? extension : ".jpg";
    }

    private async Task<bool> EnsureLocalBlobAsync(
        ISyncObjectStore client,
        S3SyncSettings settings,
        string hash,
        string targetPath,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        Action<long, long>? onDownloadProgress = null)
    {
        if (!IsSha256(hash))
            throw new InvalidDataException("同步文件缺少有效的 SHA-256 校验值。");

        if (File.Exists(targetPath))
        {
            try
            {
                var existingHash = await GetCachedFileHashAsync(targetPath, cancellationToken);
                if (string.Equals(existingHash, hash, StringComparison.OrdinalIgnoreCase)) return false;
            }
            catch (IOException)
            {
            }
        }

        var staged = await DownloadBlobToStagingAsync(
            client, settings, hash, targetPath, cancellationToken, onDownloadProgress);
        try
        {
            PublishStagedSyncBlob(staged.Path, targetPath);
            progress?.Report(UiText.Get("已下载 {0}", Path.GetFileName(targetPath)));
        }
        finally
        {
            TryDeleteSyncPartialFile(staged.Path);
        }
        return true;
    }

    /// <summary>
    /// Downloads and verifies one content-addressed blob in the target
    /// directory. The caller decides when to publish it, so network
    /// I/O never has to run while the library writer lease is held.
    /// </summary>
    private async Task<StagedSyncBlob> DownloadBlobToStagingAsync(
        ISyncObjectStore client,
        S3SyncSettings settings,
        string hash,
        string targetPath,
        CancellationToken cancellationToken,
        Action<long, long>? onDownloadProgress = null,
        bool retainCiphertext = false)
    {
        if (!IsSha256(hash))
            throw new InvalidDataException("同步文件缺少有效的 SHA-256 校验值。");

        var directory = Path.GetDirectoryName(targetPath);
        if (string.IsNullOrWhiteSpace(directory))
            throw new InvalidDataException("同步文件目标目录无效。");
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        // Same-volume moves, short components and backup-excluded suffixes.
        // A book directory already identifies the book. A collision can change
        // the planned filename on retry without changing the requested bytes.
        // Shared directories (e.g. covers) still need separate per-target files.
        var perBook = Guid.TryParseExact(Path.GetFileName(directory), "N", out _)
            && Path.GetDirectoryName(directory) is { } parent && PathsEqual(parent, _paths.Library);
        var profile = S3SyncSettingsStore.ProfileIdentity(settings.AccountRegion, settings.AccountServerUrl, settings.AccountUserId);
        var stem = SnapshotCacheStem(profile + "|" + BuildStorageIdentity(settings),
            hash.ToLowerInvariant() + "\n" + Path.GetRelativePath(_paths.Data, perBook ? directory : targetPath));
        var prefix = Path.Combine(directory, ".sync-" + stem);
        var temporaryPath = prefix + ".part";
        var verifiedPath = prefix + ".verified.part";
        var decryptedPath = prefix + ".plain.tmp";
        if ((perBook && new DirectoryInfo(directory).LinkTarget is not null)
            || new FileInfo(temporaryPath).LinkTarget is not null || new FileInfo(verifiedPath).LinkTarget is not null
            || new FileInfo(decryptedPath).LinkTarget is not null
            || string.Equals(targetPath, temporaryPath, StringComparison.OrdinalIgnoreCase)
            || string.Equals(targetPath, verifiedPath, StringComparison.OrdinalIgnoreCase)
            || string.Equals(targetPath, decryptedPath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("同步文件目标目录无效。");
        if (settings.EncryptionKey.Length > 0 && File.Exists(verifiedPath))
        {
            try
            {
                await DecryptAndVerifyDownloadAsync(verifiedPath, decryptedPath, settings.EncryptionKey, hash, cancellationToken);
                if (!retainCiphertext) TryDeleteSyncPartialFile(verifiedPath);
                return new StagedSyncBlob(decryptedPath, retainCiphertext ? verifiedPath : null);
            }
            catch (Exception exception) when (exception is InvalidDataException or CryptographicException)
            {
                // The interrupted batch's cache changed. Fetch a fresh copy.
                TryDeleteSyncPartialFile(verifiedPath);
            }
        }

        var legacyPath = targetPath + $".sync-{hash.ToLowerInvariant()}.part";
        if (!File.Exists(temporaryPath) && File.Exists(legacyPath) && new FileInfo(legacyPath).LinkTarget is null)
            File.Move(legacyPath, temporaryPath);
        if (settings.EncryptionKey.Length == 0 && File.Exists(temporaryPath)
            && (await Hashing.Sha256Async(temporaryPath, cancellationToken)).Equals(hash, StringComparison.OrdinalIgnoreCase))
            return new StagedSyncBlob(temporaryPath);

        var keepPartial = true;
        string? stagedPath = null;
        try
        {
            var partialLength = File.Exists(temporaryPath) ? new FileInfo(temporaryPath).Length : 0;
            using var response = await OpenBlobReadAsync(
                client,
                settings,
                hash,
                cancellationToken,
                partialLength);
            if (partialLength > 0 && !response.IsPartialResponse)
            {
                TryDeleteSyncPartialFile(temporaryPath);
                partialLength = 0;
            }

            await using (var output = new FileStream(
                temporaryPath,
                partialLength > 0 ? FileMode.Append : FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                1024 * 128,
                useAsync: true))
            {
                if (onDownloadProgress is null)
                {
                    await response.ResponseStream.CopyToAsync(output, cancellationToken);
                }
                else
                {
                    var totalBytes = response.TotalLength ?? 0;
                    var received = partialLength;
                    onDownloadProgress(received, totalBytes);
                    var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
                    try
                    {
                        long lastReportTicks = Environment.TickCount64;
                        int read;
                        while ((read = await response.ResponseStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
                        {
                            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                            received += read;
                            var now = Environment.TickCount64;
                            if (now - lastReportTicks >= 80 || (totalBytes > 0 && received >= totalBytes))
                            {
                                lastReportTicks = now;
                                onDownloadProgress(received, totalBytes);
                            }
                        }
                        onDownloadProgress(received, totalBytes > 0 ? totalBytes : received);
                    }
                    finally
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
                    }
                }
                await output.FlushAsync(cancellationToken);
            }

            var remoteLength = response.TotalLength;
            var receivedLength = new FileInfo(temporaryPath).Length;
            if (remoteLength is > 0 && receivedLength != remoteLength.Value)
            {
                if (receivedLength < remoteLength.Value)
                    throw new TimeoutException("远端文件传输中断，已保存部分数据；下次同步会从断点继续。");
                keepPartial = false;
                throw new InvalidDataException("远端文件长度超过响应声明，已拒绝安装。");
            }

            if (settings.EncryptionKey.Length > 0)
            {
                try
                {
                    await DecryptAndVerifyDownloadAsync(temporaryPath, decryptedPath, settings.EncryptionKey, hash, cancellationToken);
                }
                catch (Exception exception) when (exception is InvalidDataException or CryptographicException)
                {
                    keepPartial = false;
                    throw;
                }
                if (retainCiphertext) File.Move(temporaryPath, verifiedPath);
                else TryDeleteSyncPartialFile(temporaryPath);
                stagedPath = decryptedPath;
                return new StagedSyncBlob(stagedPath, retainCiphertext ? verifiedPath : null);
            }

            var actualHash = await Hashing.Sha256Async(temporaryPath, cancellationToken);
            if (!string.Equals(actualHash, hash, StringComparison.OrdinalIgnoreCase))
            {
                keepPartial = false;
                throw new InvalidDataException("下载后的同步文件校验值不匹配。");
            }
            stagedPath = temporaryPath;
            return new StagedSyncBlob(stagedPath);
        }
        finally
        {
            if (stagedPath is null)
            {
                TryDeleteSyncPartialFile(decryptedPath);
                if (!keepPartial) TryDeleteSyncPartialFile(temporaryPath);
            }
        }
    }

    private static void PublishStagedSyncBlob(string stagedPath, string targetPath, bool overwrite = true)
    {
        var directory = Path.GetDirectoryName(targetPath);
        if (string.IsNullOrWhiteSpace(directory))
            throw new InvalidDataException("同步文件目标目录无效。");
        Directory.CreateDirectory(directory);
        File.Move(stagedPath, targetPath, overwrite);
    }

    private async Task<bool> BookFileMatchesAsync(
        BookFile expected,
        string targetPath,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenDatabaseConnectionAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT f.BookId, f.RelativePath, f.Sha256
            FROM BookFiles f
            JOIN Books b ON b.Id = f.BookId
            WHERE f.Id = $id;
            """;
        command.Parameters.AddWithValue("$id", expected.Id.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return false;
        if (!Guid.TryParse(reader.GetString(0), out var bookId) || bookId != expected.BookId) return false;
        if (!string.Equals(reader.GetString(2), expected.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
        var currentTarget = ResolveDataPath(reader.GetString(1));
        return currentTarget is not null && PathsEqual(currentTarget, targetPath);
    }

    private static bool PathsEqual(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            comparison);
    }

    private sealed record StagedSyncBlob(string Path, string? VerifiedCiphertext = null);

    private static void TryDeleteSyncPartialFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
