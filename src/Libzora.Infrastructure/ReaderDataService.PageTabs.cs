using System.Text.Json;
using Libzora.Core;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

public sealed partial class ReaderDataService
{
    // Like annotations, tabs can temporarily outlive a file while it is in the trash.
    // Keep them separate from annotations, statistics, annotation exports and Kindle writes.
    internal static async Task EnsurePageTabSchemaAsync(SqliteConnection connection, CancellationToken token)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS ReaderPageTabs (
                Id TEXT PRIMARY KEY, BookId TEXT NOT NULL, BookFileId TEXT NOT NULL,
                ChapterPath TEXT NOT NULL, StartOffset INTEGER NOT NULL, EndOffset INTEGER NOT NULL,
                Quote TEXT NOT NULL, Prefix TEXT NOT NULL, Suffix TEXT NOT NULL,
                Color TEXT NOT NULL, Title TEXT NOT NULL, CreatedAt TEXT NOT NULL, UpdatedAt TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_ReaderPageTabs_File ON ReaderPageTabs(BookFileId, ChapterPath, StartOffset);
            CREATE TABLE IF NOT EXISTS ReaderPageTabImports (BookFileId TEXT PRIMARY KEY);
            """;
        await command.ExecuteNonQueryAsync(token);
    }

    private const string InsertPageTabSql = """
        INSERT INTO ReaderPageTabs (Id,BookId,BookFileId,ChapterPath,StartOffset,EndOffset,
            Quote,Prefix,Suffix,Color,Title,CreatedAt,UpdatedAt)
        VALUES ($id,$book,$file,$chapter,$start,$end,$quote,$prefix,$suffix,$color,$title,$created,$updated)
        """;
    internal const string SavePageTabSql = InsertPageTabSql + " " + """
        ON CONFLICT(Id) DO UPDATE SET BookId=excluded.BookId, BookFileId=excluded.BookFileId,
            ChapterPath=excluded.ChapterPath, StartOffset=excluded.StartOffset, EndOffset=excluded.EndOffset,
            Quote=excluded.Quote, Prefix=excluded.Prefix, Suffix=excluded.Suffix, Color=excluded.Color,
            Title=excluded.Title, CreatedAt=excluded.CreatedAt, UpdatedAt=excluded.UpdatedAt;
        """;

    internal static bool IsValidPageTab(LocalPageTab tab) => tab is not null && tab.Id != Guid.Empty
        && !string.IsNullOrWhiteSpace(tab.ChapterPath) && !Path.IsPathRooted(tab.ChapterPath)
        && !tab.ChapterPath.Contains('\\') && !tab.ChapterPath.Contains(':')
        && !tab.ChapterPath.Split('/').Any(part => part is "" or "." or "..")
        && tab.StartOffset >= 0 && tab.EndOffset > tab.StartOffset && !string.IsNullOrWhiteSpace(tab.Quote)
        && tab.Color is not null && LocalPageTab.HasValidLabelContent(tab.Title, tab.Color);

    internal static void BindPageTab(SqliteCommand command, LocalPageTab tab, Guid book, Guid file,
        DateTimeOffset created, DateTimeOffset updated)
    {
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", tab.Id.ToString());
        command.Parameters.AddWithValue("$book", book.ToString());
        command.Parameters.AddWithValue("$file", file.ToString());
        command.Parameters.AddWithValue("$chapter", tab.ChapterPath);
        command.Parameters.AddWithValue("$start", tab.StartOffset);
        command.Parameters.AddWithValue("$end", tab.EndOffset);
        command.Parameters.AddWithValue("$quote", tab.Quote);
        command.Parameters.AddWithValue("$prefix", tab.Prefix ?? "");
        command.Parameters.AddWithValue("$suffix", tab.Suffix ?? "");
        command.Parameters.AddWithValue("$color", tab.Color);
        command.Parameters.AddWithValue("$title", tab.Title);
        command.Parameters.AddWithValue("$created", created.ToString("O"));
        command.Parameters.AddWithValue("$updated", updated.ToString("O"));
    }

    // Import under the caller's regional process lease. Never scan the installation root
    // or infer identity from a title. Unavailable files are retried after library restore.
    internal static async Task InitializePageTabsAsync(AppPaths paths, SqliteConnection db, CancellationToken token,
        bool archiveSource = true)
    {
        await EnsurePageTabSchemaAsync(db, token);
        var dir = new DirectoryInfo(Path.Combine(paths.Root, "page-tabs"));
        if (!dir.Exists || dir.LinkTarget is not null || !await TableExistsAsync(db, "BookFiles", token)) return;
        foreach (var file in dir.EnumerateFiles("*.json"))
        {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out var id)) continue;
            try
            {
                await ImportPageTabsAsync(paths, db, id, token, archiveSource);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // One broken sidecar must not prevent other books from opening. Leave it
                // untouched; the reader reports a failure if this specific book is opened.
            }
        }
    }

    private static async Task<bool> ImportPageTabsAsync(AppPaths paths, SqliteConnection db, Guid file, CancellationToken token, bool archiveSource = true)
    {
        var dir = new DirectoryInfo(Path.Combine(paths.Root, "page-tabs"));
        var source = new FileInfo(Path.Combine(dir.FullName, $"{file:N}.json"));
        if (!source.Exists || dir.LinkTarget is not null || source.LinkTarget is not null) return false;
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM ReaderPageTabImports WHERE BookFileId=$file;";
        cmd.Parameters.AddWithValue("$file", file.ToString());
        if (await cmd.ExecuteScalarAsync(token) is not null) return false;
        await using var input = source.OpenRead();
        var tabs = await JsonSerializer.DeserializeAsync(input, PageTabJsonContext.Default.ListLocalPageTab, token)
            ?? throw new JsonException();
        var ids = new HashSet<Guid>();
        if (tabs.Any(t => !IsValidPageTab(t) || !ids.Add(t.Id))) throw new JsonException();
        if (!await TableExistsAsync(db, "BookFiles", token)) return false;
        var hasTrash = await TableExistsAsync(db, "LibraryTrash", token);
        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT BookId FROM BookFiles WHERE Id=$file;";
        var owner = await cmd.ExecuteScalarAsync(token) as string;
        if (owner is null && hasTrash)
        {
            // A recoverable format can be in a separate trash entry or nested in a book.
            cmd.CommandText = """
                SELECT BookId FROM LibraryTrash WHERE BookFileId=$file
                UNION ALL
                SELECT t.BookId FROM LibraryTrash t,
                    json_each(CASE WHEN json_valid(t.BookJson) THEN t.BookJson ELSE '{}' END, '$.Files') f
                WHERE f.type='object' AND json_extract(f.value, '$.Id')=$file LIMIT 1;
                """;
            owner = await cmd.ExecuteScalarAsync(token) as string;
        }
        if (!Guid.TryParse(owner, out var book) || book == Guid.Empty) return false;
        cmd.CommandText = "INSERT OR IGNORE INTO ReaderPageTabImports(BookFileId) VALUES ($file);";
        var first = await cmd.ExecuteNonQueryAsync(token) == 1;
        var changed = false;
        if (first)
        {
            var time = new DateTimeOffset(source.LastWriteTimeUtc);
            cmd.CommandText = InsertPageTabSql + " ON CONFLICT(Id) DO NOTHING;";
            foreach (var tab in tabs)
            {
                BindPageTab(cmd, tab, book, file, time, time);
                changed |= await cmd.ExecuteNonQueryAsync(token) != 0;
            }
        }
        tx.Commit();
        if (!archiveSource) return changed;
        input.Close();
        // Keep the original for recovery, but never replay a deleted tab on restart.
        try { source.MoveTo(source.FullName + ".migrated"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return changed;
    }

    // Restoring a backup replaces the library. Do not merge pre-restore local sidecars
    // into it on the next launch, even when the backup predates page-tab support.
    internal static async Task PreparePageTabsForRestoreAsync(AppPaths paths, SqliteConnection db, CancellationToken token)
    {
        await EnsurePageTabSchemaAsync(db, token);
        var dir = new DirectoryInfo(Path.Combine(paths.Root, "page-tabs"));
        if (!dir.Exists || dir.LinkTarget is not null) return;
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO ReaderPageTabImports(BookFileId) VALUES ($file);";
        var id = cmd.Parameters.Add("$file", SqliteType.Text);
        foreach (var file in dir.EnumerateFiles("*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out var key)) continue;
            id.Value = key.ToString();
            await cmd.ExecuteNonQueryAsync(token);
        }
        tx.Commit();
    }

    public async Task<List<LocalPageTab>> UpdatePageTabsAsync(Guid bookId, Guid fileId,
        Action<List<LocalPageTab>>? change = null, CancellationToken token = default)
    {
        if (bookId == Guid.Empty || fileId == Guid.Empty) throw new InvalidOperationException();
        using var lease = await AppDataProcessLock.AcquireAsync(_paths, token);
        await _databaseGate.WaitAsync(token);
        try
        {
            await using var db = await OpenConnectionAsync(token);
            await EnsurePageTabSchemaAsync(db, token);
            var changed = await ImportPageTabsAsync(_paths, db, fileId, token);
            using var tx = db.BeginTransaction(deferred: change is null);
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT Id,Title,Color,ChapterPath,StartOffset,EndOffset,Quote,Prefix,Suffix,CreatedAt
                FROM ReaderPageTabs WHERE BookFileId=$file ORDER BY CreatedAt,rowid;
                """;
            cmd.Parameters.AddWithValue("$file", fileId.ToString());
            var tabs = new List<LocalPageTab>();
            var created = new Dictionary<Guid, DateTimeOffset>();
            await using (var reader = await cmd.ExecuteReaderAsync(token))
            {
                while (await reader.ReadAsync(token))
                {
                    var id = Guid.Parse(reader.GetString(0));
                    tabs.Add(new(id, reader.GetString(1), reader.GetString(2), reader.GetString(3),
                        reader.GetInt32(4), reader.GetInt32(5), reader.GetString(6), reader.GetString(7), reader.GetString(8)));
                    created[id] = DateTimeOffset.Parse(reader.GetString(9));
                }
            }
            if (change is not null)
            {
                var old = tabs.ToDictionary(t => t.Id);
                change(tabs);
                var now = DateTimeOffset.UtcNow;
                var ids = new HashSet<Guid>();
                foreach (var tab in tabs)
                {
                    if (!IsValidPageTab(tab) || !ids.Add(tab.Id)) throw new InvalidOperationException();
                    if (old.GetValueOrDefault(tab.Id) == tab) continue;
                    cmd.CommandText = old.ContainsKey(tab.Id) ? SavePageTabSql : InsertPageTabSql;
                    BindPageTab(cmd, tab, bookId, fileId, created.GetValueOrDefault(tab.Id, now), now);
                    changed |= await cmd.ExecuteNonQueryAsync(token) > 0;
                }
                foreach (var id in old.Keys.Except(ids))
                {
                    cmd.CommandText = "DELETE FROM ReaderPageTabs WHERE Id=$id AND BookFileId=$file;";
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("$id", id.ToString());
                    cmd.Parameters.AddWithValue("$file", fileId.ToString());
                    changed |= await cmd.ExecuteNonQueryAsync(token) > 0;
                }
            }
            tx.Commit();
            if (changed) NotifyDataChanged(LocalDataChangeKind.Annotation);
            return tabs;
        }
        finally { _databaseGate.Release(); }
    }
}
