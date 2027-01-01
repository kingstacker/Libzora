using System.Text.Json;
using Libzora.Core;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

internal sealed record LocalKindleBaseline(Guid SourceId, Guid CounterId, KindleReadingBaseline Value);

public sealed partial class ReaderDataService
{
    // Local to the library, unlike progress and time. If the reader index was rebuilt,
    // the transport key can recover the previous baseline and the original timer source.
    internal async Task<LocalKindleBaseline?> GetKindleBaselineAsync(Guid fileId, Guid source,
        Guid transport, CancellationToken token)
    {
        await using var connection = await OpenConnectionAsync(token);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT SourceId, CounterId, Baseline FROM KindleReadingBaselines
            WHERE BookFileId=$file AND (SourceId=$source OR TransportId=$transport)
            ORDER BY (SourceId=$source) DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$file", fileId.ToString());
        command.Parameters.AddWithValue("$source", source.ToString("N"));
        command.Parameters.AddWithValue("$transport", transport.ToString("N"));
        await using var row = await command.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token) || !Guid.TryParse(row.GetString(0), out var id)
            || !Guid.TryParse(row.GetString(1), out var counter)) return null;
        try
        {
            var value = JsonSerializer.Deserialize<KindleReadingBaseline>(row.GetString(2));
            return value is null ? null : new(id, counter, value);
        }
        catch (JsonException) { return null; }
    }

    internal async Task<bool> SaveKindleBaselineAsync(ReaderProgressRow progress, Guid source,
        Guid transport, Guid counter, KindleReadingBaseline value, CancellationToken token)
    {
        using var processLease = await AppDataProcessLock.AcquireAsync(_paths, token);
        await _databaseGate.WaitAsync(token);
        try
        {
            await using var connection = await OpenConnectionAsync(token);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(token);
            if (await ReadProgressAsync(connection, transaction, progress.BookFileId, token) != progress) return false;
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM KindleReadingBaselines WHERE BookFileId=$file AND TransportId=$transport AND SourceId<>$source;
                INSERT INTO KindleReadingBaselines (BookFileId, SourceId, TransportId, CounterId, Baseline)
                VALUES ($file, $source, $transport, $counter, $baseline)
                ON CONFLICT(BookFileId,SourceId) DO UPDATE SET
                    TransportId=excluded.TransportId, CounterId=excluded.CounterId, Baseline=excluded.Baseline;
                """;
            command.Parameters.AddWithValue("$file", progress.BookFileId.ToString());
            command.Parameters.AddWithValue("$source", source.ToString("N"));
            command.Parameters.AddWithValue("$transport", transport.ToString("N"));
            command.Parameters.AddWithValue("$counter", counter.ToString("N"));
            command.Parameters.AddWithValue("$baseline", JsonSerializer.Serialize(value));
            await command.ExecuteNonQueryAsync(token);
            await transaction.CommitAsync(token);
            return true;
        }
        finally { _databaseGate.Release(); }
    }
}
