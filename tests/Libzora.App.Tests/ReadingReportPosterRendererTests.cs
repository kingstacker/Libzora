using Libzora.Core;
using SkiaSharp;
using Xunit;

namespace Libzora.AppTests;

public sealed class ReadingReportPosterRendererTests
{
    [Theory]
    [InlineData(ReadingReportTemplate.Brief, ReadingReportPeriod.Week, "zh-CN")]
    [InlineData(ReadingReportTemplate.Shelf, ReadingReportPeriod.Month, "zh-CN")]
    [InlineData(ReadingReportTemplate.Annual, ReadingReportPeriod.Year, "zh-CN")]
    [InlineData(ReadingReportTemplate.Brief, ReadingReportPeriod.Week, "en-US")]
    [InlineData(ReadingReportTemplate.Annual, ReadingReportPeriod.Year, "en-US")]
    public void RendersExact1440x1920PngForAllTemplatesAndLocales(
        ReadingReportTemplate template,
        ReadingReportPeriod period,
        string locale)
    {
        var previous = UiText.CurrentLanguage;
        try
        {
            UiText.SetLanguage(locale);
            var today = new DateOnly(2026, 12, 27);
            var days = Enumerable.Range(0, 60)
                .Select(i => new ReadingDashboardDay(today.AddDays(-i), (i % 4 == 0 ? 0 : 3600 + (i % 5) * 900))
                {
                    ListeningSeconds = i % 4 == 0 ? 0 : 1200
                })
                .ToArray();
            var books = new ReadingDashboardBook[]
            {
                new(Guid.NewGuid(), Guid.NewGuid(), 68, 10500, new DateTimeOffset(2026, 12, 26, 22, 0, 0, TimeSpan.Zero))
                {
                    Title = "额尔古纳河右岸",
                    Author = "迟子建",
                    IsInLibrary = true
                },
                new(Guid.NewGuid(), Guid.NewGuid(), 100, 9600, new DateTimeOffset(2026, 12, 24, 21, 0, 0, TimeSpan.Zero))
                {
                    Title = "个人的体验",
                    Author = "大江健三郎",
                    ListeningSeconds = 3600,
                    HasFinished = true,
                    IsInLibrary = true
                }
            };
            var dashboard = new ReadingDashboard(2, 1, 1_310_400, 84, 3, 12, books, days)
            {
                ListeningSeconds = 345_600,
                TotalWords = 3_180_000,
                StreakDays = 36,
                PeakReadingHour = 22,
                PeakListeningHour = 8,
                Books = books,
                MostReadBooks = books
            };
            var companion = new ReadingReportCompanion(
                "cat",
                "cat-tuxedo",
                "小猫",
                dashboard.TotalSeconds,
                ReadingReportBuilder.ResolveCompanionStageIndex(dashboard.TotalSeconds),
                "藏书博士");
            var snapshot = ReadingReportBuilder.Build(
                dashboard,
                new ReadingReportOptions(template, period),
                today,
                companion);

            var png = ReadingReportPosterRenderer.RenderPng(snapshot);
            Assert.NotEmpty(png);

            using var decoded = SKBitmap.Decode(png);
            Assert.NotNull(decoded);
            Assert.Equal(ReadingReportPosterRenderer.OutputWidth, decoded!.Width);
            Assert.Equal(ReadingReportPosterRenderer.OutputHeight, decoded.Height);
            // Verify the rendered E-Ink surface is neither blank black nor flat single-color
            var corner = decoded.GetPixel(10, 10);
            Assert.True(corner.Red > 220 && corner.Green > 220 && corner.Blue > 220);
            // All templates share the same paper frame and four registration ticks at 2x.
            foreach (var x in new[] { 68, decoded.Width - 68 })
            foreach (var y in new[] { 60, decoded.Height - 56 })
                Assert.True(decoded.GetPixel(x, y).Red < 140, $"Missing corner tick at {x}, {y}");
        }
        finally
        {
            UiText.SetLanguage(previous);
        }
    }
}
