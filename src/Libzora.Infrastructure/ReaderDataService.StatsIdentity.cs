using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

public sealed partial class ReaderDataService
{
    // Resolve historical files without rewriting their grow-only sync counters,
    // sessions or daily totals. Each original file remains an independent time
    // component; a reimport only changes the identity exposed to callers.
    // Never infer content identity from a title/author or an empty fingerprint.
    private static async Task<string> ReadingIdentitySqlAsync(
        SqliteConnection connection, CancellationToken token, SqliteTransaction? transaction = null)
    {
        using var tables = connection.CreateCommand();
        tables.Transaction = transaction;
        tables.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name IN ('Books','BookFiles');";
        var count = 0;
        await using (var reader = await tables.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) count++;
        var activeFiles = count == 2
            ? "SELECT f.Id, f.BookId, f.Sha256 FROM BookFiles f JOIN Books b ON b.Id=f.BookId"
            : "SELECT NULL AS Id, NULL AS BookId, NULL AS Sha256 WHERE 0";
        return $$"""
            WITH ActiveReadingFiles AS ({{activeFiles}}),
            ReadingIdentities AS (
                SELECT s.BookFileId AS SourceFileId,
                       COALESCE(f.Id, representative.BookFileId, s.BookFileId) AS BookFileId,
                       COALESCE(f.BookId, representative.BookId, s.BookId) AS BookId
                FROM ReaderReadingStats s
                LEFT JOIN ReaderReadingHistory h ON h.BookFileId=s.BookFileId
                LEFT JOIN ActiveReadingFiles f ON f.Id=COALESCE(
                    (SELECT exact.Id FROM ActiveReadingFiles exact WHERE exact.Id=s.BookFileId),
                    (SELECT matched.Id FROM ActiveReadingFiles matched
                     WHERE length(h.Sha256)=64 AND h.Sha256 NOT GLOB '*[^0-9A-Fa-f]*' AND matched.Sha256=h.Sha256 COLLATE NOCASE LIMIT 1))
                LEFT JOIN ReaderReadingHistory representative ON representative.BookFileId=(
                    SELECT candidate.BookFileId FROM ReaderReadingHistory candidate
                    JOIN ReaderReadingStats candidateStats ON candidateStats.BookFileId=candidate.BookFileId
                    WHERE length(h.Sha256)=64 AND h.Sha256 NOT GLOB '*[^0-9A-Fa-f]*' AND candidate.Sha256=h.Sha256 COLLATE NOCASE
                    ORDER BY candidate.BookFileId LIMIT 1)
            )
            """;
    }

    private static async Task<(long Active, long Listening)> OtherReadingComponentsAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid fileId, CancellationToken token)
    {
        var identitySql = await ReadingIdentitySqlAsync(connection, token, transaction);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = identitySql + """
            SELECT COALESCE(SUM(s.CumulativeSeconds),0), COALESCE(SUM(s.ListeningSeconds),0)
            FROM ReadingIdentities i JOIN ReaderReadingStats s ON s.BookFileId=i.SourceFileId
            WHERE i.BookFileId=$file AND i.SourceFileId<>$file;
            """;
        command.Parameters.AddWithValue("$file", fileId.ToString());
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }
}
