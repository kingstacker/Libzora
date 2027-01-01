using Libzora.Core;
using Xunit;

namespace Libzora.Tests;

public sealed class ReadingReportTests
{
    [Fact]
    public void CompanionStageThresholdsMatchWidgetProgression()
    {
        Assert.Equal(0, ReadingReportBuilder.ResolveCompanionStageIndex(0));
        Assert.Equal(1, ReadingReportBuilder.ResolveCompanionStageIndex(1));
        Assert.Equal(1, ReadingReportBuilder.ResolveCompanionStageIndex(3_599));
        Assert.Equal(2, ReadingReportBuilder.ResolveCompanionStageIndex(3_600));
        Assert.Equal(3, ReadingReportBuilder.ResolveCompanionStageIndex(18_000));
        Assert.Equal(4, ReadingReportBuilder.ResolveCompanionStageIndex(72_000));
        Assert.Equal(5, ReadingReportBuilder.ResolveCompanionStageIndex(216_000));
        Assert.Equal(6, ReadingReportBuilder.ResolveCompanionStageIndex(648_000));
        Assert.Equal(6, ReadingReportBuilder.ResolveCompanionStageIndex(1_310_400));
    }

    [Fact]
    public void BuildWeekReportComputesExactReadingAndListeningSplits()
    {
        var today = new DateOnly(2026, 12, 27); // Sunday
        var days = new ReadingDashboardDay[]
        {
            new(new DateOnly(2026, 12, 21), 50 * 60) { ListeningSeconds = 18 * 60 },
            new(new DateOnly(2026, 12, 22), 69 * 60) { ListeningSeconds = 22 * 60 },
            new(new DateOnly(2026, 12, 23), 91 * 60) { ListeningSeconds = 15 * 60 },
            new(new DateOnly(2026, 12, 24), 69 * 60) { ListeningSeconds = 28 * 60 },
            new(new DateOnly(2026, 12, 25), 82 * 60) { ListeningSeconds = 20 * 60 },
            new(new DateOnly(2026, 12, 26), 114 * 60) { ListeningSeconds = 25 * 60 },
            new(new DateOnly(2026, 12, 27), 73 * 60) { ListeningSeconds = 18 * 60 }
        };
        var books = new ReadingDashboardBook[]
        {
            new(Guid.NewGuid(), Guid.NewGuid(), 68, 175 * 60, new DateTimeOffset(2026, 12, 26, 22, 0, 0, TimeSpan.Zero))
            {
                Title = "额尔古纳河右岸",
                Author = "迟子建",
                IsInLibrary = true
            },
            new(Guid.NewGuid(), Guid.NewGuid(), 100, 170 * 60, new DateTimeOffset(2026, 12, 25, 21, 0, 0, TimeSpan.Zero))
            {
                Title = "个人的体验",
                Author = "大江健三郎",
                ListeningSeconds = 81 * 60,
                HasFinished = true,
                IsInLibrary = true
            }
        };
        var dashboard = new ReadingDashboard(2, 1, 548 * 60, 84, 3, 12, books, days)
        {
            ListeningSeconds = 146 * 60,
            TotalWords = 120_000,
            StreakDays = 7,
            Books = books,
            MostReadBooks = books
        };

        var snapshot = ReadingReportBuilder.Build(
            dashboard,
            new ReadingReportOptions(ReadingReportTemplate.Brief, ReadingReportPeriod.Week),
            today);

        Assert.Equal(new DateOnly(2026, 12, 21), snapshot.PeriodStart);
        Assert.Equal(new DateOnly(2026, 12, 27), snapshot.PeriodEnd);
        Assert.Equal(548 * 60, snapshot.TotalSeconds);
        Assert.Equal(402 * 60, snapshot.ReadingSeconds);
        Assert.Equal(146 * 60, snapshot.ListeningSeconds);
        Assert.Equal(7, snapshot.ActiveDays);
        Assert.Equal(7, snapshot.LongestStreakDays);
        Assert.Equal(114 * 60, snapshot.SingleDayMaxSeconds);
        Assert.Equal(2, snapshot.Books.Count);
        Assert.Equal("迟子建", snapshot.Books[0].Author);
    }

    [Fact]
    public void PrivacyOptionsExcludeBooksListeningWordsAndAnnotations()
    {
        var today = new DateOnly(2026, 12, 27);
        var days = new ReadingDashboardDay[]
        {
            new(today, 3600) { ListeningSeconds = 1200 }
        };
        var books = new ReadingDashboardBook[]
        {
            new(Guid.NewGuid(), Guid.NewGuid(), 50, 3600, new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.Zero))
            {
                Title = "Hidden Book",
                ListeningSeconds = 1200,
                IsInLibrary = true
            }
        };
        var dashboard = new ReadingDashboard(1, 0, 3600, 50, 4, 9, books, days)
        {
            ListeningSeconds = 1200,
            TotalWords = 50_000,
            PeakReadingHour = 22,
            PeakListeningHour = 8,
            Books = books
        };

        var snapshot = ReadingReportBuilder.Build(
            dashboard,
            new ReadingReportOptions(
                ReadingReportTemplate.Annual,
                ReadingReportPeriod.Year,
                ShowBooks: false,
                ShowListening: false,
                ShowWords: false,
                ShowAnnotations: false),
            today);

        Assert.Empty(snapshot.Books);
        Assert.Equal(0, snapshot.ListeningSeconds);
        Assert.Equal(2400, snapshot.TotalSeconds);
        Assert.Equal(0, snapshot.TotalWords);
        Assert.Equal(0, snapshot.AnnotationCount);
        Assert.Null(snapshot.PeakListeningHour);
        Assert.Equal(22, snapshot.PeakReadingHour);
    }

    [Theory]
    [InlineData("=1+1")]
    [InlineData(" +1")]
    [InlineData("-1")]
    [InlineData("\t@title")]
    public void CsvTreatsFormulaLikeBookTitlesAsText(string title)
    {
        var book = new ReadingDashboardBook(Guid.NewGuid(), Guid.NewGuid(), 0, 0, default)
        {
            Title = title, IsInLibrary = true
        };
        var dashboard = new ReadingDashboard(1, 0, 0, 0, 0, 0, [book], []);
        Assert.Contains($"\"'{title}\",", ReadingReportCsvBuilder.Build(dashboard));
    }

    [Fact]
    public void CsvBuilderEscapesQuotesAndIncludesListeningColumn()
    {
        var books = new ReadingDashboardBook[]
        {
            new(Guid.NewGuid(), Guid.NewGuid(), 42.5, 5400, new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero))
            {
                Title = "Book \"One\"",
                ListeningSeconds = 1800,
                IsInLibrary = true
            }
        };
        var dashboard = new ReadingDashboard(1, 0, 5400, 42.5, 0, 0, books, [])
        {
            ListeningSeconds = 1800,
            Books = books
        };

        var csv = ReadingReportCsvBuilder.Build(dashboard);
        Assert.Contains("\"Book \"\"One\"\"\",42.5,5400,1800,", csv);
    }
}
