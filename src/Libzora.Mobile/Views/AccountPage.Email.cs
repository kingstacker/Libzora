using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Mobile.Views;

public partial class AccountPage
{
    private void OnPasswordResetContextEdited(object? sender, TextChangedEventArgs e)
    {
        if (_busy || !_resetMode || _resetContext is not { } ctx) return;
        var currentIdentifier = UsernameBox.Text?.Trim() ?? "";
        var currentServer = (ServerUrlBox.Text ?? "").Trim().TrimEnd('/');
        if (!string.Equals(ctx.Identifier, currentIdentifier, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(ctx.ServerUrl, currentServer, StringComparison.Ordinal))
        {
            ExitPasswordResetDueToContextChange();
        }
    }

    private void ExitPasswordResetDueToContextChange()
    {
        _resetMode = false;
        _resetContext = null;
        ApplyResetMode();
        ClearPasswords();
        ShowStatus("找回密码信息已变更，请重新获取验证码。");
    }

    private async void OnForgotPasswordClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null || _register) return;
        if (!IsRegionAccountAvailable)
        {
            ShowChinaAccountUnavailableNotice(openDialog: true);
            return;
        }
        var identifier = UsernameBox.Text?.Trim() ?? "";
        var serverUrl = (ServerUrlBox.Text ?? "").Trim().TrimEnd('/');
        var region = CurrentRegion;
        if (!AccountValidation.IsLogin(identifier)) { ShowStatus("请输入有效的用户名或邮箱。"); return; }
        SetBusy(true);
        ShowStatus("正在发送验证码…");
        try
        {
            _mailCooldown.Track(ForgotPasswordButton, await _accounts.RequestPasswordResetAsync(serverUrl, identifier, _lifetime.Token));
            _resetContext = (region, serverUrl, identifier);
            _resetMode = true;
            ApplyResetMode();
            ResetCodeBox.Text = ""; ResetPasswordBox.Text = ""; ResetConfirmPasswordBox.Text = "";
            ShowStatus("若该账号可以通过邮箱找回密码，我们会发送验证码。请查收邮件并设置新密码，有效期以邮件为准。");
            ResetCodeBox.Focus();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (AccountApiException failure)
        {
            _mailCooldown.Track(ForgotPasswordButton, failure.RetryAfterSeconds);
            ShowStatus(failure.Message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowStatus(exception.Message); }
        finally { SetBusy(false); }
    }

    private async void OnResetSubmitClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null) return;
        if (!IsRegionAccountAvailable)
        {
            ShowChinaAccountUnavailableNotice(openDialog: true);
            return;
        }
        var currentIdentifier = UsernameBox.Text?.Trim() ?? "";
        var currentServer = (ServerUrlBox.Text ?? "").Trim().TrimEnd('/');
        if (_resetContext is { } ctx
            && (ctx.Region != CurrentRegion
                || !string.Equals(ctx.ServerUrl, currentServer, StringComparison.Ordinal)
                || !string.Equals(ctx.Identifier, currentIdentifier, StringComparison.OrdinalIgnoreCase)))
        {
            ExitPasswordResetDueToContextChange();
            return;
        }
        if (ResetPasswordBox.Text != ResetConfirmPasswordBox.Text)
        { ShowStatus("两次输入的密码不一致。"); return; }
        SetBusy(true);
        ShowStatus("正在重置密码…");
        try
        {
            var user = await _accounts.ResetPasswordAsync(currentServer, currentIdentifier,
                ResetCodeBox.Text ?? "", ResetPasswordBox.Text ?? "", ResetConfirmPasswordBox.Text ?? "", _lifetime.Token);
            UsernameBox.Text = user.Username;
            _resetMode = false;
            _resetContext = null;
            ApplyResetMode();
            ClearPasswords();
            ShowStatus("密码已重置，请使用新密码登录。");
            PasswordBox.Focus();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowStatus(exception.Message); }
        finally { SetBusy(false); }
    }

    private void OnResetCancelClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _resetMode = false;
        _resetContext = null;
        ApplyResetMode();
        ResetCodeBox.Text = ""; ResetPasswordBox.Text = ""; ResetConfirmPasswordBox.Text = "";
        ShowStatus("已返回登录。");
    }

    private async void OnSendEmailCodeClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null) return;
        var expectedScope = CurrentAccountScope();
        SetBusy(true);
        ShowStatus("正在发送邮箱验证码…");
        try
        {
            _mailCooldown.Track(SendEmailCodeButton, await _accounts.RequestEmailVerificationAsync(_lifetime.Token, expectedScope: expectedScope));
            _emailCodeSent = true;
            EmailCodeBox.Text = "";
            PresentEmailVerification();
            EmailCodeBox.Focus();
            ShowStatus("验证码已发送至注册邮箱，有效期以邮件为准。");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (AccountApiException failure)
        {
            _mailCooldown.Track(SendEmailCodeButton, failure.RetryAfterSeconds);
            ShowStatus(failure.Message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowStatus(exception.Message); }
        finally { SetBusy(false); }
    }

    private async void OnConfirmEmailCodeClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null) return;
        var expectedScope = CurrentAccountScope();
        SetBusy(true);
        ShowStatus("正在验证邮箱…");
        try
        {
            Present(await _accounts.ConfirmEmailVerificationAsync(EmailCodeBox.Text ?? "", _lifetime.Token, expectedScope));
            EmailCodeBox.Text = "";
            ShowStatus("邮箱验证成功。");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            EmailCodeBox.Text = "";
            ShowStatus(exception.Message);
            PresentEmailVerification();
        }
        finally { SetBusy(false); }
    }
}
