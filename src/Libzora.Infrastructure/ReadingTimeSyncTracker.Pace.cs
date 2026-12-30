using System.Security.Cryptography;
using System.Text;
using Libzora.Core;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

internal static partial class ReadingTimeSyncTracker
{
    // One source has the same component on every importing desktop. The file
    // is already part of the primary key and can be remapped during sync.
    public static string KindleCounterId(Guid source)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"kindle-reading-v1:{source:N}"));
        return new Guid(hash.AsSpan(0, 16)).ToString("N");
    }

    // Use the same speed range as ReadingWordSampler. Idle intervals and
    // very fast traversal still contribute words and imported reading time.
    private static bool ValidSample(long words, long milliseconds) =>
        milliseconds > 0 && words * 60_000d / milliseconds is >= 30 and <= 1800;

    public static async Task AddWordsAsync(SqliteConnection connection, SqliteTransaction transaction,
        Guid file, long words, long milliseconds, CancellationToken token)
    {
        var device = await GetLocalCounterIdAsync(connection, transaction, file, token);
        var sample = ValidSample(words, milliseconds);
        using var add = Command(connection, transaction, """
            INSERT INTO S3SyncReadingTimeCounters (BookFileId,DeviceId,Seconds,TotalWords,SampleMilliseconds,SampleWords)
            VALUES ($file,$device,0,$words,$duration,$sample)
            ON CONFLICT(BookFileId,DeviceId) DO UPDATE SET
                TotalWords=TotalWords+excluded.TotalWords,
                SampleMilliseconds=SampleMilliseconds+excluded.SampleMilliseconds,
                SampleWords=SampleWords+excluded.SampleWords;
            """, ("$file", file.ToString()), ("$device", device), ("$words", words),
            ("$duration", sample ? milliseconds : 0), ("$sample", sample ? words : 0));
        await add.ExecuteNonQueryAsync(token);
    }

    public static async Task ImportKindleAsync(SqliteConnection connection, SqliteTransaction transaction,
        Guid file, Guid source, long words, long milliseconds, CancellationToken token)
    {
        // Import a cumulative pair. Rounding each delta separately would lose
        // seconds. Older clients still merge the whole seconds by device ID.
        var device = KindleCounterId(source);
        var sample = ValidSample(words, milliseconds);
        var counter = new S3SyncPaceCounter(words, sample ? milliseconds : 0, sample ? words : 0, milliseconds);
        await SetMaximumAsync(connection, transaction, file, device, milliseconds / 1000, token);
        await SetPaceMaximumAsync(connection, transaction, file, device, counter, token);
        await RecordCurrentTotalAsync(connection, transaction, file, token);
    }

    public static Dictionary<string, S3SyncPaceCounter>? MergePaceCounters(IEnumerable<S3SyncReadingStats> rows)
    {
        Dictionary<string, S3SyncPaceCounter>? result = null;
        foreach (var row in rows)
        {
            if (row.PaceByDevice is null) continue;
            foreach (var (raw, value) in row.PaceByDevice)
            {
                var device = NormalizeDeviceId(raw);
                if (device is null || value.TotalWords < 0 || value.SampleWords < 0 || value.SampleWords > value.TotalWords
                    || value.SampleMilliseconds < 0 || value.KindleMilliseconds < 0
                    || value.KindleMilliseconds > 0 && value.SampleMilliseconds > value.KindleMilliseconds
                    || value.KindleMilliseconds / 1000 > (row.SecondsByDevice?.GetValueOrDefault(raw) ?? 0))
                    throw new InvalidDataException(UiText.Get("S3 阅读时长计数无效。"));
                result ??= new(StringComparer.Ordinal);
                var previous = result.GetValueOrDefault(device);
                var valid = ValidSample(value.SampleWords, value.SampleMilliseconds);
                result[device] = new S3SyncPaceCounter(
                    Math.Max(previous.TotalWords, value.TotalWords),
                    valid ? Math.Max(previous.SampleMilliseconds, value.SampleMilliseconds) : previous.SampleMilliseconds,
                    valid ? Math.Max(previous.SampleWords, value.SampleWords) : previous.SampleWords,
                    Math.Max(previous.KindleMilliseconds, value.KindleMilliseconds));
            }
        }
        return result;
    }

    public static async Task MergePaceAsync(SqliteConnection connection, SqliteTransaction transaction, Guid file,
        Dictionary<string, S3SyncPaceCounter>? counters, CancellationToken token)
    {
        if (counters is null) return;
        foreach (var (device, counter) in counters)
            await SetPaceMaximumAsync(connection, transaction, file, device, counter, token);
    }

    private static async Task SetPaceMaximumAsync(SqliteConnection connection, SqliteTransaction transaction,
        Guid file, string device, S3SyncPaceCounter counter, CancellationToken token)
    {
        using var command = Command(connection, transaction, """
            INSERT INTO S3SyncReadingTimeCounters
                (BookFileId,DeviceId,Seconds,TotalWords,SampleMilliseconds,SampleWords,KindleMilliseconds)
            VALUES ($file,$device,0,$words,$duration,$sample,$kindle)
            ON CONFLICT(BookFileId,DeviceId) DO UPDATE SET
                TotalWords=MAX(TotalWords,excluded.TotalWords),
                SampleMilliseconds=MAX(SampleMilliseconds,excluded.SampleMilliseconds),
                SampleWords=MAX(SampleWords,excluded.SampleWords),
                KindleMilliseconds=MAX(KindleMilliseconds,excluded.KindleMilliseconds);
            """, ("$file", file.ToString()), ("$device", device), ("$words", counter.TotalWords),
            ("$duration", counter.SampleMilliseconds), ("$sample", counter.SampleWords), ("$kindle", counter.KindleMilliseconds));
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<Dictionary<Guid, Dictionary<string, S3SyncPaceCounter>>> ReadPaceCountersAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid? file, CancellationToken token)
    {
        var counters = new Dictionary<Guid, Dictionary<string, S3SyncPaceCounter>>();
        using var command = Command(connection, transaction, """
            SELECT BookFileId, DeviceId, TotalWords, SampleMilliseconds, SampleWords, KindleMilliseconds
            FROM S3SyncReadingTimeCounters WHERE (TotalWords>0 OR KindleMilliseconds>0)
            """ + (file.HasValue ? " AND BookFileId=$file" : "") + " ORDER BY BookFileId,DeviceId;");
        if (file.HasValue) command.Parameters.AddWithValue("$file", file.Value.ToString());
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var id = Guid.Parse(reader.GetString(0));
            if (!counters.TryGetValue(id, out var values)) counters[id] = values = new(StringComparer.Ordinal);
            values[reader.GetString(1)] = new S3SyncPaceCounter(reader.GetInt64(2), reader.GetInt64(3),
                reader.GetInt64(4), reader.GetInt64(5));
        }
        return counters;
    }
}
