using Libzora.Core;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    private Dictionary<string, HashSet<string>>? _captureJournal;
    private S3SyncSnapshot? _captureBaseline;
    private bool HasJournalChanges(params string[] tables) => tables.Any(table => _captureJournal?.GetValueOrDefault(table) is { Count: > 0 });
    internal long SnapshotRowsRead { get; private set; }
    internal long SnapshotFullTableScans { get; private set; }
    internal long JournalCaptureCount { get; private set; }
    internal long IdentityRowsRead { get; private set; }
    internal long IdentityFullTableScans { get; private set; }
    private async Task<bool> ReadIdentityRowAsync(SqliteDataReader reader, CancellationToken token)
    {
        var read = await reader.ReadAsync(token); if (read) IdentityRowsRead++; return read;
    }

    private async Task<bool> ReadSnapshotRowAsync(SqliteDataReader reader, CancellationToken token)
    {
        var read = await reader.ReadAsync(token); if (read) SnapshotRowsRead++; return read;
    }

    private SqliteCommand CreateSnapshotCommand(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        var table = MutationKeys.Keys.FirstOrDefault(name => sql.Contains("FROM " + name + ";", StringComparison.Ordinal)
            || sql.Contains("FROM " + name + " ", StringComparison.Ordinal)
            || sql.Contains("FROM " + name + "\n", StringComparison.Ordinal));
        if (_captureJournal is null || table is null)
        {
            if (table is not null && !sql.Contains("WHERE", StringComparison.Ordinal)) SnapshotFullTableScans++;
            return CreateCommand(connection, transaction, sql);
        }
        var keys = _captureJournal.GetValueOrDefault(table) ?? [];
        if (keys.Count > 500) { SnapshotFullTableScans++; return CreateCommand(connection, transaction, sql); }
        var expression = table == "ReaderReadingStats" ? "s.BookFileId" : MutationKeys[table];
        var names = keys.Select((_, index) => "$mutation" + index).ToArray();
        sql = sql.TrimEnd().TrimEnd(';') + (sql.Contains("WHERE", StringComparison.Ordinal) ? " AND " : " WHERE ")
            + (keys.Count == 0 ? "0" : expression + " IN (" + string.Join(',', names) + ")") + ";";
        var command = CreateCommand(connection, transaction, sql);
        var i = 0; foreach (var key in keys) AddParameter(command, names[i++], key);
        return command;
    }

    private async Task<S3SyncSnapshot> CaptureJournalDatabaseSnapshotAsync(SqliteConnection connection,
        SqliteTransaction transaction, string device, IReadOnlyCollection<S3SyncTombstone> tombstones,
        S3SyncSnapshot baseline, DateTimeOffset started, CancellationToken token)
    {
        long revision; string epoch;
        using (var read = CreateCommand(connection, transaction, $"SELECT Revision,Epoch FROM {LocalMutationTable} WHERE Id=1;"))
        await using (var reader = await read.ExecuteReaderAsync(token))
        { await reader.ReadAsync(token); revision = reader.GetInt64(0); epoch = reader.GetString(1); }
        if (baseline.LocalMutationRevision is not { } since || baseline.LocalMutationEpoch != epoch || since > revision
            || !await IsMutationSchemaCurrentAsync(connection, transaction, token))
            return await CaptureIncrementalDatabaseSnapshotAsync(connection, transaction, device, tombstones,
                baseline, baseline.CreatedAt, started, token, fullScanNonAnnotationTables: true, fullScanAnnotations: true);
        var changes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        using (var read = CreateCommand(connection, transaction,
                   "SELECT TableName,EntityKey FROM S3SyncLocalChanges WHERE Revision>$revision;"))
        {
            AddParameter(read, "$revision", since);
            await using var reader = await read.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var table = reader.GetString(0);
                if (!changes.TryGetValue(table, out var keys)) changes[table] = keys = new(StringComparer.Ordinal);
                keys.Add(reader.GetString(1));
            }
        }
        // Publication may have deliberately retained one older reader position.
        // Its write predates the checkpoint, so replay that key even after restart.
        if (baseline.DeferredProgressBookFileId is { } deferred)
        {
            if (!changes.TryGetValue("ReaderProgress", out var progress))
                changes["ReaderProgress"] = progress = new(StringComparer.Ordinal);
            progress.Add(deferred.ToString());
        }
        // Counters and historic identity affect stats even without a stats-row
        // update. Read the affected file IDs, never all annotations or books.
        var stats = new HashSet<string>(changes.GetValueOrDefault("ReaderReadingStats") ?? [], StringComparer.Ordinal);
        foreach (var table in new[] { "ReaderReadingHistory", "S3SyncReadingTimeCounters", "S3SyncReadingDayCounters" })
            stats.UnionWith(changes.GetValueOrDefault(table) ?? []);
        changes["ReaderReadingStats"] = stats;
        // The old projection never read these columns. Refresh only the affected
        // rows even if no SQLite mutation has occurred since the client upgrade.
        foreach (var layout in baseline.Layouts.Where(row => row.NeedsTypographyCapture))
        {
            if (!changes.TryGetValue("ReaderLayoutSettings", out var keys))
                changes["ReaderLayoutSettings"] = keys = new(StringComparer.Ordinal);
            keys.Add(layout.BookFileId.ToString());
        }
        JournalCaptureCount++;
        S3SyncSnapshot delta;
        _captureJournal = changes; _captureBaseline = baseline;
        try { delta = await CaptureDatabaseSnapshotAsync(connection, transaction, device, tombstones, token, started, baseline); }
        finally { _captureJournal = null; _captureBaseline = null; }

        delta.OnlyProgressChanged = changes.TryGetValue("ReaderProgress", out var positions)
            && positions.Count > 0
            && changes.All(entry => entry.Key == "ReaderProgress" || entry.Value.Count == 0);

        List<T> Overlay<T>(string table, IEnumerable<T> old, IEnumerable<T> fresh, Func<T, string> key)
        {
            var changed = (changes.GetValueOrDefault(table) ?? []).Select(NormalizeJournalKey).ToHashSet(StringComparer.Ordinal);
            var result = old.Where(row => !changed.Contains(NormalizeJournalKey(key(row))))
                .ToDictionary(row => NormalizeJournalKey(key(row)), StringComparer.Ordinal);
            foreach (var row in fresh) result[NormalizeJournalKey(key(row))] = row;
            return result.Values.ToList();
        }
        delta.Books = Overlay("Books", baseline.Books, delta.Books, row => row.Id.ToString());
        delta.Files = Overlay("BookFiles", baseline.Files, delta.Files, row => row.Id.ToString());
        delta.Collections = Overlay("BookCollections", baseline.Collections, delta.Collections, row => row.Id.ToString());
        delta.CollectionItems = Overlay("BookCollectionItems", baseline.CollectionItems, delta.CollectionItems,
            row => row.CollectionId + "|" + row.BookId);
        delta.Annotations = Overlay("ReaderAnnotations", baseline.Annotations, delta.Annotations, row => row.Id.ToString());
        var tabs = Overlay("ReaderPageTabs", baseline.PageTabs ?? [], delta.PageTabs ?? [], row => row.Id.ToString());
        delta.PageTabs = tabs.Count == 0 ? null : tabs;
        delta.BookReflections = Overlay("ReaderBookReflections", baseline.BookReflections, delta.BookReflections, row => row.BookId.ToString());
        delta.Progress = Overlay("ReaderProgress", baseline.Progress, delta.Progress, row => row.BookFileId.ToString());
        delta.Bookmarks = Overlay("ReaderBookmarks", baseline.Bookmarks, delta.Bookmarks, row => row.Id.ToString());
        delta.Layouts = Overlay("ReaderLayoutSettings", baseline.Layouts, delta.Layouts, row => row.BookFileId.ToString());
        delta.ReadingStats = Overlay("ReaderReadingStats", baseline.ReadingStats, delta.ReadingStats, row => row.BookFileId.ToString());
        foreach (var file in delta.Files)
            if (!delta.LocalFilePaths.ContainsKey(file.Id) && baseline.LocalFilePaths.TryGetValue(file.Id, out var path))
                delta.LocalFilePaths[file.Id] = path;
        var changedBooks = (changes.GetValueOrDefault("Books") ?? []).Select(NormalizeJournalKey).ToHashSet(StringComparer.Ordinal);
        foreach (var book in delta.Books)
            if (!delta.LocalCoverPaths.ContainsKey(book.Id) && !changedBooks.Contains(book.Id.ToString("N"))
                && baseline.LocalCoverPaths.TryGetValue(book.Id, out var path)) delta.LocalCoverPaths[book.Id] = path;
        delta.Tombstones = MergeTombstones(FilterReadingTombstones(tombstones, delta.ReadingDataReset),
            GetRecordedTombstones(delta.LocalDeletionTimes, delta));
        delta.TombstonesPrunedBefore = baseline.TombstonesPrunedBefore;
        return delta;
    }
    private async Task<S3SyncSnapshot> CaptureCurrentMergeBaselineAsync(SqliteConnection connection,
        SqliteTransaction transaction, S3SyncSnapshot local, CancellationToken token)
    {
        var current = _trackLocalMutations
            ? await CaptureJournalDatabaseSnapshotAsync(connection, transaction, local.DeviceId,
                local.Tombstones, local, DateTimeOffset.UtcNow, token)
            : await CaptureIncrementalDatabaseSnapshotAsync(connection, transaction, local.DeviceId,
                local.Tombstones, local, local.CreatedAt, DateTimeOffset.UtcNow, token,
                fullScanNonAnnotationTables: true);
        await StampCapturedLocalRevisionAsync(connection, transaction, current, token);
        return current;
    }

    private static string NormalizeJournalKey(string key) => string.Join('|', key.Split('|')
        .Select(part => Guid.TryParse(part, out var id) ? id.ToString("N") : part));
}
