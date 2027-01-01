using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Fact]
    public Task ReaderFontCatalogRespectsRegionAndWorksOfflineFromBothEntrances() => Run(async () =>
    {
        await using (var china = await TestWindow.Create())
        {
            Assert.False(china.Get<Button>("ReaderMoreFontsButton").IsVisible);
            Assert.False(china.Get<Button>("SettingsMoreFontsButton").IsVisible);
        }
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International);
        var entry = ReaderFontCatalog.Entries[0];
        var family = ReaderFontDefaults.CatalogFamilyPrefix + entry.Id;
        var paths = AccountRegionPaths.ForRegion(scope.Paths, AccountRegion.International);
        var file = Path.Combine(paths.Fonts, "test.ttf");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", "NotoSansSymbols2-Regular.ttf"), file);
        var font = new ManagedFont(entry.Id, entry.DisplayName, family, Path.GetFileName(file), DateTimeOffset.UtcNow);
        await File.WriteAllTextAsync(Path.Combine(paths.Fonts, "manifest.json"), System.Text.Json.JsonSerializer.Serialize(new[] { font }));
        await scope.Call<Task>("RefreshManagedFontsAsync", CancellationToken.None);
        try
        {
            var settings = scope.Get<Button>("SettingsMoreFontsButton");
            Assert.True(settings.IsVisible);
            ClickFontButton(settings);
            await Render();
            var dialog = Assert.Single(scope.Window.OwnedWindows.OfType<ReaderFontCatalogWindow>());
            Assert.Null(dialog.FindControl<Button>("RefreshButton"));
            var rows = dialog.FontRows.Items.OfType<ReaderFontCatalogRow>().ToArray();
            Assert.Equal(4, rows.Length);
            Assert.All(rows, row =>
            {
                Assert.IsType<Bitmap>(row.Preview.Source);
                Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", "catalog", row.Entry.LicenseFile)));
            });
            Assert.All(rows.Skip(1), row => Assert.False(row.CanAct));
            var delete = FontButton(dialog, rows[0], "删除");
            var apply = FontButton(dialog, rows[0], "立即使用");
            Assert.Equal(apply.Bounds.Size, delete.Bounds.Size);
            Assert.Equal(apply.Bounds.Y, delete.Bounds.Y);
            Assert.Equal(35, delete.Bounds.Height);
            Assert.All(rows.Skip(1), row => Assert.Equal(delete.Bounds.Size, FontButton(dialog, row, "下载").Bounds.Size));
            Capture(dialog, "reader-font-catalog-installed");
            ClickFontButton(delete);
            var confirmation = Assert.Single(dialog.OwnedWindows.OfType<AccountActionConfirmationWindow>());
            confirmation.Close(false);
            await Render();
            Assert.True(File.Exists(file));
            ClickFontButton(FontButton(dialog, rows[0], "立即使用"));
            await WaitForFontAsync(() => !dialog.IsVisible);
            Assert.Equal(family, (await new AppSettingsStore(paths).LoadAsync()).DefaultReaderLayout.FontFamily);

            scope.Get<Grid>("ReaderRoot").IsVisible = true;
            scope.Call("ReaderLayoutSettingsButton_Click", null, new RoutedEventArgs());
            var popup = scope.Get<Popup>("ReaderLayoutSettingsPopup");
            var more = scope.Get<Button>("ReaderMoreFontsButton");
            Assert.True(more.IsVisible);
            ClickFontButton(more);
            await Render();
            Assert.False(popup.IsOpen);
            Assert.Single(scope.Window.OwnedWindows.OfType<ReaderFontCatalogWindow>()).Close();
            await WaitForFontAsync(() => popup.IsOpen);
            var options = scope.Get<ComboBox>("ReaderFontFamilyBox").Items.OfType<ComboBoxItem>().ToArray();
            Assert.Equal(ReaderFontDefaults.DefaultFamily, options[0].Tag);
            Assert.Equal(family, options[1].Tag);
            Assert.Equal(ReaderFontDefaults.SystemDefaultFamily, options[2].Tag);
            popup.IsOpen = false;
            scope.Get<Grid>("ReaderRoot").IsVisible = false;
            ClickFontButton(settings);
            await Render();
            var removal = Assert.Single(scope.Window.OwnedWindows.OfType<ReaderFontCatalogWindow>());
            var installed = removal.FontRows.Items.OfType<ReaderFontCatalogRow>().Single(candidate => candidate.Installed);
            Assert.Equal("正在使用", installed.Action);
            ClickFontButton(FontButton(removal, installed, "删除"));
            Assert.Single(removal.OwnedWindows.OfType<AccountActionConfirmationWindow>()).Close(true);
            await WaitForFontAsync(() => !installed.Installed);
            Assert.False(File.Exists(file));
            Assert.Empty(scope.Window.ManagedFonts);
            Assert.Equal(ReaderFontDefaults.DefaultFamily, (await new AppSettingsStore(paths).LoadAsync()).DefaultReaderLayout.FontFamily);
            removal.Close();
        }
        finally { ReaderFontRegistry.Replace([]); }
    });

    [Fact]
    public Task ReaderFontCatalogShowsOnePreviewAndOnlyRequestsDownloadsOnClick() => Run(async () =>
    {
        ((App)Application.Current!).ApplyLanguage("zh-CN");
        var attempts = 0;
        var dialog = new ReaderFontCatalogWindow
        {
            CurrentFamily = ReaderFontDefaults.DefaultFamily, NetworkPermit = default,
            Install = (_, _, _) => { attempts++; throw new InvalidOperationException("字体下载已达限额，请稍后重试。"); },
            Apply = _ => throw new InvalidOperationException(), Remove = _ => throw new InvalidOperationException()
        };
        try
        {
            dialog.Show();
            await Render();
            var rows = dialog.FontRows.Items.OfType<ReaderFontCatalogRow>().ToArray();
            Assert.All(rows, row => Assert.True(row.CanAct));
            Assert.All(rows, row => Assert.Equal(35, FontButton(dialog, row, "下载").Bounds.Height));
            Assert.Null(dialog.FindControl<TextBlock>("ScopeText"));
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "关闭"));
            Assert.Same(rows[0].Preview, dialog.PreviewSample.OpacityMask);
            Assert.Single(dialog.GetVisualDescendants().OfType<Border>(), border => border.OpacityMask is Avalonia.Media.ImageBrush);
            FontButton(dialog, rows[2], "下载").Focus();
            await Render();
            Assert.Same(rows[2].Preview, dialog.PreviewSample.OpacityMask);
            Capture(dialog, "reader-font-catalog");
            Assert.Equal(0, attempts);
            ClickFontButton(FontButton(dialog, rows[2], "下载"));
            Assert.Equal(1, attempts);
            Assert.Equal("重试", rows[2].Action);
            Assert.All(rows, row => Assert.True(row.CanAct));
        }
        finally { dialog.Close(); }
    });

    [Fact]
    public Task ReaderFontCatalogRejectsStaleProgressAndHidesTransportErrors() => Run(async () =>
    {
        ((App)Application.Current!).ApplyLanguage("en-US");
        var transfers = new List<(IProgress<double> Progress, CancellationToken Token)>();
        var dialog = new ReaderFontCatalogWindow
        {
            CurrentFamily = ReaderFontDefaults.DefaultFamily, NetworkPermit = default,
            Install = (_, progress, token) =>
            {
                transfers.Add((progress, token));
                return transfers.Count == 2 ? Task.FromException(new HttpRequestException("private endpoint"))
                    : Task.Delay(Timeout.Infinite, token);
            },
            Apply = _ => throw new InvalidOperationException(), Remove = _ => throw new InvalidOperationException()
        };
        try
        {
            dialog.Show();
            await Render();
            var rows = dialog.FontRows.Items.OfType<ReaderFontCatalogRow>().ToArray();
            var row = rows[1];
            var button = FontButton(dialog, row, "Download");
            ClickFontButton(button);
            transfers[0].Progress.Report(0.6);
            await WaitForFontAsync(() => row.Progress == 0.6);
            Assert.Equal("Cancel", button.Content);
            ClickFontButton(button);
            await WaitForFontAsync(() => row.Idle);
            Assert.True(transfers[0].Token.IsCancellationRequested);
            ClickFontButton(button);
            Assert.Equal("Retry", button.Content);
            Assert.DoesNotContain("private endpoint", row.Status);
            ClickFontButton(button);
            transfers[0].Progress.Report(1);
            transfers[2].Progress.Report(0.25);
            transfers[2].Progress.Report(double.NaN);
            await Render();
            Assert.Equal(0.25, row.Progress);
            dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.False(dialog.IsVisible);
            Assert.True(transfers[2].Token.IsCancellationRequested);
        }
        finally
        {
            if (dialog.IsVisible) dialog.Close();
            ((App)Application.Current!).ApplyLanguage("zh-CN");
        }
    });

    private static Button FontButton(ReaderFontCatalogWindow dialog, ReaderFontCatalogRow row, string text) =>
        dialog.GetVisualDescendants().OfType<Button>().Single(button => button.DataContext == row && Equals(button.Content, text));

    private static void ClickFontButton(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task WaitForFontAsync(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready()) await Task.Delay(10, timeout.Token);
    }
}
