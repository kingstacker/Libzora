using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Fact]
    public Task ContinueAfterReopeningWithOnlyEmailAndOriginalCode() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        using var handler = new AccountHttpHandler();
        using var http = new HttpClient(handler);
        using (var first = new AccountService(scope.Paths, new AccountTestProtector(), http))
        {
            var status = await first.SelectRegionAsync(AccountRegion.International);
            await first.BeginRegistrationAsync(status.ServerUrl, AccountHttpHandler.TestUsername, AccountHttpHandler.TestPassword,
                "reader@example.invalid", AccountHttpHandler.TestPassword);
        }
        using var restarted = new AccountService(scope.Paths, new AccountTestProtector(), http);
        var page = new AccountCenterView(restarted, registrationAvailable: true);
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
        void Click(string name) => Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            MountAccountCenter(scope, page);
            await Until(() => Get<Button>("SubmitButton").IsEnabled);
            Get<ComboBox>("ModeBox").SelectedIndex = 1;
            Get<TextBox>("RegistrationEmailBox").Text = "reader@example.invalid";
            Assert.Null(page.FindControl<Button>("RegistrationResumeButton"));
            var requests = handler.RequestCount;
            Get<TextBox>("RegistrationCodeBox").Text = AccountHttpHandler.RegistrationCode;
            await Render();
            Assert.Equal(requests, handler.RequestCount);
            Click("SubmitButton");
            await Until(() => Get<StackPanel>("AccountPanel").IsVisible);
            Assert.True((await restarted.GetStatusAsync()).IsLoggedIn);
            // A post-login account refresh can finish before the panel becomes visible.
            // Only the confirmation may add an anonymous or mutating request.
            Assert.Equal(requests + 1, handler.RequestCount - handler.AuthenticatedReads);
            Assert.Equal(1, handler.CredentialRequests);
            Assert.Equal(1, handler.ConfirmRequests);
            Assert.Equal(0, handler.ResendRequests);
        }
        finally { UnmountAccountCenter(scope, page); }
    });

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    [InlineData("zh-Hant")]
    public Task RegistrationFieldsFollowUsernameEmailPasswordsThenCodeWithoutResumeRow(string language) => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var app = (Libzora.App)Application.Current!;
        app.ApplyLanguage(language);
        using var handler = new AccountHttpHandler();
        using var http = new HttpClient(handler);
        using var service = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await service.SelectRegionAsync(AccountRegion.International);
        var page = new AccountCenterView(service, registrationAvailable: true);
        try
        {
            MountAccountCenter(scope, page);
            await Until(() => page.FindControl<Button>("SubmitButton")!.IsEnabled);
            page.FindControl<ComboBox>("ModeBox")!.SelectedIndex = 1;
            await Render();
            var names = new[] { "LoginIdentifierPanel", "RegistrationEmailPanel", "LoginPasswordPanel", "ConfirmPasswordPanel", "RegistrationCodePanel" };
            var fields = names.Select(name => page.FindControl<StackPanel>(name)!).ToArray();
            var parent = Assert.IsType<StackPanel>(fields[0].Parent);
            Assert.Equal(names, parent.Children.Where(child => names.Contains(child.Name)).Select(child => child.Name));
            Assert.All(fields, field => Assert.True(field.IsEffectivelyVisible));
            var positions = fields.Select(field => field.TranslatePoint(default, page)!.Value.Y).ToArray();
            for (var index = 1; index < positions.Length; index++)
                Assert.True(positions[index] > positions[index - 1]);
            Assert.Null(page.FindControl<Button>("RegistrationResumeButton"));
            Assert.Equal(0, handler.RequestCount);
        }
        finally
        {
            UnmountAccountCenter(scope, page);
            app.ApplyLanguage("zh-CN");
        }
    });

    [Theory]
    [InlineData("123456")]
    [InlineData("123")]
    public Task RegistrationCodeWithoutSavedPendingDoesNotSendAnotherEmail(string code) => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        using var handler = new AccountHttpHandler();
        using var http = new HttpClient(handler);
        using var service = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await service.SelectRegionAsync(AccountRegion.International);
        var page = new AccountCenterView(service, registrationAvailable: true);
        try
        {
            MountAccountCenter(scope, page);
            await Until(() => page.FindControl<Button>("SubmitButton")!.IsEnabled);
            page.FindControl<ComboBox>("ModeBox")!.SelectedIndex = 1;
            page.FindControl<TextBox>("RegistrationEmailBox")!.Text = "reader@example.invalid";
            page.FindControl<TextBox>("RegistrationCodeBox")!.Text = code;
            page.FindControl<Button>("SubmitButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => page.FindControl<Button>("SubmitButton")!.IsEnabled
                && !string.IsNullOrEmpty(page.FindControl<TextBlock>("StatusText")!.Text));
            Assert.False((await service.GetStatusAsync()).IsLoggedIn);
            Assert.Equal(0, handler.RequestCount);
        }
        finally { UnmountAccountCenter(scope, page); }
    });

    [Theory]
    [InlineData("invalid_registration_code", "注册验证码不正确")]
    [InlineData("registration_expired", "注册验证已过期")]
    [InlineData("OTP_EXPIRED", "注册验证已过期")]
    [InlineData("email_rate_limited", "等待冷却")]
    [InlineData("registration_pending_limit", "待验证的注册过多")]
    [InlineData("registration_disabled", "注册暂未上线")]
    [InlineData("registration_not_allowed", "受邀邮箱")]
    [InlineData("beta_invitation_required", "未获公测邀请")]
    [InlineData("beta_capacity_reached", "测试名额已满")]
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
            Assert.Equal(UiText.Get("验证码发送请求已受理，请查收邮件。"), Get<TextBlock>("StatusText").Text);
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
            if (AccountApiException.EndsRegistration(errorCode))
            {
                Assert.Null(progress.Pending);
                Assert.Equal("", Get<TextBox>("RegistrationCodeBox").Text);
                return;
            }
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
            Assert.Equal(AccountHttpHandler.TestUsername, Get<TextBox>("UsernameBox").Text);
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
            Get<TextBox>("UsernameBox").Text = AccountHttpHandler.TestUsername; Get<TextBox>("RegistrationEmailBox").Text = email;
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
            Get<TextBox>("UsernameBox").Text = AccountHttpHandler.TestUsername;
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

        // The closed beta label leaves the inline registration flow available.
        Get<ComboBox>("ModeBox").SelectedIndex = 1;
        await Render();
        Assert.True(Get<Border>("RegistrationNoticeBorder").IsVisible);
        Assert.Equal(UiText.Get("国际区注册内测中。"), Get<TextBlock>("RegistrationNoticeText").Text);
        Assert.Null(page.FindControl<TextBlock>("RegisterSubtitle"));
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
        Assert.False(Get<Border>("RegistrationNoticeBorder").IsVisible);
        Assert.True(string.IsNullOrEmpty(Get<TextBlock>("StatusText").Text));
        Assert.Null(page.FindControl<TextBlock>("RegisterSubtitle"));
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
        Assert.False(Get<Border>("RegistrationNoticeBorder").IsVisible);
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
            Get<TextBox>("UsernameBox").Text = AccountHttpHandler.TestUsername;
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
            Assert.Equal(AccountHttpHandler.TestUsername, (await service.GetStatusAsync()).User!.Username);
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
            Assert.Equal(AccountHttpHandler.TestUsername, (await service.GetStatusAsync()).User!.Username);
        }
        finally { UnmountAccountCenter(scope, page); }
    });

    [Theory]
    [InlineData("zh-CN", AppTheme.Classic, 1120)]
    [InlineData("en-US", AppTheme.Classic, 1024)]
    [InlineData("de-DE", AppTheme.Beige, 720)]
    public Task AccountCenterCompactCopyAndPasswordVisibilityPreserveInput(string language, AppTheme theme, int width) => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var app = (Libzora.App)Application.Current!;
        app.ApplyLanguage(language);
        app.ApplyTheme(theme);
        scope.Window.Width = width;
        scope.Window.Height = 818;
        using var handler = new AccountHttpHandler();
        using var http = new HttpClient(handler);
        using var service = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await service.SelectRegionAsync(AccountRegion.International);
        var page = new AccountCenterView(service);
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
        try
        {
            MountAccountCenter(scope, page);
            await Until(() => Get<Button>("SubmitButton").IsEnabled);
            Assert.Null(page.FindControl<TextBlock>("RegisterSubtitle"));
            Assert.Null(page.FindControl<TextBlock>("UsernameHintText"));
            AssertCompactCopy();
            var password = Get<TextBox>("PasswordBox");
            var toggle = Get<ToggleButton>("PasswordVisibilityButton");
            Assert.Same(toggle, password.InnerRightContent);
            Assert.True(toggle.Focusable);
            Assert.False(password.RevealPassword);
            Assert.Equal(Text("ShowPassword"), AutomationProperties.GetName(toggle));
            Assert.True(password.Focus());
            scope.Window.KeyTextInput(AccountHttpHandler.TestPassword);
            Assert.Equal(AccountHttpHandler.TestPassword, password.Text);
            password.CaretIndex = 7;
            password.SelectionStart = 2;
            password.SelectionEnd = 7;
            var caret = password.CaretIndex;
            var start = password.SelectionStart;
            var end = password.SelectionEnd;
            Assert.Equal('•', password.PasswordChar);
            Assert.Equal(14d, password.FontSize);
            await Render();
            var passwordPresenter = password.GetVisualDescendants().OfType<TextPresenter>()
                .Single(presenter => presenter.Name == "PART_TextPresenter");
            Assert.Equal(14d, passwordPresenter.FontSize);
            var maskedSize = password.Bounds.Size;
            Assert.True(maskedSize.Width > 0 && maskedSize.Height > 0);
            Press(Key.Tab, PhysicalKey.Tab);
            Assert.Same(toggle, scope.Window.FocusManager!.GetFocusedElement());
            Press(Key.Enter, PhysicalKey.Enter);
            Assert.True(password.RevealPassword);
            Assert.True(toggle.IsChecked);
            await Render();
            Assert.Equal(maskedSize, password.Bounds.Size);
            Assert.Equal(14d, passwordPresenter.FontSize);
            Assert.Equal(14d, password.FontSize);
            Assert.Equal(Text("HidePassword"), AutomationProperties.GetName(toggle));
            Assert.Equal(Text("HidePassword"), ToolTip.GetTip(toggle));
            Assert.Equal(AccountHttpHandler.TestPassword, password.Text);
            Assert.Equal(caret, password.CaretIndex);
            Assert.Equal(start, password.SelectionStart);
            Assert.Equal(end, password.SelectionEnd);
            Press(Key.Space, PhysicalKey.Space);
            Assert.False(password.RevealPassword);
            Assert.False(toggle.IsChecked);
            await Render();
            Assert.Equal(maskedSize, password.Bounds.Size);
            Assert.Equal(14d, passwordPresenter.FontSize);
            Assert.Equal(Text("ShowPassword"), AutomationProperties.GetName(toggle));
            Assert.Equal(caret, password.CaretIndex);
            Assert.Equal(start, password.SelectionStart);
            Assert.Equal(end, password.SelectionEnd);
            Assert.Equal(0, handler.RequestCount);
            password.Focus();
            password.CaretIndex = 10;
            password.SelectionStart = 3;
            password.SelectionEnd = 10;
            await Render();
            var point = toggle.TranslatePoint(new Point(toggle.Bounds.Width / 2, toggle.Bounds.Height / 2), scope.Window)!.Value;
            scope.Window.MouseDown(point, MouseButton.Left);
            scope.Window.MouseUp(point, MouseButton.Left);
            Assert.True(password.RevealPassword);
            Assert.Equal(10, password.CaretIndex);
            Assert.Equal(3, password.SelectionStart);
            Assert.Equal(10, password.SelectionEnd);
            scope.Window.MouseDown(point, MouseButton.Left);
            scope.Window.MouseUp(point, MouseButton.Left);
            Assert.False(password.RevealPassword);
            Assert.Equal(AccountHttpHandler.TestPassword, password.Text);

            Get<ComboBox>("ModeBox").SelectedIndex = 1;
            await Render();
            AssertCompactCopy();
            var code = Get<TextBox>("RegistrationCodeBox");
            Assert.True(string.IsNullOrEmpty(code.PlaceholderText));
            Assert.Equal(Text("RegistrationCode"), AutomationProperties.GetName(code));
            Assert.Single(Get<StackPanel>("RegistrationCodePanel").GetVisualDescendants().OfType<TextBlock>(),
                text => text.IsEffectivelyVisible && text.Text == Text("RegistrationCode"));
            Get<TextBox>("RegistrationEmailBox").Text = "reader@example.invalid";
            Get<TextBox>("UsernameBox").Text = AccountHttpHandler.TestUsername;
            password.Text = AccountHttpHandler.TestPassword;
            var confirm = Get<TextBox>("ConfirmPasswordBox");
            Assert.Equal(password.PasswordChar, confirm.PasswordChar);
            Assert.Equal(password.FontSize, confirm.FontSize);
            confirm.Text = AccountHttpHandler.TestPassword;
            var confirmToggle = Get<ToggleButton>("ConfirmPasswordVisibilityButton");
            Assert.Same(confirmToggle, confirm.InnerRightContent);
            confirm.Focus();
            confirm.CaretIndex = 9;
            confirm.SelectionStart = 4;
            confirm.SelectionEnd = 9;
            var confirmCaret = confirm.CaretIndex;
            await Render();
            var confirmPresenter = confirm.GetVisualDescendants().OfType<TextPresenter>()
                .Single(presenter => presenter.Name == "PART_TextPresenter");
            Assert.Equal(password.FontSize, confirmPresenter.FontSize);
            var confirmMaskedSize = confirm.Bounds.Size;
            Assert.True(confirmMaskedSize.Width > 0 && confirmMaskedSize.Height > 0);
            Press(Key.Tab, PhysicalKey.Tab);
            Assert.Same(confirmToggle, scope.Window.FocusManager.GetFocusedElement());
            Press(Key.Space, PhysicalKey.Space);
            Assert.True(confirm.RevealPassword);
            Assert.False(password.RevealPassword);
            await Render();
            Assert.Equal(confirmMaskedSize, confirm.Bounds.Size);
            Assert.Equal(password.FontSize, confirmPresenter.FontSize);
            Assert.Equal(password.FontSize, confirm.FontSize);
            Assert.Equal(confirmCaret, confirm.CaretIndex);
            Assert.Equal(4, confirm.SelectionStart);
            Assert.Equal(9, confirm.SelectionEnd);
            Press(Key.Enter, PhysicalKey.Enter);
            Assert.False(confirm.RevealPassword);
            await Render();
            Assert.Equal(confirmMaskedSize, confirm.Bounds.Size);
            Assert.Equal(password.FontSize, confirmPresenter.FontSize);
            Assert.Equal(AccountHttpHandler.TestPassword, confirm.Text);
            Get<Button>("RegistrationResendButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => Get<TextBlock>("RegistrationCountdownText").IsVisible && Get<Button>("SubmitButton").IsEnabled);
            var progress = (AccountRegistrationProgress)typeof(AccountCenterView)
                .GetField("_registration", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
            var pending = progress.Pending;
            await Render();
            var cooldown = Get<Button>("RegistrationResendButton").Content;
            code.Text = AccountHttpHandler.RegistrationCode;
            Assert.True(toggle.Focus());
            Assert.Same(toggle, scope.Window.FocusManager.GetFocusedElement());
            Press(Key.Space, PhysicalKey.Space);
            Assert.True(toggle.IsChecked);
            Assert.True(confirmToggle.Focus());
            Assert.Same(confirmToggle, scope.Window.FocusManager.GetFocusedElement());
            Press(Key.Space, PhysicalKey.Space);
            Assert.True(confirmToggle.IsChecked);
            Assert.True(password.RevealPassword);
            Assert.True(confirm.RevealPassword);
            Assert.Same(pending, progress.Pending);
            Assert.Equal(AccountHttpHandler.RegistrationCode, code.Text);
            Assert.Equal(cooldown, Get<Button>("RegistrationResendButton").Content);
            Assert.Equal(1, handler.CredentialRequests);
            Get<Button>("SubmitButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => Get<StackPanel>("AccountPanel").IsVisible && Get<Button>("SignOutButton").IsEnabled);
            Assert.True((await service.GetStatusAsync()).IsLoggedIn);
            Assert.Equal(1, handler.ConfirmRequests);
            Assert.False(password.RevealPassword);
            Assert.False(confirm.RevealPassword);
            Assert.Equal("", password.Text);
            Assert.Equal("", confirm.Text);

            Get<Button>("SignOutButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => Get<StackPanel>("SignInPanel").IsVisible && Get<Button>("SubmitButton").IsEnabled);
            Get<ComboBox>("ModeBox").SelectedIndex = 0;
            Get<TextBox>("UsernameBox").Text = "reader@example.invalid";
            password.Text = AccountHttpHandler.TestPassword;
            toggle.Focus();
            Press(Key.Enter, PhysicalKey.Enter);
            Get<Button>("SubmitButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => Get<StackPanel>("AccountPanel").IsVisible && Get<Button>("SignOutButton").IsEnabled);
            Assert.Equal(2, handler.CredentialRequests);
            Assert.False(password.RevealPassword);
            Assert.Equal("", password.Text);
        }
        finally
        {
            UnmountAccountCenter(scope, page);
            app.ApplyLanguage("zh-CN");
            app.ApplyTheme(AppTheme.Classic);
        }
        string Text(string suffix)
        {
            Assert.True(app.TryGetResource("Ui.Account." + suffix, app.ActualThemeVariant, out var value));
            return Assert.IsType<string>(value);
        }
        void Press(Key key, PhysicalKey physical)
        {
            scope.Window.KeyPress(key, RawInputModifiers.None, physical, null);
            scope.Window.KeyRelease(key, RawInputModifiers.None, physical, null);
        }
        void AssertCompactCopy()
        {
            var visible = Get<StackPanel>("SignInPanel").GetVisualDescendants().OfType<TextBlock>()
                .Where(text => text.IsEffectivelyVisible).Select(text => text.Text).ToArray();
            foreach (var source in new[]
            {
                "使用用户名或邮箱登录同一个账号", "8–128 位，区分大小写", "注册邮箱不可修改。",
                "3–32 位字母、数字、点、下划线或连字符",
                "创建账号后可主动领取一次 7 天试用，体验自备存储多端同步。"
            }) Assert.DoesNotContain(UiText.Get(source), visible);
        }
    });

    [Fact]
    public Task LeavingAccountCenterAndSwitchingModeAlwaysMaskPasswords() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        using var handler = new AccountHttpHandler();
        using var http = new HttpClient(handler);
        using var service = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await service.SelectRegionAsync(AccountRegion.International);
        var page = new AccountCenterView(service);
        try
        {
            MountAccountCenter(scope, page);
            await Until(() => page.FindControl<Button>("SubmitButton")!.IsEnabled);
            var password = page.FindControl<TextBox>("PasswordBox")!;
            var toggle = page.FindControl<ToggleButton>("PasswordVisibilityButton")!;
            toggle.IsChecked = true;
            password.Text = AccountHttpHandler.TestPassword;
            page.FindControl<ComboBox>("ModeBox")!.SelectedIndex = 1;
            Assert.False(password.RevealPassword);
            Assert.False(toggle.IsChecked);
            Assert.Equal("", password.Text);
            toggle.IsChecked = true;
            password.Text = AccountHttpHandler.TestPassword;
            page.Deactivate();
            Assert.False(password.RevealPassword);
            Assert.False(toggle.IsChecked);
            Assert.Equal("", password.Text);
            Assert.Equal(0, handler.RequestCount);
        }
        finally { UnmountAccountCenter(scope, page); }
    });

    private sealed class CountingAppleSignInProvider : IAppleSignInProvider
    {
        public bool IsSupported => true;
        public int Calls { get; private set; }
        public Task<AppleSignInCredential?> SignInAsync(string nonce, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<AppleSignInCredential?>(null);
        }
    }
}
