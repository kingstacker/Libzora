using Avalonia.Controls;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public Task ProfileSaveStateIsRecomputedAfterLoadingAndRefreshing(
        bool hasPassword, bool appleSupported, bool canSave) => Run(async () =>
    {
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International);
        using var handler = new MembershipHttpHandler { AppleSignInStartsPasswordless = !hasPassword };
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await accounts.SignInWithAppleAsync(AccountService.DefaultServerUrl,
            (await new FakeAppleSignInProvider().SignInAsync("fixture-nonce"))!);
        var page = new AccountCenterView(accounts, new DeviceMembershipService(accounts),
            appleSignIn: appleSupported ? new FakeAppleSignInProvider() : null);
        try
        {
            MountAccountCenter(scope, page);
            await Until(() => page.FindControl<TextBlock>("UsernameText")!.Text == handler.User.Username
                && !page.FindControl<ProgressBar>("LoadingIndicator")!.IsVisible
                && page.FindControl<Border>("AccountSettingsCard")!.IsEnabled);
            Assert.Equal(canSave, page.FindControl<Button>("ProfileSaveButton")!.IsEnabled);
            await page.RefreshAsync();
            Assert.True(page.FindControl<Border>("AccountSettingsCard")!.IsEnabled);
            Assert.Equal(canSave, page.FindControl<Button>("ProfileSaveButton")!.IsEnabled);
            Assert.Equal(hasPassword, page.FindControl<StackPanel>("ProfilePasswordPanel")!.IsVisible);
        }
        finally { UnmountAccountCenter(scope, page); }
    });
}
