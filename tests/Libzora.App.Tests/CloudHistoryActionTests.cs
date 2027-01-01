using Avalonia;
using Avalonia.Automation;
using Avalonia.VisualTree;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Fact]
    public Task CloudHistoryRowShowsDateKindAndQuietRestoreButton() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var restores = 0;
        Task OnRestore() { restores++; return Task.CompletedTask; }
        var row = MainWindow.CreateCloudHistoryRow("2026/12/30 16:04", "自动快照", OnRestore);
        var restore = Assert.Single(row.Children.OfType<Button>());
        Assert.Equal("回退", restore.Content);
        Assert.Contains("quiet", restore.Classes);
        Assert.Contains("2026/12/30 16:04", AutomationProperties.GetName(restore));
        Assert.True(restore.IsEnabled);
        restore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, restores);

        var refreshes = 0;
        var refresh = MainWindow.CreateCloudHistoryRefreshButton(() => { refreshes++; return Task.CompletedTask; });
        Assert.Contains("quiet", refresh.Classes);
        Assert.Equal("刷新", AutomationProperties.GetName(refresh));
        refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, refreshes);
    });

    [Fact]
    public Task CloudHistoryPreviewShowsAggregateChangesAndFailsClosed() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        int restores = 0, retries = 0, cancellations = 0;
        StackPanel Preview(CloudHistorySummary? summary) => MainWindow.CreateHistoryPreview(
            "2027/1/1 19:29", "自动快照", summary, () => cancellations++,
            () => { retries++; return Task.CompletedTask; }, () => { restores++; return Task.CompletedTask; });
        var content = Preview(new(new(128, 125, 2, 5, 0), new(346, 334, 3, 15, 4),
            new(42, 42, 1, 1, 0), new(12, 12, 0, 0, 0)));
        var window = new Window
        {
            Width = 520, SizeToContent = SizeToContent.Height,
            Background = AppAppearanceResources.GetBrush("PaperBrush"),
            Foreground = AppAppearanceResources.GetBrush("InkBrush"),
            Content = new Border { Padding = new Thickness(24), Child = content }
        };
        Button ButtonNamed(string name) => window.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == name);
        void Click(string name) => ButtonNamed(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.Show();
        try
        {
            await Render();
            var cells = content.GetVisualDescendants().OfType<TextBlock>().ToList();
            Assert.Contains(cells, c => c.Text == "恢复 3 · 移出 15 · 覆盖 4");
            Assert.Contains(cells, c => c.Text == "恢复 1 · 移出 1");
            Assert.Contains(cells, c => c.Text == "页边贴");
            Assert.Equal(2, content.GetVisualDescendants().OfType<Button>().Count());
            Capture(window, "history-preview");
            Click("取消");
            Assert.Equal(1, cancellations);
            Assert.Equal(0, restores);
            Click("确认回退");
            Assert.Equal(1, restores);

            window.Content = Preview(null);
            await Render();
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("destructive"));
            Click("重试");
            Assert.Equal(1, retries);
            Assert.Equal(1, restores);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task CloudHistoryRefreshReloadsBooksAndInvalidatesReadingMaterialsWhileDialogIsOpen() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var input = Path.Combine(scope.Paths.Root, "History.txt");
        await File.WriteAllTextAsync(input, "Synced book");
        await scope.Field<IBookLibraryService>("_library").ImportAsync([input]);
        scope.Set("_readingMaterialsDirty", false);
        scope.Set("_backupBusy", true);
        var result = new S3SyncResult(1, 1, 0, 0, 0, true);
        try
        {
            await scope.Call<Task>("RefreshAfterS3SyncAsync", result, CancellationToken.None, null);
            Assert.Single(scope.Window.ViewModel.Books);
            Assert.True(scope.Field<bool>("_readingMaterialsDirty"));
            Assert.Same(result, scope.Field<S3SyncResult>("_lastS3SyncResult"));
        }
        finally { scope.Set("_backupBusy", false); }
    });

    [Fact]
    public Task CloudRestoreRequiredSyncPromptsUserDirectlyAndDeduplicatesSilentRetries() => Run(async () =>
    {
        var configured = new S3SyncSettings
        {
            Provider = SyncProvider.S3,
            Enabled = true,
            AutomaticSyncEnabled = true,
            ProviderChosenByUser = true,
            Endpoint = "https://storage.fixture.invalid",
            AccessKey = "synthetic-access",
            SecretKey = "synthetic-secret",
            Bucket = "synthetic-bucket",
            EncryptionKey = "synthetic-key"
        };
        var sync = new PortableSyncService
        {
            StoredSettings = new("test-device", configured),
            PendingSync = Task.FromException<S3SyncResult>(
                new CloudRestoreRequiredException(3, UiText.Get("云端书库已恢复，请在历史快照中应用云端版本。")))
        };
        await using var scope = await TestWindow.Create(
            new AppSettings { UiLanguage = "zh-CN", OnboardingCompleted = true, NetworkEnabled = true },
            syncService: sync);

        // First silent sync prompts the user directly with a History button.
        var silentSync = scope.Call<Task<bool>>("RunS3SyncAsync", true, CancellationToken.None);
        await Until(() => scope.Get<Control>("MessageOverlay").IsVisible);
        Assert.Equal("云端书库已恢复", scope.Get<TextBlock>("MessageTitleText").Text);
        Assert.Equal("历史快照", scope.Get<Button>("MessageSecondaryButton").Content);
        Assert.True(scope.Get<Button>("MessageSecondaryButton").IsVisible);
        scope.Call("MessageOkButton_Click", null, new RoutedEventArgs());
        Assert.False(await silentSync);

        // Repeated silent sync for the same restore epoch does not re-open the modal.
        sync.PendingSync = Task.FromException<S3SyncResult>(
            new CloudRestoreRequiredException(3, UiText.Get("云端书库已恢复，请在历史快照中应用云端版本。")));
        Assert.False(await scope.Call<Task<bool>>("RunS3SyncAsync", true, CancellationToken.None));
        Assert.False(scope.Get<Control>("MessageOverlay").IsVisible);

        // Manual sync still prompts directly.
        sync.PendingSync = Task.FromException<S3SyncResult>(
            new CloudRestoreRequiredException(3, UiText.Get("云端书库已恢复，请在历史快照中应用云端版本。")));
        var manualSync = scope.Call<Task<bool>>("RunS3SyncAsync", false, CancellationToken.None);
        await Until(() => scope.Get<Control>("MessageOverlay").IsVisible);
        Assert.Equal("云端书库已恢复", scope.Get<TextBlock>("MessageTitleText").Text);
        scope.Call("MessageOkButton_Click", null, new RoutedEventArgs());
        Assert.False(await manualSync);
    });
}
