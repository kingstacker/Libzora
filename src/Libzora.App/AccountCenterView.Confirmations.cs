using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Libzora.Core;

namespace Libzora;

public partial class AccountCenterView
{
    private bool _actionConfirmationPending;
    internal Func<string, string, Task<bool>>? ConfirmActionForTest { get; set; }

    private async Task<bool> ConfirmAccountActionAsync(AccountChangeScope expectedScope, string title, string message)
    {
        if (_actionConfirmationPending || _accounts is null || CurrentAccountScope() != expectedScope) return false;
        _actionConfirmationPending = true;
        try
        {
            bool confirmed;
            if (ConfirmActionForTest is { } confirm)
                confirmed = await confirm(title, message);
            else if (TopLevel.GetTopLevel(this) is Window owner)
            {
                var dialog = new AccountActionConfirmationWindow(title, message);
                using var cancellation = _lifetime.Token.Register(() => Dispatcher.UIThread.Post(() =>
                {
                    if (dialog.IsVisible) dialog.Close(false);
                }));
                confirmed = await dialog.ShowDialog<bool>(owner);
            }
            else return false;

            if (!confirmed || _lifetime.IsCancellationRequested || !IsEffectivelyVisible
                || CurrentAccountScope() != expectedScope) return false;
            var current = await _accounts.GetStatusAsync(cancellationToken: _lifetime.Token);
            return current.IsLoggedIn && !current.RequiresDataRestart && current.User?.Id == expectedScope.AccountId
                && current.Region == expectedScope.Region && current.ServerUrl == expectedScope.ServerUrl
                && current.SessionGeneration == expectedScope.SessionGeneration;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return false; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SetAccountStatus(UiText.Localize(error.Message), isError: true);
            return false;
        }
        finally { _actionConfirmationPending = false; }
    }

    private async void OnSignOutClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null || CurrentAccountScope() is not { } scope) return;
        if (!await ConfirmAccountActionAsync(scope, SignOutButton.Content?.ToString() ?? "",
            UiText.Get("确定退出当前账号吗？本地书库会保留，同步将暂停。"))) return;
        CancelAccountRefresh();
        CancelMembershipLoad();
        SetBusy(true);
        try
        {
            var revoked = await _accounts.SignOutAsync(_lifetime.Token, revokeRemote: IsNetworkEnabled, expectedScope: scope);
            Present(await _accounts.GetStatusAsync(cancellationToken: _lifetime.Token));
            var message = UiText.Get(revoked ? "已退出登录。" : "已在本机退出；服务器暂时不可用，远端会话将在到期后失效。");
            SetAccountStatus(message, !revoked);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SetAccountStatus(UiText.Localize(error.Message), isError: true);
        }
        finally { SetBusy(false); }
    }
}
