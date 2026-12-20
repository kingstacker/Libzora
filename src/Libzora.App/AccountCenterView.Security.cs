using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

public partial class AccountCenterView
{
    private void ClearPasswords()
    {
        ResetPasswordVisibility();
        PasswordBox.Text = ""; ConfirmPasswordBox.Text = ""; ProfilePasswordBox.Text = "";
        CurrentPasswordBox.Text = ""; NewPasswordBox.Text = ""; ConfirmNewPasswordBox.Text = "";
        ResetCodeBox.Text = ""; ResetPasswordBox.Text = ""; ResetConfirmPasswordBox.Text = "";
        if (AppleLinkPasswordBox is not null) AppleLinkPasswordBox.Text = "";
    }

    private async void OnProfileSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null) return;
        if (!EnsureNetworkEnabledForAction()) return;
        var hasPassword = _status?.User?.HasPassword ?? true;
        var expectedScope = CurrentAccountScope();
        if (!hasPassword && _appleSignIn is not { IsSupported: true })
        {
            SetAccountStatus(UiText.Get("请先设置登录密码后再修改用户名。"), isError: true);
            PasswordExpander.IsExpanded = true;
            return;
        }
        SetBusy(true);
        try
        {
            AppleSignInCredential? credential = null;
            if (!hasPassword)
            {
                var challenge = await _accounts.RequestAppleChallengeAsync("profile", cancellationToken: _lifetime.Token, expectedScope: expectedScope);
                credential = await _appleSignIn!.SignInAsync(challenge.Nonce, _lifetime.Token);
                if (credential is null)
                {
                    SetAccountStatus("");
                    return;
                }
            }
            Present(await _accounts.UpdateProfileAsync(
                ProfileUsernameBox.Text ?? "",
                hasPassword ? (ProfilePasswordBox.Text ?? "") : "",
                _lifetime.Token,
                credential,
                expectedScope));
            SetAccountStatus(UiText.Get("账号资料已更新。"));
            ProfileExpander.IsExpanded = false;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SetAccountStatus(UiText.Localize(error.Message), isError: true);
        }
        finally { ClearPasswords(); SetBusy(false); }
    }

    private async void OnPasswordSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null) return;
        if (!EnsureNetworkEnabledForAction()) return;
        if (NewPasswordBox.Text != ConfirmNewPasswordBox.Text)
        { SetAccountStatus(UiText.Get("两次输入的密码不一致。"), isError: true); return; }
        var hasPassword = _status?.User?.HasPassword ?? true;
        var expectedScope = CurrentAccountScope();
        if (!hasPassword && _appleSignIn is not { IsSupported: true })
        {
            SetAccountStatus(UiText.Get("请通过 Apple 验证身份后再设置登录密码。"), isError: true);
            return;
        }
        SetBusy(true);
        try
        {
            AppleSignInCredential? credential = null;
            if (!hasPassword)
            {
                var challenge = await _accounts.RequestAppleChallengeAsync("password", cancellationToken: _lifetime.Token, expectedScope: expectedScope);
                credential = await _appleSignIn!.SignInAsync(challenge.Nonce, _lifetime.Token);
                if (credential is null)
                {
                    SetAccountStatus("");
                    return;
                }
            }
            Present(await _accounts.ChangePasswordAsync(
                hasPassword ? (CurrentPasswordBox.Text ?? "") : "",
                NewPasswordBox.Text ?? "",
                _lifetime.Token,
                expectedScope,
                credential));
            await LoadMembershipAsync(sectionOnly: false);
            PasswordExpander.IsExpanded = false;
            SetAccountStatus(UiText.Get(hasPassword ? "密码已修改，其他设备已退出登录。" : "登录密码已设置。"));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SetAccountStatus(UiText.Localize(error.Message), isError: true);
        }
        finally { ClearPasswords(); SetBusy(false); }
    }

    private async void OnAppleSignInClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null || _appleSignIn is not { IsSupported: true }) return;
        if (!IsRegionAccountAvailable)
        {
            ShowChinaAccountUnavailableNotice(openDialog: true);
            return;
        }
        if (Register && !IsRegistrationAvailable)
        {
            SetAccountStatus(UiText.Get("注册暂未上线。当前版本无需注册即可免费使用全部功能。"), isError: true);
            return;
        }
        if (!EnsureNetworkEnabledForAction()) return;
        var serverUrl = _status?.ServerUrl ?? "";
        var expectedRegion = CurrentRegion;
        var expectedGeneration = _status?.SessionGeneration;
        SetBusy(true);
        SetAccountStatus(UiText.Get("正在通过 Apple 登录…"));
        try
        {
            var challenge = await _accounts.RequestAppleChallengeAsync("login", serverUrl, _lifetime.Token, expectedRegion, expectedGeneration);
            var credential = await _appleSignIn.SignInAsync(challenge.Nonce, _lifetime.Token);
            if (credential is null)
            {
                SetAccountStatus("");
                return;
            }
            var signedIn = await _accounts.SignInWithAppleAsync(serverUrl, credential, _lifetime.Token, expectedRegion, expectedGeneration);
            Present(signedIn);
            if (_appleCredentials is not null && signedIn is { IsLoggedIn: true, User: { AppleLinked: true } signedInUser }
                && !string.IsNullOrWhiteSpace(credential.UserIdentifier))
            {
                await _appleCredentials.RememberAsync(
                    new AccountChangeScope(signedInUser.Id, signedIn.Region, signedIn.ServerUrl),
                    credential.UserIdentifier,
                    _lifetime.Token);
            }
            await AwaitAvatarOperationSafeAsync();
            SetAccountStatus(UiText.Get("登录成功。"));
            await LoadMembershipAsync(sectionOnly: false);
            if (_status?.IsLoggedIn == true && _memberStatus is { } member)
                AccountSignedIn?.Invoke(this, new(_status, member.Membership));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SetAccountStatus(UiText.Localize(exception.Message), isError: true);
        }
        finally { ClearPasswords(); SetBusy(false); }
    }

    private async void OnAppleBindClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null || _appleSignIn is not { IsSupported: true }) return;
        if (!EnsureNetworkEnabledForAction()) return;
        var currentPassword = AppleLinkPasswordBox?.Text ?? "";
        if (!AccountValidation.IsPassword(currentPassword))
        {
            SetAccountStatus(UiText.Get("请输入当前密码。"), isError: true);
            AppleLinkPasswordBox?.Focus();
            return;
        }
        var expectedScope = CurrentAccountScope();
        SetBusy(true);
        SetAccountStatus(UiText.Get("正在绑定 Apple ID…"));
        try
        {
            var challenge = await _accounts.RequestAppleChallengeAsync("bind", cancellationToken: _lifetime.Token, expectedScope: expectedScope);
            var credential = await _appleSignIn.SignInAsync(challenge.Nonce, _lifetime.Token);
            if (credential is null)
            {
                SetAccountStatus("");
                return;
            }
            var updated = await _accounts.BindAppleAsync(credential, currentPassword, _lifetime.Token, expectedScope);
            Present(updated);
            if (_appleCredentials is not null && updated is { IsLoggedIn: true, User: { AppleLinked: true } updatedUser }
                && !string.IsNullOrWhiteSpace(credential.UserIdentifier))
            {
                await _appleCredentials.RememberAsync(
                    new AccountChangeScope(updatedUser.Id, updated.Region, updated.ServerUrl),
                    credential.UserIdentifier,
                    _lifetime.Token);
            }
            SetAccountStatus(UiText.Get("Apple ID 绑定成功。"));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SetAccountStatus(UiText.Localize(exception.Message), isError: true);
        }
        finally { ClearPasswords(); SetBusy(false); }
    }

    private async void OnAppleUnbindClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null) return;
        if (!EnsureNetworkEnabledForAction()) return;
        if (_status?.User?.HasPassword == false)
        {
            SetAccountStatus(UiText.Get("请先设置登录密码后再解绑 Apple ID，以免无法登录。"), isError: true);
            PasswordExpander.IsExpanded = true;
            return;
        }
        var currentPassword = AppleLinkPasswordBox?.Text ?? "";
        if (!AccountValidation.IsPassword(currentPassword))
        {
            SetAccountStatus(UiText.Get("请输入当前密码。"), isError: true);
            AppleLinkPasswordBox?.Focus();
            return;
        }
        var expectedScope = CurrentAccountScope();
        SetBusy(true);
        SetAccountStatus(UiText.Get("正在解绑 Apple ID…"));
        try
        {
            Present(await _accounts.UnbindAppleAsync(currentPassword, _lifetime.Token, expectedScope));
            if (_appleCredentials is not null && expectedScope is not null)
                await _appleCredentials.ForgetAsync(expectedScope, _lifetime.Token);
            SetAccountStatus(UiText.Get("已解绑 Apple ID。"));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SetAccountStatus(UiText.Localize(exception.Message), isError: true);
        }
        finally { ClearPasswords(); SetBusy(false); }
    }

    private AccountChangeScope? _removalScope;
    private int _reviewDays;

    private void PresentRemovalActions(AccountStatus status)
    {
        var copy = AccountRemovalText.For(0);
        CloseAccountButton.Content = UiText.Get("注销账号");
        DeleteAccountButton.Content = copy.DeleteTitle;
        DeletionStatusButton.Content = copy.CheckStatus;
        DeletionStatusButton.IsVisible = _accounts?.HasDeletionReceipt(status) == true;
        var scope = CurrentAccountScope();
        if (_removalScope == scope) return;
        _removalScope = scope;
        _reviewDays = 0;
        DeleteAccountButton.IsVisible = false;
        if (scope is not null) _ = LoadRemovalPolicyAsync(scope);
    }

    private async Task LoadRemovalPolicyAsync(AccountChangeScope scope)
    {
        if (_accounts is null || !IsNetworkEnabled) return;
        try
        {
            var policy = await _accounts.GetDeletionCapabilityAsync(scope, _lifetime.Token);
            if (_lifetime.IsCancellationRequested || scope != CurrentAccountScope() || !policy.Enabled) return;
            _reviewDays = policy.ReviewDays;
            DeleteAccountButton.IsVisible = true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (InvalidOperationException) { /* Old server or offline. Keep deactivation independent. */ }
    }

    private async void OnDeletionStatusClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null || _status is not { } status) return;
        if (!EnsureNetworkEnabledForAction()) return;
        var scope = CurrentAccountScope();
        SetBusy(true);
        try
        {
            var results = await _accounts.CheckDeletionStatusAsync(status.Region, status.ServerUrl,
                status.SessionGeneration, _lifetime.Token);
            if (scope is not null && _appleCredentials is not null && results.Any(item => item != "unknown"))
                await _appleCredentials.ForgetAsync(scope, _lifetime.Token);
            Present(await _accounts.GetStatusAsync(cancellationToken: _lifetime.Token));
            SetAccountStatus(string.Join("\n", results.Select(AccountRemovalText.For(0).Describe)));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SetAccountStatus(AccountRemovalText.For(0).Unknown, isError: true);
        }
        finally { SetBusy(false); }
    }

    private async void OnCloseAccountClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null || TopLevel.GetTopLevel(this) is not Window owner) return;
        if (!EnsureNetworkEnabledForAction()) return;
        if (CurrentAccountScope() is not { } expectedScope || _status?.User is not { } user) return;
        var deleting = ReferenceEquals(sender, DeleteAccountButton);
        if (deleting && (_reviewDays <= 0 || _removalScope != expectedScope)) return;
        var days = deleting ? _reviewDays : 0;
        var copy = AccountRemovalText.For(days);
        var needsApple = !user.HasPassword || (deleting && user.AppleLinked);
        if (needsApple && _appleSignIn is not { IsSupported: true })
        {
            SetAccountStatus(copy.AppleUnavailable, isError: true);
            return;
        }
        var target = $"{UiText.Get(AccountRegions.DisplayName(expectedScope.Region))} · {user.Username}";
        var dialog = new AccountClosureWindow(user.HasPassword, days, target, user.AppleLinked);
        if (!await dialog.ShowDialog<bool>(owner)) return;
        if (_lifetime.IsCancellationRequested || CurrentAccountScope() != expectedScope || !IsEffectivelyVisible
            || !EnsureNetworkEnabledForAction())
        {
            dialog.ClearPassword();
            return;
        }
        CancelMembershipLoad();
        SetBusy(true);
        try
        {
            AppleSignInCredential? credential = null;
            if (needsApple)
            {
                var challenge = await _accounts.RequestAppleChallengeAsync(deleting ? "delete" : "close",
                    cancellationToken: _lifetime.Token, expectedScope: expectedScope);
                credential = await _appleSignIn!.SignInAsync(challenge.Nonce, _lifetime.Token);
                if (credential is null)
                {
                    SetAccountStatus("");
                    return;
                }
            }
            string? result = null;
            if (deleting)
                result = await _accounts.RequestDeletionAsync(expectedScope, days, "申请删除账号",
                    dialog.CurrentPassword, credential, _lifetime.Token);
            else
                // Preserve the existing protocol token; only the desktop action label changes.
                await _accounts.CloseAccountAsync(dialog.CurrentPassword, "停用账号", _lifetime.Token, credential, expectedScope);
            if (_appleCredentials is not null && result != "unknown")
                await _appleCredentials.ForgetAsync(expectedScope, _lifetime.Token);
            Present(await _accounts.GetStatusAsync(cancellationToken: _lifetime.Token));
            SetAccountStatus(result is null ? UiText.Get("账号已注销并退出登录。") : copy.Describe(result), isError: result == "unknown");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SetAccountStatus(UiText.Localize(error.Message), isError: true);
        }
        finally { dialog.ClearPassword(); ClearPasswords(); SetBusy(false); }
    }
}
