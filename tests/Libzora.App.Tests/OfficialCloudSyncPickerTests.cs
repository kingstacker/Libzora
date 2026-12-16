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
        Assert.Contains("375 MB", scope.Get<TextBlock>("OfficialSyncNoticeText").Text);

        scope.Set("_officialSyncOffer", new OfficialCloudStorageStatus(OfficialCloudStorageState.Available,
            500_000_000, 499_500_000, 0, now.AddMinutes(20), "trial", SyncOffered: true));
        scope.Call("UpdateOfficialSyncNotice");
        Assert.Contains("500 KB", scope.Get<TextBlock>("OfficialSyncNoticeText").Text);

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
}
