using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MainWindowPassesRegisteredAppleProviderAndGatesButton(bool supported) => Run(async () =>
    {
        var provider = new CancelingAppleProvider(supported);
        await using var scope = await TestWindow.Create(appleSignInProvider: provider, initialAccountRegion: AccountRegion.International);
        Assert.Same(provider, scope.Field<IAppleSignInProvider>("_appleSignInProvider"));
        scope.Get<Button>("AccountNavigationButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => scope.Get<ContentControl>("AccountCenterHost").Content is AccountCenterView);
        var page = (AccountCenterView)scope.Get<ContentControl>("AccountCenterHost").Content!;
        await page.RefreshAsync();
        Assert.Equal(supported, page.FindControl<StackPanel>("AppleSignInPanel")!.IsVisible);
        page.FindControl<Button>("AppleSignInButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Render();
        Assert.Equal(supported ? 1 : 0, provider.Calls);
    });

    [Fact]
    public Task MainWindowWithoutProviderKeepsAppleEntryHidden() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        scope.Get<Button>("AccountNavigationButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => scope.Get<ContentControl>("AccountCenterHost").Content is AccountCenterView);
        var page = (AccountCenterView)scope.Get<ContentControl>("AccountCenterHost").Content!;
        await page.RefreshAsync();
        Assert.False(page.FindControl<StackPanel>("AppleSignInPanel")!.IsVisible);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AppleCancellationAndFailureNeverSubmitAccountRequest(bool fail) => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        using var handler = new MembershipHttpHandler();
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await accounts.SelectRegionAsync(AccountRegion.International);
        var provider = new CancelingAppleProvider(true, fail);
        var page = new AccountCenterView(accounts, new DeviceMembershipService(accounts), appleSignIn: provider);
        try
        {
            MountAccountCenter(scope, page);
            await Until(() => page.FindControl<StackPanel>("AppleSignInPanel")!.IsVisible);
            page.FindControl<Button>("AppleSignInButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => provider.Calls == 1 && page.FindControl<Button>("AppleSignInButton")!.IsEnabled);
            Assert.DoesNotContain("apple/login", handler.RequestedActions);
            Assert.False((await accounts.GetStatusAsync()).IsLoggedIn);
        }
        finally { UnmountAccountCenter(scope, page); }
    });

    [Fact]
    public Task AppleSignInButtonShowsOfficialIconAndSwitchesLabelWithMode() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        using var handler = new MembershipHttpHandler();
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await accounts.SelectRegionAsync(AccountRegion.International);
        var provider = new CancelingAppleProvider(true);
        var page = new AccountCenterView(accounts, new DeviceMembershipService(accounts),
            registrationAvailable: true, appleSignIn: provider);
        try
        {
            MountAccountCenter(scope, page);
            await Until(() => page.FindControl<StackPanel>("AppleSignInPanel")!.IsVisible);
            var icon = page.FindControl<Image>("AppleSignInIcon")!;
            var label = page.FindControl<TextBlock>("AppleSignInButtonText")!;
            Assert.NotNull(icon.Source);
            Assert.Equal(UiText.Get("通过 Apple 登录"), label.Text);

            page.FindControl<ComboBox>("ModeBox")!.SelectedIndex = 1;
            await Render();
            Assert.True(page.FindControl<StackPanel>("AppleSignInPanel")!.IsVisible);
            Assert.Equal(UiText.Get("通过 Apple 注册"), label.Text);

            page.FindControl<ComboBox>("ModeBox")!.SelectedIndex = 0;
            await Render();
            Assert.Equal(UiText.Get("通过 Apple 登录"), label.Text);
        }
        finally { UnmountAccountCenter(scope, page); }
    });

    private sealed class CancelingAppleProvider(bool supported, bool fail = false) : IAppleSignInProvider
    {
        public bool IsSupported => supported;
        public int Calls { get; private set; }
        public Task<AppleSignInCredential?> SignInAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return fail ? Task.FromException<AppleSignInCredential?>(new InvalidOperationException("fictional.authorization.failure"))
                : Task.FromResult<AppleSignInCredential?>(null);
        }
    }
}
