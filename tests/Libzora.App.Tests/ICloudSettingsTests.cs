using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public Task AppleICloudChoiceUsesItsWireValueHidesServerFieldsAndKeepsEncryption(string language) => Run(async () =>
    {
        var initial = new S3SyncSettings
        {
            Provider = SyncProvider.S3, ProviderChosenByUser = true, EncryptionKey = "test-icloud-key",
            Prefix = "old-s3-root", Enabled = true, AutomaticSyncEnabled = false,
            AccessKey = "retained-s3-access", SecretKey = "retained-s3-secret", Bucket = "retained-s3-bucket",
            WebDavEndpoint = "https://example.invalid/dav", WebDavUsername = "retained-user", WebDavPassword = "retained-dav-password"
        };
        await using var scope = await TestWindow.Create(syncProviders: AppleProviders(), initialSyncSettings: initial);
        ((Libzora.App)Application.Current!).ApplyLanguage(language);
        scope.Call("SystemS3SyncNavigationButton_Click", null, new RoutedEventArgs());
        var providers = scope.Get<ComboBox>("SyncProviderBox");
        Assert.Equal(new[] { SyncProvider.ICloud, SyncProvider.S3, SyncProvider.WebDav },
            providers.Items.OfType<ComboBoxItem>().Select(item => Assert.IsType<SyncProviderDescriptor>(item.Tag).Provider).ToArray());
        providers.SelectedIndex = 0;
        Assert.Equal(SyncProvider.ICloud, Assert.IsType<SyncProviderDescriptor>(((ComboBoxItem)providers.SelectedItem!).Tag).Provider);
        foreach (var name in new[] { "S3ConnectionPanel", "WebDavConnectionPanel", "S3RegionRow", "S3PathStyleCheck",
                     "S3SkipTlsVerifyCheck", "S3ConcurrencyRow", "SettingsS3ProfileExpander" })
            Assert.False(scope.Get<Control>(name).IsVisible, name);
        Assert.True(scope.Get<Control>("ICloudConnectionPanel").IsVisible);
        Assert.Contains("iCloud", ToolTip.GetTip(providers)?.ToString());
        Assert.Equal(language == "en-US" ? "This sync method is not supported on the current platform." : "当前平台不支持此同步方式。",
            UiText.Get("当前平台不支持此同步方式。"));
        scope.Get<Expander>("SettingsS3AdvancedExpander").IsExpanded = true;
        await Render();
        Assert.False(scope.Get<TextBox>("S3EncryptionKeyBox").IsEffectivelyVisible);
        Assert.True(string.IsNullOrEmpty(scope.Get<TextBox>("S3EncryptionKeyBox").Text));
        Assert.Equal(initial.EncryptionKey, scope.Call<S3SyncSettings>("ReadS3SyncSettingsFromControls").EncryptionKey);
        Assert.False(scope.Get<TextBox>("S3PrefixBox").IsEffectivelyVisible);
        Assert.False(scope.Get<Button>("S3TestConnectionButton").IsVisible);
        Assert.False(scope.Get<Button>("S3SaveSettingsButton").IsVisible);
        var enable = scope.Get<ToggleSwitch>("S3SyncEnabledCheck");
        Assert.False(enable.IsChecked);
        Assert.Equal(SyncProvider.S3, (await scope.Sync.LoadSettingsAsync()).Settings.Provider);
        await Until(() => enable.IsEnabled);
        enable.IsChecked = true;
        await Until(() => scope.Get<Button>("S3SyncNowButton").IsEnabled);
        // The fixture's network switch is off. The first attempt must respect
        // it without an explicit Save or a call to the real cloud.
        await Until(() => scope.Get<TextBlock>("S3SyncStatusText").Text == UiText.Get("请先开启“允许网络功能”。"));
        var saved = (await scope.Sync.LoadSettingsAsync()).Settings;
        Assert.Equal(SyncProvider.ICloud, saved.Provider);
        Assert.True(saved.Enabled);
        Assert.Equal("libzora", saved.Prefix);
        Assert.Equal("ui-icloud-account-fingerprint", saved.ICloudAccountIdentity);
        Assert.Equal(initial.SecretKey, saved.SecretKey);
        Assert.Equal(initial.WebDavPassword, saved.WebDavPassword);
        Assert.False(scope.Get<Button>("S3SaveSettingsButton").IsEnabled);
        await Until(() => scope.Get<Button>("S3SyncNowButton").IsEnabled);
        Assert.True(scope.Get<Button>("S3SyncNowButton").IsEnabled);
        Assert.Equal(SyncProvider.ICloud, scope.Call<S3SyncSettings>("ReadS3SyncSettingsFromControls").Provider);
        var download = scope.Get<ToggleSwitch>("S3DownloadBookFilesCheck");
        download.IsChecked = true;
        await Until(() => download.IsEnabled);
        Assert.True((await scope.Sync.LoadSettingsAsync()).Settings.DownloadBookFilesOnSync);
        enable.IsChecked = false;
        await Until(() => !scope.Get<Button>("S3SyncNowButton").IsVisible);
        Assert.False((await scope.Sync.LoadSettingsAsync()).Settings.Enabled);
        providers.SelectedIndex = 1;
        Assert.True(scope.Get<Control>("S3PrefixRow").IsVisible);
        Assert.True(scope.Get<Button>("S3TestConnectionButton").IsVisible);
        Assert.True(scope.Get<Button>("S3SaveSettingsButton").IsVisible);
        Assert.False(scope.Get<Control>("ICloudConnectionPanel").IsVisible);
        Assert.True(scope.Get<Control>("S3ConnectionPanel").IsVisible);
        Assert.Equal(initial.SecretKey, scope.Get<TextBox>("S3SecretKeyBox").Text);
        scope.Call("S3DiscardSettingsButton_Click", null, new RoutedEventArgs());
        Assert.Equal(0, providers.SelectedIndex);
    });

    [Fact]
    public Task FreshAppleProfilePreviewsICloudWithoutSavingOrEnablingIt() => Run(async () =>
    {
        var initial = new S3SyncSettings { EncryptionKey = "test-local-key" };
        await using var scope = await TestWindow.Create(syncProviders: AppleProviders(), initialSyncSettings: initial);
        var providers = scope.Get<ComboBox>("SyncProviderBox");
        Assert.Equal(SyncProvider.ICloud, Assert.IsType<SyncProviderDescriptor>(((ComboBoxItem)providers.SelectedItem!).Tag).Provider);
        Assert.False(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsChecked);
        Assert.False(scope.Field<bool>("_s3SettingsDirty"));
        Assert.Equal(initial, (await scope.Sync.LoadSettingsAsync()).Settings);
        providers.SelectedIndex = 1;
        Assert.True(scope.Get<ToggleSwitch>("S3DownloadBookFilesCheck").IsEnabled);
    });

    [Fact]
    public Task RestoredICloudChoiceSurvivesTheLaterAutoSaveSetup() => Run(async () =>
    {
        var saved = new S3SyncSettings { Provider = SyncProvider.ICloud, ProviderChosenByUser = true, Enabled = false };
        await using var scope = await TestWindow.Create(syncProviders: AppleProviders(), initialSyncSettings: saved);
        var providers = scope.Get<ComboBox>("SyncProviderBox");
        Assert.Equal(0, providers.SelectedIndex);
        Assert.Equal(SyncProvider.ICloud, Assert.IsType<SyncProviderDescriptor>(((ComboBoxItem)providers.SelectedItem!).Tag).Provider);
        // Both sync switches stay off until a key is stored, and the draft
        // baseline uses that same displayed state (see PopulateS3SyncControls
        // and UpdateS3SettingsDraftState).
        Assert.Equal(saved with { AutomaticSyncEnabled = false },
            scope.Call<S3SyncSettings>("ReadS3SyncSettingsFromControls"));
        Assert.False(scope.Get<Button>("S3SaveSettingsButton").IsEnabled);
    });

    [Fact]
    public Task NonAppleRegistryDoesNotOfferICloudOrEnableAnImportedAppleChoice() => Run(async () =>
    {
        var saved = new S3SyncSettings { Provider = SyncProvider.ICloud, ProviderChosenByUser = true, Enabled = true };
        await using var scope = await TestWindow.Create(initialSyncSettings: saved);
        var providers = scope.Get<ComboBox>("SyncProviderBox");
        Assert.Equal(2, providers.Items.Count);
        Assert.DoesNotContain(providers.Items.OfType<ComboBoxItem>(), item => item.Tag is SyncProviderDescriptor { Provider: SyncProvider.ICloud });
        Assert.False(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsChecked);
        Assert.False(scope.Get<Button>("S3SyncNowButton").IsEnabled);
        Assert.Equal(SyncProvider.ICloud, (await scope.Sync.LoadSettingsAsync()).Settings.Provider);
    });

    [Fact]
    public Task EnablingSyncWithoutConfirmedEncryptionKeyStaysOffAndPromptsUser() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        scope.Call("SystemS3SyncNavigationButton_Click", null, new RoutedEventArgs());

        var enabledSwitch = scope.Get<ToggleSwitch>("S3SyncEnabledCheck");
        enabledSwitch.IsChecked = true;
        Assert.False(enabledSwitch.IsChecked);
        Assert.True(scope.Get<Control>("MessageOverlay").IsVisible);
        scope.Call("MessageSecondaryButton_Click", null, new RoutedEventArgs());
        await Render();
        Assert.True(scope.Get<TextBox>("S3EncryptionKeyBox").IsEffectivelyVisible);

        // Entering an unconfirmed new key still prompts for confirmation first.
        scope.Get<TextBox>("S3EncryptionKeyBox").Text = "new-sync-key";
        enabledSwitch.IsChecked = true;
        Assert.False(enabledSwitch.IsChecked);
        Assert.True(scope.Get<Control>("MessageOverlay").IsVisible);
        scope.Call("MessageOkButton_Click", null, new RoutedEventArgs());

        // Matching confirmation unlocks enabling sync.
        scope.Get<TextBox>("S3EncryptionKeyConfirmBox").Text = "new-sync-key";
        enabledSwitch.IsChecked = true;
        Assert.True(enabledSwitch.IsChecked);
    });

    private static SyncProviderRegistry AppleProviders() => SyncProviderRegistry.CreateDefault().Register(new UiICloudFactory());

    // No iCloud/network operation is started by these presentation tests.
    private sealed class UiICloudFactory : ISyncProviderFactory, ISyncProviderAccountBinding
    {
        public SyncProviderDescriptor Descriptor { get; } = new(SyncProvider.ICloud, SyncProviderIds.ICloud, "iCloud",
            new SyncProviderCapabilities(SupportsRangeRead: false, ReliableListing: false,
                ReliableLastModified: false, MaxConcurrentRequests: 1));
        public S3SyncSettings BindAccount(S3SyncSettings settings, bool allowAccountChange = false) =>
            settings with { ICloudAccountIdentity = "ui-icloud-account-fingerprint" };
        public ISyncObjectStore Create(S3SyncSettings settings) => throw new InvalidOperationException("UI tests must not start a transfer.");
        public string BuildStorageIdentity(S3SyncSettings settings) => "ui-icloud|" + settings.ICloudAccountIdentity + "|" + settings.Prefix;
        public bool IsSameRemoteDirectory(S3SyncSettings left, S3SyncSettings right) => left.ICloudAccountIdentity == right.ICloudAccountIdentity;
    }
}
