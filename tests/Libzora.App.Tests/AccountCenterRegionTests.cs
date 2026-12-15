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
        var page = new AccountCenterView(service, showNoticeDialog: (_, _) => Task.CompletedTask);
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
