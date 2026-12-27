using System.Security.Cryptography;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

public partial class AccountCenterView
{
    private readonly AccountRegistrationProgress _registration = new();
    private DispatcherTimer? _registrationTimer;
    private bool _sanitizingRegistrationCode;
    private byte[]? _pendingCredentialsDigest;

    private void EnsureRegistrationTimer()
    {
        if (_lifetime.IsCancellationRequested) return;
        _registrationTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            (_, _) => UpdateRegistrationCountdown());
        if (!_registrationTimer.IsEnabled) _registrationTimer.Start();
    }

    private void BeginRegistrationVerification(AccountRegistrationPending pending, byte[]? credentialsDigest = null, bool resumed = false)
    {
        if (_lifetime.IsCancellationRequested) return;
        if (credentialsDigest is not null) _pendingCredentialsDigest = credentialsDigest;
        _registration.Update(pending, DateTimeOffset.UtcNow, resumed);
        SetRegistrationCodeText("");
        EnsureRegistrationTimer();
        UpdateRegistrationCountdown();
    }

    private void ClearRegistration()
    {
        _registration.Clear();
        _pendingCredentialsDigest = null;
        _registrationTimer?.Stop();
        SetRegistrationCodeText("");
        UpdateRegistrationCountdown();
    }

    private void InvalidateRegistrationPending(bool clearStatus)
    {
        _registration.InvalidatePending();
        _pendingCredentialsDigest = null;
        SetRegistrationCodeText("");
        if (clearStatus) SetAccountStatus("");
        UpdateRegistrationCountdown();
    }

    private void SetRegistrationCodeText(string value)
    {
        if (RegistrationCodeBox is null) return;
        _sanitizingRegistrationCode = true;
        try { RegistrationCodeBox.Text = value; }
        finally { _sanitizingRegistrationCode = false; }
    }

    private void OnRegistrationCodeChanged(object? sender, TextChangedEventArgs e)
    {
        if (_sanitizingRegistrationCode || RegistrationCodeBox is null) return;
        var raw = RegistrationCodeBox.Text ?? "";
        var filtered = new string(raw.Where(char.IsAsciiDigit).Take(8).ToArray());
        if (filtered == raw) return;
        _sanitizingRegistrationCode = true;
        try
        {
            var caret = Math.Min(RegistrationCodeBox.CaretIndex, filtered.Length);
            RegistrationCodeBox.Text = filtered;
            RegistrationCodeBox.CaretIndex = caret;
        }
        finally { _sanitizingRegistrationCode = false; }
    }

    private void OnRegistrationCredentialChanged(object? sender, TextChangedEventArgs e)
    {
        if (_busy) return;
        if (_resetMode && ReferenceEquals(sender, UsernameBox) && _resetContext is { } resetContext)
        {
            var current = (UsernameBox.Text ?? "").Trim();
            if (!string.Equals(current, resetContext.Identifier, StringComparison.OrdinalIgnoreCase))
                ExitPasswordResetDueToContextChange();
            return;
        }
        if (!Register || _registration.Pending is null || _pendingCredentialsDigest is not { } submitted) return;
        if (CryptographicOperations.FixedTimeEquals(ComputeRegistrationCredentialsDigest(), submitted)) return;
        InvalidateRegistrationPending(clearStatus: true);
    }

    private byte[] ComputeRegistrationCredentialsDigest()
    {
        var email = RegistrationEmailBox.Text ?? "";
        var username = UsernameBox.Text ?? "";
        var password = PasswordBox.Text ?? "";
        var confirm = ConfirmPasswordBox.Text ?? "";
        return SHA256.HashData(Encoding.UTF8.GetBytes($"{email.Length}:{email}\0{username.Length}:{username}\0{password.Length}:{password}\0{confirm.Length}:{confirm}"));
    }

    private void UpdateRegistrationCountdown()
    {
        if (_lifetime.IsCancellationRequested) { _registrationTimer?.Stop(); return; }
        if (RegistrationCodePanel is null || RegistrationResendButton is null || RegistrationCountdownText is null) return;
        var now = DateTimeOffset.UtcNow;
        var pending = _registration.Pending;
        var cooldown = _registration.ResendSeconds(now);
        var expired = pending is not null && _registration.IsExpired(now);
        if (pending is null && cooldown == 0)
            _registrationTimer?.Stop();
        else if (Register && !_resetMode)
            EnsureRegistrationTimer();

        RegistrationResendButton.IsEnabled = !_busy && IsRegistrationAvailable && _registration.CanRequestCode(now);
        var buttonText = cooldown > 0
            ? UiText.Get("{0} 秒后重发", cooldown)
            : pending is null ? UiText.Get("发送验证码") : UiText.Get("重新发送验证码");
        RegistrationResendButton.Content = buttonText;
        AutomationProperties.SetName(RegistrationResendButton, buttonText);

        RegistrationCountdownText.IsVisible = Register && !_resetMode && pending is not null;
        if (pending is not null)
        {
            var seconds = _registration.RemainingSeconds(now);
            RegistrationCountdownText.Text = expired
                ? UiText.Get("注册验证已过期，请重新发送验证码。")
                : UiText.Get("验证码剩余 {0:00}:{1:00}", seconds / 60, seconds % 60);
        }
        else
        {
            RegistrationCountdownText.Text = "";
        }
        if (Register && !_resetMode)
        {
            LoginIdentifierPanel.IsVisible = LoginPasswordPanel.IsVisible = ConfirmPasswordPanel.IsVisible = !_registration.IsResumed;
        }
        RegistrationBackButton.IsVisible = Register && !_resetMode && pending is not null && IsRegistrationAvailable;
        RegistrationBackButton.IsEnabled = !_busy;
        if (Register && IsRegistrationAvailable)
        {
            var submitText = UiText.Get(pending is null ? "注册" : "验证并完成注册");
            SubmitButton.Content = submitText;
            AutomationProperties.SetName(SubmitButton, submitText);
        }
    }

    private async Task ResumeAndConfirmRegistrationAsync()
    {
        if (_busy || !Register || _resetMode || !IsRegistrationAvailable || _accounts is null || _status is null) return;
        var code = (RegistrationCodeBox.Text ?? "").Trim();
        if (!AccountRegistrationProgress.IsCode(code))
        {
            SetAccountStatus(UiText.Get("请输入邮件中的验证码。"), isError: true);
            RegistrationCodeBox.Focus();
            return;
        }

        // Email plus the original code explicitly resumes the saved request.
        // Edited credentials must start a fresh request, never reuse an older password.
        if (!string.IsNullOrEmpty(UsernameBox.Text) || !string.IsNullOrEmpty(PasswordBox.Text)
            || !string.IsNullOrEmpty(ConfirmPasswordBox.Text))
        {
            SetAccountStatus(UiText.Get("可修改注册信息后重新发送验证码。"), isError: true);
            return;
        }

        AccountRegistrationPending? resumed = null;
        SetBusy(true);
        try
        {
            var pending = await _accounts.TryResumeRegistrationAsync(_status.ServerUrl, RegistrationEmailBox.Text ?? "",
                _lifetime.Token, _status.Region, _status.SessionGeneration);
            if (pending is null)
            {
                SetAccountStatus(UiText.Get("没有找到匹配的内容。"), isError: true);
                return;
            }
            ClearPasswords();
            BeginRegistrationVerification(pending, ComputeRegistrationCredentialsDigest(), resumed: true);
            SetRegistrationCodeText(code);
            resumed = pending;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        { SetAccountStatus(UiText.Localize(error.Message), isError: true); }
        finally { SetBusy(false); }
        if (resumed is not null && !_lifetime.IsCancellationRequested)
            await ConfirmRegistrationAsync(resumed);
    }

    private void OnRegistrationBackClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || !Register || !IsRegistrationAvailable) return;
        // Return to editing in place without circumventing the server cooldown.
        InvalidateRegistrationPending(clearStatus: false);
        SetAccountStatus(UiText.Get("可修改注册信息后重新发送验证码。"));
        RegistrationEmailBox.Focus();
    }

    private async Task BeginRegistrationAsync()
    {
        if (_busy || _accounts is null) return;
        if (!IsRegionAccountAvailable)
        {
            ShowChinaAccountUnavailableNotice(openDialog: true);
            return;
        }
        if (!IsRegistrationAvailable)
        {
            SetAccountStatus(UiText.Get("注册暂未上线。当前版本无需注册即可免费使用全部功能。"), isError: true);
            return;
        }
        if (!EnsureNetworkEnabledForAction()) return;
        var now = DateTimeOffset.UtcNow;
        if (!_registration.CanRequestCode(now))
        {
            UpdateRegistrationCountdown();
            SetAccountStatus(UiText.Get("{0} 秒后可重新发送", _registration.ResendSeconds(now)), isError: true);
            return;
        }
        if ((PasswordBox.Text ?? "") != (ConfirmPasswordBox.Text ?? ""))
        {
            SetAccountStatus(UiText.Get("两次输入的密码不一致。"), isError: true);
            return;
        }
        SetBusy(true);
        SetAccountStatus(UiText.Get("正在发送验证码…"));
        var focusCode = false;
        try
        {
            var digest = ComputeRegistrationCredentialsDigest();
            var pending = await _accounts.BeginRegistrationAsync(_status?.ServerUrl ?? "", UsernameBox.Text ?? "",
                PasswordBox.Text ?? "", RegistrationEmailBox.Text ?? "", ConfirmPasswordBox.Text ?? "", _lifetime.Token,
                expectedRegion: CurrentRegion, expectedSessionGeneration: _status?.SessionGeneration);
            BeginRegistrationVerification(pending, digest);
            SetAccountStatus(UiText.Get("验证码发送请求已受理，请查收邮件。"));
            focusCode = true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (error is AccountApiException { RetryAfterSeconds: { } retry })
            {
                _registration.ApplyRetryAfter(retry, DateTimeOffset.UtcNow);
                EnsureRegistrationTimer();
            }
            SetAccountStatus(UiText.Localize(error.Message), isError: true);
        }
        finally { SetBusy(false); }
        if (focusCode && !_lifetime.IsCancellationRequested && RegistrationCodeBox.IsEnabled)
            RegistrationCodeBox.Focus();
    }

    private async Task ConfirmRegistrationAsync(AccountRegistrationPending pending)
    {
        if (_busy || _accounts is null) return;
        if (!IsRegionAccountAvailable)
        {
            ShowChinaAccountUnavailableNotice(openDialog: true);
            return;
        }
        if (!EnsureNetworkEnabledForAction()) return;
        var now = DateTimeOffset.UtcNow;
        if (_registration.IsExpired(now))
        {
            UpdateRegistrationCountdown();
            SetAccountStatus(UiText.Get("注册验证已过期，请重新发送验证码。"), isError: true);
            return;
        }
        var code = (RegistrationCodeBox.Text ?? "").Trim();
        if (!AccountRegistrationProgress.IsCode(code))
        {
            SetAccountStatus(UiText.Get("请输入邮件中的验证码。"), isError: true);
            RegistrationCodeBox.Focus();
            return;
        }
        SetBusy(true);
        SetAccountStatus(UiText.Get("正在验证邮箱…"));
        try
        {
            var status = await _accounts.ConfirmRegistrationAsync(pending.RegistrationId, code, _lifetime.Token);
            ClearRegistration();
            Present(status);
            await AwaitAvatarOperationSafeAsync();
            ClearPasswords();
            SetAccountStatus(UiText.Get("登录成功。"));
            await LoadMembershipAsync(sectionOnly: false);
            if (_status?.IsLoggedIn == true && _memberStatus is { } member)
                AccountSignedIn?.Invoke(this, new(_status, member.Membership));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (error is AccountApiException { RegistrationEnded: true }) ClearRegistration();
            SetAccountStatus(UiText.Localize(error.Message), isError: true);
        }
        finally { SetBusy(false); }
    }

    private async void OnRegistrationResendClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null || !Register) return;
        if (!IsRegionAccountAvailable)
        {
            ShowChinaAccountUnavailableNotice(openDialog: true);
            return;
        }
        if (!IsRegistrationAvailable) return;
        if (!EnsureNetworkEnabledForAction()) return;
        var now = DateTimeOffset.UtcNow;
        if (_registration.Pending is not null && _registration.IsExpired(now))
            InvalidateRegistrationPending(clearStatus: false);
        if (!_registration.CanRequestCode(now))
        {
            UpdateRegistrationCountdown();
            return;
        }
        if (_registration.Pending is not { } pending)
        {
            await BeginRegistrationAsync();
            return;
        }
        SetBusy(true);
        SetAccountStatus(UiText.Get("正在发送验证码…"));
        var focusCode = false;
        try
        {
            BeginRegistrationVerification(await _accounts.ResendRegistrationAsync(pending.RegistrationId, _lifetime.Token));
            SetAccountStatus(UiText.Get("验证码发送请求已受理，请查收邮件。"));
            focusCode = true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (error is AccountApiException { RegistrationEnded: true }) ClearRegistration();
            if (error is AccountApiException { RetryAfterSeconds: { } retry })
            {
                _registration.ApplyRetryAfter(retry, DateTimeOffset.UtcNow);
                EnsureRegistrationTimer();
            }
            SetAccountStatus(UiText.Localize(error.Message), isError: true);
        }
        finally { SetBusy(false); }
        if (focusCode && !_lifetime.IsCancellationRequested && RegistrationCodeBox.IsEnabled)
            RegistrationCodeBox.Focus();
    }
}
