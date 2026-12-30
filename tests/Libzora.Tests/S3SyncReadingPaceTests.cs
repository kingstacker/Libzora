using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudPresenceOptimizationTests
{
    [Fact]
    public async Task ReadingPace_JournalTracksWordAndSubsecondUpdatesAfterUpgrade()
    {
        var a = await CreateFixture(withBook: true);
        var book = Assert.Single(await a.Library.SearchAsync());
        var file = Assert.Single(book.Files);
        var source = Guid.NewGuid();
        await a.Reader.AddReadingTimeAsync(book.Id, file.Id, 30, 45, 4, 10);
        // Exercise the sync service's schema-first path on a pre-pace library.
        await a.Sql("""
            DROP TRIGGER S3SyncLocalMutation_S3SyncReadingTimeCounters_Update;
            ALTER TABLE S3SyncReadingTimeCounters DROP COLUMN TotalWords;
            ALTER TABLE S3SyncReadingTimeCounters DROP COLUMN SampleWords;
            ALTER TABLE S3SyncReadingTimeCounters DROP COLUMN SampleMilliseconds;
            ALTER TABLE S3SyncReadingTimeCounters DROP COLUMN KindleMilliseconds;
            """);
        await a.Sync();
        await using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={a.Paths.Database}"))
        {
            await db.OpenAsync();
            using var inspect = db.CreateCommand();
            inspect.CommandText = "SELECT sql FROM sqlite_master WHERE name='S3SyncLocalMutation_S3SyncReadingTimeCounters_Update';";
            var trigger = Assert.IsType<string>(await inspect.ExecuteScalarAsync());
            Assert.Contains("TotalWords", trigger);
            Assert.Contains("KindleMilliseconds", trigger);
        }
        await a.Reader.ImportKindleReadingTimeAsync(book.Id, file.Id, source, 30_100, 100);
        await a.Sync();
        var b = await PeerFixture(a);
        await b.Sync();
        await a.Reader.RecordReadingWordsAsync(book.Id, file.Id, 80, 20_000);
        await a.Sync(); await b.Sync();
        Assert.Equal(new ReadingPace(180, 50_100, 180), await b.Reader.GetReadingPaceAsync());
        await a.Reader.ImportKindleReadingTimeAsync(book.Id, file.Id, source, 30_500, 100);
        await a.Sync(); await b.Sync();
        Assert.Equal(30_500, await b.Reader.GetKindleReadingMillisecondsAsync(file.Id, source));
    }
}

public sealed partial class S3SyncIntegrationTests
{
    [Fact]
    public async Task ReadingPace_WeightsValidSamplesAndKeepsUntimedWords()
    {
        await using var device = await Device.CreateAsync(new MemoryBucket());
        var first = await device.AddBookAsync();
        var second = await device.AddBookAsync();
        var reader = device.Reader;
        Assert.Equal(new ReadingPace(0, 0, 0), await reader.GetReadingPaceAsync());
        await reader.RecordReadingWordsAsync(first.BookId, first.FileId, 100, 60_000);
        await reader.RecordReadingWordsAsync(second.BookId, second.FileId, 600, 120_000);
        await reader.RecordReadingWordsAsync(first.BookId, first.FileId, 50, 0);
        await reader.RecordReadingWordsAsync(first.BookId, first.FileId, 500, 1);
        await reader.RecordReadingWordsAsync(first.BookId, first.FileId, 1, 600_000);
        await reader.RecordReadingWordsAsync(first.BookId, first.FileId, -10, 60_000);
        Assert.Equal(new ReadingPace(1251, 180_000, 700), await reader.GetReadingPaceAsync());
        var dashboard = await reader.GetReadingDashboardAsync();
        Assert.Equal(1251, dashboard.TotalWords);
        Assert.Equal(700d / 3, dashboard.AverageWordsPerMinute, 8);
        Assert.Equal(0, dashboard.TotalSeconds);
    }

