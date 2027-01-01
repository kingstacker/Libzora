using Avalonia.Controls;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Fact]
    public Task InternationalProviderPickerRequiresOfferAndKeepsFreeReadOnly() => Run(async () =>
    {
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International, officialCloud: true);
        var picker = scope.Get<ComboBox>("SyncProviderBox");
        ComboBoxItem? Find() => picker.Items.OfType<ComboBoxItem>().SingleOrDefault(item =>
            item.Tag is SyncProviderDescriptor { Provider: SyncProvider.OfficialCloud });
        Assert.Contains(scope.Sync.AvailableProviders, item => item.Provider == SyncProvider.OfficialCloud);
        Assert.Null(Find()); // Registered locally, but production is disabled until offered.

        var now = DateTimeOffset.UtcNow;
        var user = new AccountUser(Guid.NewGuid(), "fixture_reader");
        var account = new AccountStatus("https://api.libzora.org", user, now.AddHours(1)) { SessionGeneration = 3 };
        scope.Set("_syncAccountStatus", account);
        scope.Set("_officialSyncOfferScope", new AccountChangeScope(user.Id, account.Region, account.ServerUrl, account.SessionGeneration));
        scope.Set("_officialSyncOffer", new OfficialCloudStorageStatus(OfficialCloudStorageState.NotEnrolled, SyncOffered: true));
        scope.Call("EnsureSyncProviderItems");
        picker.SelectedItem = Assert.IsType<ComboBoxItem>(Find());
        Assert.False(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsChecked);
        Assert.False(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsEnabled);
        Assert.False(scope.Get<Button>("S3TestConnectionButton").IsEnabled);
        Assert.False(scope.Get<Button>("S3SaveSettingsButton").IsEnabled);
        Assert.False(scope.Get<Control>("S3ConnectionPanel").IsVisible);
        Assert.False(scope.Get<Control>("WebDavConnectionPanel").IsVisible);
        Assert.False(scope.Get<Control>("S3PrefixRow").IsVisible);
        Assert.True(scope.Get<TextBlock>("OfficialSyncNoticeText").IsVisible);

        scope.Set("_officialSyncActiveDevice", true);
        scope.Set("_officialSyncOffer", new OfficialCloudStorageStatus(OfficialCloudStorageState.Available,
            500_000_000, 100_000_000, 25_000_000, now.AddMinutes(20), "trial", SyncOffered: true));
        scope.Call("UpdateSyncProviderControls");
        scope.Call("UpdateS3SettingsDraftState");
        Assert.True(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsEnabled);
        Assert.False(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsChecked);
        Assert.False(scope.Get<ToggleSwitch>("S3DownloadBookFilesCheck").IsChecked);
        Assert.False(scope.Get<StackPanel>("OfficialSyncStatusPanel").IsVisible);
        Assert.False(scope.Get<TextBlock>("OfficialSyncNoticeText").IsVisible);
        Assert.Equal("", scope.Get<TextBlock>("OfficialSyncNoticeText").Text);

        scope.Set("_officialSyncOffer", new OfficialCloudStorageStatus(OfficialCloudStorageState.Available,
            500_000_000, 499_500_000, 0, now.AddMinutes(20), "trial", SyncOffered: true));
        scope.Call("UpdateOfficialSyncNotice");
        Assert.False(scope.Get<TextBlock>("OfficialSyncNoticeText").IsVisible);

        scope.Set("_officialSyncOffer", new OfficialCloudStorageStatus(OfficialCloudStorageState.Available,
            500_000_000, 100_000_000, 25_000_000, now.AddMinutes(20), "trial", SyncOffered: true));
        scope.Call("UpdateOfficialSyncNotice");

        // Even with a current grant and an existing key, this user disabled
        // the app-wide network switch. Save must not contact their account.
        var saved = await scope.Sync.LoadSettingsAsync();
        scope.Set("_s3SyncStoredSettings", saved with { Settings = saved.Settings with { EncryptionKey = "synthetic-offline-key" } });
        scope.Get<TextBox>("S3EncryptionKeyBox").Text = "synthetic-offline-key";
        scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsChecked = true;
        Assert.False(await scope.Call<Task<bool>>("PersistS3SyncSettingsAsync", true, CancellationToken.None));
        Assert.Equal(UiText.Get("请先开启“允许网络功能”。"), scope.Get<TextBlock>("S3SyncStatusText").Text);
        Assert.NotEqual(SyncProvider.OfficialCloud, (await scope.Sync.LoadSettingsAsync()).Settings.Provider);

        scope.Set("_syncAccountStatus", account with { Region = AccountRegion.China, RequiresDataRestart = true });
        scope.Call("ResetOfficialSyncOffer");
        Assert.Null(Find());
    });

    [Fact]
    public Task MainlandClientDoesNotComposeTheOfficialProvider() => Run(async () =>
    {
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.China, officialCloud: true);
        Assert.DoesNotContain(scope.Sync.AvailableProviders, item => item.Provider == SyncProvider.OfficialCloud);
        Assert.DoesNotContain(scope.Get<ComboBox>("SyncProviderBox").Items.OfType<ComboBoxItem>(), item =>
            item.Tag is SyncProviderDescriptor { Provider: SyncProvider.OfficialCloud });
    });

    [Fact]
    public Task OfficialCloudAllowsNeverExpiresGrantAndPreservesSyncGeneration() => Run(async () =>
    {
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International,
            officialCloud: true, officialCloudSandbox: true);
        var now = DateTimeOffset.UtcNow;
        var user = new AccountUser(Guid.NewGuid(), "never_expires_reader");
        var account = new AccountStatus(OfficialCloudQaProviderFactory.SandboxEndpoint, user, now.AddHours(1))
            { SessionGeneration = 5 };
        scope.Set("_syncAccountStatus", account);
        scope.Set("_officialSyncActiveDevice", true);
        scope.Set("_officialSyncOfferScope", new AccountChangeScope(user.Id, account.Region, account.ServerUrl, 5));
        scope.Set("_officialSyncOffer", new OfficialCloudStorageStatus(OfficialCloudStorageState.Available,
            1_000_000_000, 100_000_000, 0, ExpiresAt: null, Plan: "cloud", SyncOffered: true, NeverExpires: true, SyncGeneration: 4));
        scope.Call("EnsureSyncProviderItems");
        var picker = scope.Get<ComboBox>("SyncProviderBox");
        picker.SelectedItem = picker.Items.OfType<ComboBoxItem>().Single(item =>
            item.Tag is SyncProviderDescriptor { Provider: SyncProvider.OfficialCloud });
        scope.Call("UpdateSyncProviderControls");
        scope.Call("UpdateS3SettingsDraftState");

        Assert.True(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsEnabled);
        var draft = scope.Call<S3SyncSettings>("ReadOfficialSyncSettings");
        Assert.Equal(4L, draft.OfficialCloudGeneration);

        var saved = await scope.Sync.LoadSettingsAsync();
        scope.Set("_s3SyncStoredSettings", saved with
        {
            Settings = new S3SyncSettings
            {
                Provider = SyncProvider.OfficialCloud,
                AccountRegion = AccountRegion.International,
                OfficialCloudGeneration = 7,
                Enabled = true,
                ProviderChosenByUser = true,
                EncryptionKey = "fixture-generation-key"
            }
        });
        scope.Call("PopulateS3SyncControls", (object?)null);
        var preserved = scope.Call<S3SyncSettings>("ReadOfficialSyncSettings");
        Assert.Equal(7L, preserved.OfficialCloudGeneration);
    });

    [Fact]
    public Task BookCardSyncIconHidesWhenSyncedAndOverlaysPieDuringTransfer() => Run(() =>
    {
        var book = new Book { Id = Guid.NewGuid(), Title = "Pie Test Book", Authors = "Author" };
        using var card = new BookCardViewModel(book, Path.GetTempPath());
        card.SetSyncStatusVisible(true);

        card.SetSyncStatus(BookSyncStatus.NotSynced);
        Assert.True(card.SyncStatusVisibility);
        Assert.True(card.SyncNotSyncedVisibility);
        Assert.False(card.SyncNotDownloadedVisibility);
        Assert.False(card.HasSyncTransferProgress);
        Assert.Null(card.SyncTransferPieGeometry);

        card.SetSyncTransferProgress(0.45, isDownload: false);
        Assert.True(card.SyncStatusVisibility);
        Assert.True(card.HasSyncTransferProgress);
        Assert.True(card.SyncNotSyncedVisibility);
        Assert.NotNull(card.SyncTransferPieGeometry);

        card.SetSyncTransferProgress(null);
        card.SetSyncStatus(BookSyncStatus.Synced);
        Assert.False(card.SyncStatusVisibility);
        Assert.False(card.SyncSyncedVisibility);

        card.SetSyncStatus(BookSyncStatus.NotDownloaded);
        Assert.True(card.SyncStatusVisibility);
        Assert.True(card.SyncNotDownloadedVisibility);
        Assert.False(card.SyncNotSyncedVisibility);

        card.SetSyncTransferProgress(0.7, isDownload: true);
        Assert.True(card.SyncStatusVisibility);
        Assert.True(card.HasSyncTransferProgress);
        Assert.True(card.SyncNotDownloadedVisibility);
        Assert.NotNull(card.SyncTransferPieGeometry);

        card.SetSyncTransferProgress(null);
        card.SetSyncStatus(BookSyncStatus.Downloaded);
        Assert.False(card.SyncStatusVisibility);
        return Task.CompletedTask;
    });

    [Fact]
    public Task FreshProfileDefaultsToOfficialCloudWhenOfferedWithoutOverridingUserChoice() => Run(async () =>
    {
        var registry = SyncProviderRegistry.CreateDefault().Register(new ReadinessFactory());
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International,
            syncProviders: registry, officialCloud: true, officialCloudSandbox: true, requireInternalBetaForCloudSync: true);
        var picker = scope.Get<ComboBox>("SyncProviderBox");
        SyncProvider Selected() => Assert.IsType<SyncProviderDescriptor>(
            Assert.IsType<ComboBoxItem>(picker.SelectedItem).Tag).Provider;

        // Before official cloud is offered, untouched profile falls back to S3 (iCloud is gated by beta).
        Assert.Equal(SyncProvider.S3, Selected());
        Assert.False(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsChecked);
        Assert.False(scope.Field<bool>("_s3SettingsDirty"));

        // Once official cloud becomes offered for an untouched profile, default to Official Cloud without enabling or saving.
        var account = new AccountStatus(OfficialCloudQaProviderFactory.SandboxEndpoint,
            new AccountUser(Guid.NewGuid(), "fresh_default_reader"), DateTimeOffset.UtcNow.AddHours(1)) { SessionGeneration = 2 };
        scope.Call("PresentAccountSummary", account, null);
        var end = DateTimeOffset.UtcNow.AddHours(1);
        scope.Set("_betaSyncAccess", (new AccountChangeScope(account.User!.Id, account.Region, account.ServerUrl, 2),
            new BetaAccess("active", end, end.AddDays(7))));
        scope.Call("UpdateCloudSyncAvailability");
        Assert.Equal(SyncProvider.OfficialCloud, Selected());
        Assert.False(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsChecked);
        Assert.False(scope.Field<bool>("_s3SettingsDirty"));
        Assert.NotEqual(SyncProvider.OfficialCloud, (await scope.Sync.LoadSettingsAsync()).Settings.Provider);

        // If the user explicitly picks another provider in the UI, later availability refreshes keep their choice.
        picker.SelectedItem = picker.Items.OfType<ComboBoxItem>().Single(item =>
            item.Tag is SyncProviderDescriptor { Provider: SyncProvider.WebDav });
        Assert.Equal(SyncProvider.WebDav, Selected());
        scope.Call("UpdateCloudSyncAvailability");
        Assert.Equal(SyncProvider.WebDav, Selected());

        // If the user has a saved provider choice, repopulating always respects it.
        var stored = await scope.Sync.LoadSettingsAsync();
        var chosenICloud = new S3SyncSettings
        {
            Provider = SyncProvider.ICloud,
            ProviderChosenByUser = true,
            AccountRegion = AccountRegion.International,
            Enabled = false
        };
        await scope.Sync.SaveSettingsAsync(stored.DeviceId, chosenICloud);
        scope.Set("_s3SyncStoredSettings", await scope.Sync.LoadSettingsAsync());
        scope.Call("PopulateS3SyncControls", (object?)null);
        Assert.Equal(SyncProvider.ICloud, Selected());
        scope.Call("UpdateCloudSyncAvailability");
        Assert.Equal(SyncProvider.ICloud, Selected());
    });
}
