using Avalonia;
using Avalonia.Controls;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    [InlineData("zh-Hant")]
    public Task InternalBetaOfficialSyncPreviewNeverEnablesOrReplacesPersonalStorage(string language) => Run(async () =>
    {
        var personal = CustomMembershipSyncSettings() with { AccountRegion = AccountRegion.International };
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International,
            initialSyncSettings: personal, officialCloud: true, officialCloudSandbox: true, requireInternalBetaForCloudSync: true);
        ((Libzora.App)Application.Current!).ApplyLanguage(language);
        var account = new AccountStatus(OfficialCloudQaProviderFactory.SandboxEndpoint,
            new AccountUser(Guid.NewGuid(), "fictional_beta_reader"), DateTimeOffset.UtcNow.AddHours(1)) { SessionGeneration = 3 };
        scope.Call("PresentAccountSummary", account, null);
        scope.Set("_betaSyncAccess", (new AccountChangeScope(account.User!.Id, account.Region, account.ServerUrl, 3),
            new BetaAccess("internal", null, null)));
        scope.Call("UpdateCloudSyncAvailability");
        var saved = await scope.Sync.LoadSettingsAsync();
        var picker = scope.Get<ComboBox>("SyncProviderBox");
        Assert.Equal(personal.Provider, Assert.IsType<SyncProviderDescriptor>(
            Assert.IsType<ComboBoxItem>(picker.SelectedItem).Tag).Provider);
        var first = Assert.IsType<ComboBoxItem>(picker.Items[0]);
        Assert.Equal(SyncProvider.OfficialCloud, Assert.IsType<SyncProviderDescriptor>(first.Tag).Provider);
        picker.SelectedItem = first;
        scope.Call("UpdateSyncProviderControls");
        Assert.False(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsChecked);
        Assert.False(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsEnabled);
        Assert.False(scope.Get<Button>("S3SyncNowButton").IsEnabled);
        Assert.False(scope.Get<Button>("S3TestConnectionButton").IsEnabled);
        Assert.Equal(UiText.Get("请先开启“允许网络功能”。"), scope.Get<TextBlock>("OfficialSyncNoticeText").Text);
        foreach (var name in new[] { "S3ConnectionPanel", "WebDavConnectionPanel", "S3PrefixRow", "S3RegionRow",
            "S3TimeoutRow", "S3ConcurrencyRow", "S3SyncIntervalRow", "SettingsS3ProfileExpander" })
            Assert.False(scope.Get<Control>(name).IsVisible, name);
        Assert.Equal(saved, await scope.Sync.LoadSettingsAsync());
        Assert.True(string.IsNullOrEmpty(scope.Get<TextBox>("S3EncryptionKeyBox").Text));
        Assert.Equal(personal.EncryptionKey, scope.Call<S3SyncSettings>("ReadS3SyncSettingsFromControls").EncryptionKey);
        Assert.Equal(personal.SecretKey, scope.Get<TextBox>("S3SecretKeyBox").Text);
    });

    [Theory]
    [InlineData(SyncProvider.S3)]
    [InlineData(SyncProvider.WebDav)]
    public Task DesktopCloudPickerAllowsActiveInvitationsAndPersonalSyncCanSaveWithoutLogin(SyncProvider provider) => Run(async () =>
    {
        var registry = SyncProviderRegistry.CreateDefault().Register(new ReadinessFactory());
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International,
            syncProviders: registry, officialCloud: true, officialCloudSandbox: true, requireInternalBetaForCloudSync: true);
        var picker = scope.Get<ComboBox>("SyncProviderBox");
        SyncProvider[] Providers() => picker.Items.OfType<ComboBoxItem>()
            .Select(item => Assert.IsType<SyncProviderDescriptor>(item.Tag).Provider).ToArray();
        Assert.Equal(new[] { SyncProvider.S3, SyncProvider.WebDav }, Providers());

        var stored = await scope.Sync.LoadSettingsAsync();
        var personal = CustomMembershipSyncSettings() with { Provider = provider, AccountRegion = AccountRegion.International };
        await scope.Sync.SaveSettingsAsync(stored.DeviceId, personal);
        scope.Set("_s3SyncStoredSettings", await scope.Sync.LoadSettingsAsync());
        scope.Call("PopulateS3SyncControls", (object?)null);
        Assert.True((await scope.Sync.LoadSettingsAsync()).Settings.Enabled);
        Assert.True(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsEnabled);

        var account = new AccountStatus(OfficialCloudQaProviderFactory.SandboxEndpoint,
            new AccountUser(Guid.NewGuid(), "fictional_beta_reader"), DateTimeOffset.UtcNow.AddHours(1)) { SessionGeneration = 3 };
        scope.Call("PresentAccountSummary", account, null);
        Assert.Equal(new[] { SyncProvider.S3, SyncProvider.WebDav }, Providers());
        var owner = new AccountChangeScope(account.User!.Id, account.Region, account.ServerUrl, 3);
        var end = DateTimeOffset.UtcNow.AddHours(1);
        var active = new BetaAccess("active", end, end.AddDays(7));
        scope.Set("_betaSyncAccess", (owner, active));
        scope.Call("UpdateCloudSyncAvailability");
        Assert.Equal(SyncProvider.OfficialCloud, Providers()[0]);
        Assert.Contains(SyncProvider.ICloud, Providers());
        Assert.Equal(provider, Assert.IsType<SyncProviderDescriptor>(Assert.IsType<ComboBoxItem>(picker.SelectedItem).Tag).Provider);
        // A previously active reply cannot keep providers visible after expiry or revocation.
        foreach (var denied in new[] { active with { BetaExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) },
                     active with { BetaState = "read_only" } })
        {
            scope.Set("_betaSyncAccess", (owner, denied));
            scope.Call("UpdateCloudSyncAvailability");
            Assert.Equal(new[] { SyncProvider.S3, SyncProvider.WebDav }, Providers());
            scope.Set("_betaSyncAccess", (owner, active));
            scope.Call("UpdateCloudSyncAvailability");
            Assert.Contains(SyncProvider.ICloud, Providers());
        }
        scope.Call("PresentAccountSummary", account with { SessionGeneration = 4 }, null);
        Assert.Equal(new[] { SyncProvider.S3, SyncProvider.WebDav }, Providers());
        Assert.Equal(personal, (await scope.Sync.LoadSettingsAsync()).Settings);
    });

    [Fact]
    public Task SavedCloudSyncStaysPausedWithoutBetaAccessAndDoesNotBecomeAPersonalDraft() => Run(async () =>
    {
        var cloud = new S3SyncSettings { Provider = SyncProvider.OfficialCloud, AccountRegion = AccountRegion.International,
            Enabled = true, ProviderChosenByUser = true, EncryptionKey = "fixture-cloud-sync-key" };
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International,
            initialSyncSettings: cloud, officialCloud: true, officialCloudSandbox: true, requireInternalBetaForCloudSync: true);
        scope.Call("SystemS3SyncNavigationButton_Click", null, new Avalonia.Interactivity.RoutedEventArgs());
        Assert.Null(scope.Get<ComboBox>("SyncProviderBox").SelectedItem);
        Assert.True(scope.Get<TextBlock>("DesktopCloudSyncRestrictionText").IsVisible);
        Assert.False(scope.Get<Control>("S3SyncTogglesPanel").IsVisible);
        Assert.False(scope.Get<Control>("SettingsS3ActionBar").IsVisible);
        Assert.False(scope.Field<bool>("_s3SettingsDirty"));
        Assert.False(scope.Call<bool>("IsAutomaticS3SyncReady"));
        Assert.Equal(SyncProvider.OfficialCloud, (await scope.Sync.LoadSettingsAsync()).Settings.Provider);

        scope.Get<Expander>("SettingsS3AdvancedExpander").IsExpanded = true;
        var backupKey = new string('k', 20);
        scope.Call("S3ChangeEncryptionKeyButton_Click", null, new Avalonia.Interactivity.RoutedEventArgs());
        Assert.True(scope.Get<Control>("S3EncryptionKeyEditorPanel").IsVisible);
        scope.Get<TextBox>("S3EncryptionKeyBox").Text = backupKey;
        scope.Get<TextBox>("S3EncryptionKeyConfirmBox").Text = backupKey;
        var saving = scope.Call<Task<bool>>("SaveS3SyncSettingsFromControlsAsync", true, CancellationToken.None);
        await Until(() => scope.Get<Control>("ConfirmationOverlay").IsVisible);
        scope.Get<Button>("ConfirmationOkButton").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.True(await saving);
        var saved = (await scope.Sync.LoadSettingsAsync()).Settings;
        Assert.Equal(SyncProvider.OfficialCloud, saved.Provider);
        Assert.Equal(backupKey, saved.EncryptionKey);
        Assert.False(saved.Enabled);
    });

    [Fact]
    public Task BetaOfficialSyncStillRequiresCurrentAccountDeviceAndServerGrant() => Run(async () =>
    {
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International,
            officialCloud: true, officialCloudSandbox: true, requireInternalBetaForCloudSync: true);
        var now = DateTimeOffset.UtcNow;
        var user = new AccountUser(Guid.NewGuid(), "fictional_beta_reader");
        var account = new AccountStatus(OfficialCloudQaProviderFactory.SandboxEndpoint, user, now.AddHours(1))
            { SessionGeneration = 3 };
        scope.Set("_syncAccountStatus", account);
        var owner = new AccountChangeScope(user.Id, account.Region, account.ServerUrl, 3);
        scope.Set("_betaSyncAccess", (owner, new BetaAccess("active", now.AddDays(1), now.AddDays(8))));
        scope.Set("_officialSyncOfferScope", owner);
        scope.Set("_officialSyncOffer", new OfficialCloudStorageStatus(OfficialCloudStorageState.Available,
            500_000_000, 0, 0, now.AddDays(1), "trial", SyncOffered: true));
        scope.Call("UpdateCloudSyncAvailability");
        var picker = scope.Get<ComboBox>("SyncProviderBox");
        picker.SelectedItem = picker.Items.OfType<ComboBoxItem>().Single(item =>
            item.Tag is SyncProviderDescriptor { Provider: SyncProvider.OfficialCloud });
        Assert.False(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsEnabled);
        scope.Set("_officialSyncActiveDevice", true);
        scope.Call("UpdateS3SettingsDraftState");
        Assert.True(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsEnabled);
        Assert.False(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsChecked);
        scope.Set("_syncAccountStatus", account with { SessionGeneration = 4 });
        scope.Call("UpdateS3SettingsDraftState");
        Assert.False(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsEnabled);
        Assert.False(scope.Get<Button>("S3SyncNowButton").IsEnabled);
        scope.Set("_syncAccountStatus", account with { Region = AccountRegion.China, RequiresDataRestart = true });
        scope.Call("ResetOfficialSyncOffer");
        Assert.DoesNotContain(picker.Items.OfType<ComboBoxItem>(), item =>
            item.Tag is SyncProviderDescriptor { Provider: SyncProvider.OfficialCloud });
    });

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    [InlineData("zh-Hant")]
    public Task DesktopICloudShowsOneSetupHintWhenReady(string language) => Run(async () =>
    {
        var factory = new ReadinessFactory { State = SyncProviderReadinessState.Unavailable };
        await using var scope = await TestWindow.Create(syncProviders: SyncProviderRegistry.CreateDefault().Register(factory),
            initialSyncSettings: new S3SyncSettings { Provider = SyncProvider.ICloud });
        ((Libzora.App)Application.Current!).ApplyLanguage(language);
        var help = scope.Get<TextBlock>("ICloudHelpText");
        await scope.Call<Task>("RefreshICloudReadinessAsync");
        Assert.False(help.IsVisible);
        factory.State = SyncProviderReadinessState.Ready;
        await scope.Call<Task>("RefreshICloudReadinessAsync");
        Assert.True(help.IsVisible);
        Assert.False(scope.Get<TextBlock>("ICloudReadinessDetailText").IsVisible);
        Assert.Contains("Apple", help.Text);
        Assert.Contains("Libzora", help.Text);
    });
}
