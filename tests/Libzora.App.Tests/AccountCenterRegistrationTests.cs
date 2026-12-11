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
}
