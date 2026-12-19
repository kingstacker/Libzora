using System.Net;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;

namespace Libzora.Tests;

public sealed class DesktopAccountServiceFixesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "libzora-account-fixes-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void ConfigureProxyRoutesRemoteHostsBypassesLoopbackAndResetsOnInvalidOrEmptyInput()
    {
        using var accounts = new AccountService(new(_root), new Protector());
        var remote = new Uri("https://accounts.example.invalid/api/accounts/login");
        var loopback = new Uri("http://127.0.0.1:8080/api/accounts/login");

        Assert.True(accounts.TryConfigureProxy("127.0.0.1:7890"));
        Assert.Equal(new Uri("http://127.0.0.1:7890/"), accounts.ResolveProxyForTest(remote));
        Assert.Equal(loopback, accounts.ResolveProxyForTest(loopback));
        Assert.True(accounts.AccountProxy.IsBypassed(loopback));
        Assert.False(accounts.AccountProxy.IsBypassed(remote));

        Assert.False(accounts.TryConfigureProxy("socks5://127.0.0.1:1080"));
        Assert.Equal(HttpClient.DefaultProxy.GetProxy(remote), accounts.ResolveProxyForTest(remote));

        accounts.ConfigureProxy("https://proxy.example.invalid:8443");
        Assert.Equal(new Uri("https://proxy.example.invalid:8443/"), accounts.ResolveProxyForTest(remote));

        accounts.ConfigureProxy("   ");
        Assert.Equal(HttpClient.DefaultProxy.GetProxy(remote), accounts.ResolveProxyForTest(remote));
    }

    [Fact]
    public async Task SignOutWithoutRemoteRevokeClearsLocalSessionWithoutHttpRequest()
    {
        using var handler = new MembershipHttpHandler();
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(new(_root), new Protector(), http);
        await accounts.SelectRegionAsync(AccountRegion.International);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, handler.User.Username, MembershipHttpHandler.Password);
        handler.RequestedActions.Clear();

        var revoked = await accounts.SignOutAsync(revokeRemote: false);

        Assert.False(revoked);
        Assert.Empty(handler.RequestedActions);
        Assert.False((await accounts.GetStatusAsync()).IsLoggedIn);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(-1)]
    public async Task CloudSubscriptionDoesNotTriggerTrialRenewalOrExpiryMonitorNotices(int days)
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var cloudEnd = clock.UtcNow.AddDays(days);
        using var handler = new MembershipHttpHandler
        {
            Now = clock.UtcNow,
            UseMinimalMembershipContract = false,
            LifetimeFeatures = false,
            ProExpiresAt = null,
            TransformStatus = status => status with
            {
                Membership = status.Membership with
                {
                    Tier = "pro",
                    HasLifetimeFeatures = days > 0,
                    ActivatedDeviceCount = days > 0 ? status.Membership.LoggedInDeviceCount : 0,
                    ProExpiresAt = null,
                    CloudProExpiresAt = cloudEnd,
                    EntitlementExpiresAt = cloudEnd
                }
            }
        };
        using var http = new HttpClient(handler);
        var paths = new AppPaths(_root);
        using var accounts = new AccountService(paths, new Protector(), http, clock);
        await accounts.SelectRegionAsync(AccountRegion.International);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, handler.User.Username, MembershipHttpHandler.Password);

        var expiringCount = 0;
        var expiredCount = 0;
        using var monitor = new AccountDeviceMonitor(accounts, paths, clock);
        monitor.MembershipExpiring += (_, _) => expiringCount++;
        monitor.MembershipExpired += (_, _) => expiredCount++;

        Assert.True(await monitor.CheckIfDueAsync());
        Assert.Equal(0, expiringCount);
        Assert.Equal(0, expiredCount);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed class Protector : ISecretProtector
    {
        public byte[] Protect(byte[] value) => value.ToArray();
        public byte[] Unprotect(byte[] value) => value.ToArray();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
