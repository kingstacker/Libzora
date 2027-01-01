using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Theory]
    [InlineData("zh-CN", "logout")]
    [InlineData("en-US", "logout")]
    [InlineData("zh-Hant", "logout")]
    [InlineData("zh-CN", "current-device")]
    [InlineData("en-US", "current-device")]
    [InlineData("zh-Hant", "current-device")]
    [InlineData("zh-CN", "other-device")]
    [InlineData("en-US", "other-device")]
    [InlineData("zh-Hant", "other-device")]
    public Task AccountExitActionsRequireARealConfirmationAndCancelKeepsTheSession(string language, string action) => Run(async () =>
    {
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International);
        ((Libzora.App)Application.Current!).ApplyLanguage(language);
        using var handler = new MembershipHttpHandler();
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, handler.User.Username, MembershipHttpHandler.Password);
        var page = new AccountCenterView(accounts, new DeviceMembershipService(accounts));
        try
        {
            MountAccountCenter(scope, page);
            page.ConfirmActionForTest = null;
            await Until(() => page.FindControl<StackPanel>("DeviceListPanel")!.Children.Count == 2
                && page.FindControl<StackPanel>("MembershipPanel")!.IsEnabled);
            var before = await accounts.GetStatusAsync();
            var beforeKick = handler.LastKickedDevice;
            var device = await accounts.GetDeviceAsync();
            var button = action == "logout" ? page.FindControl<Button>("SignOutButton")!
                : page.FindControl<StackPanel>("DeviceListPanel")!.GetVisualDescendants().OfType<Button>()
                    .Single(item => item.Tag is Guid id && (action == "current-device" ? id == device.DeviceId : id != device.DeviceId));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => scope.Window.OwnedWindows.OfType<AccountActionConfirmationWindow>().Any());
            var dialog = scope.Window.OwnedWindows.OfType<AccountActionConfirmationWindow>().Single();
            Assert.False(string.IsNullOrWhiteSpace(dialog.FindControl<TextBlock>("ActionMessageText")!.Text));
            Assert.Equal(before, await accounts.GetStatusAsync());
            Assert.Equal(beforeKick, handler.LastKickedDevice);
            Assert.False(handler.AccountClosed);
            Assert.DoesNotContain("logout", handler.RequestedActions);
            // A repeated event must not create another prompt or send the action.
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Single(scope.Window.OwnedWindows.OfType<AccountActionConfirmationWindow>());
            dialog.FindControl<Button>("ActionCancelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => !scope.Window.OwnedWindows.Any());
            Assert.Equal(before, await accounts.GetStatusAsync());
            Assert.Equal(beforeKick, handler.LastKickedDevice);
            Assert.DoesNotContain("logout", handler.RequestedActions);
        }
        finally { UnmountAccountCenter(scope, page); }
    });

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    [InlineData("zh-Hant")]
    public Task AccountClosureUsesTheNewLabelAndCancelDoesNotCloseTheAccount(string language) => Run(async () =>
    {
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International);
        ((Libzora.App)Application.Current!).ApplyLanguage(language);
        using var handler = new MembershipHttpHandler();
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, handler.User.Username, MembershipHttpHandler.Password);
        var page = new AccountCenterView(accounts, new DeviceMembershipService(accounts));
        try
        {
            MountAccountCenter(scope, page);
            await Until(() => page.FindControl<StackPanel>("AccountPanel")!.IsVisible);
            var button = page.FindControl<Button>("CloseAccountButton")!;
            Assert.Equal(UiText.Get("注销账号"), button.Content);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => scope.Window.OwnedWindows.OfType<AccountClosureWindow>().Any());
            var dialog = scope.Window.OwnedWindows.OfType<AccountClosureWindow>().Single();
            Assert.Equal(UiText.Get("注销账号"), dialog.Title);
            Assert.False(dialog.FindControl<Button>("ClosureConfirmButton")!.IsEnabled);
            Assert.True(dialog.FindControl<TextBox>("ClosurePasswordBox")!.IsVisible);
            dialog.FindControl<Button>("ClosureCancelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => !scope.Window.OwnedWindows.Any());
            Assert.False(handler.AccountClosed);
            Assert.True((await accounts.GetStatusAsync()).IsLoggedIn);
        }
        finally { UnmountAccountCenter(scope, page); }
    });

    [Fact]
    public Task ConfirmedLogoutCannotSignOutAReplacementSession() => Run(async () =>
    {
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International);
        using var handler = new MembershipHttpHandler();
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, handler.User.Username, MembershipHttpHandler.Password);
        var page = new AccountCenterView(accounts, new DeviceMembershipService(accounts));
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        page.ConfirmActionForTest = (_, _) => { started = true; return pending.Task; };
        try
        {
            MountAccountCenter(scope, page);
            await Until(() => page.FindControl<StackPanel>("AccountPanel")!.IsVisible);
            var before = await accounts.GetStatusAsync();
            page.FindControl<Button>("SignOutButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => started);
            await accounts.SignInAsync(AccountService.DefaultServerUrl, handler.User.Username, MembershipHttpHandler.Password);
            var replacement = await accounts.GetStatusAsync();
            pending.SetResult(true);
            await Render();
            await Assert.ThrowsAsync<InvalidOperationException>(() => accounts.SignOutAsync(expectedScope:
                new(before.User!.Id, before.Region, before.ServerUrl, before.SessionGeneration)));
            var kicked = handler.LastKickedDevice;
            await Assert.ThrowsAsync<InvalidOperationException>(() => new DeviceMembershipService(accounts).KickAsync(
                handler.OtherDeviceId, expectedScope: new(before.User!.Id, before.Region, before.ServerUrl, before.SessionGeneration)));
            Assert.Equal(kicked, handler.LastKickedDevice);
            Assert.Equal(replacement, await accounts.GetStatusAsync());
            Assert.DoesNotContain("logout", handler.RequestedActions);
        }
        finally { pending.TrySetResult(false); UnmountAccountCenter(scope, page); }
    });
}
