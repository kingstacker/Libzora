using System.Globalization;
using System.Text;

namespace Libzora.Core;

public enum ReadingReportTemplate
{
    Brief = 0,
    Shelf = 1,
    Annual = 2
}

public enum ReadingReportPeriod
{
    Week = 0,
    Month = 1,
    Year = 2,
    All = 3
}

public sealed record ReadingReportOptions(
    ReadingReportTemplate Template = ReadingReportTemplate.Brief,
    ReadingReportPeriod Period = ReadingReportPeriod.Week,
    bool ShowBooks = true,
    bool ShowListening = true,
    bool ShowWords = true,
    bool ShowAnnotations = true);

public sealed record ReadingReportCompanion(
    string Role,
    string? Appearance,
    string DisplayName,
    long TotalReadingSeconds,
    int StageIndex,
    string StageTitle);

public sealed record ReadingReportDayPoint(
    DateOnly Date,
    long TotalSeconds,
    long ReadingSeconds,
    long ListeningSeconds);

public sealed record ReadingReportMonthPoint(
    int Year,
    int Month,
    long TotalSeconds,
    long ReadingSeconds,
    long ListeningSeconds);

public sealed record ReadingReportBookItem(
    Guid BookId,
    string Title,
    string Author,
    string? CoverPath,
    double ProgressPercent,
    long TotalSeconds,
    long ReadingSeconds,
    long ListeningSeconds,
    bool HasFinished);

public sealed record ReadingReportSnapshot(
    ReadingReportOptions Options,
    DateOnly Today,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    long TotalSeconds,
    long ReadingSeconds,
    long ListeningSeconds,
    long DailyAverageSeconds,
    int ActiveDays,
    int PeriodDayCount,
    int StreakDays,
    int LongestStreakDays,
    DateOnly? LongestStreakStart,
    DateOnly? LongestStreakEnd,
    long SingleDayMaxSeconds,
    int BooksCount,
    int BooksFinishedCount,
    long TotalWords,
    int AnnotationCount,
    int BookmarkCount,
    int? PeakReadingHour,
    int? PeakListeningHour,
    ReadingReportCompanion? Companion,
    IReadOnlyList<ReadingReportDayPoint> DailyPoints,
    IReadOnlyList<ReadingReportMonthPoint> MonthlyPoints,
    IReadOnlyList<ReadingReportDayPoint> HeatmapDays,
    IReadOnlyList<ReadingReportBookItem> Books);

/// <summary>
/// Builds period-scoped reading report data shared across desktop and mobile
/// report poster renderers. Pure domain logic with no UI or I/O dependencies.
/// </summary>
public static class ReadingReportBuilder
{
    private static readonly long[] CompanionStageMinimumSeconds =
    [
        0,       // 0: seed
        1,       // 1: sprout
        3_600,   // 2: seedling (1 hr)
        18_000,  // 3: sapling (5 hr)
        72_000,  // 4: leafy (20 hr)
        216_000, // 5: lush (60 hr)
        648_000  // 6: ancient (180 hr)
    ];

    public static int ResolveCompanionStageIndex(long totalSeconds)
    {
        var safe = Math.Max(0L, totalSeconds);
        var stage = 0;
        for (var i = 0; i < CompanionStageMinimumSeconds.Length; i++)
        {
            if (safe >= CompanionStageMinimumSeconds[i]) stage = i;
        }
        return stage;
    }

    public static ReadingReportPeriod FromDashboardPeriod(ReadingPeriod period) => period switch
    {
        ReadingPeriod.Week => ReadingReportPeriod.Week,
        ReadingPeriod.Month => ReadingReportPeriod.Month,
        ReadingPeriod.Year => ReadingReportPeriod.Year,
        _ => ReadingReportPeriod.Week
    };