    [Fact]
    public async Task ReadingPace_KindleUsesHighWaterAndNeverCreatesSessionsOrMovesProgress()
    {
        await using var device = await Device.CreateAsync(new MemoryBucket());
        var (book, file, _) = await device.AddBookAsync();
        var reader = device.Reader;
        var source = Guid.NewGuid();
        await reader.AddReadingTimeAsync(book, file, 40, 65, 6, 10, 12);
        var original = (await reader.GetReadingStatsAsync(file))!;
        Assert.Equal(0, await reader.GetKindleReadingMillisecondsAsync(file, source));
        Assert.Equal(60_850, await reader.ImportKindleReadingTimeAsync(book, file, source, 60_850, 200));
        Assert.Equal(0, await reader.ImportKindleReadingTimeAsync(book, file, source, 60_850, 200));
        Assert.Equal(0, await reader.ImportKindleReadingTimeAsync(book, file, source, 10_500, 20));
        Assert.Equal(60_850, await reader.GetKindleReadingMillisecondsAsync(file, source));
        Assert.Equal(400, await reader.ImportKindleReadingTimeAsync(book, file, source, 61_250, 205));
        Assert.Equal(10_000, await reader.ImportKindleReadingTimeAsync(book, file, Guid.NewGuid(), 10_000, 0));
        var stats = (await reader.GetReadingStatsAsync(file))!;
        Assert.Equal(111, stats.CumulativeSeconds);
        Assert.Equal(12, stats.ListeningSeconds);
        Assert.Equal(original.UpdatedAt, stats.UpdatedAt);
        Assert.Equal(65, stats.ProgressPercent);
        Assert.Equal(6, stats.CompletedChapters);
        Assert.Equal(10, stats.TotalChapters);
        Assert.Equal(new ReadingPace(205, 61_250, 205), await reader.GetReadingPaceAsync());
        var dashboard = await reader.GetReadingDashboardAsync();
        Assert.Equal(40, dashboard.DailyReading.Sum(day => day.ActiveSeconds));
        Assert.Equal(12, dashboard.DailyReading.Sum(day => day.ListeningSeconds));
        Assert.Equal(1, await device.ScalarAsync("SELECT COUNT(*) FROM ReaderReadingSessions;"));
    }

