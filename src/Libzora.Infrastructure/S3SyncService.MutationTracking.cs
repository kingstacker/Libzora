using Libzora.Core;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    private const int LocalMutationSchemaVersion = 3;
    private const string LocalMutationTable = "S3SyncLocalMutation";
    private const string LocalMutationTriggerPrefix = "S3SyncLocalMutation_";
    private bool _trackLocalMutations;
    private int? _localMutationSchemaCookie;
    internal int MutationSchemaInstallCount { get; private set; }

    private static readonly Dictionary<string, string> MutationKeys = new(StringComparer.Ordinal)
    {
        ["Books"] = "Id", ["BookFiles"] = "Id", ["BookCollections"] = "Id",
        ["BookCollectionItems"] = "CollectionId || '|' || BookId",
        ["ReaderAnnotations"] = "Id", ["ReaderPageTabs"] = "Id", ["ReaderBookReflections"] = "BookId",
        ["ReaderProgress"] = "BookFileId", ["ReaderBookmarks"] = "Id",
        ["ReaderLayoutSettings"] = "BookFileId", ["ReaderReadingStats"] = "BookFileId",
        ["ReaderReadingHistory"] = "BookFileId", ["ReaderReadingSessions"] = "BookFileId",
        ["S3SyncReadingTimeCounters"] = "BookFileId", ["S3SyncReadingDayCounters"] = "BookFileId",
        ["S3SyncLocalMetadata"] = "Key", ["ReadingMaterialBooks"] = "Id",
        ["LibraryTrash"] = "Id", ["TerminalBookPurges"] = "EntityKey",
        ["S3SyncDeletionLog"] = "EntityType || ':' || EntityKey", ["LocalFileCleanupQueue"] = "RelativePath"
    };

    private sealed record LocalSyncPreflight(long DatabaseRevision, string DatabaseEpoch,
        int PendingTerminalPurges, int PendingLocalCleanup);

    private async Task EnsureLocalMutationTrackingAsync(SqliteConnection connection, CancellationToken token)
    {
        using var cookieCommand = connection.CreateCommand(); cookieCommand.CommandText = "PRAGMA schema_version;";
        var cookie = Convert.ToInt32(await cookieCommand.ExecuteScalarAsync(token));
        // SQLite changes this cookie on any CREATE/DROP/ALTER, including a lost
        // trigger. No per-trigger checks on an unchanged schema, or per-capture
        // reinstallation. A fresh process always checks the complete schema.
        if (_localMutationSchemaCookie == cookie) return;
        var tables = new HashSet<string>(StringComparer.Ordinal);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='table';";
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) tables.Add(reader.GetString(0));
        }
        var tracked = MutationKeys.Keys.Where(tables.Contains).Order(StringComparer.Ordinal).ToArray();
        var expected = tracked.SelectMany(table => new[] { "Insert", "Update", "Delete" }
            .Select(kind => LocalMutationTriggerPrefix + table + "_" + kind)).ToHashSet(StringComparer.Ordinal);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(token);
        using (var create = CreateCommand(connection, transaction, $"""
            CREATE TABLE IF NOT EXISTS {LocalMutationTable} (
                Id INTEGER PRIMARY KEY CHECK(Id=1), Revision INTEGER NOT NULL DEFAULT 0,
                SchemaVersion INTEGER NOT NULL DEFAULT 0, TrackedTables TEXT NOT NULL DEFAULT '',
                Epoch TEXT NOT NULL DEFAULT '');
            INSERT OR IGNORE INTO {LocalMutationTable}(Id) VALUES(1);
            CREATE TABLE IF NOT EXISTS S3SyncLocalChanges (
                TableName TEXT NOT NULL, EntityKey TEXT NOT NULL, Revision INTEGER NOT NULL,
                PRIMARY KEY(TableName,EntityKey));
            CREATE INDEX IF NOT EXISTS IX_S3SyncLocalChanges_Revision ON S3SyncLocalChanges(Revision);
            """)) await create.ExecuteNonQueryAsync(token);
        // The first implementation shipped only locally; still migrate its
        // schema without dropping user rows or the existing revision.
        if (!await ColumnExistsAsync(connection, transaction, LocalMutationTable, "Epoch", token))
        {
            using var alter = CreateCommand(connection, transaction,
                $"ALTER TABLE {LocalMutationTable} ADD COLUMN Epoch TEXT NOT NULL DEFAULT '';" );
            await alter.ExecuteNonQueryAsync(token);
        }
        int version; string tableText; string epoch;
        using (var read = CreateCommand(connection, transaction,
                   $"SELECT SchemaVersion,TrackedTables,Epoch FROM {LocalMutationTable} WHERE Id=1;"))
        await using (var reader = await read.ExecuteReaderAsync(token))
        {
            await reader.ReadAsync(token); version = reader.GetInt32(0); tableText = reader.GetString(1); epoch = reader.GetString(2);
        }
        var installed = new HashSet<string>(StringComparer.Ordinal);
        using (var read = CreateCommand(connection, transaction,
                   "SELECT name FROM sqlite_master WHERE type='trigger' AND name LIKE 'S3SyncLocalMutation_%';"))
        await using (var reader = await read.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) installed.Add(reader.GetString(0));
        if (!tables.Contains("S3SyncLocalChanges") || version != LocalMutationSchemaVersion || tableText != string.Join('\n', tracked)
            || !expected.SetEquals(installed) || epoch.Length == 0)
        {
            MutationSchemaInstallCount++;
            foreach (var name in installed)
            {
                using var drop = CreateCommand(connection, transaction, $"DROP TRIGGER {QuoteSqlIdentifier(name)};");
                await drop.ExecuteNonQueryAsync(token);
            }
            using (var invalidate = CreateCommand(connection, transaction, $"""
                UPDATE {LocalMutationTable} SET Revision=Revision+1, SchemaVersion=$version,
                    TrackedTables=$tables, Epoch=$epoch WHERE Id=1;
                DELETE FROM S3SyncLocalChanges;
                """))
            {
                AddParameter(invalidate, "$version", LocalMutationSchemaVersion);
                AddParameter(invalidate, "$tables", string.Join('\n', tracked));
                // Every gap in journal coverage establishes a new epoch. An old
                // revision cannot be treated as complete after trigger loss.
                AddParameter(invalidate, "$epoch", Guid.NewGuid().ToString("N"));
                await invalidate.ExecuteNonQueryAsync(token);
            }
            var updateConditions = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var table in tracked)
            {
                using var columns = CreateCommand(connection, transaction, $"PRAGMA table_info({QuoteSqlIdentifier(table)});");
                await using var reader = await columns.ExecuteReaderAsync(token);
                var differences = new List<string>();
                while (await reader.ReadAsync(token))
                {
                    var column = QuoteSqlIdentifier(reader.GetString(1));
                    differences.Add($"OLD.{column} IS NOT NEW.{column}");
                }
                updateConditions[table] = " WHEN " + string.Join(" OR ", differences);
            }
            foreach (var table in tracked)
            foreach (var kind in new[] { "Insert", "Update", "Delete" })
            {
                var action = kind.ToUpperInvariant();
                var condition = kind == "Update" ? updateConditions[table] : "";
                var old = kind == "Insert" ? "" : JournalWrite(table, "OLD");
                var next = kind == "Delete" ? "" : JournalWrite(table, "NEW");
                using var create = CreateCommand(connection, transaction, $"""
                    CREATE TRIGGER {QuoteSqlIdentifier(LocalMutationTriggerPrefix + table + "_" + kind)}
                    AFTER {action} ON {QuoteSqlIdentifier(table)}{condition}
                    BEGIN
                        UPDATE {LocalMutationTable} SET Revision=Revision+1 WHERE Id=1;
                        {old}
                        {next}
                    END;
                    """);
                await create.ExecuteNonQueryAsync(token);
            }
        }
        await transaction.CommitAsync(token);
        _localMutationSchemaCookie = Convert.ToInt32(await cookieCommand.ExecuteScalarAsync(token));
    }

    private static string JournalWrite(string table, string row)
    {
        var key = MutationKeys[table];
        // Expressions consist only of the fixed identifiers above, never user SQL.
        var expression = string.Join(" || ", key.Split(" || ").Select(part => part.StartsWith('\'') ? part : row + "." + part));
        return $"""
            INSERT INTO S3SyncLocalChanges(TableName,EntityKey,Revision)
            VALUES('{table}', {expression}, (SELECT Revision FROM {LocalMutationTable} WHERE Id=1))
            ON CONFLICT(TableName,EntityKey) DO UPDATE SET Revision=excluded.Revision;
            """;
    }
    private static string QuoteSqlIdentifier(string value) => "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private async Task<bool> IsMutationSchemaCurrentAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken token)
    {
        using var command = CreateCommand(connection, transaction, "PRAGMA schema_version;");
        return _localMutationSchemaCookie == Convert.ToInt32(await command.ExecuteScalarAsync(token));
    }

    private async Task StampCapturedLocalRevisionAsync(SqliteConnection connection, SqliteTransaction transaction,
        S3SyncSnapshot snapshot, CancellationToken token)
    {
        if (!_trackLocalMutations) return;
        using var command = CreateCommand(connection, transaction, $"SELECT Revision,Epoch FROM {LocalMutationTable} WHERE Id=1;");
        await using var reader = await command.ExecuteReaderAsync(token); await reader.ReadAsync(token);
        snapshot.LocalMutationRevision = reader.GetInt64(0); snapshot.LocalMutationEpoch = reader.GetString(1);
    }

    private async Task<LocalSyncPreflight> ReadLocalSyncPreflightAsync(CancellationToken token)
    {
        await using var connection = await OpenDatabaseConnectionAsync(token);
        var schemaCurrent = await IsMutationSchemaCurrentAsync(connection, null, token);
        using var read = CreateCommand(connection, null, $"""
            SELECT Revision,Epoch,
                EXISTS(SELECT 1 FROM TerminalBookPurges WHERE PhysicallyReclaimedAt IS NULL),
                EXISTS(SELECT 1 FROM LocalFileCleanupQueue) FROM {LocalMutationTable} WHERE Id=1;
            """);
        await using var reader = await read.ExecuteReaderAsync(token); await reader.ReadAsync(token);
        return new(reader.GetInt64(0), schemaCurrent ? reader.GetString(1) : string.Empty, reader.GetInt32(2), reader.GetInt32(3));
    }
}