    public static ReadingReportSnapshot Build(
        ReadingDashboard dashboard,
        ReadingReportOptions options,
        DateOnly today,
        ReadingReportCompanion? companion = null)
    {
        ArgumentNullException.ThrowIfNull(dashboard);
        ArgumentNullException.ThrowIfNull(options);

        var (start, end) = ResolvePeriodBounds(options.Period, today, dashboard.DailyReading);

        var dayMap = dashboard.DailyReading
            .GroupBy(day => day.Date)
            .ToDictionary(
                group => group.Key,
                group =>
                {
                    var active = Math.Max(0L, group.Sum(d => Math.Max(0L, d.ActiveSeconds)));
                    var listening = Math.Clamp(group.Sum(d => Math.Max(0L, d.ListeningSeconds)), 0L, active);
                    return (Active: active, Listening: listening);
                });

        var effectiveEnd = end > today ? today : end;
        var spanDays = Math.Max(1, end.DayNumber - start.DayNumber + 1);
        var elapsedDays = effectiveEnd >= start ? Math.Max(1, effectiveEnd.DayNumber - start.DayNumber + 1) : 1;

        // Build daily points for week/month chart (or last 7 days when period is Year/All for Brief)
        var (chartStart, chartEnd) = options.Period switch
        {
            ReadingReportPeriod.Week => (start, end),
            ReadingReportPeriod.Month => (start, end),
            _ => (today.AddDays(-6), today)
        };
        var dailyPoints = BuildDaySeries(chartStart, chartEnd, today, dayMap, options.ShowListening);

        // Build 12 monthly points for the target year
        var targetYear = options.Period == ReadingReportPeriod.All ? today.Year : start.Year;
        var monthlyPoints = BuildYearMonths(targetYear, today, dayMap, options.ShowListening);

        // Build 52-week (364-day) heatmap ending on the Sunday of target year's last week (or Dec 31)
        var heatmapStart = new DateOnly(targetYear, 1, 1);
        var heatmapEnd = new DateOnly(targetYear, 12, 31);
        var heatmapDays = BuildDaySeries(heatmapStart, heatmapEnd, today, dayMap, options.ShowListening);

        // Aggregate period-scoped time from daily counters
        var periodDays = BuildDaySeries(start, effectiveEnd >= start ? effectiveEnd : start, today, dayMap, options.ShowListening);
        long totalSeconds;
        long listeningSeconds;
        long readingSeconds;

        if (options.Period == ReadingReportPeriod.All)
        {
            var rawTotal = Math.Max(0L, dashboard.TotalSeconds);
            var rawListening = Math.Clamp(dashboard.ListeningSeconds, 0L, rawTotal);
            var rawReading = Math.Max(0L, rawTotal - rawListening);
            listeningSeconds = options.ShowListening ? rawListening : 0L;
            readingSeconds = rawReading;
            totalSeconds = readingSeconds + listeningSeconds;
        }
        else
        {
            totalSeconds = periodDays.Sum(d => d.TotalSeconds);
            listeningSeconds = periodDays.Sum(d => d.ListeningSeconds);
            readingSeconds = periodDays.Sum(d => d.ReadingSeconds);
        }

        var activeDays = periodDays.Count(d => d.TotalSeconds > 0);
        var dailyAverage = elapsedDays > 0 ? (long)Math.Round(totalSeconds / (double)elapsedDays) : 0L;
        var singleDayMax = periodDays.Count > 0 ? periodDays.Max(d => d.TotalSeconds) : 0L;

        // Longest consecutive streak within the selected period
        var (longestStreak, longestStart, longestEnd) = ComputeLongestStreak(periodDays);

        // Current streak (capped to period length for Week view so "7 / 7 天" is natural and honest)
        var globalStreak = Math.Max(dashboard.StreakDays, ReadingMedalCatalog.ComputeStreakDays(dashboard.DailyReading));
        var displayStreak = options.Period == ReadingReportPeriod.Week
            ? Math.Min(activeDays, Math.Min(spanDays, Math.Max(globalStreak, longestStreak)))
            : Math.Max(globalStreak, longestStreak);

        // Books scoped to period (for All, use all books; for Week/Month/Year, books touched in range,
        // falling back to most-read books when counters exist without book-level timestamps in range)
        var sourceBooks = SelectPeriodBooks(dashboard, options.Period, start, end);
        var mappedBooks = sourceBooks
            .Select(book =>
            {
                var rawTotal = Math.Max(0L, book.CumulativeSeconds);
                var rawListen = Math.Clamp(book.ListeningSeconds, 0L, rawTotal);
                var rawRead = Math.Max(0L, rawTotal - rawListen);
                var effListen = options.ShowListening ? rawListen : 0L;
                var effTotal = rawRead + effListen;
                return new ReadingReportBookItem(
                    book.BookId,
                    string.IsNullOrWhiteSpace(book.Title) ? UiText.Get("未知书名") : book.Title,
                    book.Author,
                    book.CoverPath,
                    book.HasFinished ? 100d : Math.Clamp(book.ProgressPercent, 0d, 100d),
                    effTotal,
                    rawRead,
                    effListen,
                    book.HasFinished || book.ProgressPercent >= 99.5);
            })
            .ToArray();

        var booksCount = options.Period == ReadingReportPeriod.All
            ? Math.Max(dashboard.BooksStarted, mappedBooks.Length)
            : mappedBooks.Length;
        var booksFinished = options.Period == ReadingReportPeriod.All
            ? dashboard.BooksFinished
            : mappedBooks.Count(b => b.HasFinished);

        // Scale estimated words proportionally if viewing a sub-period and dashboard has total words
        var totalWords = ComputePeriodWords(dashboard, options.Period, totalSeconds);

        return new ReadingReportSnapshot(
            Options: options,
            Today: today,
            PeriodStart: start,
            PeriodEnd: end,
            TotalSeconds: totalSeconds,
            ReadingSeconds: readingSeconds,
            ListeningSeconds: listeningSeconds,
            DailyAverageSeconds: dailyAverage,
            ActiveDays: activeDays,
            PeriodDayCount: spanDays,
            StreakDays: displayStreak,
            LongestStreakDays: longestStreak,
            LongestStreakStart: longestStart,
            LongestStreakEnd: longestEnd,
            SingleDayMaxSeconds: singleDayMax,
            BooksCount: booksCount,
            BooksFinishedCount: booksFinished,
            TotalWords: options.ShowWords ? totalWords : 0L,
            AnnotationCount: options.ShowAnnotations ? dashboard.AnnotationCount : 0,
            BookmarkCount: options.ShowAnnotations ? dashboard.BookmarkCount : 0,
            PeakReadingHour: dashboard.PeakReadingHour,
            PeakListeningHour: options.ShowListening ? dashboard.PeakListeningHour : null,
            Companion: companion,
            DailyPoints: dailyPoints,
            MonthlyPoints: monthlyPoints,
            HeatmapDays: heatmapDays,
            Books: options.ShowBooks ? mappedBooks : Array.Empty<ReadingReportBookItem>());
    }

