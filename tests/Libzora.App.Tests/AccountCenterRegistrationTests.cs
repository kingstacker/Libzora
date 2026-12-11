using System.Reflection;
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
    [InlineData("invalid_registration_code", "注册验证码不正确")]
    [InlineData("registration_expired", "注册验证已过期")]
    [InlineData("email_rate_limited", "等待冷却")]
    [InlineData("registration_pending_limit", "待验证的注册过多")]
    [InlineData("registration_disabled", "注册暂未上线")]
    [InlineData("registration_not_allowed", "受邀邮箱")]
    [InlineData("registration_already_completed", "注册已完成")]
    public Task RegistrationPendingCanShowErrorsResendAndReturnToEditableDetails(string errorCode, string message) => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        using var handler = new AccountHttpHandler(); using var http = new HttpClient(handler);
        using var service = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await service.SelectRegionAsync(AccountRegion.International);
        var page = new AccountCenterView(service, registrationAvailable: true);
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
        void Click(string name) => Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var updateCountdown = typeof(AccountCenterView).GetMethod("UpdateRegistrationCountdown", BindingFlags.Instance | BindingFlags.NonPublic)!;
        try
        {
            MountAccountCenter(scope, page);
            await Until(() => Get<Button>("SubmitButton").IsEnabled);
            Assert.DoesNotContain("注册暂未上线", Get<TextBlock>("AccountPageSubtitle").Text);
            Get<ComboBox>("ModeBox").SelectedIndex = 1;
            Assert.True(Get<StackPanel>("RegistrationCodePanel").IsVisible);
            Assert.Equal(UiText.Get("发送验证码"), Get<Button>("RegistrationResendButton").Content);
            Assert.Equal(UiText.Get("注册"), Get<Button>("SubmitButton").Content);

            // Code box filters to ASCII digits (up to 8 characters), matching iOS.
            Get<TextBox>("RegistrationCodeBox").Text = "12a34５67890";
            await Render();
            Assert.Equal("12346789", Get<TextBox>("RegistrationCodeBox").Text);

            Fill("reader@example.invalid"); Click("RegistrationResendButton");
            await Until(() => Get<TextBlock>("RegistrationCountdownText").IsVisible && Get<Button>("SubmitButton").IsEnabled);
            Assert.False((await service.GetStatusAsync()).IsLoggedIn);
            // Form fields remain visible and editable inline, matching iOS.
            Assert.True(Get<StackPanel>("RegistrationEmailPanel").IsVisible);
            Assert.True(Get<StackPanel>("LoginPasswordPanel").IsVisible);
            Assert.Equal(UiText.Get("验证并完成注册"), Get<Button>("SubmitButton").Content);
            Assert.True(Get<Button>("RegistrationBackButton").IsVisible);
            Assert.True(Get<Button>("RegistrationBackButton").IsEnabled);
            Assert.Contains("秒后", Get<Button>("RegistrationResendButton").Content!.ToString());
            Click("RegistrationResendButton"); Assert.Equal(0, handler.ResendRequests);

            handler.NextRegistrationError = errorCode;
            Get<TextBox>("RegistrationCodeBox").Text = AccountHttpHandler.RegistrationCode;
            Click("SubmitButton");
            await Until(() => Get<Button>("SubmitButton").IsEnabled && Get<TextBlock>("StatusText").Text!.Contains(message));
            Assert.False((await service.GetStatusAsync()).IsLoggedIn);

            var progress = (AccountRegistrationProgress)typeof(AccountCenterView).GetField("_registration", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
            progress.Update(progress.Pending!, DateTimeOffset.UtcNow.AddSeconds(-61));
            updateCountdown.Invoke(page, null);
            Assert.Equal(UiText.Get("重新发送验证码"), Get<Button>("RegistrationResendButton").Content);
            Click("RegistrationResendButton");
            await Until(() => handler.ResendRequests == 1 && Get<Button>("SubmitButton").IsEnabled);
            Assert.False(Get<Button>("RegistrationResendButton").IsEnabled);
            Assert.False((await service.GetStatusAsync()).IsLoggedIn);

            // Editing email inline invalidates pending code while keeping resend cooldown and passwords.
            Get<TextBox>("RegistrationEmailBox").Text = "changed@example.invalid";
            await Render();
            Assert.Null(progress.Pending);
            Assert.Equal("", Get<TextBox>("RegistrationCodeBox").Text);
            Assert.False(Get<TextBlock>("RegistrationCountdownText").IsVisible);
            Assert.False(Get<Button>("RegistrationResendButton").IsEnabled);
            Assert.Equal("test_reader", Get<TextBox>("UsernameBox").Text);
            Assert.Equal(AccountHttpHandler.TestPassword, Get<TextBox>("PasswordBox").Text);

            // Clicking Submit during resend cooldown after inline edit reports cooldown without sending.
            var requestsBeforeCooldownSubmit = handler.RequestCount;
            Click("SubmitButton");
            await Render();
            Assert.Equal(requestsBeforeCooldownSubmit, handler.RequestCount);
            Assert.Contains("秒后", Get<TextBlock>("StatusText").Text!);

            progress.Clear();
            updateCountdown.Invoke(page, null);
            Assert.Equal(UiText.Get("发送验证码"), Get<Button>("RegistrationResendButton").Content);
            Click("RegistrationResendButton");
            await Until(() => Get<TextBlock>("RegistrationCountdownText").IsVisible && Get<Button>("SubmitButton").IsEnabled);
            Get<TextBox>("RegistrationCodeBox").Text = AccountHttpHandler.RegistrationCode;
            Click("SubmitButton");
            await Until(() => Get<StackPanel>("AccountPanel").IsVisible && Get<Button>("SignOutButton").IsEnabled);
            Assert.Equal("changed@example.invalid", (await service.GetStatusAsync()).User!.Email);
            Assert.True((await service.GetStatusAsync()).User!.EmailVerified);
        }
        finally { UnmountAccountCenter(scope, page); }
        void Fill(string email)
        {
            Get<TextBox>("UsernameBox").Text = "test_reader"; Get<TextBox>("RegistrationEmailBox").Text = email;
            Get<TextBox>("PasswordBox").Text = AccountHttpHandler.TestPassword;
            Get<TextBox>("ConfirmPasswordBox").Text = AccountHttpHandler.TestPassword;
        }
    });

    [Fact]
    public Task ExpiredInlineRegistrationRejectsConfirmAndAllowsFreshCodeRequest() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        using var handler = new AccountHttpHandler(); using var http = new HttpClient(handler);
        using var service = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await service.SelectRegionAsync(AccountRegion.International);
        var page = new AccountCenterView(service, registrationAvailable: true);
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
        void Click(string name) => Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var updateCountdown = typeof(AccountCenterView).GetMethod("UpdateRegistrationCountdown", BindingFlags.Instance | BindingFlags.NonPublic)!;
        try
        {
            MountAccountCenter(scope, page);
            await Until(() => Get<Button>("SubmitButton").IsEnabled);
            Get<ComboBox>("ModeBox").SelectedIndex = 1;
            Get<TextBox>("UsernameBox").Text = "test_reader";
            Get<TextBox>("RegistrationEmailBox").Text = "reader@example.invalid";
            Get<TextBox>("PasswordBox").Text = AccountHttpHandler.TestPassword;
            Get<TextBox>("ConfirmPasswordBox").Text = AccountHttpHandler.TestPassword;
            Click("RegistrationResendButton");
            await Until(() => Get<TextBlock>("RegistrationCountdownText").IsVisible && Get<Button>("SubmitButton").IsEnabled);

            var progress = (AccountRegistrationProgress)typeof(AccountCenterView).GetField("_registration", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
            var expiredPending = progress.Pending! with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) };
            progress.Update(expiredPending, DateTimeOffset.UtcNow.AddSeconds(-61));
            updateCountdown.Invoke(page, null);
            Assert.Equal(UiText.Get("注册验证已过期，请重新发送验证码。"), Get<TextBlock>("RegistrationCountdownText").Text);
            Assert.True(Get<Button>("RegistrationResendButton").IsEnabled);

            Get<TextBox>("RegistrationCodeBox").Text = AccountHttpHandler.RegistrationCode;
            Click("SubmitButton");
            await Render();
            Assert.Equal(0, handler.ConfirmRequests);
            Assert.Equal(UiText.Get("注册验证已过期，请重新发送验证码。"), Get<TextBlock>("StatusText").Text);

            // Requesting a code after expiry starts a new pending registration rather than resending the expired ID.
            Click("RegistrationResendButton");
            await Until(() => progress.Pending is { } fresh && fresh.RegistrationId != expiredPending.RegistrationId && Get<Button>("SubmitButton").IsEnabled);
            Assert.Equal(0, handler.ResendRequests);
            Assert.Equal("", Get<TextBox>("RegistrationCodeBox").Text);

            Get<TextBox>("RegistrationCodeBox").Text = AccountHttpHandler.RegistrationCode;
            Click("SubmitButton");
            await Until(() => Get<StackPanel>("AccountPanel").IsVisible && Get<Button>("SignOutButton").IsEnabled);
            Assert.Equal(1, handler.ConfirmRequests);
        }
        finally { UnmountAccountCenter(scope, page); }
    });

    [Fact]
    public Task MainWindowAccountCenterFollowsRegionAvailabilityAndShowsChinaPopup() => Run(async () =>
    {
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International);
        scope.Get<Button>("AccountNavigationButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var host = scope.Get<ContentControl>("AccountCenterHost");
        await Until(() => host.Content is AccountCenterView && host.IsVisible);
        var page = Assert.IsType<AccountCenterView>(host.Content);
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
        void Click(string name) => Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        await Until(() => Get<Button>("SubmitButton").IsEnabled);
        Assert.Equal((int)AccountRegion.International, Get<ComboBox>("RegionBox").SelectedIndex);
        Assert.DoesNotContain("暂未上线", Get<TextBlock>("AccountPageSubtitle").Text);
        Assert.False(Get<Border>("RegistrationNoticeBorder").IsVisible);
        Assert.Equal(UiText.Get("登录"), Get<Button>("SubmitButton").Content);
        Assert.True(Get<Button>("ForgotPasswordButton").IsVisible);

        // International registration works inline by default without dev override.
        Get<ComboBox>("ModeBox").SelectedIndex = 1;
        await Render();
        Assert.False(Get<Border>("RegistrationNoticeBorder").IsVisible);
        Assert.True(Get<TextBlock>("RegisterSubtitle").IsVisible);
        Assert.True(Get<StackPanel>("RegistrationEmailPanel").IsVisible);
        Assert.True(Get<StackPanel>("RegistrationCodePanel").IsVisible);
        Assert.True(Get<TextBox>("RegistrationEmailBox").IsEnabled);
        Assert.True(Get<TextBox>("UsernameBox").IsEnabled);
        Assert.True(Get<TextBox>("RegistrationCodeBox").IsEnabled);
        Assert.True(Get<Button>("RegistrationResendButton").IsEnabled);
        Assert.Equal(UiText.Get("注册"), Get<Button>("SubmitButton").Content);
        Assert.True(Get<Button>("SubmitButton").IsEnabled);

        // Switching to China shows the unavailable modal dialog and gates auth controls.
        Get<ComboBox>("RegionBox").SelectedIndex = (int)AccountRegion.China;
        await Until(() => scope.Get<Control>("MessageOverlay").IsVisible);
        Assert.Contains("中国区账号暂未上线", scope.Get<TextBlock>("MessageTitleText").Text);
        Assert.Contains("中国区账号注册与登录功能暂未上线", scope.Get<TextBlock>("MessageBodyText").Text);
        scope.Get<Button>("MessageOkButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => !scope.Get<Control>("MessageOverlay").IsVisible);

        Assert.Contains("中国区账号功能暂未上线", Get<TextBlock>("AccountPageSubtitle").Text);
        Assert.True(Get<Border>("RegistrationNoticeBorder").IsVisible);
        Assert.Contains("中国区账号注册与登录功能暂未上线", Get<TextBlock>("RegistrationNoticeText").Text);
        Assert.False(Get<TextBlock>("RegisterSubtitle").IsVisible);
        Assert.False(Get<TextBox>("RegistrationEmailBox").IsEnabled);
        Assert.False(Get<TextBox>("UsernameBox").IsEnabled);
        Assert.False(Get<TextBox>("RegistrationCodeBox").IsEnabled);
        Assert.False(Get<TextBox>("PasswordBox").IsEnabled);
        Assert.False(Get<TextBox>("ConfirmPasswordBox").IsEnabled);
        Assert.False(Get<Button>("RegistrationResendButton").IsEnabled);
        Assert.Equal(UiText.Get("暂未上线"), Get<Button>("SubmitButton").Content);
        Assert.True(Get<Button>("SubmitButton").IsEnabled);

        // Attempting to submit in China region re-opens the popup.
        Click("SubmitButton");
        await Until(() => scope.Get<Control>("MessageOverlay").IsVisible);
        scope.Get<Button>("MessageOkButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => !scope.Get<Control>("MessageOverlay").IsVisible);

        // Login mode in China also stays gated and shows the popup on attempt.
        Get<ComboBox>("ModeBox").SelectedIndex = 0;
        await Render();
        Assert.True(Get<Border>("RegistrationNoticeBorder").IsVisible);
        Assert.False(Get<Button>("ForgotPasswordButton").IsVisible);
        Assert.Equal(UiText.Get("暂未上线"), Get<Button>("SubmitButton").Content);
        Click("SubmitButton");
        await Until(() => scope.Get<Control>("MessageOverlay").IsVisible);
        scope.Get<Button>("MessageOkButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => !scope.Get<Control>("MessageOverlay").IsVisible);

        // Switching back to International restores login and registration controls.
        Get<ComboBox>("RegionBox").SelectedIndex = (int)AccountRegion.International;
        await Until(() => Get<TextBox>("UsernameBox").IsEnabled && Get<Button>("SubmitButton").IsEnabled);
        Assert.False(scope.Get<Control>("MessageOverlay").IsVisible);
        Assert.DoesNotContain("暂未上线", Get<TextBlock>("AccountPageSubtitle").Text);
        Assert.False(Get<Border>("RegistrationNoticeBorder").IsVisible);
        Assert.True(Get<Button>("ForgotPasswordButton").IsVisible);
        Assert.Equal(UiText.Get("登录"), Get<Button>("SubmitButton").Content);
    });

    [Fact]
    public Task ChinaRegionBlocksAuthRequestsWhileInternationalCompletesInlineRegistrationAndLogin() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        using var handler = new AccountHttpHandler();
        using var http = new HttpClient(handler);
        using var service = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await service.SelectRegionAsync(AccountRegion.International);
        var appleProvider = new CountingAppleSignInProvider();
        var notices = new List<(string Title, string Message)>();
        var page = new AccountCenterView(service, appleSignIn: appleProvider,
            showNoticeDialog: (title, message) => { notices.Add((title, message)); return Task.CompletedTask; });
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
        void Click(string name) => Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            MountAccountCenter(scope, page);
            await Until(() => Get<Button>("SubmitButton").IsEnabled);
            Assert.True(Get<StackPanel>("AppleSignInPanel").IsVisible);

            // Switch to China and attempt login, register mode, submit, resend, forgot password, and Apple sign-in.
            Get<ComboBox>("RegionBox").SelectedIndex = (int)AccountRegion.China;
            await Until(() => notices.Count == 1 && Get<Button>("SubmitButton").IsEnabled);
            Assert.False(Get<StackPanel>("AppleSignInPanel").IsVisible);

            Click("SubmitButton");
            Assert.Equal(2, notices.Count);

            Get<ComboBox>("ModeBox").SelectedIndex = 1;
            await Render();
            Assert.Equal(3, notices.Count);

            Click("SubmitButton");
            Assert.Equal(4, notices.Count);
            Click("RegistrationResendButton");
            Assert.Equal(5, notices.Count);
            Click("AppleSignInButton");
            Assert.Equal(6, notices.Count);

            Get<ComboBox>("ModeBox").SelectedIndex = 0;
            await Render();
            Click("ForgotPasswordButton");
            Assert.Equal(7, notices.Count);

            Assert.Equal(0, handler.RequestCount);
            Assert.Equal(0, appleProvider.Calls);
            Assert.False((await service.GetStatusAsync()).IsLoggedIn);

            // Switch back to International and verify inline registration + login via existing AccountService endpoints.
            Get<ComboBox>("RegionBox").SelectedIndex = (int)AccountRegion.International;
            await Until(() => Get<TextBox>("UsernameBox").IsEnabled && Get<Button>("SubmitButton").IsEnabled);
            Assert.True(Get<StackPanel>("AppleSignInPanel").IsVisible);

            Get<ComboBox>("ModeBox").SelectedIndex = 1;
            await Render();
            Get<TextBox>("RegistrationEmailBox").Text = "intl@example.invalid";
            Get<TextBox>("UsernameBox").Text = "test_reader";
            Get<TextBox>("PasswordBox").Text = AccountHttpHandler.TestPassword;
            Get<TextBox>("ConfirmPasswordBox").Text = AccountHttpHandler.TestPassword;
            Click("RegistrationResendButton");
            await Until(() => Get<TextBlock>("RegistrationCountdownText").IsVisible && Get<Button>("SubmitButton").IsEnabled);
            Assert.True(Get<StackPanel>("RegistrationEmailPanel").IsVisible);
            Assert.True(Get<StackPanel>("RegistrationCodePanel").IsVisible);
            Assert.True(Get<StackPanel>("LoginPasswordPanel").IsVisible);
            Assert.True(Get<StackPanel>("ConfirmPasswordPanel").IsVisible);

            Get<TextBox>("RegistrationCodeBox").Text = AccountHttpHandler.RegistrationCode;
            Click("SubmitButton");
            await Until(() => Get<StackPanel>("AccountPanel").IsVisible && Get<Button>("SignOutButton").IsEnabled);
            Assert.Equal(AccountRegion.International, (await service.GetStatusAsync()).Region);
            Assert.Equal("test_reader", (await service.GetStatusAsync()).User!.Username);
            Assert.Equal("intl@example.invalid", (await service.GetStatusAsync()).User!.Email);

            // Sign out and sign back in on International via /api/accounts/login.
            Click("SignOutButton");
            await Until(() => Get<StackPanel>("SignInPanel").IsVisible && Get<Button>("SubmitButton").IsEnabled);
            Get<ComboBox>("ModeBox").SelectedIndex = 0;
            await Render();
            Get<TextBox>("UsernameBox").Text = "intl@example.invalid";
            Get<TextBox>("PasswordBox").Text = AccountHttpHandler.TestPassword;
            Click("SubmitButton");
            await Until(() => Get<StackPanel>("AccountPanel").IsVisible && Get<Button>("SignOutButton").IsEnabled);
            Assert.Equal("test_reader", (await service.GetStatusAsync()).User!.Username);
        }
        finally { UnmountAccountCenter(scope, page); }
    });

    private sealed class CountingAppleSignInProvider : IAppleSignInProvider
    {
        public bool IsSupported => true;
        public int Calls { get; private set; }
        public Task<AppleSignInCredential?> SignInAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<AppleSignInCredential?>(null);
        }
    }
}
