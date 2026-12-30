using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.ApplicationServices;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile.Views;
using Libzora.TestFixtures;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Libzora.Mobile.Tests;

[Collection("Mobile UI")]
public sealed partial class AccountAndReadingDataTests(MobileUiSession session)
{
    [Fact]
    public async Task SignedOutDeviceChecksStayOfflineUntilExplicitSignIn()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var paths = new AppPaths(root.FullName);
            paths.EnsureDirectories();
            using var transport = new OfflineTransport();
            using var http = new HttpClient(transport);
            using var accounts = new AccountService(paths, new TestProtector(), http);
            using var monitor = new AccountDeviceMonitor(accounts, paths);
            var state = await accounts.GetStatusAsync();
            Assert.False(state.IsLoggedIn);
            Assert.False(await monitor.CheckIfDueAsync());
            Assert.Equal(0, transport.Requests);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                accounts.SignInAsync(state.ServerUrl, AccountHttpHandler.TestUsername, AccountHttpHandler.TestPassword));
            Assert.Contains("网络", error.Message);
            Assert.Equal(1, transport.Requests);
            Assert.False(await monitor.CheckIfDueAsync());
            Assert.Equal(1, transport.Requests);
        }
        finally { root.Delete(true); }
    }

    private sealed class OfflineTransport : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            throw new HttpRequestException(HttpRequestError.ConnectionError);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task NativeRootDoesNotConstructASecondShelfOrAcceptConsent(bool native) => session.Session.Dispatch(() =>
    {
        var root = Path.Combine(Path.GetTempPath(), "libzora-mobile-shell-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            paths.EnsureDirectories();
            var services = Services(paths, new TestProtector()) with { UsesNativeRoot = native };
            using var modules = MobileComposition.Create(services);
            var preferences = new MobilePreferencesStore(modules.Paths);
            var shell = new MobileShell(modules, services, preferences);
            if (native) Assert.Null(shell.CurrentPage);
            else Assert.IsType<LibraryPage>(shell.CurrentPage);
            Assert.False(preferences.Current.OnboardingAccepted);
            return Task.FromResult(true);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }, CancellationToken.None);

    [Theory]
    [InlineData(null)]
    [InlineData(AccountRegion.China)]
    [InlineData(AccountRegion.International)]
    public Task RegionButtonsUseSavedSelectionOrInternationalDefault(AccountRegion? savedRegion) => session.Session.Dispatch(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "libzora-mobile-default-region-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var protector = new TestProtector();
        paths.EnsureDirectories();
        var sessionPath = Path.Combine(paths.Data, "account-session.json");
        if (savedRegion is { } saved)
            await File.WriteAllTextAsync(sessionPath, $"{{\"activeRegion\":{(int)saved}}}");
        using var accounts = new AccountService(paths, protector);
        var services = Services(paths, protector);
        using var modules = MobileComposition.Create(services);
        var shell = new MobileShell(modules, services, new MobilePreferencesStore(paths));
        var page = new AccountPage(accounts, shell, showNoticeDialog: (_, _) => Task.CompletedTask);
        var window = new Window { Width = 411, Height = 880, Content = page };
        try
        {
            window.Show();
            await Until(() => page.FindControl<Button>("SubmitButton")!.IsEnabled);
            var expected = savedRegion ?? AccountRegion.International;
            Assert.Equal(expected, modules.DataRegion);
            Assert.Equal(expected == AccountRegion.China, page.FindControl<Button>("ChinaRegionButton")!.Classes.Contains("on"));
            Assert.Equal(expected == AccountRegion.International, page.FindControl<Button>("InternationalRegionButton")!.Classes.Contains("on"));
            Assert.Equal(AccountRegions.DefaultServerUrl(expected), page.FindControl<TextBox>("ServerUrlBox")!.Text);
            Assert.Equal(expected == AccountRegion.International, page.FindControl<TextBox>("UsernameBox")!.IsEnabled);
            if (savedRegion is { } original)
                Assert.Equal($"{{\"activeRegion\":{(int)original}}}", await File.ReadAllTextAsync(sessionPath));
            else Assert.False(File.Exists(sessionPath));
        }
        finally
        {
            page.OnClosed(); window.Close(); SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task RegionButtonsKeepIndependentLoginsAndClearPasswordFields() => session.Session.Dispatch(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "libzora-mobile-regions-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var protector = new TestProtector();
        using var handler = new AccountHttpHandler();
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(paths, protector, http, dataRegion: AccountRegion.China, enforceRegionalAvailability: false);
        await accounts.SelectRegionAsync(AccountRegion.China);
        var services = Services(paths, protector);
        using var modules = MobileComposition.Create(services);
        var shell = new MobileShell(modules, services, new MobilePreferencesStore(paths));
        var notices = new List<(string Title, string Message)>();
        var page = new AccountPage(accounts, shell, showNoticeDialog: (title, message) => { notices.Add((title, message)); return Task.CompletedTask; });
        var window = new Window { Width = 411, Height = 880, Content = page };
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
        try
        {
            window.Show();
            await Until(() => Get<Button>("SubmitButton").IsEnabled && notices.Count == 1);
            Assert.Contains("中国区账号暂未上线", notices[0].Title);
            Get<TextBox>("PasswordBox").Text = "fictional-draft-password";
            Click(Get<Button>("InternationalRegionButton"));
            await Until(() => Get<Button>("SubmitButton").IsEnabled && Get<Button>("InternationalRegionButton").Classes.Contains("on"));
            Assert.Equal("", Get<TextBox>("PasswordBox").Text);
            Assert.Equal(AccountRegions.DefaultServerUrl(AccountRegion.International), Get<TextBox>("ServerUrlBox").Text);
            Assert.True(Get<TextBlock>("RestartText").IsVisible);
            Click(Get<Button>("RegisterModeButton"));
            await Register();
            var foreign = (await accounts.GetStatusAsync()).User;
            Assert.Equal(AccountRegion.International, handler.LastRequestRegion);
            // Existing China session created out-of-band remains isolated from International sign-out.
            await accounts.SelectRegionAsync(AccountRegion.China);
            var chinaPending = await accounts.BeginRegistrationAsync(AccountRegions.DefaultServerUrl(AccountRegion.China),
                AccountHttpHandler.TestUsername, AccountHttpHandler.TestPassword, "reader@example.invalid", AccountHttpHandler.TestPassword);
            var chinese = (await accounts.ConfirmRegistrationAsync(chinaPending.RegistrationId, AccountHttpHandler.RegistrationCode)).User;
            Assert.NotEqual(chinese, foreign);
            await accounts.SelectRegionAsync(AccountRegion.International);
            Click(Get<Button>("ChinaRegionButton"));
            await Until(() => Get<StackPanel>("AccountPanel").IsVisible && Get<Button>("SignOutButton").IsEnabled);
            Assert.False(Get<TextBlock>("RestartText").IsVisible);
            Assert.Equal(AccountRegions.DefaultServerUrl(AccountRegion.China), Get<TextBox>("ServerUrlBox").Text);
            Assert.Equal(chinese, (await accounts.GetStatusAsync()).User);
            Click(Get<Button>("InternationalRegionButton"));
            await Until(() => Get<Button>("SignOutButton").IsEnabled && Get<Button>("InternationalRegionButton").Classes.Contains("on"));
            Assert.Equal(foreign, (await accounts.GetStatusAsync()).User);
            Click(Get<Button>("SignOutButton"));
            await Until(() => Get<StackPanel>("SignInPanel").IsVisible && Get<Button>("SubmitButton").IsEnabled);
            Click(Get<Button>("ChinaRegionButton"));
            await Until(() => Get<StackPanel>("AccountPanel").IsVisible && Get<Button>("SignOutButton").IsEnabled);
            Assert.Equal(chinese, (await accounts.GetStatusAsync()).User);
        }
        finally
        {
            page.OnClosed(); window.Close(); SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        async Task Register()
        {
            Get<TextBox>("UsernameBox").Text = AccountHttpHandler.TestUsername;
            Get<TextBox>("RegistrationEmailBox").Text = "reader@example.invalid";
            Get<TextBox>("PasswordBox").Text = AccountHttpHandler.TestPassword;
            Get<TextBox>("ConfirmPasswordBox").Text = AccountHttpHandler.TestPassword;
            Click(Get<Button>("SubmitButton"));
            await Until(() => Get<StackPanel>("RegistrationCodePanel").IsVisible && Get<Button>("RegistrationConfirmButton").IsEnabled);
            Assert.False((await accounts.GetStatusAsync()).IsLoggedIn);
            Get<TextBox>("RegistrationCodeBox").Text = AccountHttpHandler.RegistrationCode;
            Click(Get<Button>("RegistrationConfirmButton"));
            await Until(() => Get<StackPanel>("AccountPanel").IsVisible && Get<Button>("SignOutButton").IsEnabled);
        }
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task RegisterChecksConfirmationThenShowsAccountAndLogoutRestoresTheForm() => session.Session.Dispatch(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "libzora-mobile-account-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var protector = new TestProtector();
        using var handler = new AccountHttpHandler();
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(paths, protector, http);
        var services = Services(paths, protector);
        using var modules = MobileComposition.Create(services);
        var shell = new MobileShell(modules, services, new MobilePreferencesStore(paths));
        var page = new AccountPage(accounts, shell, registrationAvailable: true);
        var window = new Window { Width = 411, Height = 880, Content = page };
        try
        {
            window.Show();
            T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
            await Until(() => Get<Button>("SubmitButton").IsEnabled);
            Click(Get<Button>("RegisterModeButton"));
            Assert.True(Get<StackPanel>("ConfirmPasswordPanel").IsVisible);
            Assert.True(Get<StackPanel>("RegistrationEmailPanel").IsVisible);
            Get<TextBox>("UsernameBox").Text = AccountHttpHandler.TestUsername;
            Get<TextBox>("RegistrationEmailBox").Text = "reader@example.invalid";
            Get<TextBox>("PasswordBox").Text = AccountHttpHandler.TestPassword;
            Get<TextBox>("ConfirmPasswordBox").Text = "fictional-mismatch";
            Click(Get<Button>("SubmitButton"));
            Assert.Contains("密码不一致", Get<TextBlock>("StatusText").Text);
            Assert.Equal(0, handler.CredentialRequests);
            Get<TextBox>("ConfirmPasswordBox").Text = AccountHttpHandler.TestPassword;
            Click(Get<Button>("SubmitButton"));
            await Until(() => Get<StackPanel>("RegistrationCodePanel").IsVisible && Get<Button>("RegistrationConfirmButton").IsEnabled);
            Assert.False((await accounts.GetStatusAsync()).IsLoggedIn);
            Assert.False(Get<Button>("RegistrationResendButton").IsEnabled);
            Get<TextBox>("RegistrationCodeBox").Text = AccountHttpHandler.RegistrationCode;
            Click(Get<Button>("RegistrationConfirmButton"));
            await Until(() => Get<StackPanel>("AccountPanel").IsVisible);
            Assert.Equal(AccountHttpHandler.TestUsername, Get<TextBlock>("UsernameText").Text);
            Assert.Equal("", Get<TextBox>("PasswordBox").Text);
            Assert.Equal("", Get<TextBox>("ConfirmPasswordBox").Text);
            Assert.False(Get<StackPanel>("SignInPanel").IsVisible);
            using var restored = new AccountService(paths, protector, http);
            Assert.True((await restored.GetStatusAsync(true)).IsLoggedIn);
            Click(Get<Button>("SignOutButton"));
            await Until(() => Get<StackPanel>("SignInPanel").IsVisible);
            Assert.True(handler.Revoked);
            Assert.False((await accounts.GetStatusAsync()).IsLoggedIn);
        }
        finally
        {
            page.OnClosed(); window.Close(); SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task RegistrationShowsUnavailableNoticeAndDoesNotSendCredentials() => session.Session.Dispatch(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "libzora-mobile-register-closed-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var protector = new TestProtector();
        using var handler = new AccountHttpHandler();
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(paths, protector, http);
        var services = Services(paths, protector);
        using var modules = MobileComposition.Create(services);
        var shell = new MobileShell(modules, services, new MobilePreferencesStore(paths));
        var page = new AccountPage(accounts, shell, registrationAvailable: false);
        var window = new Window { Width = 411, Height = 880, Content = page };
        try
        {
            window.Show();
            T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
            await Until(() => Get<Button>("SubmitButton").IsEnabled);
            Click(Get<Button>("RegisterModeButton"));
            Assert.True(Get<Border>("RegistrationNoticeBorder").IsVisible);
            Assert.False(Get<Button>("SubmitButton").IsEnabled);
            Assert.Contains("注册暂未上线", Get<Button>("SubmitButton").Content!.ToString());
            Get<TextBox>("UsernameBox").Text = AccountHttpHandler.TestUsername;
            Get<TextBox>("RegistrationEmailBox").Text = "reader@example.invalid";
            Get<TextBox>("PasswordBox").Text = AccountHttpHandler.TestPassword;
            Get<TextBox>("ConfirmPasswordBox").Text = AccountHttpHandler.TestPassword;
            Click(Get<Button>("SubmitButton"));
            Assert.Contains("注册暂未上线", Get<TextBlock>("StatusText").Text);
            Assert.Equal(0, handler.CredentialRequests);
            Assert.True(Get<StackPanel>("SignInPanel").IsVisible);
        }
        finally
        {
            page.OnClosed(); window.Close(); SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task DefaultAccountPageFollowsRegionAvailabilityForChinaAndInternational() => session.Session.Dispatch(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "libzora-mobile-region-gating-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var protector = new TestProtector();
        using var handler = new AccountHttpHandler();
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(paths, protector, http);
        var services = Services(paths, protector);
        using var modules = MobileComposition.Create(services);
        var shell = new MobileShell(modules, services, new MobilePreferencesStore(paths));
        var notices = new List<(string Title, string Message)>();
        var page = new AccountPage(accounts, shell, showNoticeDialog: (title, message) => { notices.Add((title, message)); return Task.CompletedTask; });
        var window = new Window { Width = 411, Height = 880, Content = page };
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
        try
        {
            window.Show();
            await Until(() => Get<Button>("SubmitButton").IsEnabled);
            Assert.Empty(notices);
            Assert.Contains("on", Get<Button>("InternationalRegionButton").Classes);
            Assert.False(Get<Border>("RegistrationNoticeBorder").IsVisible);
            Assert.True(Get<Button>("ForgotPasswordButton").IsVisible);

            // Switch to China: notice dialog opens, auth inputs disable, submit shows "暂未上线" and blocks requests.
            Click(Get<Button>("ChinaRegionButton"));
            await Until(() => notices.Count == 1 && Get<Button>("SubmitButton").IsEnabled);
            Assert.Contains("中国区账号暂未上线", notices[0].Title);
            Assert.True(Get<Border>("RegistrationNoticeBorder").IsVisible);
            Assert.Contains("中国区账号注册与登录功能暂未上线", Get<TextBlock>("RegistrationNoticeText").Text);
            Assert.False(Get<TextBox>("UsernameBox").IsEnabled);
            Assert.False(Get<TextBox>("PasswordBox").IsEnabled);
            Assert.False(Get<Button>("ForgotPasswordButton").IsVisible);
            Assert.Equal(UiText.Get("暂未上线"), Get<Button>("SubmitButton").Content);

            Click(Get<Button>("SubmitButton"));
            Assert.Equal(2, notices.Count);
            Click(Get<Button>("RegisterModeButton"));
            Assert.Equal(3, notices.Count);
            Click(Get<Button>("SubmitButton"));
            Assert.Equal(4, notices.Count);
            Assert.Equal(0, handler.RequestCount);
            Assert.False((await accounts.GetStatusAsync()).IsLoggedIn);

            // Switch back to International: registration works without any development override.
            Click(Get<Button>("InternationalRegionButton"));
            await Until(() => Get<TextBox>("UsernameBox").IsEnabled && Get<Button>("SubmitButton").IsEnabled);
            Assert.False(Get<Border>("RegistrationNoticeBorder").IsVisible);
            Assert.Equal(UiText.Get("发送注册验证码"), Get<Button>("SubmitButton").Content);

            Get<TextBox>("UsernameBox").Text = AccountHttpHandler.TestUsername;
            Get<TextBox>("RegistrationEmailBox").Text = "intl@example.invalid";
            Get<TextBox>("PasswordBox").Text = AccountHttpHandler.TestPassword;
            Get<TextBox>("ConfirmPasswordBox").Text = AccountHttpHandler.TestPassword;
            Click(Get<Button>("SubmitButton"));
            await Until(() => Get<StackPanel>("RegistrationCodePanel").IsVisible && Get<Button>("RegistrationConfirmButton").IsEnabled);
            Get<TextBox>("RegistrationCodeBox").Text = AccountHttpHandler.RegistrationCode;
            Click(Get<Button>("RegistrationConfirmButton"));
            await Until(() => Get<StackPanel>("AccountPanel").IsVisible && Get<Button>("SignOutButton").IsEnabled);
            Assert.Equal(AccountRegion.International, (await accounts.GetStatusAsync()).Region);
            Assert.Equal("intl@example.invalid", (await accounts.GetStatusAsync()).User!.Email);
        }
        finally
        {
            page.OnClosed(); window.Close(); SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task WrongPasswordKeepsTheLoginFormAndShowsAnError() => session.Session.Dispatch(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "libzora-mobile-login-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var protector = new TestProtector();
        using var http = new HttpClient(new AccountHttpHandler());
        using var accounts = new AccountService(paths, protector, http);
        var services = Services(paths, protector);
        using var modules = MobileComposition.Create(services);
        var shell = new MobileShell(modules, services, new MobilePreferencesStore(paths));
        var page = new AccountPage(accounts, shell);
        var window = new Window { Width = 411, Height = 880, Content = page };
        try
        {
            window.Show();
            await Until(() => page.FindControl<Button>("SubmitButton")!.IsEnabled);
            page.FindControl<TextBox>("UsernameBox")!.Text = AccountHttpHandler.TestUsername;
            page.FindControl<TextBox>("PasswordBox")!.Text = "fictional-wrong-password";
            Click(page.FindControl<Button>("SubmitButton")!);
            await Until(() => page.FindControl<TextBlock>("StatusText")!.Text == "用户名、邮箱或密码错误。");
            Assert.True(page.FindControl<StackPanel>("SignInPanel")!.IsVisible);
            Assert.False((await accounts.GetStatusAsync()).IsLoggedIn);
            Assert.Equal("", page.FindControl<TextBox>("PasswordBox")!.Text);
        }
        finally
        {
            page.OnClosed(); window.Close(); SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task MembershipPageManagesDevicesRightsRefreshAndDailyInvalidation() => session.Session.Dispatch(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "libzora-mobile-membership-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root); var protector = new TestProtector();
        using var handler = new MembershipHttpHandler(); using var http = new HttpClient(handler);
        using var accounts = new AccountService(paths, protector, http);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, handler.User.Username, MembershipHttpHandler.Password, email: handler.User.Email);
        var services = Services(paths, protector); using var modules = MobileComposition.Create(services);
        var confirmations = 0;
        var shell = new MobileShell(modules, services, new MobilePreferencesStore(paths))
            { NativeConfirmation = (_, _, _) => { confirmations++; return Task.FromResult(true); } };
        var page = new AccountPage(accounts, shell, new DeviceMembershipService(accounts));
        var window = new Window { Width = 411, Height = 880, Content = page };
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
        try
        {
            window.Show();
            await Until(() => Get<StackPanel>("DeviceListPanel").Children.Count == 2 && Get<StackPanel>("MembershipPanel").IsEnabled);
            Assert.Contains("买断订阅", Get<TextBlock>("MembershipSummary").Text);
            Assert.Contains("已登录 2/6 台", Get<TextBlock>("MembershipSummary").Text);
            var kick = Get<StackPanel>("DeviceListPanel").Children.OfType<StackPanel>().SelectMany(row => row.Children).OfType<Button>()
                .Single(button => button.Tag is Guid id && id == handler.OtherDeviceId);
            Click(kick);
            await Until(() => Get<StackPanel>("DeviceListPanel").Children.Count == 1 && Get<StackPanel>("MembershipPanel").IsEnabled);
            Assert.Equal(1, confirmations); Assert.True((await accounts.GetStatusAsync()).IsLoggedIn);
            var checks = handler.DeviceStatusChecks;
            Click(Get<Button>("LifetimeRightsButton"));
            await Until(() => handler.DeviceStatusChecks > checks && Get<StackPanel>("MembershipPanel").IsEnabled);
            AssertNoRetiredMemberControls(page);
            AssertNoRetiredMemberRequests(handler);
            using var monitor = new AccountDeviceMonitor(accounts, paths); handler.Revoked = true;
            await monitor.CheckIfDueAsync(); await Until(() => Get<StackPanel>("SignInPanel").IsVisible);
            Assert.Contains("重新登录", Get<TextBlock>("StatusText").Text); Assert.False(Get<StackPanel>("MembershipPanel").IsVisible);
        }
        finally { page.OnClosed(); window.Close(); SqliteConnection.ClearAllPools(); if (Directory.Exists(root)) Directory.Delete(root, true); }
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task ReadingPeriodButtonsChangeTheChartAndPreserveTheOverview() => session.Session.Dispatch(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "libzora-mobile-periods-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var services = Services(paths, new TestProtector());
        using var modules = MobileComposition.Create(services);
        await modules.Library.Books.InitializeAsync();
        await modules.Reader.Data.InitializeAsync();
        var book = Guid.NewGuid();
        var file = Guid.NewGuid();
        await modules.Reader.Data.AddReadingTimeAsync(book, file, 120, 10, 0, 1);
        await modules.Reader.Data.RecordReadingWordsAsync(book, file, 123_000, 0);
        await modules.Reader.Data.RecordReadingWordsAsync(book, file, 400, 60_000);
        var shell = new MobileShell(modules, services, new MobilePreferencesStore(paths));
        var window = new Window { Width = 411, Height = 880, Content = shell };
        try
        {
            window.Show(); shell.ShowReadingData();
            var page = Assert.IsType<ReadingDataPage>(shell.CurrentPage);
            T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
            await Until(() => Get<ItemsControl>("DaysChart").Items.Count == 7);
            var overview = Get<TextBlock>("HeroDetailText").Text;
            Assert.Equal("12.34w 字", Get<TextBlock>("TotalWordsText").Text);
            Assert.Equal("400 字/分钟", Get<TextBlock>("AverageSpeedText").Text);
            Assert.Null(page.FindControl<Button>("Range14"));
            Click(Get<Button>("RangeYear"));
            var bars = Get<ItemsControl>("DaysChart").Items.Cast<ReadingDayBar>().ToArray();
            Assert.Equal(12, bars.Length);
            Assert.Equal(120, bars.Sum(bar => bar.Seconds));
            Assert.Contains("on", Get<Button>("RangeYear").Classes);
            Assert.Equal(overview, Get<TextBlock>("HeroDetailText").Text);
            Assert.Equal("12.34w 字", Get<TextBlock>("TotalWordsText").Text);
            Assert.Equal("400 字/分钟", Get<TextBlock>("AverageSpeedText").Text);
            Click(Get<Button>("RangeMonth"));
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            Assert.Equal(DateTime.DaysInMonth(today.Year, today.Month), Get<ItemsControl>("DaysChart").Items.Count);
            Click(Get<Button>("RangeWeek"));
            Assert.Equal(7, Get<ItemsControl>("DaysChart").Items.Count);
            Assert.DoesNotContain("on", Get<Button>("RangeYear").Classes);
        }
        finally
        {
            window.Close(); await Task.Delay(100); SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task MobileRightsRefreshOnlyUsesServerGrantsAndKeepsRegionsSeparate() => session.Session.Dispatch(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "libzora-mobile-rights-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root); var protector = new TestProtector();
        using var handler = new MembershipHttpHandler { LifetimeFeatures = false }; using var http = new HttpClient(handler);
        using var accounts = new AccountService(paths, protector, http);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, handler.User.Username, MembershipHttpHandler.Password);
        var services = Services(paths, protector); using var modules = MobileComposition.Create(services);
        var shell = new MobileShell(modules, services, new MobilePreferencesStore(paths));
        var page = new AccountPage(accounts, shell, new DeviceMembershipService(accounts));
        var window = new Window { Width = 411, Height = 880, Content = page };
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
        try
        {
            window.Show(); await Until(() => Get<StackPanel>("DeviceListPanel").Children.Count == 2 && Get<StackPanel>("MembershipPanel").IsEnabled);
            AssertNoRetiredMemberControls(page);
            Assert.Contains("Free", Get<TextBlock>("MembershipSummary").Text);
            var checks = handler.DeviceStatusChecks;
            Click(Get<Button>("LifetimeRightsButton"));
            await Until(() => handler.DeviceStatusChecks > checks && Get<StackPanel>("MembershipPanel").IsEnabled);
            Assert.False(handler.LifetimeFeatures);
            Assert.Contains("Free", Get<TextBlock>("MembershipSummary").Text);
            Assert.Null(handler.TrialClaimedAt);

            // A fictional protected server grant is the only source of permanent rights.
            handler.LifetimeFeatures = true;
            checks = handler.DeviceStatusChecks;
            Click(Get<Button>("LifetimeRightsButton"));
            await Until(() => handler.DeviceStatusChecks > checks && Get<StackPanel>("MembershipPanel").IsEnabled);
            Assert.Contains("买断订阅", Get<TextBlock>("MembershipSummary").Text);
            Assert.DoesNotContain("Plus", Get<TextBlock>("MembershipSummary").Text);
            AssertNoRetiredMemberRequests(handler);

            handler.LifetimeFeatures = false;
            checks = handler.DeviceStatusChecks;
            Click(Get<Button>("LifetimeRightsButton"));
            await Until(() => handler.DeviceStatusChecks > checks && Get<StackPanel>("MembershipPanel").IsEnabled);
            Assert.Contains("Free", Get<TextBlock>("MembershipSummary").Text);
            Assert.True((await accounts.GetStatusAsync()).IsLoggedIn);
            Click(Get<Button>("SignOutButton"));
            await Until(() => Get<StackPanel>("SignInPanel").IsVisible && Get<Button>("SubmitButton").IsEnabled);
            Click(Get<Button>("InternationalRegionButton"));
            await Until(() => Get<Button>("SubmitButton").IsEnabled && (Get<TextBlock>("PlansRegionText").Text?.Contains("国际区") == true));
            Assert.False(Get<StackPanel>("MembershipPanel").IsVisible);
            Assert.False((await accounts.GetStatusAsync()).IsLoggedIn);
            Assert.Equal(AccountRegion.International, (await accounts.GetStatusAsync()).Region);
            AssertNoRetiredMemberControls(page);
            AssertNoRetiredMemberRequests(handler);
        }
        finally { page.OnClosed(); window.Close(); SqliteConnection.ClearAllPools(); if (Directory.Exists(root)) Directory.Delete(root, true); }
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task MobileAccountPageDegradesMembershipFailureWithoutStatusFalseAlarmAndSupportsTimeoutRetry() => session.Session.Dispatch(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "libzora-mobile-membership-degrade-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var protector = new TestProtector();
        using var membership = new MembershipHttpHandler { LifetimeFeatures = false, ProExpiresAt = DateTimeOffset.UtcNow.AddDays(5) };
        using var handler = new MissingOrHungMembershipHandler(membership) { ReturnNotFound = true };
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(paths, protector, http);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, membership.User.Username, MembershipHttpHandler.Password, email: membership.User.Email);
        var services = Services(paths, protector);
        using var modules = MobileComposition.Create(services);
        var shell = new MobileShell(modules, services, new MobilePreferencesStore(paths));
        var page = new AccountPage(accounts, shell, new DeviceMembershipService(accounts))
        {
            MembershipLoadTimeout = TimeSpan.FromMilliseconds(120)
        };
        var window = new Window { Width = 411, Height = 880, Content = page };
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
        try
        {
            window.Show();
            await Until(() => Get<Button>("MembershipRetryButton").IsVisible && Get<StackPanel>("MembershipPanel").IsEnabled);
            Assert.False(Get<TextBlock>("StatusText").IsVisible);
            Assert.Equal("会员信息暂不可用", Get<TextBlock>("MembershipSummary").Text);
            Assert.Equal("设备信息暂不可用", Get<TextBlock>("DevicesStatusText").Text);
            Assert.True(Get<Button>("DevicesRetryButton").IsVisible);

            handler.ReturnNotFound = false;
            handler.DeferDevices = true;
            Click(Get<Button>("MembershipRetryButton"));
            await handler.DevicesStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(Get<StackPanel>("MembershipPanel").IsEnabled);
            Assert.True(Get<Button>("SignOutButton").IsEnabled);
            await Until(() => Get<Button>("MembershipRetryButton").IsVisible && Get<StackPanel>("MembershipPanel").IsEnabled);
            Assert.Equal("会员信息读取超时", Get<TextBlock>("MembershipSummary").Text);
            Assert.Equal("设备信息读取超时", Get<TextBlock>("DevicesStatusText").Text);
            Assert.False(Get<TextBlock>("StatusText").IsVisible);

            handler.DeferDevices = false;
            Click(Get<Button>("DevicesRetryButton"));
            await Until(() => !Get<Button>("MembershipRetryButton").IsVisible && Get<StackPanel>("DeviceListPanel").Children.Count == 2);
            Assert.Equal("已登录设备 · 2 台", Get<TextBlock>("DevicesHeaderText").Text);
            Assert.Contains("试用剩余 5 天", Get<TextBlock>("PlansRegionText").Text);
            Assert.False(Get<TextBlock>("StatusText").IsVisible);
        }
        finally
        {
            page.OnClosed();
            window.Close();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        return true;
    }, CancellationToken.None);

    private sealed class MissingOrHungMembershipHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public bool ReturnNotFound { get; set; }
        public bool DeferDevices { get; set; }
        public TaskCompletionSource<bool> DevicesStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.Contains("/api/accounts/devices/", StringComparison.Ordinal))
            {
                if (DeferDevices)
                {
                    DevicesStarted.TrySetResult(true);
                    await Task.Delay(Timeout.Infinite, token);
                }
                if (ReturnNotFound)
                    return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            }
            return await base.SendAsync(request, token);
        }
    }

    private static void AssertNoRetiredMemberControls(AccountPage page)
    {
        foreach (var name in new[] { "ActivationCodeBox", "ActivationRedeemButton", "ActivationStatusText", "ProductsBox", "PurchaseButton", "OrderListPanel" })
            Assert.Null(page.FindControl<Control>(name));
    }

    private static void AssertNoRetiredMemberRequests(MembershipHttpHandler handler) =>
        Assert.DoesNotContain(handler.RequestedActions, action => action is "products" or "orders"
            || action.StartsWith("orders/", StringComparison.Ordinal) || action.StartsWith("activation-codes/", StringComparison.Ordinal));

    private static MobileServices Services(AppPaths paths, ISecretProtector protector) => new(paths, protector,
        new BookMetadataService(), new UnavailableBookFormatConverter(), new NoFiles());
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }
    private sealed class TestProtector : ISecretProtector
    {
        public byte[] Protect(byte[] value) => value.ToArray();
        public byte[] Unprotect(byte[] value) => value.ToArray();
    }
    private sealed class NoFiles : IFileImportSource
    {
        public Task<IReadOnlyList<string>> PickFilesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public void ReleaseFiles(IReadOnlyList<string> files) { }
    }
}
