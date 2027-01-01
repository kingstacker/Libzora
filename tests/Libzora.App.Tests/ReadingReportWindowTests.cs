using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Libzora.Core;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Theory]
    [InlineData(AppTheme.Classic, "zh-CN", 880, 720)]
    [InlineData(AppTheme.Beige, "en-US", 760, 620)]
    [InlineData(AppTheme.Green, "zh-Hant", 880, 720)]
    public Task ReadingReportWindowFollowsThemeAndOnlyExportsTheCurrentPreview(
        AppTheme theme, string language, int width, int height) => Run(async () =>
    {
        var app = (Libzora.App)Application.Current!;
        app.ApplyLanguage(language);
        app.ApplyTheme(theme);
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var coverRoot = Environment.GetEnvironmentVariable("LIBZORA_SETTINGS_ARTIFACTS");
        var books = new[] { ("Hand and Ring", "Anna Katharine Green"), ("The Gold Bag", "Carolyn Wells"),
            ("The Vultures", "Henry Seton Merriman") }.Select((book, i) =>
                new ReadingDashboardBook(Guid.NewGuid(), Guid.NewGuid(), 68 - i * 22, 2800 - i * 600, now)
                {
                    Title = book.Item1, Author = book.Item2, IsInLibrary = true,
                    CoverPath = string.IsNullOrEmpty(coverRoot) ? null : $"{i}.jpg"
                }).ToArray();
        var days = Enumerable.Range(0, 7).Select(i => new ReadingDashboardDay(today.AddDays(-i), 1800 - i * 225)
            { ListeningSeconds = 120 }).ToArray();
        var dashboard = new ReadingDashboard(3, 0, days.Sum(d => d.ActiveSeconds), 46, 4, 29, books, days)
            { TotalWords = 35000, StreakDays = 7, ListeningSeconds = 840 };
        var window = new ReadingReportWindow(dashboard, ReadingPeriod.Week, coverRoot, null, () => Task.FromResult<string?>(null))
            { Width = width, Height = height };
        try
        {
            window.Show();
            await Render();
            var palette = AppPalette.For(theme);
            Color ColorOf(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;
            Assert.Equal(palette.Paper, ColorOf(window.Background));
            Assert.Equal(palette.Ink, ColorOf(window.Foreground));
            var controls = ((Grid)window.Content!).GetVisualDescendants().ToArray();
            var preview = Assert.Single(controls.OfType<Image>());
            var buttons = controls.OfType<Button>().ToArray();
            var save = buttons.Single(b => Equals(b.Content, UiText.Get("保存图片")));
            var copy = buttons.Single(b => Equals(b.Content, UiText.Get("复制图片")));
            await Until(() => preview.Source is not null && save.IsEnabled && copy.IsEnabled);
            await Render();
            var options = controls.OfType<CheckBox>().ToArray();
            Assert.Equal(4, options.Length);
            Assert.All(options, check => Assert.Equal(palette.Ink, ColorOf(check.Foreground)));
            foreach (var button in buttons.Where(b => b.Content is string))
            {
                AssertWithinWindow(button, window);
                Assert.NotEqual(ColorOf(button.Background), ColorOf(button.Foreground));
            }
            Assert.Equal(palette.Ink, ColorOf(save.Background));
            Assert.Equal(palette.Paper, ColorOf(copy.Background));
            Capture(window, $"reading-report-{theme}");

            var first = preview.Source;
            options[0].IsChecked = false;
            Assert.Null(preview.Source);
            Assert.False(save.IsEnabled);
            Assert.False(copy.IsEnabled);
            var annual = buttons.Single(b => Equals(b.Tag, ReadingReportTemplate.Annual));
            annual.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => preview.Source is not null && save.IsEnabled && copy.IsEnabled);
            Assert.NotSame(first, preview.Source);
            await UntilSettled(() => ColorOf(annual.Background) == palette.Ink, "Annual must be selected");
            Assert.Equal(palette.Ink, ColorOf(buttons.Single(b => Equals(b.Tag, ReadingReportPeriod.Year)).Background));
        }
        finally
        {
            window.Close();
            app.ApplyTheme(AppTheme.Classic);
            app.ApplyLanguage("zh-CN");
        }
    });
}
