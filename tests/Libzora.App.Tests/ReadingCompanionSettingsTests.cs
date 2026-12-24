using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Fact]
    public Task MacReadingCompanionSettingsGateMemberRolesPersistSelectionAndSyncPerks() => Run(async () =>
    {
        await using var scope = await TestWindow.Create(new AppSettings { UiLanguage = "zh-CN", OnboardingCompleted = true });
        var sharedRoot = Path.Combine(scope.Paths.Root, "widget-shared");
        var reloads = 0;
        scope.Window.WidgetSharedRootOverrideForTest = sharedRoot;
        scope.Window.ForceReadingCompanionSupportForTest = true;
        scope.Window.OnWidgetsReloadedForTest = () => reloads++;
        scope.Window.InitializeReadingCompanionSettings();

        var expander = scope.Get<Expander>("ReadingCompanionExpander");
        var optionsPanel = scope.Get<WrapPanel>("ReadingCompanionOptionsPanel");
        Assert.True(expander.IsVisible);
        Assert.Equal(8, optionsPanel.Children.Count);

        Button Option(string id) => optionsPanel.Children.OfType<Button>().Single(b => b.Name == $"ReadingCompanionOption_{id}");

        // Without member perks, only Tree is unlocked; member roles stay disabled.
        Assert.True(Option("tree").IsEnabled);
        Assert.False(Option("cat").IsEnabled);
        Assert.False(Option("plum").IsEnabled);
        Assert.Null(scope.Window.FindControl<Border>("ReadingCompanionPreviewBorder"));
        Assert.StartsWith(UiText.Get("小树苗"), expander.Tag?.ToString());

        // Grant verified member perks via PresentAccountSummary.
        var userId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var sessionEnd = now.AddDays(14);
        var account = new AccountStatus(
            AccountServerEndpoints.InternationalDefaultServerUrl,
            User: new AccountUser(userId, "mac_reader", "mac@example.invalid", EmailVerified: true, AppleLinked: false, HasPassword: true),
            ExpiresAt: sessionEnd,
            Region: AccountRegion.International,
            RequiresDataRestart: false)
        {
            SessionGeneration = 1
        };
        var membership = new AccountMembership(
            AccountId: userId,
            Region: AccountRegion.International,
            Tier: "lifetime",
            HasLifetimeFeatures: true,
            ProExpiresAt: null,
            DeviceLimit: 6,
            LoggedInDeviceCount: 1,
            ActivatedDeviceCount: 1,
            UploadBytes: 0,
            UploadQuota: 0,
            DownloadBytes: 0,
            DownloadRemainingBytes: 0,
            DownloadCreditBytes: 0,
            StorageBytes: 0,
            StorageQuota: 0,
            StorageAddonNextExpiresAt: null,
            ManualLifetime: true);
        scope.Call("PresentAccountSummary", account, membership);

        Assert.True(Option("cat").IsEnabled);
        Assert.True(Option("fox").IsEnabled);
        Assert.True(File.Exists(Path.Combine(sharedRoot, WidgetSnapshotPublisher.CompanionPerksFileName)));
        Assert.True(reloads >= 1);

        var reloadsBeforePick = reloads;
        Option("cat").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("cat", WidgetSnapshotPublisher.ReadCompanionSelection(sharedRoot));
        Assert.StartsWith(UiText.Get("小猫"), expander.Tag?.ToString());
        Assert.Equal(reloadsBeforePick + 1, reloads);

        // Signing out removes companion-perks.txt and falls back to Seedling while keeping companion.txt.
        var signedOut = account with { User = null, ExpiresAt = null, SessionGeneration = 2 };
        scope.Call("PresentAccountSummary", signedOut, null);
        Assert.False(File.Exists(Path.Combine(sharedRoot, WidgetSnapshotPublisher.CompanionPerksFileName)));
        Assert.False(Option("cat").IsEnabled);
        Assert.StartsWith(UiText.Get("小树苗"), expander.Tag?.ToString());
    });
}
