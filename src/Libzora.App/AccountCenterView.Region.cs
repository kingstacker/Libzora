using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;

namespace Libzora;

public partial class AccountCenterView
{
    private AccountRegion CurrentRegion =>
        _status?.Region
        ?? (RegionBox?.SelectedIndex is >= 0 and <= 1 ? (AccountRegion)RegionBox.SelectedIndex : AccountRegion.International);

    private bool IsRegionAccountAvailable => AccountAvailability.IsAccountAvailable(CurrentRegion);

    private bool IsRegistrationAvailable =>
        IsRegionAccountAvailable && (_registrationAvailableOverride ?? AccountAvailability.IsRegistrationAvailable(CurrentRegion));

    internal event Action? LocalReadingRequested;

    private bool ShowInvitationNotice =>
        (ForceBetaUiForTest ?? AccountServerEndpoints.IsFullBetaBuild)
        && _status is { IsLoggedIn: false, Region: AccountRegion.International }
        && !_resetMode && (!Register || IsRegistrationAvailable);

    private void PresentAdmissionNotice()
    {
        var inviteOnly = ShowInvitationNotice;
        RegistrationNoticeBorder.IsVisible = inviteOnly || (IsRegionAccountAvailable && Register && !_resetMode && _status?.IsLoggedIn != true);
        RegistrationNoticeText.Text = inviteOnly
            ? UiText.Get("账号仅向受邀用户开放，无需登录即可本地阅读。")
            : IsRegistrationAvailable
                ? UiText.Get("国际区注册内测中。")
                : UiText.Get("注册暂未上线。当前版本无需注册即可免费使用全部功能。");
        ContinueLocalReadingButton.IsVisible = inviteOnly;
        AppleInvitationHint.IsVisible = inviteOnly && _appleSignIn?.IsSupported == true;
        AppleSignInHint.IsVisible = !inviteOnly;
    }

    private void OnContinueLocalReadingClick(object? sender, RoutedEventArgs e)
    {
        if (!_busy && ShowInvitationNotice) LocalReadingRequested?.Invoke();
    }

    // China has a notice action, not an enabled authentication action.
    private bool CanSubmitCurrentAuthAction =>
        _loaded && !_busy && (!IsRegionAccountAvailable || !Register || IsRegistrationAvailable);

    private void UpdateAuthInputState()
    {
        var allowInput = _accounts is not null && _loaded && !_busy && IsRegionAccountAvailable;
        if (RegistrationEmailBox is not null) RegistrationEmailBox.IsEnabled = allowInput;
        if (UsernameBox is not null) UsernameBox.IsEnabled = allowInput;
        if (RegistrationCodeBox is not null) RegistrationCodeBox.IsEnabled = allowInput && IsRegistrationAvailable;
        if (PasswordBox is not null) PasswordBox.IsEnabled = allowInput;
        if (ConfirmPasswordBox is not null) ConfirmPasswordBox.IsEnabled = allowInput;
    }

    internal void NotifyUnavailableAccountEntry()
    {
        if (_loaded && !IsRegionAccountAvailable && _status?.IsLoggedIn != true)
            _ = ShowRegionAccountUnavailableDialogAsync();
    }

    private void ShowChinaAccountUnavailableNotice(bool openDialog)
    {
        if (openDialog) _ = ShowRegionAccountUnavailableDialogAsync();
    }

    private Task ShowRegionAccountUnavailableDialogAsync()
    {
        if (_lifetime.IsCancellationRequested) return Task.CompletedTask;
        var title = UiText.Get("中国区账号暂未上线");
        var message = UiText.Get("中国区账号注册与登录功能暂未上线。当前版本无需账号即可免费使用全部本地功能；如需使用账号功能，请切换到国际区。");
        if (_showNoticeDialog is not null)
            return _showNoticeDialog(title, message);
        if (TopLevel.GetTopLevel(this) is MainWindow mainWindow)
            return mainWindow.ShowAccountNoticeAsync(title, message);
        return Task.CompletedTask;
    }

    private async void OnRegionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_presenting || _busy || RegionPanel is null || _accounts is null || RegionBox.SelectedIndex < 0) return;
        var requestedRegion = (AccountRegion)RegionBox.SelectedIndex;
        CancelAccountRefresh();
        CancelMembershipLoad();
        SetBusy(true);
        _resetMode = false;
        _resetContext = null;
        ClearRegistration();
        _emailCodeSent = false;
        ClearPasswords();
        UsernameBox.Text = "";
        RegistrationEmailBox.Text = "";
        SetAccountStatus("");
        try
        {
            _mailCooldown.Clear();
            Present(await _accounts.SelectRegionAsync(requestedRegion, _lifetime.Token));
            Present(await _accounts.GetStatusAsync(IsNetworkEnabled, _lifetime.Token));
            await AwaitAvatarOperationSafeAsync();
            if (IsNetworkEnabled)
                await LoadMembershipAsync();
            else if (_status?.IsLoggedIn == true && _membership is not null)
                MarkMembershipUnavailable(UiText.Get("请先开启“允许网络功能”。"));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Selection can fail before it is persisted (for example a malformed
            // server override). Restore the actual region, never a mixed UI scope.
            try { Present(await _accounts.GetStatusAsync(cancellationToken: _lifetime.Token)); }
            catch (Exception fallback) when (fallback is not OutOfMemoryException)
            {
                _presenting = true;
                try { RegionBox.SelectedIndex = (int)CurrentRegion; }
                finally { _presenting = false; }
                PresentAccountSubtitles();
                PresentLoginMode();
                ApplyResetMode();
            }
            SetAccountStatus(UiText.Localize(exception.Message), isError: true);
        }
        finally { SetBusy(false); }
        // Also explain China availability if configuration/session validation
        // failed; do not overwrite the specific error shown on the account page.
        if (requestedRegion == AccountRegion.China && !_lifetime.IsCancellationRequested)
            _ = ShowRegionAccountUnavailableDialogAsync();
    }
}