    private static (DateOnly Start, DateOnly End) ResolvePeriodBounds(
        ReadingReportPeriod period,
        DateOnly today,
        IReadOnlyList<ReadingDashboardDay> days)
    {
        switch (period)
        {
            case ReadingReportPeriod.Week:
            {
                var range = ReadingPeriodRange.Create(ReadingPeriod.Week, today);
                return (range.StartDate, range.EndDate);
            }
            case ReadingReportPeriod.Month:
            {
                var range = ReadingPeriodRange.Create(ReadingPeriod.Month, today);
                return (range.StartDate, range.EndDate);
            }
            case ReadingReportPeriod.Year:
            {
                var range = ReadingPeriodRange.Create(ReadingPeriod.Year, today);
                return (range.StartDate, range.EndDate);
            }
            default:
            {
                var firstActive = days.Where(d => d.ActiveSeconds > 0).Select(d => d.Date).DefaultIfEmpty(today.AddDays(-364)).Min();
                return (firstActive <= today ? firstActive : today, today);
            }
        }
    }

    private static IReadOnlyList<ReadingReportDayPoint> BuildDaySeries(
        DateOnly start,
        DateOnly end,
        DateOnly today,
        Dictionary<DateOnly, (long Active, long Listening)> map,
        bool includeListening)
    {
        if (end < start) return Array.Empty<ReadingReportDayPoint>();
        var count = end.DayNumber - start.DayNumber + 1;
        var list = new List<ReadingReportDayPoint>(count);
        for (var i = 0; i < count; i++)
        {
            var date = start.AddDays(i);
            if (date > today)
            {
                list.Add(new ReadingReportDayPoint(date, 0, 0, 0));
                continue;
            }
            var entry = map.GetValueOrDefault(date);
            var read = Math.Max(0L, entry.Active - entry.Listening);
            var listen = includeListening ? entry.Listening : 0L;
            list.Add(new ReadingReportDayPoint(date, read + listen, read, listen));
        }
        return list;
    }

    private static IReadOnlyList<ReadingReportMonthPoint> BuildYearMonths(
        int year,
        DateOnly today,
        Dictionary<DateOnly, (long Active, long Listening)> map,
        bool includeListening)
    {
        var result = new ReadingReportMonthPoint[12];
        for (var month = 1; month <= 12; month++)
        {
            var start = new DateOnly(year, month, 1);
            var end = new DateOnly(year, month, DateTime.DaysInMonth(year, month));
            long read = 0;
            long listen = 0;
            for (var d = start; d <= end && d <= today; d = d.AddDays(1))
            {
                if (!map.TryGetValue(d, out var entry)) continue;
                read += Math.Max(0L, entry.Active - entry.Listening);
                if (includeListening) listen += entry.Listening;
            }
            result[month - 1] = new ReadingReportMonthPoint(year, month, read + listen, read, listen);
        }
        return result;
    }

