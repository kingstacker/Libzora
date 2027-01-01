using Avalonia.Interactivity;
using Avalonia.Threading;
using Libzora.Core;

namespace Libzora.Mobile.Views;

public partial class AccountPage
{
    private readonly AccountRegistrationProgress _registration = new();
    private DispatcherTimer? _registrationTimer;

    private void EnsureRegistrationTimer()
    {
        if (_lifetime.IsCancellationRequested) return;
        _registrationTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            (_, _) => UpdateRegistrationCountdown());
        if (!_registrationTimer.IsEnabled) _registrationTimer.Start();
    }

    private void BeginRegistrationVerification(AccountRegistrationPending pending, bool resumed = false)
    {
        if (_lifetime.IsCancellationRequested) return;
        _registration.Update(pending, DateTimeOffset.UtcNow, resumed);
        RegistrationCodeBox.Text = "";
        EnsureRegistrationTimer();
        ApplyResetMode();
        RegistrationCodeBox.Focus();
    }

    private void ClearRegistration()
    {
        _registration.Clear();
        _registrationTimer?.Stop();
        RegistrationCodeBox.Text = "";
    }

    private void UpdateRegistrationCountdown()
    {
        if (_lifetime.IsCancellationRequested) { _registrationTimer?.Stop(); return; }
        if (RegistrationCodePanel is null) return;
        var now = DateTimeOffset.UtcNow;
        var cooldown = _registration.ResendSeconds(now);
        if (_registration.Pending is null)
        {
            if (_register && IsRegionAccountAvailable && IsRegistrationAvailable)
            {
                SubmitButton.Content = cooldown > 0
                    ? UiText.Get("{0} 秒后可重新发送", cooldown)
                    : UiText.Get("发送注册验证码");
                SubmitButton.IsEnabled = !_busy && cooldown == 0;
            }
            if (cooldown == 0) _registrationTimer?.Stop();
            return;
        }
        var seconds = _registration.RemainingSeconds(now);
        var expired = _registration.IsExpired(now);
        RegistrationCountdownText.Text = expired
            ? UiText.Get("注册验证已过期，请返回修改并重新注册。")
            : UiText.Get("验证码剩余 {0:00}:{1:00}", seconds / 60, seconds % 60);
        RegistrationConfirmButton.IsEnabled = !_busy && !expired;
        RegistrationResendButton.IsEnabled = !_busy && !expired && cooldown == 0;
        RegistrationResendButton.Content = cooldown > 0
            ? UiText.Get("{0} 秒后可重新发送", cooldown) : UiText.Get("重新发送验证码");
        RegistrationBackButton.IsEnabled = !_busy;
        RegionPanel.IsEnabled = !_busy && _registration.Pending is null;
    }

    private async void OnRegistrationResumeClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || !_register || _resetMode || !IsRegistrationAvailable || _accounts is null) return;
        SetBusy(true);
        try
        {
            var pending = await _accounts.TryResumeRegistrationAsync(ServerUrlBox.Text ?? "", RegistrationEmailBox.Text ?? "", _lifetime.Token);
            if (pending is null) { ShowStatus("没有找到匹配项"); return; }
            ClearPasswords();
            BeginRegistrationVerification(pending, resumed: true);
            ShowStatus("请输入邮件中的验证码。");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException) { ShowStatus(error.Message); }
        finally { SetBusy(false); }
    }

    private async void OnRegistrationConfirmClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null || _registration.Pending is not { } pending) return;
        if (!IsRegionAccountAvailable)
        {
            ShowChinaAccountUnavailableNotice(openDialog: true);
            return;
        }
        if (_registration.IsExpired(DateTimeOffset.UtcNow))
        { UpdateRegistrationCountdown(); return; }
        SetBusy(true);
        ShowStatus("正在验证邮箱…");
        try
        {
            var status = await _accounts.ConfirmRegistrationAsync(pending.RegistrationId, RegistrationCodeBox.Text ?? "", _lifetime.Token);
            ClearRegistration();
            Present(status);
            ClearPasswords();
            ShowStatus("登录成功。");
            await LoadMembershipAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (error is AccountApiException { RegistrationEnded: true }) { ClearRegistration(); ApplyResetMode(); RegionPanel.IsEnabled = true; }
            ShowStatus(error.Message);
        }
        finally { RegistrationCodeBox.Text = ""; SetBusy(false); }
    }

    private async void OnRegistrationResendClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null || _registration.Pending is not { } pending) return;
        if (!IsRegionAccountAvailable)
        {
            ShowChinaAccountUnavailableNotice(openDialog: true);
            return;
        }
        if (_registration.IsExpired(DateTimeOffset.UtcNow) || _registration.ResendSeconds(DateTimeOffset.UtcNow) > 0)
        { UpdateRegistrationCountdown(); return; }
        SetBusy(true);
        try
        {
            BeginRegistrationVerification(await _accounts.ResendRegistrationAsync(pending.RegistrationId, _lifetime.Token));
            ShowStatus("验证码发送请求已受理，请查收邮件。");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (error is AccountApiException { RegistrationEnded: true }) { ClearRegistration(); ApplyResetMode(); RegionPanel.IsEnabled = true; }
            if (error is AccountApiException { RetryAfterSeconds: { } retry }) _registration.ApplyRetryAfter(retry, DateTimeOffset.UtcNow);
            ShowStatus(error.Message);
        }
        finally { SetBusy(false); }
    }

    private void OnRegistrationBackClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        // Preserve the server resend cooldown when returning to edit details.
        _registration.InvalidatePending();
        RegistrationCodeBox.Text = "";
        ClearPasswords();
        ApplyResetMode();
        RegionPanel.IsEnabled = true;
        ShowStatus("可修改注册信息后重新发送验证码。");
        RegistrationEmailBox.Focus();
    }
}
