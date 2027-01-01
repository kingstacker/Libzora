using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    [InlineData("zh-Hant")]
    public Task OnboardingFillsCompactWindowAndRestoresMainWindow(string language) => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        ((Libzora.App)Application.Current!).ApplyLanguage(language);
        var originalMinimum = new Size(scope.Window.MinWidth, scope.Window.MinHeight);
        scope.Set("_appSettings", scope.Field<AppSettings>("_appSettings") with { OnboardingCompleted = false });
        scope.Call("ShowOnboardingIfNeeded");
        await Render();

        var frame = scope.Get<Border>("OnboardingFrame");
        Assert.Equal(scope.Window.ClientSize, frame.Bounds.Size);
        Assert.Equal(new Thickness(0), frame.Margin);
        Assert.InRange(scope.Window.Width, 1, 760);
        Assert.InRange(scope.Window.Height, 1, 576);
        Assert.False(scope.Window.CanResize);
        for (var step = 1; step <= 3; step++)
        {
            scope.Set("_onboardingStep", step);
            scope.Call("UpdateOnboardingPage");
            await Render();
            AssertWithinWindow(scope.Get<Button>(step == 3 ? "OnboardingFinishButton" : "OnboardingNextButton"), scope.Window);
            if (step == 1)
            {
                var install = scope.Get<CheckBox>("OnboardingInstallCalibreCheckBox");
                var installTts = scope.Get<CheckBox>("OnboardingInstallTtsCheckBox");
                Assert.True(install.IsEffectivelyVisible);
                Assert.True(installTts.IsEffectivelyVisible);
                Assert.False(install.IsChecked);
                Assert.True(installTts.IsChecked);
                Capture(scope.Window, $"{language}-onboarding-defaults");
                installTts.IsChecked = false;
                Assert.False(scope.Field<bool>("_onboardingInstallingCalibre"));
                Assert.False(scope.Field<bool>("_onboardingInstallingTts"));
                Assert.True(scope.Get<Button>("OnboardingNextButton").IsEnabled);
                if (OperatingSystem.IsMacOS())
                    Assert.Equal(new Thickness(0), frame.BorderThickness);
            }
            Capture(scope.Window, $"{language}-onboarding-{step}");
        }

        await scope.Call<Task>("CompleteOnboardingAsync", (object?)null);
        await Render();
        Assert.False(scope.Get<Control>("OnboardingOverlay").IsVisible);
        Assert.True((await new Libzora.Infrastructure.AppSettingsStore(scope.Paths).LoadAsync()).DeferTtsInstallationUntilUse);
        // Native windows round dimensions to physical pixels.
        Assert.InRange(Math.Abs(scope.Window.Height - scope.Window.Width / ((1 + Math.Sqrt(5)) / 2)), 0, 1);
        Assert.Equal(WindowState.Normal, scope.Window.WindowState);
        if (scope.Window.Screens.ScreenFromWindow(scope.Window) is { } screen)
        {
            var scale = screen.Scaling;
            Assert.InRange(Math.Abs(scope.Window.Position.X + scope.Window.Width * scale / 2
                - (screen.WorkingArea.X + screen.WorkingArea.Width / 2d)), 0, 1);
            Assert.InRange(Math.Abs(scope.Window.Position.Y + scope.Window.Height * scale / 2
                - (screen.WorkingArea.Y + screen.WorkingArea.Height / 2d)), 0, 1);
        }
        Assert.Equal(originalMinimum, new Size(scope.Window.MinWidth, scope.Window.MinHeight));
        Assert.True(scope.Window.CanResize);
    });

    [Theory]
    [InlineData("zh-CN", "下载", "跳过")]
    [InlineData("en-US", "Download", "skip")]
    [InlineData("zh-Hant", "下載", "略過")]
    public Task CalibreSetupShowsOptInAndKeepsLocalSetupAvailableOffline(
        string language, string download, string skip) => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        ((Libzora.App)Application.Current!).ApplyLanguage(language);
        await Render();
        var choice = scope.Get<CheckBox>("OnboardingInstallCalibreCheckBox");
        Assert.False(choice.IsChecked);
        Assert.Contains(download, Assert.IsType<TextBlock>(choice.Content).Text);
        Assert.Contains(skip, scope.Get<TextBlock>("OnboardingCalibreHelp").Text);
        var install = scope.Get<Button>("InstallCalibreButton");
        Assert.Contains(download, Assert.IsType<string>(install.Content));
        Assert.Contains("ebook-convert", scope.Get<TextBlock>("CalibreSetupHelp").Text);
        var network = scope.Get<ToggleSwitch>("NetworkEnabledCheck");
        Assert.False(network.IsChecked);
        Assert.False(install.IsEnabled);
        Assert.True(scope.Get<Button>("BrowseCalibreButton").IsEnabled);
        Assert.False(scope.Get<Button>("InstallKfxInputButton").IsEnabled);
        network.IsChecked = true;
        Assert.True(install.IsEnabled);
        var local = Path.Combine(scope.Paths.Data, OperatingSystem.IsWindows() ? "ebook-convert.exe" : "ebook-convert");
        await File.WriteAllTextAsync(local, string.Empty);
        scope.Get<TextBox>("CalibrePathBox").Text = local;
        Assert.False(install.IsEnabled);
        Assert.False(scope.Get<Button>("CheckCalibreUpdateButton").IsVisible);
        Assert.False(scope.Get<Button>("RestoreCalibreButton").IsVisible);
        network.IsChecked = false;
        Assert.True(scope.Get<Button>("InstallKfxInputButton").IsEnabled);
        Assert.False(install.IsEnabled);
        scope.Get<TextBox>("CalibrePathBox").Text = string.Empty;
    });

    [Fact]
    public Task CalibreDiagnosticRepairRequiresNetworkAndConfirmation() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        using var diagnostic = new PlatformDiagnosticViewModel(new PlatformDiagnostic(
            "Calibre", PlatformDiagnosticStatus.Warning, string.Empty, PlatformDiagnosticRepairKind.InstallCalibre));
        scope.Window.PlatformDiagnostics.Add(diagnostic);
        await scope.Call<Task>("RepairDiagnosticsAsync", (object?)null);
        Assert.Contains("允许网络功能", scope.Get<TextBlock>("DiagnosticsStatusText").Text);
        Assert.False(scope.Get<Control>("ConfirmationOverlay").IsVisible);

        scope.Get<ToggleSwitch>("NetworkEnabledCheck").IsChecked = true;
        var pending = scope.Call<Task>("RepairDiagnosticsAsync", (object?)null);
        Assert.True(scope.Get<Control>("ConfirmationOverlay").IsVisible);
        Assert.Contains("下载", scope.Get<TextBlock>("ConfirmationMessageText").Text);
        Assert.Contains("下载", Assert.IsType<string>(scope.Get<Button>("ConfirmationOkButton").Content));
        scope.Get<Button>("ConfirmationCancelButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await pending;
        Assert.False(scope.Get<ProgressBar>("CalibreSetupProgressBar").IsVisible);
        Assert.False(diagnostic.IsRepairing);
        scope.Window.PlatformDiagnostics.Remove(diagnostic);
        scope.Get<ToggleSwitch>("NetworkEnabledCheck").IsChecked = false;
    });

    [Fact]
    public Task CalibreCancellationButtonsAndNetworkRevocationStopActiveDownloads() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        foreach (var name in new[] { "OnboardingCancelCalibreButton", "CancelCalibreSetupButton", "CancelDiagnosticCalibreButton" })
        {
            using var cancellation = new CancellationTokenSource();
            scope.Set("_calibreSetupCancellation", cancellation);
            scope.Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(cancellation.IsCancellationRequested);
            scope.Set("_calibreSetupCancellation", null);
        }

        var network = scope.Get<ToggleSwitch>("NetworkEnabledCheck");
        network.IsChecked = true;
        using var active = new CancellationTokenSource();
        scope.Set("_calibreSetupCancellation", active);
        scope.Set("_calibreDownloading", true);
        network.IsChecked = false;
        Assert.True(active.IsCancellationRequested);
        scope.Set("_calibreDownloading", false);
        scope.Set("_calibreSetupCancellation", null);
    });
}