    [Fact]
    public async Task ReadingPace_ConcurrentKindleImportsConvergeAndDeviceSamplesAreAdditive()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        var (book, file, _) = await a.AddBookAsync();
        var source = Guid.NewGuid();
        await a.SyncAsync();
        await b.SyncAsync();
        await a.Reader.AddReadingTimeAsync(book, file, 60, 75, 3, 4, 10);
        await a.Reader.RecordReadingWordsAsync(book, file, 200, 50_000);
        await b.Reader.RecordReadingWordsAsync(book, file, 100, 30_000);
        await a.Reader.ImportKindleReadingTimeAsync(book, file, source, 90_150, 300);
        await b.Reader.ImportKindleReadingTimeAsync(book, file, source, 120_300, 400);
        for (var i = 0; i < 2; i++) { await a.SyncAsync(); await b.SyncAsync(); }
        await b.Reader.RecordReadingWordsAsync(book, file, 50, 0);
        Assert.Equal(100, await b.Reader.ImportKindleReadingTimeAsync(book, file, source, 120_400, 400));
        await b.SyncAsync(); await a.SyncAsync(); await b.SyncAsync();
        foreach (var device in new[] { a, b })
        {
            Assert.Equal(120_400, await device.Reader.GetKindleReadingMillisecondsAsync(file, source));
            Assert.Equal(new ReadingPace(750, 200_400, 700), await device.Reader.GetReadingPaceAsync());
            var stats = (await device.Reader.GetReadingStatsAsync(file))!;
            Assert.Equal(180, stats.CumulativeSeconds);
            Assert.Equal(75, stats.ProgressPercent);
            Assert.Equal(10, stats.ListeningSeconds);
            Assert.Equal(60, (await device.Reader.GetReadingDashboardAsync()).DailyReading.Sum(day => day.ActiveSeconds));
        }
        var old = bucket.Snapshot(a.SnapshotKey);
        var legacy = Assert.Single(old.ReadingStats);
        legacy.PaceByDevice = null;
        legacy.ProgressStamp = null;
        bucket.Objects[a.SnapshotKey] = MemoryBucket.Encode(old);
        await b.SyncAsync();
        Assert.Equal(new ReadingPace(750, 200_400, 700), await b.Reader.GetReadingPaceAsync());
        await a.Reader.ResetReadingDataAsync();
        await a.SyncAsync(); await b.SyncAsync(); await a.SyncAsync();
        foreach (var device in new[] { a, b })
        {
            Assert.Equal(0, await device.Reader.GetKindleReadingMillisecondsAsync(file, source));
            Assert.Equal(new ReadingPace(0, 0, 0), await device.Reader.GetReadingPaceAsync());
        }
    }

    [Fact]
    public async Task ReadingPace_UpgradesExistingTimeCountersWithoutInventingSamples()
    {
        await using var device = await Device.CreateAsync(new MemoryBucket());
        var (book, file, _) = await device.AddBookAsync();
        await device.Reader.AddReadingTimeAsync(book, file, 60, 50, 5, 10, 10);
        await device.SqlAsync("""
            ALTER TABLE S3SyncReadingTimeCounters DROP COLUMN TotalWords;
            ALTER TABLE S3SyncReadingTimeCounters DROP COLUMN SampleWords;
            ALTER TABLE S3SyncReadingTimeCounters DROP COLUMN SampleMilliseconds;
            ALTER TABLE S3SyncReadingTimeCounters DROP COLUMN KindleMilliseconds;
            """);
        var upgraded = new ReaderDataService(device.Paths);
        await upgraded.InitializeAsync();
        Assert.Equal(new ReadingPace(0, 0, 0), await upgraded.GetReadingPaceAsync());
        await upgraded.RecordReadingWordsAsync(book, file, 250, 60_000);
        await upgraded.ImportKindleReadingTimeAsync(book, file, Guid.NewGuid(), 30_000, 20_000);
        Assert.Equal(new ReadingPace(20_250, 60_000, 250), await upgraded.GetReadingPaceAsync());
        var stats = (await upgraded.GetReadingStatsAsync(file))!;
        Assert.Equal(90, stats.CumulativeSeconds);
        Assert.Equal(10, stats.ListeningSeconds);
    }

    [Fact]
    public async Task ReadingPace_IndependentFileIdsDeduplicateKindleButRetainBothLocalComponents()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        var first = await AddMatchingReadingBookAsync(a, DateTimeOffset.UtcNow.AddMinutes(-2));
        var second = await AddMatchingReadingBookAsync(b, DateTimeOffset.UtcNow.AddMinutes(-1));
        var source = Guid.NewGuid();
        await a.Reader.ImportKindleReadingTimeAsync(first.BookId, first.FileId, source, 75_750, 250);
        await b.Reader.ImportKindleReadingTimeAsync(second.BookId, second.FileId, source, 75_750, 250);
        await a.Reader.RecordReadingWordsAsync(first.BookId, first.FileId, 50, 10_000);
        await b.Reader.RecordReadingWordsAsync(second.BookId, second.FileId, 100, 20_000);
        for (var i = 0; i < 2; i++) { await a.SyncAsync(); await b.SyncAsync(); }
        foreach (var device in new[] { a, b })
        {
            var file = Assert.Single(Assert.Single(await device.Library.SearchAsync()).Files);
            Assert.Equal(75_750, await device.Reader.GetKindleReadingMillisecondsAsync(file.Id, source));
            Assert.Equal(new ReadingPace(400, 105_750, 400), await device.Reader.GetReadingPaceAsync());
            Assert.Equal(75, (await device.Reader.GetReadingDashboardAsync()).TotalSeconds);
        }
    }

    [Fact]
    public async Task ReadingPace_ImportingOnStaleDeviceDoesNotRepublishOlderProgress()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        var (book, file, _) = await a.AddBookAsync();
        await a.Reader.AddReadingTimeAsync(book, file, 10, 20, 2, 10);
        await a.SyncAsync(); await b.SyncAsync();
        await a.Reader.AddReadingTimeAsync(book, file, 30, 70, 7, 10);
        await a.SyncAsync();
        // An unrelated observation on B has advanced its sync clock beyond the progress edit on A.
        await b.SqlAsync("UPDATE S3SyncClock SET PhysicalTicks=$ticks;", ("$ticks", DateTimeOffset.UtcNow.AddMinutes(1).UtcTicks));
        await b.Reader.ImportKindleReadingTimeAsync(book, file, Guid.NewGuid(), 60_000, 200);
        await b.SyncAsync(); await a.SyncAsync();
        foreach (var device in new[] { a, b })
        {
            var stats = (await device.Reader.GetReadingStatsAsync(file))!;
            Assert.Equal(70, stats.ProgressPercent);
            Assert.Equal(100, stats.CumulativeSeconds);
        }
    }

    [Fact]
    public async Task ReadingPace_ReimportUsesRetainedKindleCounterBeforeAndAfterConsolidation()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        var original = await AddMatchingReadingBookAsync(a, DateTimeOffset.UtcNow.AddMinutes(-2));
        var source = Guid.NewGuid();
        await a.Reader.ImportKindleReadingTimeAsync(original.BookId, original.FileId, source, 30_500, 100);
        await a.Reader.RecordReadingWordsAsync(original.BookId, original.FileId, 50, 10_000);
        await a.Library.DeleteAsync(original.BookId);
        await a.Library.PurgeTrashItemAsync(Assert.Single(await a.Library.GetTrashItemsAsync()).Id);
        var next = await AddMatchingReadingBookAsync(a, DateTimeOffset.UtcNow);
        Assert.Equal(30_500, await a.Reader.GetKindleReadingMillisecondsAsync(next.FileId, source));
        Assert.Equal(30_000, await a.Reader.ImportKindleReadingTimeAsync(next.BookId, next.FileId, source, 60_500, 200));
        await a.Reader.RecordReadingWordsAsync(next.BookId, next.FileId, 100, 20_000);
        Assert.Equal(60, (await a.Reader.GetReadingDashboardAsync()).TotalSeconds);
        await a.SyncAsync();
        await using var b = await Device.CreateAsync(bucket);
        await b.SyncAsync(); await a.SyncAsync();
        foreach (var device in new[] { a, b })
        {
            Assert.Equal(60_500, await device.Reader.GetKindleReadingMillisecondsAsync(next.FileId, source));
            Assert.Equal(new ReadingPace(350, 90_500, 350), await device.Reader.GetReadingPaceAsync());
            var dashboard = await device.Reader.GetReadingDashboardAsync();
            Assert.Equal(60, dashboard.TotalSeconds);
            Assert.Equal(0, dashboard.StreakDays);
            Assert.All(dashboard.DailyReading, day => Assert.Equal(0, day.ActiveSeconds));
        }
    }
}
