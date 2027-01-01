using System.Reflection;
using Avalonia.Automation;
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
    [InlineData(false)]
    [InlineData(true)]
    public Task FullBetaInvitationPrecedesBothFormsAndReturnsToLibrary(bool appleSupported) => Run(async () =>
    {
        var apple = new CancelingAppleProvider(appleSupported);
        await using var scope = await TestWindow.Create(appleSignInProvider: apple, initialAccountRegion: AccountRegion.International);
        scope.Get<Button>("AccountNavigationButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var host = scope.Get<ContentControl>("AccountCenterHost");
        await Until(() => host.Content is AccountCenterView && host.IsVisible);
        var page = Assert.IsType<AccountCenterView>(host.Content);
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
        page.ForceBetaUiForTest = true;
        await page.RefreshAsync();
        var local = Get<Button>("ContinueLocalReadingButton");
        foreach (var mode in new[] { 0, 1 })
        {
            Get<ComboBox>("ModeBox").SelectedIndex = mode;
            await Render();
            var notice = Get<Border>("RegistrationNoticeBorder");
            Assert.True(notice.IsVisible);
            Assert.Same(notice, Get<StackPanel>("SignInPanel").Children[0]);
            Assert.Equal(UiText.Get("账号仅向受邀用户开放，无需登录即可本地阅读。"), Get<TextBlock>("RegistrationNoticeText").Text);
            Assert.True(local.IsVisible && local.IsEnabled);
            Assert.Equal(local.Content, AutomationProperties.GetName(local));
            Assert.Equal(appleSupported, Get<TextBlock>("AppleInvitationHint").IsVisible);
            Assert.False(Get<TextBlock>("AppleSignInHint").IsVisible);
            Assert.True(Get<Button>("SubmitButton").IsEnabled);
        }
        Get<TextBox>("PasswordBox").Text = MembershipHttpHandler.Password;
        local.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(host.IsVisible);
        Assert.True(scope.Get<Grid>("LibraryWorkspace").IsVisible);
        Assert.Equal("", Get<TextBox>("PasswordBox").Text);
        Assert.Equal(0, apple.Calls);
    });

    [Fact]
    public Task FullBetaInvitationIsHiddenWhileResettingPasswordAndAfterSigningIn() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        using var handler = new MembershipHttpHandler();
        using var http = new HttpClient(handler);
        using var service = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await service.SelectRegionAsync(AccountRegion.International);
        var page = new AccountCenterView(service) { ForceBetaUiForTest = true };
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
        void Click(string name) => Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            MountAccountCenter(scope, page);
            await Until(() => Get<Button>("SubmitButton").IsEnabled);
            Get<TextBox>("UsernameBox").Text = handler.User.Username;
            Click("ForgotPasswordButton");
            await Until(() => Get<StackPanel>("ResetPanel").IsVisible && Get<StackPanel>("SignInPanel").IsEnabled);
            Assert.False(Get<Border>("RegistrationNoticeBorder").IsVisible);
            Assert.False(Get<Button>("ContinueLocalReadingButton").IsVisible);
            Click("ResetCancelButton");
            Assert.True(Get<Border>("RegistrationNoticeBorder").IsVisible);
            Get<TextBox>("PasswordBox").Text = MembershipHttpHandler.Password;
            Click("SubmitButton");
            await Until(() => Get<StackPanel>("AccountPanel").IsVisible);
            Assert.False(Get<Border>("RegistrationNoticeBorder").IsVisible);
            Assert.False(Get<Button>("ContinueLocalReadingButton").IsVisible);
        }
        finally { UnmountAccountCenter(scope, page); }
    });

    [Fact]
    public Task OpeningAccountCenterWithSavedChinaRegionShowsUnavailableDialog() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        scope.Get<Button>("AccountNavigationButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => scope.Get<Control>("MessageOverlay").IsVisible);
        Assert.Contains("中国区账号暂未上线", scope.Get<TextBlock>("MessageTitleText").Text);
        var page = Assert.IsType<AccountCenterView>(scope.Get<ContentControl>("AccountCenterHost").Content);
        Assert.Equal((int)AccountRegion.China, page.FindControl<ComboBox>("RegionBox")!.SelectedIndex);
        Assert.False(page.FindControl<TextBox>("UsernameBox")!.IsEnabled);
        Assert.Equal(UiText.Get("暂未上线"), page.FindControl<Button>("SubmitButton")!.Content);
        scope.Get<Button>("MessageOkButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    });

    [Fact]
    public Task InlineRegistrationBackAndRegionSwitchClearPendingWithoutChangingPage() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        using var handler = new AccountHttpHandler();
        using var http = new HttpClient(handler);
        using var service = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await service.SelectRegionAsync(AccountRegion.International);
        var page = new AccountCenterView(service, showNoticeDialog: (_, _) => Task.CompletedTask) { ForceBetaUiForTest = true };
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
        void Click(string name) => Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var progress = (AccountRegistrationProgress)typeof(AccountCenterView).GetField("_registration", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
        try
        {
            MountAccountCenter(scope, page);
            await Until(() => Get<Button>("SubmitButton").IsEnabled);
            Get<ComboBox>("ModeBox").SelectedIndex = 1;
            Get<TextBox>("RegistrationEmailBox").Text = "reader@example.invalid";
            Get<TextBox>("UsernameBox").Text = AccountHttpHandler.TestUsername;
            Get<TextBox>("PasswordBox").Text = AccountHttpHandler.TestPassword;
            Get<TextBox>("ConfirmPasswordBox").Text = AccountHttpHandler.TestPassword;
            Click("RegistrationResendButton");
            await Until(() => progress.Pending is not null && Get<Button>("SubmitButton").IsEnabled);
            Assert.Equal(UiText.Get("验证并完成注册"), AutomationProperties.GetName(Get<Button>("SubmitButton")));
            Assert.True(Get<TextBox>("RegistrationCodeBox").IsFocused);
            var requests = handler.RequestCount;
            var resendAt = progress.ResendAt;
            Click("RegistrationBackButton");
            Assert.Null(progress.Pending);
            Assert.Equal(resendAt, progress.ResendAt);
            Assert.False(Get<Button>("RegistrationResendButton").IsEnabled);
            Assert.False(Get<Button>("RegistrationBackButton").IsVisible);
            Assert.Equal(UiText.Get("注册"), Get<Button>("SubmitButton").Content);
            Assert.Equal(AccountHttpHandler.TestPassword, Get<TextBox>("PasswordBox").Text);
            Assert.True(Get<TextBox>("RegistrationEmailBox").IsFocused);
            Assert.Same(page, scope.Get<ContentControl>("AccountCenterHost").Content);
            Assert.Equal(requests, handler.RequestCount);

            Get<ComboBox>("RegionBox").SelectedIndex = (int)AccountRegion.China;
            await Until(() => Get<Button>("SubmitButton").IsEnabled);
            Assert.False(Get<Border>("RegistrationNoticeBorder").IsVisible);
            Assert.False(Get<Button>("ContinueLocalReadingButton").IsVisible);
            Assert.Null(progress.Pending);
            Assert.Equal(default, progress.ResendAt);
            Assert.Equal("", Get<TextBox>("PasswordBox").Text);
            Assert.Equal("", Get<TextBox>("RegistrationEmailBox").Text);
            Assert.Equal(1, Get<ComboBox>("ModeBox").SelectedIndex);
            Get<ComboBox>("RegionBox").SelectedIndex = (int)AccountRegion.International;
            await Until(() => Get<TextBox>("RegistrationEmailBox").IsEnabled);
            Assert.True(Get<Button>("RegistrationResendButton").IsEnabled);
            Assert.False(Get<TextBlock>("RegistrationCountdownText").IsVisible);
            Assert.Equal(UiText.Get("注册"), Get<Button>("SubmitButton").Content);
            Assert.Equal(requests, handler.RequestCount);
        }
        finally { UnmountAccountCenter(scope, page); }
    });

    [Fact]
    public Task FailedRegionConfigurationRestoresActualRegionAndKeepsSpecificError() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        using var handler = new AccountHttpHandler();
        using var http = new HttpClient(handler);
        var rejectChina = false;
        using var service = new AccountService(scope.Paths, new AccountTestProtector(), http,
            defaultServerUrl: region => region == AccountRegion.China && rejectChina
                ? throw new InvalidOperationException("账号服务器地址配置无效。")
                : AccountServerEndpoints.LocalDevelopmentServerUrl(region));
        await service.SelectRegionAsync(AccountRegion.International);
        rejectChina = true;
        var notices = 0;
        var page = new AccountCenterView(service, showNoticeDialog: (_, _) => { notices++; return Task.CompletedTask; });
        try
        {
            MountAccountCenter(scope, page);
            await Until(() => page.FindControl<Button>("SubmitButton")!.IsEnabled);
            page.FindControl<ComboBox>("RegionBox")!.SelectedIndex = (int)AccountRegion.China;
            await Until(() => notices == 1);
            Assert.Equal((int)AccountRegion.International, page.FindControl<ComboBox>("RegionBox")!.SelectedIndex);
            Assert.Contains("账号服务器地址配置无效", page.FindControl<TextBlock>("StatusText")!.Text);
            Assert.DoesNotContain("暂未上线", page.FindControl<TextBlock>("AccountPageSubtitle")!.Text);
            Assert.Equal(AccountRegion.International, (await service.GetStatusAsync()).Region);
            Assert.Equal(0, handler.RequestCount);
        }
        finally { UnmountAccountCenter(scope, page); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InternationalNetworkFailureNeverReportsAuthenticationSuccess(bool register) => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        using var handler = new OfflineAccountHandler();
        using var http = new HttpClient(handler);
        using var service = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await service.SelectRegionAsync(AccountRegion.International);
        var page = new AccountCenterView(service);
        try
        {
            MountAccountCenter(scope, page);
            await Until(() => page.FindControl<Button>("SubmitButton")!.IsEnabled);
            page.FindControl<ComboBox>("ModeBox")!.SelectedIndex = register ? 1 : 0;
            page.FindControl<TextBox>("UsernameBox")!.Text = AccountHttpHandler.TestUsername;
            page.FindControl<TextBox>("RegistrationEmailBox")!.Text = "reader@example.invalid";
            page.FindControl<TextBox>("PasswordBox")!.Text = AccountHttpHandler.TestPassword;
            page.FindControl<TextBox>("ConfirmPasswordBox")!.Text = AccountHttpHandler.TestPassword;
            page.FindControl<Button>("SubmitButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => page.FindControl<Button>("SubmitButton")!.IsEnabled && handler.Calls > 0);
            Assert.Equal(UiText.Get("无法连接账号服务，请检查服务地址和网络。"), page.FindControl<TextBlock>("StatusText")!.Text);
            Assert.Contains("accountStatusError", page.FindControl<TextBlock>("StatusText")!.Classes);
            Assert.False((await service.GetStatusAsync()).IsLoggedIn);
            Assert.False(page.FindControl<StackPanel>("AccountPanel")!.IsVisible);
            Assert.False(page.FindControl<TextBlock>("RegistrationCountdownText")!.IsVisible);
        }
        finally { UnmountAccountCenter(scope, page); }
    });

    private sealed class OfflineAccountHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            throw new HttpRequestException("account.network.offline");
        }
    }
}
