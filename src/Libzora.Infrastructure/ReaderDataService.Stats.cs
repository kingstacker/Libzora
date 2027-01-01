using System.Buffers.Binary;
using System.Text.RegularExpressions;
using Libzora.Core;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

/// <summary>
/// Reading stats and the reading dashboard.
/// </summary>
public sealed partial class ReaderDataService
{
    public async Task<ReaderReadingStats?> GetReadingStatsAsync(
        Guid bookFileId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = await ReadingIdentitySqlAsync(connection, cancellationToken) + """
            SELECT i.BookId, i.BookFileId, SUM(s.CumulativeSeconds) OVER (), SUM(s.ListeningSeconds) OVER (),
                   s.ProgressPercent, s.CompletedChapters, s.TotalChapters, s.UpdatedAt, MAX(s.HasFinished) OVER ()
            FROM ReadingIdentities i JOIN ReaderReadingStats s ON s.BookFileId=i.SourceFileId
            WHERE i.BookFileId=COALESCE(
                (SELECT BookFileId FROM ReadingIdentities WHERE SourceFileId=$bookFileId), $bookFileId)
            ORDER BY s.UpdatedAt DESC, s.BookFileId LIMIT 1;
            """;
        command.Parameters.AddWithValue("$bookFileId", bookFileId.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new ReaderReadingStats
        {
            BookId = Guid.Parse(reader.GetString(0)),
            BookFileId = Guid.Parse(reader.GetString(1)),
            CumulativeSeconds = reader.GetInt64(2),
            ListeningSeconds = reader.GetInt64(3),
            ProgressPercent = reader.GetDouble(4),
            CompletedChapters = reader.GetInt32(5),
            TotalChapters = reader.GetInt32(6),
            UpdatedAt = DateTimeOffset.Parse(reader.GetString(7)),
            HasFinished = reader.GetInt32(8) != 0
        };
    }

    public async Task SaveReadingStatsAsync(ReaderReadingStats stats, CancellationToken cancellationToken = default)
    {
        using var processLease = await AppDataProcessLock.AcquireAsync(_paths, cancellationToken);
        await _databaseGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO ReaderReadingStats (
                    BookFileId, BookId, CumulativeSeconds, ListeningSeconds, HasFinished, ProgressPercent, CompletedChapters, TotalChapters, UpdatedAt)
                VALUES (
                    $bookFileId, $bookId, $cumulativeSeconds, $listening, $finished, $progressPercent, $completedChapters, $totalChapters, $updatedAt)
                ON CONFLICT(BookFileId) DO UPDATE SET
                    BookId=$bookId, CumulativeSeconds=MAX(CumulativeSeconds, $cumulativeSeconds),
                    ListeningSeconds=MAX(ListeningSeconds,$listening), HasFinished=MAX(HasFinished,$finished), ProgressPercent=$progressPercent,
                    CompletedChapters=$completedChapters, TotalChapters=$totalChapters, UpdatedAt=$updatedAt;
                """;
            command.Parameters.AddWithValue("$bookFileId", stats.BookFileId.ToString());
            command.Parameters.AddWithValue("$bookId", stats.BookId.ToString());
            // Absolute saves receive the resolved total from GetReadingStatsAsync.
            // Store only this incarnation's component, not the retained history a
            // second time. Incremental saves continue to append to their own file.
            var retained = await OtherReadingComponentsAsync(connection, transaction, stats.BookFileId, cancellationToken);
            var active = Math.Max(0, stats.CumulativeSeconds - retained.Active);
            var listening = Math.Clamp(stats.ListeningSeconds - retained.Listening, 0, active);
            command.Parameters.AddWithValue("$cumulativeSeconds", active);
            command.Parameters.AddWithValue("$listening", listening);
            command.Parameters.AddWithValue("$finished", stats.HasFinished || stats.ProgressPercent >= 99.5 ? 1 : 0);
            command.Parameters.AddWithValue("$progressPercent", stats.ProgressPercent);
            command.Parameters.AddWithValue("$completedChapters", stats.CompletedChapters);
            command.Parameters.AddWithValue("$totalChapters", stats.TotalChapters);
            command.Parameters.AddWithValue("$updatedAt", stats.UpdatedAt.ToString("O"));
            await command.ExecuteNonQueryAsync(cancellationToken);
            await ReadingTimeSyncTracker.RecordCurrentTotalAsync(connection, transaction, stats.BookFileId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            NotifyDataChanged(LocalDataChangeKind.ReadingStats);
        }
        finally
        {
            _databaseGate.Release();
        }
    }

    public async Task<ReadingDashboard> GetReadingDashboardAsync(
        int recentLimit = 12,
        CancellationToken cancellationToken = default,
        int dayCount = 14,
        DateOnly? throughDate = null)
    {
        dayCount = Math.Clamp(dayCount, 1, 366);
        var lastDay = throughDate ?? DateOnly.FromDateTime(DateTime.UtcNow);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var hasLibrary = await TableExistsAsync(connection, "Books", cancellationToken);
        var hasRetainedBooks = await TableExistsAsync(connection, "ReadingMaterialBooks", cancellationToken);
        var hasTrash = await TableExistsAsync(connection, "LibraryTrash", cancellationToken);
        var titleParts = new List<string>(3);
        if (hasLibrary) titleParts.Add("NULLIF(b.Title, '')");
        if (hasRetainedBooks) titleParts.Add("NULLIF(rmb.Title, '')");
        titleParts.Add("h.Title");
        titleParts.Add("''");
        var titleExpr = $"COALESCE({string.Join(", ", titleParts)})";
        var coverParts = new List<string>(3);
        if (hasLibrary) coverParts.Add("NULLIF(b.CoverPath, '')");
        if (hasRetainedBooks) coverParts.Add("NULLIF(rmb.CoverPath, '')");
        if (hasTrash)
        {
            coverParts.Add("""
                (SELECT t.TrashCoverPath FROM LibraryTrash t
                 WHERE t.BookId = i.BookId AND t.Kind = 0
                   AND t.TrashCoverPath IS NOT NULL AND trim(t.TrashCoverPath) <> ''
                 ORDER BY t.DeletedAt DESC LIMIT 1)
                """);
        }
        var coverExpr = coverParts.Count switch
        {
            0 => "NULL",
            1 => coverParts[0],
            _ => $"COALESCE({string.Join(", ", coverParts)})"
        };
        var authorExpr = hasLibrary ? "b.Authors" : "''";
        var inLibraryExpr = "EXISTS(SELECT 1 FROM ActiveReadingFiles WHERE Id=i.BookFileId)";
        using var history = connection.CreateCommand();
        history.CommandText = await ReadingIdentitySqlAsync(connection, cancellationToken) + $"""
            SELECT i.BookId, i.BookFileId, s.ProgressPercent, s.CumulativeSeconds, s.ListeningSeconds, s.UpdatedAt,
                   {titleExpr}, {inLibraryExpr}, s.HasFinished, {coverExpr}, {authorExpr}
            FROM ReaderReadingStats s
            JOIN ReadingIdentities i ON i.SourceFileId=s.BookFileId
            LEFT JOIN ReaderReadingHistory h ON h.BookFileId = s.BookFileId
            {(hasLibrary ? "LEFT JOIN Books b ON b.Id = i.BookId" : string.Empty)}
            {(hasRetainedBooks ? "LEFT JOIN ReadingMaterialBooks rmb ON rmb.Id = i.BookId" : string.Empty)};
            """;
        var fileHistory = new List<ReadingDashboardBook>();
        await using (var reader = await history.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                fileHistory.Add(new ReadingDashboardBook(
                    Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetDouble(2),
                    reader.GetInt64(3), DateTimeOffset.Parse(reader.GetString(5)))
                {
                    ListeningSeconds = reader.GetInt64(4),
                    Title = reader.GetString(6),
                    IsInLibrary = reader.GetInt32(7) != 0,
                    HasFinished = reader.GetInt32(8) != 0 || reader.GetDouble(2) >= 99.5,
                    CoverPath = reader.IsDBNull(9) ? null : reader.GetString(9),
                    Author = reader.IsDBNull(10) ? string.Empty : reader.GetString(10)
                });
        }
        // A book can have several formats. Sum their time, but use the most
        // recently read format for its progress and count the book only once.
        var books = fileHistory.GroupBy(item => item.BookId)
            .Select(group => group.OrderByDescending(item => item.UpdatedAt).ThenBy(item => item.BookFileId).First() with
            {
                CumulativeSeconds = group.Sum(item => item.CumulativeSeconds),
                ListeningSeconds = group.Sum(item => item.ListeningSeconds),
                IsInLibrary = group.Any(item => item.IsInLibrary),
                BookFileId = group.OrderByDescending(item => item.IsInLibrary)
                    .ThenByDescending(item => item.UpdatedAt).ThenBy(item => item.BookFileId).First().BookFileId,
                HasFinished = group.Any(item => item.HasFinished),
                Title = group.Select(item => item.Title).FirstOrDefault(title => !string.IsNullOrWhiteSpace(title)) ?? string.Empty,
                Author = group.Select(item => item.Author).FirstOrDefault(author => !string.IsNullOrWhiteSpace(author)) ?? string.Empty,
                CoverPath = group.Select(item => item.CoverPath).FirstOrDefault(path => !string.IsNullOrWhiteSpace(path))
            })
            .OrderByDescending(item => item.UpdatedAt).ThenBy(item => item.BookId).ToArray();
        var started = books.Length;
        var finished = books.Count(item => item.HasFinished);
        var seconds = books.Sum(item => item.CumulativeSeconds);
        var listeningSeconds = books.Sum(item => item.ListeningSeconds);
        var average = books.Length == 0 ? 0 : books.Average(item => item.ProgressPercent);

        var counts = connection.CreateCommand();
        counts.CommandText = hasLibrary ? """
            SELECT
                (SELECT COUNT(*) FROM ReaderBookmarks r
                    JOIN BookFiles f ON f.Id = r.BookFileId AND f.BookId = r.BookId
                    JOIN Books b ON b.Id = f.BookId),
                (SELECT COUNT(*) FROM ReaderAnnotations r
                    JOIN BookFiles f ON f.Id = r.BookFileId AND f.BookId = r.BookId
                    JOIN Books b ON b.Id = f.BookId);
            """ : "SELECT (SELECT COUNT(*) FROM ReaderBookmarks), (SELECT COUNT(*) FROM ReaderAnnotations);";
        int bookmarks;
        int annotations;
        await using (var reader = await counts.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            bookmarks = reader.GetInt32(0);
            annotations = reader.GetInt32(1);
        }

        var recentBooks = books.Take(Math.Clamp(recentLimit, 1, 100)).ToArray();

        var firstDay = lastDay.AddDays(-(dayCount - 1));
        var dailyCommand = connection.CreateCommand();
        dailyCommand.CommandText = """
            SELECT ReadingDate, COALESCE(SUM(Seconds), 0), COALESCE(SUM(ListeningSeconds), 0)
            FROM S3SyncReadingDayCounters
            WHERE ReadingDate >= $cutoff AND ReadingDate <= $lastDay
            GROUP BY ReadingDate
            ORDER BY ReadingDate;
            """;
        dailyCommand.Parameters.AddWithValue("$cutoff", firstDay.ToString("yyyy-MM-dd"));
        dailyCommand.Parameters.AddWithValue("$lastDay", lastDay.ToString("yyyy-MM-dd"));
        var dailyValues = new Dictionary<DateOnly, (long Active, long Listening)>();
        await using (var reader = await dailyCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                if (DateOnly.TryParse(reader.GetString(0), out var day))
                    dailyValues[day] = (reader.GetInt64(1), reader.GetInt64(2));
            }
        }
        var dailyReading = Enumerable.Range(0, dayCount)
            .Select(offset => firstDay.AddDays(offset))
            .Select(day =>
            {
                var entry = dailyValues.GetValueOrDefault(day);
                return new ReadingDashboardDay(day, entry.Active) { ListeningSeconds = entry.Listening };
            })
            .ToArray();

        // Compute true consecutive streak across all recorded years so streaks
        // beyond 30/366 days never get truncated by the chart window.
        var streakCommand = connection.CreateCommand();
        streakCommand.CommandText = """
            SELECT ReadingDate
            FROM S3SyncReadingDayCounters
            WHERE ReadingDate <= $lastDay AND Seconds > 0
            GROUP BY ReadingDate
            HAVING SUM(Seconds) > 0
            ORDER BY ReadingDate DESC;
            """;
        streakCommand.Parameters.AddWithValue("$lastDay", lastDay.ToString("yyyy-MM-dd"));
        var streakDays = 0;
        var expectedStreakDate = lastDay;
        await using (var streakReader = await streakCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await streakReader.ReadAsync(cancellationToken))
            {
                if (!DateOnly.TryParseExact(
                        streakReader.GetString(0),
                        "yyyy-MM-dd",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None,
                        out var activeDate))
                {
                    continue;
                }
                if (activeDate > lastDay) continue;
                if (activeDate == expectedStreakDate)
                {
                    streakDays++;
                    expectedStreakDate = expectedStreakDate.AddDays(-1);
                }
                else if (streakDays == 0 && activeDate == lastDay.AddDays(-1))
                {
                    streakDays++;
                    expectedStreakDate = activeDate.AddDays(-1);
                }
                else
                {
                    break;
                }
            }
        }

        var pace = await ReadPaceAsync(connection, cancellationToken);
        var (peakReadingHour, peakListeningHour) = await ReadPeakHoursAsync(connection, firstDay, cancellationToken);
        return new ReadingDashboard(started, finished, seconds, average, bookmarks, annotations, recentBooks, dailyReading)
        {
            TotalWords = pace.TotalWords,
            AverageWordsPerMinute = pace.AverageWordsPerMinute,
            ListeningSeconds = listeningSeconds,
            StreakDays = streakDays,
            PeakReadingHour = peakReadingHour,
            PeakListeningHour = peakListeningHour,
            Books = books,
            MostReadBooks = books.OrderByDescending(item => item.CumulativeSeconds)
                .ThenByDescending(item => item.UpdatedAt).Take(8).ToArray()
        };
    }

    private static async Task<(int? PeakReadingHour, int? PeakListeningHour)> ReadPeakHoursAsync(
        SqliteConnection connection,
        DateOnly cutoffDay,
        CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, "ReaderReadingSessions", cancellationToken))
            return (null, null);

        var readingByHour = new long[24];
        var listeningByHour = new long[24];
        var cutoff = new DateTimeOffset(cutoffDay.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT RecordedAt, ActiveSeconds, ListeningSeconds
            FROM ReaderReadingSessions
            WHERE ActiveSeconds > 0 AND RecordedAt >= $cutoff;
            """;
        command.Parameters.AddWithValue("$cutoff", cutoff.ToString("O"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!DateTimeOffset.TryParse(reader.GetString(0), out var recordedAt)) continue;
            var active = Math.Max(0L, reader.GetInt64(1));
            var listening = Math.Clamp(reader.GetInt64(2), 0L, active);
            var visual = active - listening;
            var localHour = recordedAt.ToLocalTime().Hour;
            if (localHour is < 0 or >= 24) continue;
            readingByHour[localHour] += visual;
            listeningByHour[localHour] += listening;
        }

        static int? PickPeak(long[] buckets)
        {
            var bestHour = -1;
            long bestSeconds = 0;
            for (var h = 0; h < buckets.Length; h++)
            {
                if (buckets[h] > bestSeconds)
                {
                    bestSeconds = buckets[h];
                    bestHour = h;
                }
            }
            return bestSeconds >= 60 ? bestHour : null;
        }

        return (PickPeak(readingByHour), PickPeak(listeningByHour));
    }

    private static async Task<bool> TableExistsAsync(
        SqliteConnection connection,
        string tableName,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name);";
        command.Parameters.AddWithValue("$name", tableName);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) != 0;
    }

    public Task AddReadingTimeAsync(
        Guid bookId,
        Guid bookFileId,
        long activeSeconds,
        double progressPercent,
        int completedChapters,
        int totalChapters,
        CancellationToken cancellationToken = default) =>
        AddReadingTimeCoreAsync(bookId, bookFileId, activeSeconds, 0, progressPercent, completedChapters, totalChapters,
            DateTimeOffset.UtcNow, null, cancellationToken);

    public Task AddReadingTimeAsync(
        Guid bookId,
        Guid bookFileId,
        long activeSeconds,
        double progressPercent,
        int completedChapters,
        int totalChapters,
        long listeningSeconds,
        CancellationToken cancellationToken = default) =>
        AddReadingTimeCoreAsync(bookId, bookFileId, activeSeconds, listeningSeconds, progressPercent, completedChapters, totalChapters,
            DateTimeOffset.UtcNow, null, cancellationToken);

    public Task AddReadingTimeAsync(Guid bookId, Guid bookFileId, long activeSeconds,
        double progressPercent, int completedChapters, int totalChapters, long listeningSeconds,
        IReadOnlyList<ReadingDashboardDay> days, DateTimeOffset recordedAt, CancellationToken token = default) =>
        AddReadingTimeCoreAsync(bookId, bookFileId, activeSeconds, listeningSeconds, progressPercent,
            completedChapters, totalChapters, recordedAt, null, token, days);

    internal Task AddRecoveredReadingTimeAsync(ReadingTimeCheckpoint checkpoint, CancellationToken token) =>
        AddReadingTimeCoreAsync(checkpoint.BookId, checkpoint.BookFileId, checkpoint.Seconds, checkpoint.ListeningSeconds,
            checkpoint.ProgressPercent, checkpoint.CompletedChapters, checkpoint.TotalChapters, checkpoint.RecordedAt,
            checkpoint, token, checkpoint.Days);

    private async Task AddReadingTimeCoreAsync(Guid bookId, Guid bookFileId, long activeSeconds, long listeningSeconds,
        double progressPercent, int completedChapters, int totalChapters, DateTimeOffset recordedAt,
        ReadingTimeCheckpoint? checkpoint, CancellationToken cancellationToken,
        IReadOnlyList<ReadingDashboardDay>? readingDays = null, bool hasFinished = false)
    {
        // A position-only save must refresh the dashboard even when the
        // activity clock has not accumulated another whole second. Recovery
        // checkpoints still represent positive, idempotently applied time.
        if (activeSeconds < 0 || checkpoint is not null && activeSeconds == 0) return;
        using var processLease = await AppDataProcessLock.AcquireAsync(_paths, cancellationToken);
        await _databaseGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            if (checkpoint is not null) await MakeRecoveryCommitDurableAsync(connection, cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            if (checkpoint is not null)
            {
                if (await ReaderRecoveryEpoch.ReadAsync(connection, transaction, cancellationToken) != checkpoint.Context) return;
                using var applied = connection.CreateCommand();
                applied.Transaction = transaction;
                applied.CommandText = "INSERT OR IGNORE INTO ReaderReadingTimeRecoveryApplied (Id) VALUES ($id);";
                applied.Parameters.AddWithValue("$id", checkpoint.Id.ToString("N"));
                if (await applied.ExecuteNonQueryAsync(cancellationToken) == 0) return;
            }
            var applyMetadata = true;
            using (var current = connection.CreateCommand())
            {
                current.Transaction = transaction;
                current.CommandText = "SELECT UpdatedAt FROM ReaderReadingStats WHERE BookFileId=$id;";
                current.Parameters.AddWithValue("$id", bookFileId.ToString());
                if (await current.ExecuteScalarAsync(cancellationToken) is string version)
                    applyMetadata = !hasFinished && DateTimeOffset.Parse(version) <= recordedAt;
            }
            var clampedListening = Math.Clamp(listeningSeconds, 0, Math.Max(0, activeSeconds));
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO ReaderReadingStats (
                    BookFileId, BookId, CumulativeSeconds, ListeningSeconds, HasFinished, ProgressPercent, CompletedChapters, TotalChapters, UpdatedAt)
                VALUES (
                    $bookFileId, $bookId, $seconds, $listening, $finished, $progressPercent, $completedChapters, $totalChapters, $updatedAt)
                ON CONFLICT(BookFileId) DO UPDATE SET
                    CumulativeSeconds = CumulativeSeconds + $seconds,
                    ListeningSeconds = ListeningSeconds + $listening,
                    HasFinished = MAX(HasFinished,$finished),
                    ProgressPercent = CASE WHEN $applyMetadata=1 THEN $progressPercent ELSE ProgressPercent END,
                    CompletedChapters = CASE WHEN $applyMetadata=1 THEN $completedChapters ELSE CompletedChapters END,
                    TotalChapters = CASE WHEN $applyMetadata=1 THEN $totalChapters ELSE TotalChapters END,
                    UpdatedAt = CASE WHEN $applyMetadata=1 THEN $updatedAt ELSE UpdatedAt END;
                """;
            command.Parameters.AddWithValue("$bookFileId", bookFileId.ToString());
            command.Parameters.AddWithValue("$bookId", bookId.ToString());
            command.Parameters.AddWithValue("$seconds", activeSeconds);
            command.Parameters.AddWithValue("$listening", clampedListening);
            command.Parameters.AddWithValue("$finished", hasFinished || progressPercent >= 99.5 ? 1 : 0);
            command.Parameters.AddWithValue("$progressPercent", progressPercent);
            command.Parameters.AddWithValue("$completedChapters", completedChapters);
            command.Parameters.AddWithValue("$totalChapters", totalChapters);
            command.Parameters.AddWithValue("$updatedAt", recordedAt.ToString("O"));
            command.Parameters.AddWithValue("$applyMetadata", applyMetadata ? 1 : 0);
            await command.ExecuteNonQueryAsync(cancellationToken);

            if (activeSeconds > 0)
            {
                using var session = connection.CreateCommand();
                session.Transaction = transaction;
                session.CommandText = """
                    INSERT INTO ReaderReadingSessions (
                        BookId, BookFileId, ActiveSeconds, ListeningSeconds, ProgressPercent, RecordedAt)
                    VALUES ($bookId, $bookFileId, $seconds, $listening, $progressPercent, $recordedAt);
                    """;
                session.Parameters.AddWithValue("$bookId", bookId.ToString());
                session.Parameters.AddWithValue("$bookFileId", bookFileId.ToString());
                session.Parameters.AddWithValue("$seconds", activeSeconds);
                session.Parameters.AddWithValue("$listening", clampedListening);
                session.Parameters.AddWithValue("$progressPercent", progressPercent);
                session.Parameters.AddWithValue("$recordedAt", recordedAt.ToString("O"));
                await session.ExecuteNonQueryAsync(cancellationToken);
                if (readingDays is null)
                    await ReadingTimeSyncTracker.RecordReadingDayAsync(
                        connection, transaction, bookFileId, recordedAt, activeSeconds, cancellationToken, clampedListening);
                else
                {
                    if (readingDays.Any(day => day.ActiveSeconds < 0 || day.ListeningSeconds < 0 || day.ListeningSeconds > day.ActiveSeconds)
                        || readingDays.Sum(day => day.ActiveSeconds) != activeSeconds
                        || readingDays.Sum(day => day.ListeningSeconds) != clampedListening)
                        throw new InvalidDataException("Reading day breakdown does not match its total.");
                    foreach (var day in readingDays)
                        await ReadingTimeSyncTracker.RecordReadingDayAsync(connection, transaction, bookFileId,
                            new DateTimeOffset(day.Date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), day.ActiveSeconds,
                            cancellationToken, day.ListeningSeconds);
                }
                await ReadingTimeSyncTracker.RecordCurrentTotalAsync(connection, transaction, bookFileId, cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            NotifyDataChanged(LocalDataChangeKind.ReadingStats);
        }
        finally
        {
            _databaseGate.Release();
        }
    }
}
