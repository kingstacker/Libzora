using Avalonia.Controls;
using System.Text.Json;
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
        var currentArtwork = scope.Get<ReadingCompanionArtworkView>("ReadingCompanionCurrentArtwork");
        Assert.True(currentArtwork.ShowGrowthDetails);
        Assert.Equal("tree", currentArtwork.CompanionId);
        Assert.Equal(0, currentArtwork.StageIndex);
        Assert.Equal(UiText.Get("埋下书种"), scope.Get<TextBlock>("ReadingCompanionStageTitle").Text);
        Assert.False(string.IsNullOrWhiteSpace(scope.Get<TextBlock>("ReadingCompanionStageHint").Text));
        for (var i = 1; i <= 6; i++)
            Assert.True(ReadingCompanionCatalog.GrowthScale(i) > ReadingCompanionCatalog.GrowthScale(i - 1));
        Assert.Equal(0.50, ReadingCompanionCatalog.GrowthScale(0));
        Assert.Equal(1.00, ReadingCompanionCatalog.GrowthScale(6));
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

        var appearancePanel = scope.Get<StackPanel>("ReadingCompanionAppearancePanel");
        var appearances = scope.Get<WrapPanel>("ReadingCompanionAppearances");
        Button Appearance(string id) => appearances.Children.OfType<Button>().Single(b => Equals(b.Tag, id));
        void CheckArt(string role)
        {
            Assert.True(appearancePanel.IsVisible);
            Assert.Equal(6, appearances.Children.Count);
            foreach (var button in appearances.Children.OfType<Button>())
            {
                var view = Assert.IsType<ReadingCompanionArtworkView>(button.Content);
                Assert.Equal(role, view.CompanionId);
                Assert.Equal(button.Tag, view.AppearanceId);
                var uri = new Uri($"avares://Libzora.App/Assets/ReadingCompanions/{view.AppearanceId}.png");
                Assert.True(Avalonia.Platform.AssetLoader.Exists(uri), uri.ToString());
            }
        }

        CheckArt("cat");
        var catFile = Path.Combine(sharedRoot, "companion-cat-appearance.txt");
        var dogFile = Path.Combine(sharedRoot, "companion-dog-appearance.txt");
        var catName = expander.Tag;
        Appearance("cat-orange").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Appearance("cat-orange").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(reloadsBeforePick + 2, reloads);
        Assert.Equal(catName, expander.Tag);
        Assert.Equal("cat-orange", File.ReadAllText(catFile));
        Assert.Equal("cat", currentArtwork.CompanionId);
        Assert.Equal("cat-orange", currentArtwork.AppearanceId);
        Assert.Equal("cat", WidgetSnapshotPublisher.ReadCompanionSelection(sharedRoot));
        Option("dog").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        CheckArt("dog");
        Appearance("dog-corgi").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("dog-corgi", File.ReadAllText(dogFile));
        Option("fox").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(appearancePanel.IsVisible);
        Option("cat").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        scope.Window.InitializeReadingCompanionSettings();
        var title = scope.Get<TextBlock>("ReadingCompanionAppearanceTitle");
        Assert.Contains(UiText.Get("橘猫"), title.Text);
        File.WriteAllText(catFile, "dog-corgi");
        scope.Window.InitializeReadingCompanionSettings();
        Assert.Contains(UiText.Get("灰猫"), title.Text);
        Assert.Equal("dog-corgi", File.ReadAllText(dogFile));

        // Signing out removes companion-perks.txt and falls back to Seedling while keeping companion.txt.
        var signedOut = account with { User = null, ExpiresAt = null, SessionGeneration = 2 };
        scope.Call("PresentAccountSummary", signedOut, null);
        Assert.False(appearancePanel.IsVisible);
        Assert.False(File.Exists(Path.Combine(sharedRoot, WidgetSnapshotPublisher.CompanionPerksFileName)));
        Assert.False(Option("cat").IsEnabled);
        Assert.StartsWith(UiText.Get("小树苗"), expander.Tag?.ToString());
    });

    [Fact]
    public Task ReadingCompanionNamesProjectOnlyActiveIdentityAndKeepGuestSeparate() => Run(async () =>
    {
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International);
        var sharedRoot = Path.Combine(scope.Paths.Root, "widget-name-test");
        scope.Window.WidgetSharedRootOverrideForTest = sharedRoot;
        scope.Window.ForceReadingCompanionSupportForTest = true;
        var reloads = 0;
        scope.Window.OnWidgetsReloadedForTest = () => reloads++;
        scope.Window.InitializeReadingCompanionSettings();

        var guest = new AccountStatus(AccountServerEndpoints.InternationalDefaultServerUrl,
            null, null, AccountRegion.International);
        var projection = Path.Combine(sharedRoot, "companion-account-names.json");
        Dictionary<string, string> Projected() => JsonSerializer.Deserialize<Dictionary<string, string>>(
            File.ReadAllText(projection))!;

        scope.Window.SetCompanionNameIdentity(guest);
        var rename = scope.Get<Button>("ReadingCompanionRenameButton");
        Assert.True(rename.IsEnabled);
        rename.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await scope.Window.SaveReadingCompanionNameAsync("  小   树  ");
        Assert.Equal("小 树", Projected()["tree"]);
        Assert.Equal("小 树", scope.Get<TextBlock>("ReadingCompanionCurrentName").Text);

        var first = guest with
        {
            User = new AccountUser(Guid.NewGuid(), "reader_a",
                CompanionNames: new Dictionary<string, string> { ["tree"] = "Alpha", ["cat"] = "Secret Cat" }),
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            SessionGeneration = 1
        };
        scope.Window.SetCompanionNameIdentity(first);
        Assert.Equal("Alpha", Projected()["tree"]);
        Assert.Equal("Alpha", scope.Get<TextBlock>("ReadingCompanionCurrentName").Text);

        var beforeRemote = reloads;
        scope.Window.SetCompanionNameIdentity(first with
        {
            User = first.User! with { CompanionNames = new Dictionary<string, string> { ["tree"] = "Remote" } }
        });
        Assert.Equal("Remote", scope.Get<TextBlock>("ReadingCompanionCurrentName").Text);
        Assert.Equal("Remote", Projected()["tree"]);
        Assert.Equal(beforeRemote + 1, reloads);

        rename.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(scope.Get<StackPanel>("ReadingCompanionRenamePanel").IsVisible);
        var second = first with
        {
            User = new AccountUser(Guid.NewGuid(), "reader_b", CompanionNames: new()),
            SessionGeneration = 2
        };
        scope.Window.SetCompanionNameIdentity(second);
        Assert.False(scope.Get<StackPanel>("ReadingCompanionRenamePanel").IsVisible);
        Assert.Empty(Projected());
        await scope.Window.SaveReadingCompanionNameAsync("stale");
        Assert.Empty(Projected());

        scope.Window.SetCompanionNameIdentity(guest with { SessionGeneration = 3 });
        Assert.Equal("小 树", Projected()["tree"]);
        rename.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await scope.Window.SaveReadingCompanionNameAsync("");
        Assert.Empty(Projected());
        Assert.Equal(UiText.Get("小树苗"), scope.Get<TextBlock>("ReadingCompanionCurrentName").Text);
    });
}
