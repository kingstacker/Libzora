using Libzora.Core;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

public sealed partial class ReaderDataService
{
    public async Task<ReadingPace> GetReadingPaceAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await ReadPaceAsync(connection, cancellationToken);
    }

    private static async Task<ReadingPace> ReadPaceAsync(SqliteConnection connection, CancellationToken token)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(SUM(TotalWords),0), COALESCE(SUM(SampleMilliseconds),0), COALESCE(SUM(SampleWords),0)
            FROM S3SyncReadingTimeCounters;
            """;
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return new ReadingPace(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    public Task RecordReadingWordsAsync(Guid bookId, Guid bookFileId, long words, long sampleMilliseconds,
        CancellationToken cancellationToken = default, (long Generation, Guid Id)? readingEpoch = null,
        bool guardReset = false) => words <= 0 ? Task.CompletedTask :
        SaveReadingCounterAsync(bookId, bookFileId, null, words, sampleMilliseconds, cancellationToken, readingEpoch, guardReset);

    public Task<long> ImportKindleReadingTimeAsync(Guid bookId, Guid bookFileId, Guid sourceId,
        long totalMilliseconds, long totalWords, CancellationToken cancellationToken = default) =>
        totalMilliseconds <= 0 || sourceId == Guid.Empty ? Task.FromResult(0L) :
        SaveReadingCounterAsync(bookId, bookFileId, sourceId, Math.Max(0, totalWords), totalMilliseconds, cancellationToken);

    public async Task<long> GetKindleReadingMillisecondsAsync(Guid bookFileId, Guid sourceId,
        CancellationToken cancellationToken = default)
    {
        if (sourceId == Guid.Empty) return 0;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var current = await FindKindleCounterAsync(connection, null, bookFileId, sourceId, cancellationToken);
        return current.Milliseconds;
    }

    // Reuse the original counter on a SHA-256 reimport, even before sync has
    // consolidated archived stats. Never attach a second copy to the new ID.
    private static async Task<(Guid File, long Milliseconds, long Words)> FindKindleCounterAsync(
        SqliteConnection connection, SqliteTransaction? transaction, Guid file, Guid source, CancellationToken token)
    {
        using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = await ReadingIdentitySqlAsync(connection, token, transaction) + """
            SELECT c.BookFileId, MAX(c.KindleMilliseconds, c.Seconds * 1000) AS Milliseconds, c.TotalWords
            FROM S3SyncReadingTimeCounters c JOIN ReadingIdentities i ON i.SourceFileId=c.BookFileId
            WHERE c.DeviceId=$source AND i.BookFileId=COALESCE(
                (SELECT BookFileId FROM ReadingIdentities WHERE SourceFileId=$file), $file)
            ORDER BY Milliseconds DESC, c.BookFileId LIMIT 1;
            """;
        read.Parameters.AddWithValue("$source", ReadingTimeSyncTracker.KindleCounterId(source));
        read.Parameters.AddWithValue("$file", file.ToString());
        await using var row = await read.ExecuteReaderAsync(token);
        return await row.ReadAsync(token)
            ? (Guid.Parse(row.GetString(0)), row.GetInt64(1), row.GetInt64(2))
            : (file, 0, 0);
    }

    private async Task<long> SaveReadingCounterAsync(Guid bookId, Guid file, Guid? kindleSource,
        long words, long milliseconds, CancellationToken token,
        (long Generation, Guid Id)? readingEpoch = null, bool guardReset = false)
    {
        using var processLease = await AppDataProcessLock.AcquireAsync(_paths, token);
        await _databaseGate.WaitAsync(token);
        try
        {
            await using var connection = await OpenConnectionAsync(token);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(token);
            if (guardReset)
            {
                // A pending page turn must not resurrect statistics after another device resets the library.
                var reset = await ReaderReadingDataReset.ReadAsync(connection, transaction, token);
                (long Generation, Guid Id)? current = reset is null ? null : (reset.Generation, reset.Id);
                if (current != readingEpoch) return 0;
            }
            long added = 0;
            if (kindleSource is { } source)
            {
                var current = await FindKindleCounterAsync(connection, transaction, file, source, token);
                if (milliseconds < current.Milliseconds || milliseconds == current.Milliseconds && words <= current.Words)
                    return 0;
                file = current.File;
                added = milliseconds - current.Milliseconds;
            }

            // A counter has no progress timestamp. Use the minimum sentinel only
            // for a brand new stats row and leave all existing metadata intact.
            using var ensure = connection.CreateCommand();
            ensure.Transaction = transaction;
            ensure.CommandText = """
                INSERT INTO ReaderReadingStats (BookId, BookFileId, UpdatedAt) VALUES ($book, $file, $time)
                ON CONFLICT(BookFileId) DO NOTHING;
                """;
            ensure.Parameters.AddWithValue("$book", bookId.ToString());
            ensure.Parameters.AddWithValue("$file", file.ToString());
            ensure.Parameters.AddWithValue("$time", DateTimeOffset.MinValue.ToString("O"));
            await ensure.ExecuteNonQueryAsync(token);

            if (kindleSource is { } kindle)
            {
                await ReadingTimeSyncTracker.ImportKindleAsync(connection, transaction, file, kindle, words, milliseconds, token);
            }
            else
            {
                await ReadingTimeSyncTracker.AddWordsAsync(connection, transaction, file, words, milliseconds, token);
            }
            await transaction.CommitAsync(token);
            NotifyDataChanged(LocalDataChangeKind.ReadingStats);
            return added;
        }
        finally
        {
            _databaseGate.Release();
        }
    }
}