    private static (int Length, DateOnly? Start, DateOnly? End) ComputeLongestStreak(
        IReadOnlyList<ReadingReportDayPoint> days)
    {
        var bestLen = 0;
        DateOnly? bestStart = null;
        DateOnly? bestEnd = null;
        var curLen = 0;
        DateOnly? curStart = null;
        DateOnly? prevDate = null;

        foreach (var day in days)
        {
            if (day.TotalSeconds > 0)
            {
                if (curLen == 0 || (prevDate is not null && day.Date.DayNumber != prevDate.Value.DayNumber + 1))
                {
                    curLen = 1;
                    curStart = day.Date;
                }
                else
                {
                    curLen++;
                }
                if (curLen >= bestLen)
                {
                    bestLen = curLen;
                    bestStart = curStart;
                    bestEnd = day.Date;
                }
            }
            else
            {
                curLen = 0;
                curStart = null;
            }
            prevDate = day.Date;
        }
        return (bestLen, bestStart, bestEnd);
    }

    private static IReadOnlyList<ReadingDashboardBook> SelectPeriodBooks(
        ReadingDashboard dashboard,
        ReadingReportPeriod period,
        DateOnly start,
        DateOnly end)
    {
        var all = dashboard.Books.Count > 0 ? dashboard.Books : dashboard.RecentBooks;
        if (all.Count == 0) return Array.Empty<ReadingDashboardBook>();

        if (period == ReadingReportPeriod.All)
        {
            return all
                .OrderByDescending(b => b.CumulativeSeconds)
                .ThenByDescending(b => b.UpdatedAt)
                .ToArray();
        }

        var inRange = all
            .Where(b =>
            {
                var updatedDate = DateOnly.FromDateTime(b.UpdatedAt.ToLocalTime().Date);
                return updatedDate >= start && updatedDate <= end;
            })
            .OrderByDescending(b => b.CumulativeSeconds)
            .ThenByDescending(b => b.UpdatedAt)
            .ToArray();

        if (inRange.Length > 0) return inRange;

        return all
            .OrderByDescending(b => b.UpdatedAt)
            .ThenByDescending(b => b.CumulativeSeconds)
            .Take(9)
            .ToArray();
    }

    private static long ComputePeriodWords(ReadingDashboard dashboard, ReadingReportPeriod period, long periodTotalSeconds)
    {
        var totalWords = Math.Max(0L, dashboard.TotalWords);
        if (totalWords == 0 || period == ReadingReportPeriod.All) return totalWords;
        var allSeconds = Math.Max(1L, dashboard.TotalSeconds);
        if (periodTotalSeconds <= 0) return 0L;
        var ratio = Math.Clamp(periodTotalSeconds / (double)allSeconds, 0d, 1d);
        return (long)Math.Round(totalWords * ratio);
    }
}

/// <summary>
/// Formats reading dashboard rows into UTF-8 CSV for secondary analytical export.
/// </summary>
public static class ReadingReportCsvBuilder
{
    public static string Build(ReadingDashboard dashboard)
    {
        ArgumentNullException.ThrowIfNull(dashboard);
        var header = UiText.Get("书名,进度,阅读秒数,听书秒数,最近阅读");
        var csv = new StringBuilder(header).Append("\r\n");
        var books = dashboard.Books.Count > 0 ? dashboard.Books : dashboard.RecentBooks;
        foreach (var item in books)
        {
            var title = string.IsNullOrWhiteSpace(item.Title) ? UiText.Get("未知书名") : item.Title;
            if (!item.IsInLibrary) title = UiText.Get("{0}（已移出书库）", title);
            // CSV quotes alone do not prevent spreadsheets from evaluating imported book titles.
            if (title.AsSpan().TrimStart() is ['=' or '+' or '-' or '@', ..])
                title = "'" + title;
            csv.Append('"')
                .Append(title.Replace("\"", "\"\"", StringComparison.Ordinal))
                .Append("\",")
                .Append(item.ProgressPercent.ToString("0.##", CultureInfo.InvariantCulture))
                .Append(',')
                .Append(item.CumulativeSeconds.ToString(CultureInfo.InvariantCulture))
                .Append(',')
                .Append(item.ListeningSeconds.ToString(CultureInfo.InvariantCulture))
                .Append(',')
                .AppendLine(item.UpdatedAt == default ? string.Empty : item.UpdatedAt.ToString("O", CultureInfo.InvariantCulture));
        }
        return csv.ToString();
    }
}
