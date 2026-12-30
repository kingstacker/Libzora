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
    [InlineData("trial", 500_000_000, 100_000_000, 25_000_000, "100 MB", "400 MB")]
    [InlineData("trial", 500_000_000, 499_500_000, 0, "499.5 MB", "500 KB")]
    [InlineData("cloud", 5_000_000_000, 1_250_000_000, 250_000_000, "1.25 GB", "3.75 GB")]
    [InlineData("cloud_plus", 20_000_000_000, 5_000_000_000, 1_500_000_000, "5 GB", "15 GB")]
    public Task AccountLoginShowsOfficialCloudQuotaAndRefreshRemovesUnavailableValues(
        string plan, long quota, long used, long pending, string expectedUsed, string expectedRemaining) => Run(async () =>
    {
        await using var window = await TestWindow.Create(new AppSettings { UiLanguage = "zh-CN", OnboardingCompleted = true });
        var now = DateTimeOffset.UtcNow;
        var periodStart = now.AddDays(-2);
        var periodEnd = now.AddDays(7);
        using var handler = new AccountHttpHandler
        {
            OfficialCloudReply = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    version = 1,
                    plan,
                    quotaBytes = quota,
                    usedBytes = used,
                    pendingBytes = pending,
                    expiresAt = periodEnd,
                    hasHistory = true,
                    usage = new
                    {
                        periodStart,
                        periodEnd,
                        measuredSince = periodStart,
                        putRequests = 12L,
                        getRequests = 34L,
                        headRequests = 5L,
                        listRequests = 3L,
                        deleteRequests = 1L,
                        downloadBytes = 12_500_000L,
                        incompleteDownloads = plan == "trial" ? 1L : 0L,
                        downloadUnlimited = true
                    }
                })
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
            var quotaPanel = Get<StackPanel>("OfficialCloudQuotaPanel");
            await Until(() => quotaPanel.IsVisible && !string.IsNullOrWhiteSpace(Get<TextBlock>("OfficialCloudUsedText").Text));
            Assert.True(Get<Border>("OfficialCloudStorageCard").IsVisible);
            Assert.Equal(expectedUsed, Get<TextBlock>("OfficialCloudUsedText").Text);
            Assert.Equal(expectedRemaining, Get<TextBlock>("OfficialCloudRemainingText").Text);
            Assert.False(Get<Border>("OfficialCloudReservedBar").IsVisible);
            Assert.True(Get<StackPanel>("OfficialCloudUsagePanel").IsVisible);
            Assert.False(Get<TextBlock>("OfficialCloudUsageUnavailableText").IsVisible);
            Assert.Equal(plan == "trial" ? "已统计下载流量" : "下载流量", Get<TextBlock>("OfficialCloudDownloadLabel").Text);
            Assert.Equal("12.5 MB", Get<TextBlock>("OfficialCloudDownloadBytesText").Text);
            Assert.Equal("55", Get<TextBlock>("OfficialCloudTotalRequestsText").Text);
            Assert.False(Get<Grid>("OfficialCloudStateRow").IsVisible);

            handler.OfficialCloudReply = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            await Until(() => Get<Button>("MembershipRefreshButton").IsEnabled);
            Get<Button>("MembershipRefreshButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var state = Get<TextBlock>("OfficialCloudStateText");
            await Until(() => state.Text == UiText.Get("暂时无法读取官方云空间"));
            Assert.False(quotaPanel.IsVisible);
            Assert.Equal("", Get<TextBlock>("OfficialCloudUsedText").Text);
            Assert.True(Get<Button>("OfficialCloudRetryButton").IsVisible);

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
                Assert.False(quotaPanel.IsVisible);
                Assert.False(Get<Button>("OfficialCloudRetryButton").IsVisible);
            }

            handler.OfficialCloudReply = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    version = 1,
                    plan = (string?)null,
                    quotaBytes = 0,
                    usedBytes = 0,
                    pendingBytes = 0,
                    expiresAt = (DateTimeOffset?)null,
                    hasHistory = false
                })
            });
            await Until(() => Get<Button>("MembershipRefreshButton").IsEnabled);
            Get<Button>("MembershipRefreshButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => state.Text == UiText.Get("当前账号尚未开通官方云空间。"));
            Assert.False(quotaPanel.IsVisible);
            Assert.Equal("", Get<TextBlock>("OfficialCloudUsedText").Text);

            await Until(() => Get<Button>("SignOutButton").IsEnabled);
            Get<Button>("SignOutButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => !Get<Border>("OfficialCloudStorageCard").IsVisible);
            Assert.Equal("", Get<TextBlock>("OfficialCloudUsedText").Text);
        }
        finally { UnmountAccountCenter(window, page); }
    });

    [Fact]
    public Task OfficialCloudQuotaHandlesOverQuotaMissingUsageAndNonExpiringPeriod() => Run(async () =>
    {
        await using var window = await TestWindow.Create(new AppSettings { UiLanguage = "zh-CN", OnboardingCompleted = true });
        var now = DateTimeOffset.UtcNow;
        var periodStart = now.AddDays(-5);
        var replyIndex = 0;
        using var handler = new AccountHttpHandler
        {
            OfficialCloudReply = (_, _) =>
            {
                object payload = replyIndex == 0
                    ? new
                    {
                        version = 1,
                        plan = "cloud",
                        quotaBytes = 5_000_000_000L,
                        usedBytes = 5_500_000_000L,
                        pendingBytes = 0L,
                        expiresAt = (DateTimeOffset?)null,
                        neverExpires = true,
                        hasHistory = true,
                        usage = new
                        {
                            periodStart,
                            periodEnd = (DateTimeOffset?)null,
                            measuredSince = periodStart,
                            putRequests = long.MaxValue - 10,
                            getRequests = 100L,
                            headRequests = 0L,
                            listRequests = 0L,
                            deleteRequests = 0L,
                            downloadBytes = 0L,
                            downloadUnlimited = true
                        }
                    }
                    : new
                    {
                        version = 1,
                        plan = "cloud_plus",
                        quotaBytes = 20_000_000_000L,
                        usedBytes = 1_000_000_000L,
                        pendingBytes = 0L,
                        expiresAt = now.AddDays(30),
                        hasHistory = true
                    };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(payload) });
            }
        };
        using var client = new HttpClient(handler);
        using var accounts = new AccountService(window.Paths, new AccountTestProtector(), client);
        await accounts.SelectRegionAsync(AccountRegion.International);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var page = new AccountCenterView(accounts);
        T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;

        try
        {
            MountAccountCenter(window, page);
            await Until(() => Get<StackPanel>("OfficialCloudQuotaPanel").IsVisible
                && Get<TextBlock>("OfficialCloudRemainingText").Text == UiText.Get("已超出配额（{0}）", "5 GB"));
            Assert.Equal("Cloud 5 GB", Get<TextBlock>("MembershipSummary").Text);
            Assert.Equal(UiText.Get("长期有效"), Get<TextBlock>("MembershipExpiryText").Text);
            Assert.Contains("长期有效", Get<TextBlock>("OfficialCloudUsagePeriodText").Text);
            Assert.False(string.IsNullOrWhiteSpace(Get<TextBlock>("OfficialCloudTotalRequestsText").Text));

            replyIndex = 1;
            await Until(() => Get<Button>("MembershipRefreshButton").IsEnabled);
            Get<Button>("MembershipRefreshButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => Get<TextBlock>("OfficialCloudUsageUnavailableText").IsVisible);
            Assert.Equal("Cloud Plus 20 GB", Get<TextBlock>("MembershipSummary").Text);
            Assert.False(Get<StackPanel>("OfficialCloudUsagePanel").IsVisible);
        }
        finally { UnmountAccountCenter(window, page); }
    });

    [Fact]
    public Task CloudStorageCardHasNoPerformanceOptionOrOutgoingSamples() => Run(async () =>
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
        await accounts.SignInAsync(AccountServerEndpoints.InternationalDefaultServerUrl, "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var page = new AccountCenterView(accounts);
        try
        {
            MountAccountCenter(window, page);
            await Until(() => page.FindControl<Border>("OfficialCloudStorageCard")!.IsVisible && handler.OfficialCloudRequests > 0);
            Assert.Null(page.FindControl<StackPanel>("CloudSamplePermission"));
            Assert.Null(page.FindControl<CheckBox>("CloudSampleOptIn"));
            Assert.Null(page.FindControl<TextBlock>("CloudSampleConsent"));
            await accounts.GetOfficialCloudStorageAsync();
            await accounts.GetOfficialCloudStorageAsync();
            Assert.Empty(reports);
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
                    Content = JsonContent.Create(new
                    {
                        version = 1,
                        plan = "cloud",
                        quotaBytes = 5_000_000_000L,
                        usedBytes = 0,
                        pendingBytes = 0,
                        expiresAt = DateTimeOffset.UtcNow.AddDays(1),
                        hasHistory = true
                    })
                };
            }
        };
        using var client = new HttpClient(handler);
        using var accounts = new AccountService(window.Paths, new AccountTestProtector(), client);
        await accounts.SelectRegionAsync(AccountRegion.International);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var page = new AccountCenterView(accounts);
        var card = page.FindControl<Border>("OfficialCloudStorageCard")!;
        var quotaPanel = page.FindControl<StackPanel>("OfficialCloudQuotaPanel")!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            MountAccountCenter(window, page);
            await entered.Task.WaitAsync(deadline.Token);
            Assert.True(card.IsVisible);
            Assert.False(quotaPanel.IsVisible);
            await accounts.SignOutAsync(deadline.Token);
            await Until(() => !card.IsVisible);
            reply.TrySetResult();
            await page.RefreshAsync();
            Assert.False(card.IsVisible);
            Assert.Equal("", page.FindControl<TextBlock>("OfficialCloudUsedText")!.Text);
        }
        finally
        {
            reply.TrySetResult();
            UnmountAccountCenter(window, page);
        }
    });

    [Fact]
    public Task AccountPageUsesSlimStorageBarAndInlineCurrentDeviceBadge() => Run(async () =>
    {
        await using var window = await TestWindow.Create(new AppSettings { UiLanguage = "zh-CN", OnboardingCompleted = true });
        using var handler = new MembershipHttpHandler();
        using var client = new HttpClient(handler);
        using var accounts = new AccountService(window.Paths, new AccountTestProtector(), client, enforceRegionalAvailability: false);
        var membership = new DeviceMembershipService(accounts);
        await accounts.SelectRegionAsync(AccountRegion.International);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, handler.User.Username, MembershipHttpHandler.Password, email: handler.User.Email);

        var page = new AccountCenterView(accounts, membership);
        try
        {
            MountAccountCenter(window, page);
            var list = page.FindControl<StackPanel>("DeviceListPanel")!;
            await Until(() => list.Children.Count > 0);

            var track = page.FindControl<Border>("OfficialCloudQuotaTrack")!;
            var usedBar = page.FindControl<Border>("OfficialCloudUsedBar")!;
            var usageColumn = page.FindControl<StackPanel>("OfficialCloudUsageColumn")!;
            Assert.Equal(4, track.Height);
            Assert.Equal(new Avalonia.CornerRadius(0), track.CornerRadius);
            Assert.Equal(new Avalonia.CornerRadius(0), usedBar.CornerRadius);
            Assert.Contains("cloudQuotaTrack", track.Classes);
            Assert.Contains("cloudQuotaUsedBar", usedBar.Classes);
            Assert.Equal(2, Grid.GetColumn(usageColumn));
            Assert.Equal(0, Grid.GetRow(usageColumn));

            // Current device badge sits inline in the device title row next to the device name.
            var firstWrapper = Assert.IsType<Border>(list.Children[0]);
            var row = Assert.IsType<Grid>(firstWrapper.Child);
            Assert.Equal(3, row.ColumnDefinitions.Count);
            var description = Assert.IsType<StackPanel>(row.Children[1]);
            var titleRow = Assert.IsType<Grid>(description.Children[0]);
            Assert.Equal(2, titleRow.Children.Count);
            var badgeBorder = Assert.IsType<Border>(titleRow.Children[1]);
            var badgeText = Assert.IsType<TextBlock>(badgeBorder.Child);
            Assert.Equal(UiText.Get("当前设备"), badgeText.Text);
            var activity = Assert.IsType<TextBlock>(description.Children[1]);
            Assert.StartsWith("最近活跃 ", activity.Text);
            Assert.DoesNotContain(" · ", activity.Text);
        }
        finally { UnmountAccountCenter(window, page); }
    });
}
