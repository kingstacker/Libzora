using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Fact]
    public Task StorageSettingsRestoreAndAutoSaveReaderCacheMode() => Run(async () =>
    {
        await using var scope = await TestWindow.Create(new AppSettings
        {
            UiLanguage = "zh-CN", OnboardingCompleted = true, NetworkEnabled = false,
            AutoUpdateCheckEnabled = false, AutoConnectDevice = false, ReaderCacheMode = ReaderCacheMode.Compact
        });
        var picker = scope.Get<ComboBox>("ReaderCacheModeBox");
        Assert.Equal(3, picker.Items.Count);
        Assert.Equal((int)ReaderCacheMode.Compact, picker.SelectedIndex);
        picker.SelectedIndex = (int)ReaderCacheMode.Performance;
        await Until(() => scope.Field<AppSettings>("_appSettings").ReaderCacheMode == ReaderCacheMode.Performance
                          && scope.Field<long>("_appSettingsEditVersion") == scope.Field<long>("_appSettingsSavedVersion"));
        var store = new AppSettingsStore(scope.Paths);
        Assert.Equal(ReaderCacheMode.Performance, (await store.LoadAsync()).ReaderCacheMode);
        picker.SelectedIndex = (int)ReaderCacheMode.Smart;
        scope.RequestQuit();
        await Until(() => !scope.Window.IsVisible);
        Assert.Equal(ReaderCacheMode.Smart, store.LoadSynchronously().ReaderCacheMode);
    });

    [Fact]
    public Task StorageSettingsShowsUsageAndRequiresConfirmationBeforeClearing() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        Directory.CreateDirectory(scope.Paths.ReaderCache);
        var cache = Path.Combine(scope.Paths.ReaderCache, "example.cache");
        await File.WriteAllBytesAsync(cache, new byte[50]);
        scope.Call("OpenSettingsExpander", "Data", scope.Get<Expander>("SettingsStorageUsageExpander"));
        var clear = scope.Get<Button>("StorageUsageClearButton");
        await Until(() => clear.IsEnabled);
        Assert.NotEqual("—", scope.Get<TextBlock>("StorageUsageClearableText").Text);
        var snapshot = scope.Field<StorageUsageSnapshot>("_storageUsage");
        var visible = snapshot.Categories.Count(item => item.Bytes > 0);
        Assert.Equal(visible, scope.Get<StackPanel>("StorageUsageRows").Children.Count);
        Assert.Equal(visible, scope.Get<Grid>("StorageUsageBar").Children.Count);
        await Render();
        Capture(scope.Window, "settings-storage-usage");

        clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => scope.Get<Control>("ConfirmationOverlay").IsVisible);
        Assert.True(File.Exists(cache));
        Assert.Contains("离线听书", scope.Get<TextBlock>("ConfirmationMessageText").Text);
        scope.Get<Button>("ConfirmationCancelButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => !scope.Get<Control>("ConfirmationOverlay").IsVisible
                          && scope.Field<TaskCompletionSource<bool>?>("_confirmationCompletion") is null);
        Assert.True(File.Exists(cache));

        clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => scope.Get<Control>("ConfirmationOverlay").IsVisible);
        scope.Get<Button>("ConfirmationOkButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => !File.Exists(cache) && !scope.Field<bool>("_storageUsageBusy"));
    });
}
