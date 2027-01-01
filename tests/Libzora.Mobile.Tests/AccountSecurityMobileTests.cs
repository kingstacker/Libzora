using Avalonia.Controls;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile.Localization;
using Libzora.Mobile.Views;
using Libzora.TestFixtures;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed partial class AccountAndReadingDataTests
{
    [Fact]
    public Task PasswordlessMobileControlsAndActionResultsAreActuallyLocalized() => session.Session.Dispatch(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "libzora-mobile-security-language-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var protector = new TestProtector();
        using var handler = new MembershipHttpHandler { AppleSignInStartsPasswordless = true };
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(paths, protector, http);
        await accounts.SignInWithAppleAsync(AccountService.DefaultServerUrl,
            new AppleSignInCredential { IdentityToken = "fictional.apple.token", AuthorizationCode = "fixture-code", Nonce = "fixture-nonce" });
        var services = Services(paths, protector) with { PreferredLanguages = () => ["en-US"] };
        using var modules = MobileComposition.Create(services);
        var preferences = new MobilePreferencesStore(paths);
        preferences.UpdateAndSave(value => value with { UiLanguage = "en-US" });
        var shell = new MobileShell(modules, services, preferences);
        var page = new AccountPage(accounts, shell);
        var window = new Window { Width = 411, Height = 880, Content = page };
        try
        {
            window.Show();
            T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
            await Until(() => Get<StackPanel>("SetPasswordSection").IsVisible && Get<StackPanel>("SetPasswordSection").IsEnabled);
            Assert.Equal(UiText.Get("设置登录密码"), Get<Button>("SetPasswordButton").Content);
            Assert.Equal(UiText.Get("新密码（8–128 位）"), Get<TextBox>("SetPasswordBox").PlaceholderText);
            Assert.Equal(MobileUiTextCatalog.Translate(
                "当前账号尚未设置登录密码。设置密码后可在其他平台登录，或解绑 Apple ID。", "en-US"), Get<TextBlock>("SetPasswordHintText").Text);
            Click(Get<Button>("OpenCloseAccountButton"));
            Assert.Equal(UiText.Get("请先设置登录密码后再注销账号。"), Get<TextBlock>("StatusText").Text);
            Get<TextBox>("SetPasswordBox").Text = "short";
            Get<TextBox>("SetPasswordConfirmBox").Text = "short";
            Click(Get<Button>("SetPasswordButton"));
            await Until(() => Get<TextBlock>("StatusText").Text == UiText.Get("密码需为 8–128 位，且不能全部为空格。"));
            Get<TextBox>("SetPasswordBox").Text = "fictional-new-password";
            Get<TextBox>("SetPasswordConfirmBox").Text = "fictional-new-password";
            Click(Get<Button>("SetPasswordButton"));
            await Until(() => Get<TextBlock>("StatusText").Text == UiText.Get("请通过 Apple 验证身份后再设置登录密码。"));
            Assert.DoesNotContain("password", handler.RequestedActions);
        }
        finally
        {
            page.OnClosed(); window.Close(); UiText.SetLanguage("zh-CN"); SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        return true;
    }, CancellationToken.None);
}
