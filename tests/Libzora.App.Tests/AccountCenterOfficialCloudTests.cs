using System.Net;
using System.Net.Http.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Theory]
    [InlineData("trial", 500_000_000, 100_000_000, 25_000_000, "500 MB", "375 MB")]
    [InlineData("cloud", 5_000_000_000, 1_250_000_000, 250_000_000, "5 GB", "3.5 GB")]
    [InlineData("cloud_plus", 20_000_000_000, 5_000_000_000, 1_500_000_000, "20 GB", "13.5 GB")]
    public Task AccountLoginShowsOfficialCloudQuotaAndRefreshRemovesUnavailableValues(
        string plan, long quota, long used, long pending, string expectedQuota, string expectedRemaining) => Run(async () =>
    {
        await using var window = await TestWindow.Create(new AppSettings { UiLanguage = "zh-CN", OnboardingCompleted = true });
        using var handler = new AccountHttpHandler
        {
            OfficialCloudReply = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { version = 1, plan, quotaBytes = quota, usedBytes = used, pendingBytes = pending,
                    expiresAt = DateTimeOffset.UtcNow.AddDays(7), hasHistory = true })
            })
        };
        using var client = new HttpClient(handler);
        using var accounts = new AccountService(window.Paths, new AccountTestProtector(), client);
        await accounts.SelectRegionAsync(AccountRegion.International);
        var page = new AccountCenterView(accounts);
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;

        try
        {
            MountAccountCenter(window, page);
            await Until(() => Get<Button>("SubmitButton").IsEnabled && Get<TextBox>("UsernameBox").IsEnabled);
            Assert.False(Get<Border>("OfficialCloudStorageCard").IsVisible);
            Assert.Equal(0, handler.OfficialCloudRequests);
            Get<TextBox>("UsernameBox").Text = "offline_fixture_reader";
            Get<TextBox>("PasswordBox").Text = AccountHttpHandler.TestPassword;
            Get<Button>("SubmitButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var detail = Get<TextBlock>("OfficialCloudCapacityText");
            await Until(() => detail.IsVisible && !string.IsNullOrWhiteSpace(detail.Text));
            Assert.True(Get<Border>("OfficialCloudStorageCard").IsVisible);
            Assert.Equal(UiText.Get("总容量 {0} · 剩余 {1}", expectedQuota, expectedRemaining), detail.Text);
            var state = Get<TextBlock>("OfficialCloudStateText");
            Assert.Equal(plan == "trial", state.IsVisible);
            Assert.Equal(plan == "trial" ? UiText.Get("7 天免费试用，不自动续费。此处仅统计官方云空间。") : "", state.Text);

            handler.OfficialCloudReply = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            await Until(() => Get<Button>("MembershipRefreshButton").IsEnabled);
            Get<Button>("MembershipRefreshButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => state.Text == UiText.Get("暂时无法读取官方云空间"));
            Assert.False(detail.IsVisible);
            Assert.Equal("", detail.Text);

            if (plan == "trial")
            {
                handler.OfficialCloudReply = (_, _) =>
                {
                    var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    response.Headers.Add("X-Libzora-Error", "cloud_disabled");
                    return Task.FromResult(response);
                };
                await Until(() => Get<Button>("MembershipRefreshButton").IsEnabled);
                Get<Button>("MembershipRefreshButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => state.Text == UiText.Get("官方云暂未开放"));
                Assert.False(detail.IsVisible);
                Assert.Equal("", detail.Text);
            }

            handler.OfficialCloudReply = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { version = 1, plan = (string?)null,
                    quotaBytes = 0, usedBytes = 0, pendingBytes = 0, expiresAt = (DateTimeOffset?)null, hasHistory = false })
            });
            await Until(() => Get<Button>("MembershipRefreshButton").IsEnabled);
            Get<Button>("MembershipRefreshButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => state.Text == UiText.Get("未开通官方云会员"));
            Assert.False(detail.IsVisible);
            Assert.Equal("", detail.Text);

            await Until(() => Get<Button>("SignOutButton").IsEnabled);
            Get<Button>("SignOutButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => !Get<Border>("OfficialCloudStorageCard").IsVisible);
            Assert.Equal("", detail.Text);
        }
        finally { UnmountAccountCenter(window, page); }
    });

    [Fact]
    public Task AccountCloudDiagnosticsRequireExplicitOptInAndStopWhenDisabled() => Run(async () =>
    {
        await using var window = await TestWindow.Create(new AppSettings { UiLanguage = "zh-CN", OnboardingCompleted = true });
        var reports = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var handler = new AccountHttpHandler
        {
            OfficialCloudReply = (request, _) =>
            {
                if (request.Headers.TryGetValues("X-Libzora-Sync-Metric", out var values)) reports.Enqueue(Assert.Single(values));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
        };
        using var client = new HttpClient(handler);
        using var accounts = new AccountService(window.Paths, new AccountTestProtector(), client,
            defaultServerUrl: _ => AccountServerEndpoints.InternationalDefaultServerUrl);
        await accounts.SelectRegionAsync(AccountRegion.International);
        var status = await accounts.SignInAsync(AccountServerEndpoints.InternationalDefaultServerUrl, "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var scope = new AccountChangeScope(status.User!.Id, status.Region, status.ServerUrl, status.SessionGeneration);
        var page = new AccountCenterView(accounts);
        try
        {
            MountAccountCenter(window, page);
            var optIn = page.FindControl<CheckBox>("CloudSampleOptIn")!;
            await Until(() => page.FindControl<StackPanel>("CloudSamplePermission")!.IsVisible && handler.OfficialCloudRequests > 0);
            Assert.False(optIn.IsChecked);
            Assert.False(string.IsNullOrWhiteSpace(optIn.Content?.ToString()));
            Assert.False(string.IsNullOrWhiteSpace(page.FindControl<TextBlock>("CloudSampleConsent")!.Text));
            Assert.Empty(reports);
            optIn.IsChecked = true;
            optIn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => accounts.CloudMetricsEnabled(scope));
            await accounts.GetOfficialCloudStorageAsync();
            await accounts.GetOfficialCloudStorageAsync();
            Assert.StartsWith("v1;status;server;", Assert.Single(reports));
            optIn.IsChecked = false;
            optIn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => !accounts.CloudMetricsEnabled(scope));
            await accounts.GetOfficialCloudStorageAsync();
            Assert.Single(reports);
        }
        finally { UnmountAccountCenter(window, page); }
    });

    [Fact]
    public Task AccountPageDiscardsOfficialCloudReplyAfterSignOut() => Run(async () =>
    {
        await using var window = await TestWindow.Create(new AppSettings { UiLanguage = "zh-CN", OnboardingCompleted = true });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new AccountHttpHandler
        {
            OfficialCloudReply = async (_, _) =>
            {
                entered.TrySetResult();
                await reply.Task; // Deliberately ignore cancel so scope checking is exercised.
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { version = 1, plan = "cloud",
                        quotaBytes = 5_000_000_000L, usedBytes = 0, pendingBytes = 0,
                        expiresAt = DateTimeOffset.UtcNow.AddDays(1), hasHistory = true })
                };
            }
        };
        using var client = new HttpClient(handler);
        using var accounts = new AccountService(window.Paths, new AccountTestProtector(), client);
        await accounts.SelectRegionAsync(AccountRegion.International);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var page = new AccountCenterView(accounts);
        var card = page.FindControl<Border>("OfficialCloudStorageCard")!;
        var detail = page.FindControl<TextBlock>("OfficialCloudCapacityText")!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            MountAccountCenter(window, page);
            await entered.Task.WaitAsync(deadline.Token);
            Assert.True(card.IsVisible);
            Assert.False(detail.IsVisible);
            await accounts.SignOutAsync(deadline.Token);
            await Until(() => !card.IsVisible);
            reply.TrySetResult();
            await page.RefreshAsync();
            Assert.False(card.IsVisible);
            Assert.Equal("", detail.Text);
        }
        finally
        {
            reply.TrySetResult();
            UnmountAccountCenter(window, page);
        }
    });
}
