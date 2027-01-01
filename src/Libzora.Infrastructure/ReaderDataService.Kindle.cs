using Libzora.Core;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

public sealed partial class ReaderDataService
{
    private sealed record KindleCheckpoint(ReaderProgressRow? Previous, Guid Source, int Chapters);

    internal Task<bool> ApplyKindleProgressAsync(ReaderProgressRow progress, ReaderProgressRow? previous,
        Guid source, int chapters, CancellationToken token) =>
        SaveProgressCoreAsync(progress, false, null, token, new(previous, source, chapters));

    private static async Task SaveKindleResumeAsync(SqliteConnection connection, SqliteTransaction transaction,
        ReaderProgressRow progress, KindleCheckpoint checkpoint, CancellationToken token)
    {
        static S3SyncProgress Position(ReaderProgressRow row) => new()
        {
            BookId = row.BookId, BookFileId = row.BookFileId, ChapterPath = row.ChapterPath,
            ChapterIndex = row.ChapterIndex, Fragment = row.Fragment, ScrollPosition = row.ScrollPosition,
            FlowMode = row.FlowMode, ProgressPercent = row.ProgressPercent, UpdatedAt = row.UpdatedAt,
            ContentPositionJson = ReaderContentPositionJson.Serialize(row.ContentPosition)
        };
        var incoming = Position(progress);
        // The USB confirmation already resolved the direction (including a deliberate
        // reread). A second cloud-style choice on opening the book would undo it.
        await ReaderSyncedPositionMarkerStore.UpsertInTransactionAsync(connection, transaction, progress.BookId,
            progress.BookFileId, incoming, checkpoint.Source.ToString("N"), DateTimeOffset.UtcNow, token);

        // The resume point and the dashboard must agree even without a positive timer sample.
        // Do not manufacture a reading session or mark the book finished from a mapped offset.
        using var stats = connection.CreateCommand();
        stats.Transaction = transaction;
        stats.CommandText = """
            INSERT INTO ReaderReadingStats (BookFileId, BookId, ProgressPercent, CompletedChapters, TotalChapters, UpdatedAt)
            VALUES ($file, $book, $progress, $chapter, $total, $time)
            ON CONFLICT(BookFileId) DO UPDATE SET ProgressPercent=excluded.ProgressPercent,
                CompletedChapters=excluded.CompletedChapters, TotalChapters=excluded.TotalChapters,
                UpdatedAt=excluded.UpdatedAt
            WHERE julianday(ReaderReadingStats.UpdatedAt) <= julianday(excluded.UpdatedAt);
            """;
        stats.Parameters.AddWithValue("$file", progress.BookFileId.ToString());
        stats.Parameters.AddWithValue("$book", progress.BookId.ToString());
        stats.Parameters.AddWithValue("$progress", progress.ProgressPercent);
        stats.Parameters.AddWithValue("$chapter", progress.ChapterIndex);
        stats.Parameters.AddWithValue("$total", checkpoint.Chapters);
        stats.Parameters.AddWithValue("$time", progress.UpdatedAt.ToString("O"));
        await stats.ExecuteNonQueryAsync(token);
    }
}
