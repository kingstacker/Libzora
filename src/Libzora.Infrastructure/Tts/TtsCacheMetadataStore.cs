using System.Globalization;
using Libzora.Core;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

/// <summary>
/// Persistent SQLite metadata store for client-side TTS audio cache entries,
/// playback checkpoints, and local cache/prefetch telemetry. Audio binaries
/// stay on disk separately from this database.
/// </summary>
internal sealed class TtsCacheMetadataStore
{
    private readonly string _cacheRoot;
    private readonly string _databasePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _schemaInitialized;
    private long _accessSequence;

    public TtsCacheMetadataStore(string cacheRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheRoot);
        _cacheRoot = Path.GetFullPath(cacheRoot);
        _databasePath = Path.Combine(_cacheRoot, "tts-cache.db");
    }

    public string DatabasePath => _databasePath;

    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = _databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Private,
        Pooling = false,
        DefaultTimeout = 5
    }.ToString();

    public Task UpsertEntryAsync(
        TtsCacheEntryMetadata entry,
        CancellationToken cancellationToken = default)
        => UpsertEntryAndRecordMetricsAsync(
            entry,
            skipIfAlreadyReady: entry.Status == TtsCacheEntryStatus.Generating,
            cancellationToken: cancellationToken);

    public async Task UpsertEntryAndRecordMetricsAsync(
        TtsCacheEntryMetadata entry,
        long totalRequestsDelta = 0,
        long cacheHitsDelta = 0,
        long generatedCharactersDelta = 0,
        long downloadFailuresDelta = 0,
        long prefetchSuccessesDelta = 0,
        bool skipIfAlreadyReady = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            var seq = entry.Status == TtsCacheEntryStatus.Ready
                ? Interlocked.Increment(ref _accessSequence)
                : 0;
            using var cmd = connection.CreateCommand();
            var conflictFilter = skipIfAlreadyReady ? " WHERE TtsAudioCacheEntries.Status != 1" : string.Empty;
            var sql = $"""
                INSERT INTO TtsAudioCacheEntries
                    (CacheKey, BookKey, ChapterKey, RelativePath, Provider, Model, Voice, Language,
                     AudioFormat, TextLength, FileSize, Status, CreatedAt, LastAccessedAt, LastAccessedSeq)
                VALUES
                    ($cacheKey, $bookKey, $chapterKey, $relativePath, $provider, $model, $voice, $language,
                     $audioFormat, $textLength, $fileSize, $status, $createdAt, $lastAccessedAt, $seq)
                ON CONFLICT(CacheKey, BookKey, ChapterKey) DO UPDATE SET
                    RelativePath = excluded.RelativePath,
                    Provider = excluded.Provider,
                    Model = excluded.Model,
                    Voice = excluded.Voice,
                    Language = excluded.Language,
                    AudioFormat = excluded.AudioFormat,
                    TextLength = excluded.TextLength,
                    FileSize = excluded.FileSize,
                    Status = excluded.Status,
                    LastAccessedAt = excluded.LastAccessedAt,
                    LastAccessedSeq = CASE
                        WHEN excluded.Status = 1 THEN excluded.LastAccessedSeq
                        ELSE TtsAudioCacheEntries.LastAccessedSeq
                    END{conflictFilter};
                """;
            if (HasAnyMetricDelta(totalRequestsDelta, cacheHitsDelta, generatedCharactersDelta, downloadFailuresDelta, prefetchSuccessesDelta, 0))
            {
                sql += "\n" + BuildMetricsUpdateSql();
                BindMetricParameters(cmd, totalRequestsDelta, cacheHitsDelta, generatedCharactersDelta, downloadFailuresDelta, prefetchSuccessesDelta, 0);
            }
            cmd.CommandText = sql;
            BindEntryParameters(cmd, entry, seq);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TtsCacheEntryMetadata?> TryGetEntryAsync(
        string cacheKey,
        string bookKey,
        string chapterKey,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_databasePath)) return null;
            await using var connection = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT CacheKey, BookKey, ChapterKey, RelativePath, Provider, Model, Voice, Language,
                       AudioFormat, TextLength, FileSize, Status, CreatedAt, LastAccessedAt
                FROM TtsAudioCacheEntries
                WHERE CacheKey = $cacheKey AND BookKey = $bookKey AND ChapterKey = $chapterKey
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$cacheKey", cacheKey);
            cmd.Parameters.AddWithValue("$bookKey", bookKey);
            cmd.Parameters.AddWithValue("$chapterKey", chapterKey);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                return null;
            return ReadEntry(reader);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task TouchAsync(
        string cacheKey,
        string bookKey,
        string chapterKey,
        CancellationToken cancellationToken = default)
        => TouchAsync(cacheKey, bookKey, chapterKey, recordMetricHit: false, cancellationToken);

    public async Task TouchAsync(
        string cacheKey,
        string bookKey,
        string chapterKey,
        bool recordMetricHit,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_databasePath) && !recordMetricHit) return;
            await using var connection = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            var seq = Interlocked.Increment(ref _accessSequence);
            var now = DateTimeOffset.UtcNow.ToString("O");
            using var cmd = connection.CreateCommand();
            var sql = """
                UPDATE TtsAudioCacheEntries
                SET LastAccessedAt = $now, LastAccessedSeq = $seq
                WHERE CacheKey = $cacheKey AND BookKey = $bookKey AND ChapterKey = $chapterKey;
                """;
            if (recordMetricHit)
            {
                sql += "\n" + BuildMetricsUpdateSql();
                BindMetricParameters(cmd, totalRequestsDelta: 1, cacheHitsDelta: 1, 0, 0, 0, 0, now);
            }
            else
            {
                cmd.Parameters.AddWithValue("$now", now);
            }
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$seq", seq);
            cmd.Parameters.AddWithValue("$cacheKey", cacheKey);
            cmd.Parameters.AddWithValue("$bookKey", bookKey);
            cmd.Parameters.AddWithValue("$chapterKey", chapterKey);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task TouchOrBackfillHitAsync(
        TtsCacheEntryMetadata fallbackEntry,
        bool recordMetricHit = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fallbackEntry);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            var seq = Interlocked.Increment(ref _accessSequence);
            var now = fallbackEntry.LastAccessedAtUtc.ToString("O");
            using var updateCmd = connection.CreateCommand();
            updateCmd.CommandText = """
                UPDATE TtsAudioCacheEntries
                SET LastAccessedAt = $now, LastAccessedSeq = $seq, FileSize = $fileSize, Status = 1
                WHERE CacheKey = $cacheKey AND BookKey = $bookKey AND ChapterKey = $chapterKey;
                """;
            updateCmd.Parameters.AddWithValue("$now", now);
            updateCmd.Parameters.AddWithValue("$seq", seq);
            updateCmd.Parameters.AddWithValue("$fileSize", fallbackEntry.FileSize);
            updateCmd.Parameters.AddWithValue("$cacheKey", fallbackEntry.CacheKey);
            updateCmd.Parameters.AddWithValue("$bookKey", fallbackEntry.BookKey);
            updateCmd.Parameters.AddWithValue("$chapterKey", fallbackEntry.ChapterKey);
            var updated = await updateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (updated == 0)
            {
                using var upsertCmd = connection.CreateCommand();
                upsertCmd.CommandText = """
                    INSERT INTO TtsAudioCacheEntries
                        (CacheKey, BookKey, ChapterKey, RelativePath, Provider, Model, Voice, Language,
                         AudioFormat, TextLength, FileSize, Status, CreatedAt, LastAccessedAt, LastAccessedSeq)
                    VALUES
                        ($cacheKey, $bookKey, $chapterKey, $relativePath, $provider, $model, $voice, $language,
                         $audioFormat, $textLength, $fileSize, $status, $createdAt, $lastAccessedAt, $seq)
                    ON CONFLICT(CacheKey, BookKey, ChapterKey) DO UPDATE SET
                        FileSize = excluded.FileSize,
                        Status = excluded.Status,
                        LastAccessedAt = excluded.LastAccessedAt,
                        LastAccessedSeq = excluded.LastAccessedSeq;
                    """;
                BindEntryParameters(upsertCmd, fallbackEntry, seq);
                await upsertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (recordMetricHit)
            {
                using var metricCmd = connection.CreateCommand();
                metricCmd.CommandText = BuildMetricsUpdateSql();
                BindMetricParameters(metricCmd, totalRequestsDelta: 1, cacheHitsDelta: 1, 0, 0, 0, 0, now);
                await metricCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<TtsCacheEntryMetadata>> GetLruEvictionCandidatesAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_databasePath)) return [];
            await using var connection = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT CacheKey, BookKey, ChapterKey, RelativePath, Provider, Model, Voice, Language,
                       AudioFormat, TextLength, FileSize, Status, CreatedAt, LastAccessedAt
                FROM TtsAudioCacheEntries
                WHERE Status = 1
                ORDER BY LastAccessedSeq ASC, LastAccessedAt ASC, RelativePath ASC;
                """;
            var items = new List<TtsCacheEntryMetadata>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                items.Add(ReadEntry(reader));
            return items;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task DeleteEntryByRelativePathAsync(string relativePath, CancellationToken cancellationToken = default)
        => DeleteEntriesByRelativePathAsync([relativePath], cancellationToken);

    internal async Task DeleteEntriesByRelativePathAsync(IEnumerable<string> relativePaths,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_databasePath)) return;
            await using var connection = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            // A chapter can contain thousands of segments. Avoid reopening the database
            // per segment and stay below SQLite's parameter limit on older systems.
            foreach (var batch in relativePaths.Chunk(256))
            {
                using var cmd = connection.CreateCommand();
                var parameters = Enumerable.Range(0, batch.Length).Select(i => "$path" + i).ToArray();
                cmd.CommandText = $"DELETE FROM TtsAudioCacheEntries WHERE RelativePath IN ({string.Join(",", parameters)});";
                for (var i = 0; i < batch.Length; i++) cmd.Parameters.AddWithValue(parameters[i], batch[i]);
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteEntryAsync(
        string cacheKey,
        string bookKey,
        string chapterKey,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_databasePath)) return;
            await using var connection = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM TtsAudioCacheEntries WHERE CacheKey = $cacheKey AND BookKey = $bookKey AND ChapterKey = $chapterKey;";
            cmd.Parameters.AddWithValue("$cacheKey", cacheKey);
            cmd.Parameters.AddWithValue("$bookKey", bookKey);
            cmd.Parameters.AddWithValue("$chapterKey", chapterKey);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteBookAsync(
        string bookKey,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_databasePath)) return;
            await using var connection = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM TtsAudioCacheEntries WHERE BookKey = $bookKey;";
            cmd.Parameters.AddWithValue("$bookKey", bookKey);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearEntriesAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_databasePath)) return;
            await using var connection = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM TtsAudioCacheEntries;";
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task IncrementMetricsAsync(
        long totalRequestsDelta = 0,
        long cacheHitsDelta = 0,
        long generatedCharactersDelta = 0,
        long downloadFailuresDelta = 0,
        long prefetchSuccessesDelta = 0,
        long cancelledBySeekDelta = 0,
        CancellationToken cancellationToken = default)
    {
        if (!HasAnyMetricDelta(totalRequestsDelta, cacheHitsDelta, generatedCharactersDelta, downloadFailuresDelta, prefetchSuccessesDelta, cancelledBySeekDelta))
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = BuildMetricsUpdateSql();
            BindMetricParameters(cmd, totalRequestsDelta, cacheHitsDelta, generatedCharactersDelta, downloadFailuresDelta, prefetchSuccessesDelta, cancelledBySeekDelta);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool HasAnyMetricDelta(
        long totalRequestsDelta,
        long cacheHitsDelta,
        long generatedCharactersDelta,
        long downloadFailuresDelta,
        long prefetchSuccessesDelta,
        long cancelledBySeekDelta)
        => totalRequestsDelta != 0 || cacheHitsDelta != 0 || generatedCharactersDelta != 0
           || downloadFailuresDelta != 0 || prefetchSuccessesDelta != 0 || cancelledBySeekDelta != 0;

    private static string BuildMetricsUpdateSql() => """
        INSERT OR IGNORE INTO TtsCacheMetrics (Id, UpdatedAt) VALUES (1, $now);
        UPDATE TtsCacheMetrics
        SET TotalRequests = TotalRequests + $req,
            CacheHits = CacheHits + $hits,
            GeneratedCharacters = GeneratedCharacters + $chars,
            DownloadFailures = DownloadFailures + $fail,
            PrefetchSuccesses = PrefetchSuccesses + $prefetch,
            CancelledBySeek = CancelledBySeek + $seek,
            UpdatedAt = $now
        WHERE Id = 1;
        """;

    private static void BindMetricParameters(
        SqliteCommand cmd,
        long totalRequestsDelta,
        long cacheHitsDelta,
        long generatedCharactersDelta,
        long downloadFailuresDelta,
        long prefetchSuccessesDelta,
        long cancelledBySeekDelta,
        string? now = null)
    {
        cmd.Parameters.AddWithValue("$req", totalRequestsDelta);
        cmd.Parameters.AddWithValue("$hits", cacheHitsDelta);
        cmd.Parameters.AddWithValue("$chars", generatedCharactersDelta);
        cmd.Parameters.AddWithValue("$fail", downloadFailuresDelta);
        cmd.Parameters.AddWithValue("$prefetch", prefetchSuccessesDelta);
        cmd.Parameters.AddWithValue("$seek", cancelledBySeekDelta);
        cmd.Parameters.AddWithValue("$now", now ?? DateTimeOffset.UtcNow.ToString("O"));
    }

    public async Task<TtsCacheMetricsSnapshot> GetMetricsAsync(
        int fileCount,
        long totalBytes,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_databasePath))
                return new TtsCacheMetricsSnapshot(0, 0, 0, totalBytes, fileCount, 0, 0, 0);

            await using var connection = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT TotalRequests, CacheHits, GeneratedCharacters, DownloadFailures, PrefetchSuccesses, CancelledBySeek
                FROM TtsCacheMetrics
                WHERE Id = 1;
                """;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                return new TtsCacheMetricsSnapshot(0, 0, 0, totalBytes, fileCount, 0, 0, 0);

            return new TtsCacheMetricsSnapshot(
                TotalRequests: reader.GetInt64(0),
                CacheHits: reader.GetInt64(1),
                TotalGeneratedCharacters: reader.GetInt64(2),
                CacheTotalBytes: totalBytes,
                CacheFileCount: fileCount,
                DownloadFailures: reader.GetInt64(3),
                PrefetchSuccesses: reader.GetInt64(4),
                CancelledBySeek: reader.GetInt64(5));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ResetMetricsAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_databasePath)) return;
            await using var connection = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                UPDATE TtsCacheMetrics
                SET TotalRequests = 0,
                    CacheHits = 0,
                    GeneratedCharacters = 0,
                    DownloadFailures = 0,
                    PrefetchSuccesses = 0,
                    CancelledBySeek = 0,
                    UpdatedAt = $now
                WHERE Id = 1;
                """;
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveCheckpointAsync(
        TtsPlaybackCheckpoint checkpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO TtsPlaybackCheckpoints (BookKey, ChapterKey, TextOffset, SegmentIndex, UpdatedAt)
                VALUES ($bookKey, $chapterKey, $textOffset, $segmentIndex, $updatedAt)
                ON CONFLICT(BookKey) DO UPDATE SET
                    ChapterKey = excluded.ChapterKey,
                    TextOffset = excluded.TextOffset,
                    SegmentIndex = excluded.SegmentIndex,
                    UpdatedAt = excluded.UpdatedAt;
                """;
            cmd.Parameters.AddWithValue("$bookKey", checkpoint.BookKey);
            cmd.Parameters.AddWithValue("$chapterKey", checkpoint.ChapterKey);
            cmd.Parameters.AddWithValue("$textOffset", checkpoint.TextOffset);
            cmd.Parameters.AddWithValue("$segmentIndex", checkpoint.SegmentIndex);
            cmd.Parameters.AddWithValue("$updatedAt", checkpoint.UpdatedAtUtc.ToString("O"));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TtsPlaybackCheckpoint?> GetCheckpointAsync(
        string? bookKey = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_databasePath)) return null;
            await using var connection = await OpenInitializedConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var cmd = connection.CreateCommand();
            if (string.IsNullOrWhiteSpace(bookKey))
            {
                cmd.CommandText = """
                    SELECT BookKey, ChapterKey, TextOffset, SegmentIndex, UpdatedAt
                    FROM TtsPlaybackCheckpoints
                    ORDER BY UpdatedAt DESC
                    LIMIT 1;
                    """;
            }
            else
            {
                cmd.CommandText = """
                    SELECT BookKey, ChapterKey, TextOffset, SegmentIndex, UpdatedAt
                    FROM TtsPlaybackCheckpoints
                    WHERE BookKey = $bookKey
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("$bookKey", bookKey);
            }

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                return null;
            return new TtsPlaybackCheckpoint(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetInt32(3),
                DateTimeOffset.TryParse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var ts)
                    ? ts
                    : DateTimeOffset.UtcNow);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SqliteConnection> OpenInitializedConnectionAsync(CancellationToken cancellationToken)
    {
        var existed = File.Exists(_databasePath);
        if (!existed) _schemaInitialized = false;
        Directory.CreateDirectory(_cacheRoot);

        var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        if (!_schemaInitialized)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA busy_timeout = 5000;

                CREATE TABLE IF NOT EXISTS TtsAudioCacheEntries (
                    CacheKey TEXT NOT NULL,
                    BookKey TEXT NOT NULL,
                    ChapterKey TEXT NOT NULL,
                    RelativePath TEXT NOT NULL,
                    Provider TEXT NOT NULL,
                    Model TEXT NOT NULL,
                    Voice TEXT NOT NULL,
                    Language TEXT NOT NULL,
                    AudioFormat TEXT NOT NULL,
                    TextLength INTEGER NOT NULL,
                    FileSize INTEGER NOT NULL,
                    Status INTEGER NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    LastAccessedAt TEXT NOT NULL,
                    LastAccessedSeq INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (CacheKey, BookKey, ChapterKey)
                );
                CREATE INDEX IF NOT EXISTS IX_TtsAudioCacheEntries_Lru
                    ON TtsAudioCacheEntries(Status, LastAccessedSeq ASC, LastAccessedAt ASC);
                CREATE INDEX IF NOT EXISTS IX_TtsAudioCacheEntries_Book
                    ON TtsAudioCacheEntries(BookKey);

                CREATE TABLE IF NOT EXISTS TtsCacheMetrics (
                    Id INTEGER PRIMARY KEY CHECK (Id = 1),
                    TotalRequests INTEGER NOT NULL DEFAULT 0,
                    CacheHits INTEGER NOT NULL DEFAULT 0,
                    GeneratedCharacters INTEGER NOT NULL DEFAULT 0,
                    DownloadFailures INTEGER NOT NULL DEFAULT 0,
                    PrefetchSuccesses INTEGER NOT NULL DEFAULT 0,
                    CancelledBySeek INTEGER NOT NULL DEFAULT 0,
                    UpdatedAt TEXT NOT NULL
                );
                INSERT OR IGNORE INTO TtsCacheMetrics (Id, UpdatedAt) VALUES (1, '');

                CREATE TABLE IF NOT EXISTS TtsPlaybackCheckpoints (
                    BookKey TEXT PRIMARY KEY,
                    ChapterKey TEXT NOT NULL,
                    TextOffset INTEGER NOT NULL,
                    SegmentIndex INTEGER NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );
                """;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            using var seqCmd = connection.CreateCommand();
            seqCmd.CommandText = "SELECT COALESCE(MAX(LastAccessedSeq), 0) FROM TtsAudioCacheEntries;";
            var maxSeq = Convert.ToInt64(await seqCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
            if (maxSeq > Interlocked.Read(ref _accessSequence))
                Interlocked.Exchange(ref _accessSequence, maxSeq);

            _schemaInitialized = true;
        }
        return connection;
    }

    private static void BindEntryParameters(SqliteCommand cmd, TtsCacheEntryMetadata entry, long seq)
    {
        cmd.Parameters.AddWithValue("$cacheKey", entry.CacheKey);
        cmd.Parameters.AddWithValue("$bookKey", entry.BookKey);
        cmd.Parameters.AddWithValue("$chapterKey", entry.ChapterKey);
        cmd.Parameters.AddWithValue("$relativePath", entry.RelativePath);
        cmd.Parameters.AddWithValue("$provider", entry.Provider);
        cmd.Parameters.AddWithValue("$model", entry.Model);
        cmd.Parameters.AddWithValue("$voice", entry.Voice);
        cmd.Parameters.AddWithValue("$language", entry.Language);
        cmd.Parameters.AddWithValue("$audioFormat", entry.AudioFormat);
        cmd.Parameters.AddWithValue("$textLength", entry.TextLength);
        cmd.Parameters.AddWithValue("$fileSize", entry.FileSize);
        cmd.Parameters.AddWithValue("$status", (int)entry.Status);
        cmd.Parameters.AddWithValue("$createdAt", entry.CreatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$lastAccessedAt", entry.LastAccessedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$seq", seq);
    }

    private static TtsCacheEntryMetadata ReadEntry(SqliteDataReader reader)
    {
        return new TtsCacheEntryMetadata(
            CacheKey: reader.GetString(0),
            BookKey: reader.GetString(1),
            ChapterKey: reader.GetString(2),
            RelativePath: reader.GetString(3),
            Provider: reader.GetString(4),
            Model: reader.GetString(5),
            Voice: reader.GetString(6),
            Language: reader.GetString(7),
            AudioFormat: reader.GetString(8),
            TextLength: reader.GetInt32(9),
            FileSize: reader.GetInt64(10),
            Status: Enum.IsDefined(typeof(TtsCacheEntryStatus), reader.GetInt32(11))
                ? (TtsCacheEntryStatus)reader.GetInt32(11)
                : TtsCacheEntryStatus.Ready,
            CreatedAtUtc: DateTimeOffset.TryParse(reader.GetString(12), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var created)
                ? created
                : DateTimeOffset.UtcNow,
            LastAccessedAtUtc: DateTimeOffset.TryParse(reader.GetString(13), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var accessed)
                ? accessed
                : DateTimeOffset.UtcNow);
    }
}
