using System.Net;
using System.Net.Http.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Theory]
    [InlineData("{\"ready\":true,\"token\":\"fixture-proof\"}", "fixture-proof")]
    [InlineData("{\"ready\":true,\"token\":\"\"}", null)]
    [InlineData("\"{\\\"ready\\\":true,\\\"token\\\":\\\"fixture-proof\\\"}\"", "fixture-proof")]
    public void AccountCaptchaTokenBridgeReadsNativeResultsAndWaitsOnlyForAnInitializedPage(string result, string? expected) =>
        Assert.Equal(expected, AccountCaptchaTokenBridge.ReadToken(result));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("undefined")]
    [InlineData("\"\"")]
    [InlineData("{\"ready\":false,\"token\":\"\"}")]
    [InlineData("{\"ready\":true,\"token\":123}")]
    [InlineData("{\"ready\":true}")]
    public void AccountCaptchaTokenBridgeRejectsMissingOrInvalidPageScriptsImmediately(string? result)
    {
        var error = Assert.Throws<InvalidOperationException>(() => AccountCaptchaTokenBridge.ReadToken(result));
        Assert.Equal(UiText.Get("人机验证页面无法打开，请稍后再试。"), error.Message);
    }

    [Fact]
    public void AccountCaptchaTokenBridgeRejectsOversizedProof() =>
        Assert.Throws<InvalidOperationException>(() => AccountCaptchaTokenBridge.ReadToken(
            System.Text.Json.JsonSerializer.Serialize(new { ready = true, token = new string('x', 2049) })));

    [Theory]
    [InlineData("https://sandbox.example.invalid/account-challenge?action=login&language=zh-CN", true, true)]
    [InlineData("about:blank", true, false)]
    [InlineData("about:srcdoc", true, false)]
    [InlineData("https://challenges.cloudflare.com/cdn-cgi/challenge-platform/h/b/turnstile/if/ov2/av0/rcv/abc", true, false)]
    [InlineData("http://challenges.cloudflare.com/turnstile", false, false)]
    [InlineData("https://challenges.cloudflare.com:8443/turnstile", false, false)]
    [InlineData("https://evil.example.invalid/account-challenge?action=login&language=zh-CN", false, false)]
    [InlineData("https://sandbox.example.invalid/account-challenge?action=register&language=zh-CN", false, false)]
    [InlineData("https://sandbox.example.invalid/account-challenge?action=login&language=zh-CN#frag", false, false)]
    [InlineData("https://user@sandbox.example.invalid/account-challenge?action=login&language=zh-CN", false, false)]
    public void AccountCaptchaNavigationPolicyAllowsOnlyChallengePageAndTurnstileSubframes(
        string candidateUrl, bool expectedAllowed, bool expectedChallengePage)
    {
        var expected = new Uri("https://sandbox.example.invalid/account-challenge?action=login&language=zh-CN");
        var candidate = new Uri(candidateUrl);

        Assert.Equal(expectedAllowed, AccountCaptchaNavigationPolicy.AllowsNavigation(candidate, expected));
        Assert.Equal(expectedChallengePage, AccountCaptchaNavigationPolicy.IsChallengePage(candidate, expected));
        Assert.False(AccountCaptchaNavigationPolicy.AllowsNavigation(new Uri("/relative", UriKind.Relative), expected));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AccountCenterCanSignOutOrSwitchRegionDuringSessionRefresh(bool switchRegion) => Run(async () =>
    {
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International);
        using var membership = new MembershipHttpHandler();
        using var handler = new DeferredAccountRefreshHandler(membership);
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await accounts.SelectRegionAsync(AccountRegion.International);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, membership.User.Username, MembershipHttpHandler.Password);
        handler.DeferSession = true;
        var page = new AccountCenterView(accounts, new DeviceMembershipService(accounts));
        try
        {
            MountAccountCenter(scope, page);
            await Until(() => handler.Started.Task.IsCompleted);
            Assert.True(page.FindControl<StackPanel>("AccountPanel")!.IsVisible);
            Assert.True(page.FindControl<Control>("RegionPanel")!.IsEnabled);
            Assert.True(page.FindControl<Button>("SignOutButton")!.IsEnabled);
            if (switchRegion)
                page.FindControl<ComboBox>("RegionBox")!.SelectedIndex = (int)AccountRegion.China;
            else
                page.FindControl<Button>("SignOutButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => handler.Cancelled.Task.IsCompleted && page.FindControl<StackPanel>("SignInPanel")!.IsVisible);
            var status = await accounts.GetStatusAsync();
            Assert.False(status.IsLoggedIn);
            Assert.Equal(switchRegion ? AccountRegion.China : AccountRegion.International, status.Region);
        }
        finally { UnmountAccountCenter(scope, page); }
    });

    [Fact]
    public Task AccountCenterEnterKeySubmitsAndFailedLoginKeepsPasswordText() => Run(async () =>
    {
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International);
        using var handler = new MembershipHttpHandler();
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await accounts.SelectRegionAsync(AccountRegion.International);
        var page = new AccountCenterView(accounts, new DeviceMembershipService(accounts), isNetworkEnabled: () => true);
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;

        try
        {
            MountAccountCenter(scope, page);
            await Until(() => Get<Button>("SubmitButton").IsEnabled && Get<TextBox>("UsernameBox").IsEnabled);

            Get<TextBox>("UsernameBox").Text = handler.User.Username;
            Get<TextBox>("PasswordBox").Text = "wrong-password-kept";
            Get<TextBox>("PasswordBox").RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Enter,
                KeyModifiers = KeyModifiers.None
            });

            await Until(() => !string.IsNullOrEmpty(Get<TextBlock>("StatusText").Text) && Get<Button>("SubmitButton").IsEnabled);
            Assert.False((await accounts.GetStatusAsync()).IsLoggedIn);
            Assert.Equal("wrong-password-kept", Get<TextBox>("PasswordBox").Text);

            Get<TextBox>("PasswordBox").Text = MembershipHttpHandler.Password;
            Get<TextBox>("PasswordBox").RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Enter,
                KeyModifiers = KeyModifiers.None
            });

            await Until(() => Get<StackPanel>("AccountPanel").IsVisible && Get<StackPanel>("DeviceListPanel").Children.Count == 2);
            Assert.Equal("", Get<TextBox>("PasswordBox").Text);
        }
        finally
        {
            UnmountAccountCenter(scope, page);
        }
    });

    [Fact]
    public Task AccountCenterRespectsNetworkDisabledSwitchAndAllowsOfflineSignOut() => Run(async () =>
    {
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International);
        using var handler = new MembershipHttpHandler();
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(scope.Paths, new AccountTestProtector(), http);
        await accounts.SelectRegionAsync(AccountRegion.International);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, handler.User.Username, MembershipHttpHandler.Password);
        handler.RequestedActions.Clear();

        var networkEnabled = false;
        var page = new AccountCenterView(accounts, new DeviceMembershipService(accounts), isNetworkEnabled: () => networkEnabled);
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;

        try
        {
            MountAccountCenter(scope, page);
            await Until(() => Get<StackPanel>("AccountPanel").IsVisible && Get<Button>("SignOutButton").IsEnabled
                && Get<TextBlock>("DevicesErrorText").Text == UiText.Get("请先开启“允许网络功能”。"));
            Assert.Empty(handler.RequestedActions);
            Assert.Contains("允许网络功能", Get<TextBlock>("DevicesErrorText").Text);

            Get<Button>("SignOutButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => Get<StackPanel>("SignInPanel").IsVisible && Get<Button>("SubmitButton").IsEnabled);
            Assert.Empty(handler.RequestedActions);

            Get<TextBox>("UsernameBox").Text = handler.User.Username;
            Get<TextBox>("PasswordBox").Text = MembershipHttpHandler.Password;
            Get<Button>("SubmitButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => Get<TextBlock>("StatusText").Text == UiText.Get("请先开启“允许网络功能”。"));
            Assert.Empty(handler.RequestedActions);
        }
        finally
        {
            UnmountAccountCenter(scope, page);
        }
    });

    [Fact]
    public Task AccountCenterShowsCloudSubscriptionCopyAndBetaTrialOrReadOnlyControls() => Run(async () =>
    {
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International);
        var now = DateTimeOffset.UtcNow;
        var cloudEnd = now.AddDays(5);
        using var membershipHandler = new MembershipHttpHandler
        {
            Now = now,
            UseMinimalMembershipContract = false,
            LifetimeFeatures = false,
            ProExpiresAt = null,
            TransformStatus = status => status with
            {
                Membership = status.Membership with
                {
                    Tier = "pro",
                    HasLifetimeFeatures = true,
                    ActivatedDeviceCount = status.Membership.LoggedInDeviceCount,
                    ProExpiresAt = null,
                    CloudProExpiresAt = cloudEnd,
                    EntitlementExpiresAt = cloudEnd,
                    TrialAvailable = true,
                    TrialClaimed = false,
                    TrialDays = 14
                }
            }
        };
        using var combined = new BetaAccountUiHandler(membershipHandler)
        {
            OfficialCloudReply = new
            {
                version = 1,
                plan = "trial",
                quotaBytes = 1_000_000_000L,
                usedBytes = 50_000_000L,
                pendingBytes = 0L,
                expiresAt = now.AddDays(14),
                hasHistory = true,
                trialEnabled = true,
                trialOfferQuotaBytes = 1_000_000_000L
            }
        };
        using var http = new HttpClient(combined);
        using var accounts = new AccountService(scope.Paths, new AccountTestProtector(), http,
            dataRegion: AccountRegion.International,
            defaultServerUrl: region => region == AccountRegion.International
                ? AccountServerEndpoints.AppleStoreKitSandboxServerUrl : AccountRegions.DefaultServerUrl(region),
            officialCloudProduct: true, officialCloudProductSandbox: true);
        await accounts.SelectRegionAsync(AccountRegion.International);
        await accounts.SignInAsync(AccountServerEndpoints.AppleStoreKitSandboxServerUrl,
            membershipHandler.User.Username, MembershipHttpHandler.Password);

        var currentBeta = new BetaAccess("internal", null, null, TrialDays: 14);
        var restartRequested = false;
        var page = new AccountCenterView(
            accounts,
            new DeviceMembershipService(accounts),
            isNetworkEnabled: () => true,
            restartApplication: () => restartRequested = true,
            exportBetaCloud: (_, _, _) => Task.FromResult(new AppBackupExportResult(0, 0, 0)))
        {
            ForceBetaUiForTest = true,
            BetaAccessLoaderForTest = (_, _) => Task.FromResult(currentBeta)
        };
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;

        try
        {
            MountAccountCenter(scope, page);
            await Until(() => Get<TextBlock>("MembershipSummary").Text == UiText.Get("官方云会员")
                && Get<Button>("OfficialCloudBetaTrialButton").IsVisible);

            Assert.False(Get<Border>("ExpiryNoticeBorder").IsVisible);
            Assert.True(Get<StackPanel>("OfficialCloudQuotaPanel").IsVisible);
            Assert.Equal("50 MB", Get<TextBlock>("OfficialCloudUsedText").Text);
            Assert.Equal("950 MB", Get<TextBlock>("OfficialCloudRemainingText").Text);
            Assert.Equal(UiText.Get("领取 {0} 天免费试用", 14), Get<Button>("OfficialCloudBetaTrialButton").Content);
            Assert.False(Get<Button>("OfficialCloudBetaExportButton").IsVisible);

            // An invitation advertises 5 GB, but does not grant actual capacity before the claim.
            currentBeta = new BetaAccess("unclaimed", null, null, TrialDays: 14);
            combined.OfficialCloudReply = new
            {
                version = 1, betaState = "unclaimed", quotaBytes = 0L, usedBytes = 0L, pendingBytes = 0L,
                hasHistory = false, trialEnabled = true, trialOfferQuotaBytes = 5_000_000_000L
            };
            Get<Button>("MembershipRefreshButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await page.RefreshAsync();
            await Until(() => !Get<StackPanel>("OfficialCloudQuotaPanel").IsVisible
                && Get<Button>("OfficialCloudBetaTrialButton").IsVisible);

            // Mismatched trial days between membership and beta-access must hide the claim button.
            currentBeta = new BetaAccess("unclaimed", null, null, TrialDays: 7);
            Get<Button>("MembershipRefreshButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await page.RefreshAsync();
            await Until(() => !Get<Button>("OfficialCloudBetaTrialButton").IsVisible);

            // Read-only beta state exposes export button and deadline notice.
            var exportUntil = now.AddDays(6);
            currentBeta = new BetaAccess("read_only", now.AddDays(-1), exportUntil, TrialDays: 14);
            Get<Button>("MembershipRefreshButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await page.RefreshAsync();
            await Until(() => Get<Button>("OfficialCloudBetaExportButton").IsVisible);
            Assert.True(Get<TextBlock>("OfficialCloudBetaStatusText").IsVisible);
            Assert.Equal(UiText.Get("公测云空间已只读，请于 {0:yyyy/MM/dd} 前导出加密备份。", exportUntil.LocalDateTime),
                Get<TextBlock>("OfficialCloudBetaStatusText").Text);

            // Expired beta state hides export and displays the end-of-beta notice.
            currentBeta = new BetaAccess("expired", null, null);
            Get<Button>("MembershipRefreshButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await page.RefreshAsync();
            await Until(() => Get<TextBlock>("OfficialCloudBetaStatusText").Text == UiText.Get("公测已结束，本地书库仍可使用。"));
            Assert.False(Get<Button>("OfficialCloudBetaExportButton").IsVisible);

            // Region switch exposes the restart button and invokes the restart callback.
            Get<ComboBox>("RegionBox").SelectedIndex = (int)AccountRegion.China;
            await Until(() => Get<Button>("RestartAppButton").IsVisible);
            Get<Button>("RestartAppButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(restartRequested);
        }
        finally
        {
            UnmountAccountCenter(scope, page);
        }
    });

    private sealed class BetaAccountUiHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public object? OfficialCloudReply { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/api/cloud-sync/status", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(OfficialCloudReply)
                });
            }
            return base.SendAsync(request, cancellationToken);
        }
    }
}
