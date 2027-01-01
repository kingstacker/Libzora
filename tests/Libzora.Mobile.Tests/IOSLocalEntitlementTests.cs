using Libzora.Core;
using Libzora.iOSHead;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed class IOSLocalEntitlementTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _device = Guid.NewGuid();
    private const long Elapsed = 150000;
    private AccountStatus Scope => new(AccountServerEndpoints.AppleStoreKitSandboxServerUrl,
        new(_user, "reader"), Now.AddDays(50));
    private DeviceFeatureStatus Active(string tier) =>
        new(new AccountMembership(_user, AccountRegion.International, tier, tier != "free", null, 3, 1, 1,
            0, 0, 0, 0, 0, 0, 0, null, TrialClaimed: tier == "trial",
            TrialClaimedAt: tier == "trial" ? Now.AddDays(-1) : null,
            TrialExpiresAt: tier == "trial" ? Now.AddDays(6) : null,
            EntitlementExpiresAt: tier == "trial" ? Now.AddDays(6) : null,
            AppleStoreKitLifetime: tier == "lifetime"),
            [new(_device, "fixture", "iOS", "active", Now, Now)], _device);
    private IOSLocalEntitlement? Issue(DeviceFeatureStatus device, OfficialCloudStorageStatus? cloud = null) =>
        IOSLocalEntitlement.FromVerifiedDevice("full-beta", Scope, device, _device, "binding", Now, Elapsed, Now, cloud);

    [Theory]
    [InlineData("trial", 1)]
    public void LocalClockCannotLengthenServerWindow(string plan, int days)
    {
        var cloud = plan == "trial" ? null : new OfficialCloudStorageStatus(OfficialCloudStorageState.Available,
            QuotaBytes: 100, ExpiresAt: Now.AddDays(40), Plan: plan);
        var proof = Assert.IsType<IOSLocalEntitlement>(Issue(Active(plan == "trial" ? "trial" : "free"), cloud));
        var end = Now.AddDays(days);
        Assert.Equal(end, proof.Resolve("full-beta", Scope, _device, "binding", Now, Elapsed));
        Assert.Null(proof.Resolve("full-beta", Scope, _device, "other", Now, Elapsed));
        Assert.Null(proof.Resolve("full-beta", Scope, _device, "binding", Now.AddMinutes(-1), Elapsed));
        Assert.Null(proof.Resolve("full-beta", Scope, _device, "binding", Now, Elapsed - 1));
        Assert.Null(proof.Resolve("full-beta", Scope, _device, "binding", Now, Elapsed + 60_000));
        Assert.Null(proof.Resolve("full-beta", Scope, _device, "binding", Now, Elapsed + days * 86_400_000));
        Assert.Null(proof.Resolve("full-beta", Scope, _device, "binding", end, Elapsed + days * 86_400_000));
    }

    [Theory]
    [InlineData("cloud")]
    [InlineData("cloud_plus")]
    public void ManualQuotaAndUnverifiedCloudFieldsNeverUnlockLocalPerks(string plan)
    {
        var cloud = new OfficialCloudStorageStatus(OfficialCloudStorageState.Available,
            QuotaBytes: 500_000_000, ExpiresAt: Now.AddDays(30), Plan: plan, SubscriptionSource: "app_store_sandbox");
        Assert.Null(Issue(Active("free"), cloud));
        var unverified = Active("pro") with { Membership = Active("pro").Membership with
        {
            CloudProExpiresAt = Now.AddDays(30), EntitlementExpiresAt = Now.AddDays(30)
        } };
        Assert.Null(Issue(unverified, cloud));
    }

    [Fact]
    public void ProThirtyDayWindowIsDeviceSessionAndChannelBound()
    {
        var device = Active("lifetime");
        var proof = Assert.IsType<IOSLocalEntitlement>(Issue(device));
        var end = Now.AddDays(30);
        var elapsed = Elapsed + 29 * 86_400_000L;
        var dayTwentyNine = Now.AddDays(29);
        Assert.Equal(end, proof.Resolve("full-beta", Scope, _device, "binding", dayTwentyNine, elapsed));
        Assert.Null(proof.Resolve("production", Scope, _device, "binding", Now, Elapsed));
        Assert.Null(proof.Resolve("full-beta", Scope with { User = new(Guid.NewGuid(), "other") }, _device, "binding", Now, Elapsed));
        Assert.Null(proof.Resolve("full-beta", Scope with { Region = AccountRegion.China }, _device, "binding", Now, Elapsed));
        Assert.Null(proof.Resolve("full-beta", Scope with { RequiresDataRestart = true }, _device, "binding", Now, Elapsed));
        Assert.Null(proof.Resolve("full-beta", Scope, Guid.NewGuid(), "binding", Now, Elapsed));
        Assert.Null(proof.Resolve("full-beta", Scope, _device, "differentSession", Now, Elapsed));
        Assert.Null(proof.Resolve("full-beta", Scope, _device, null, Now, Elapsed));
        Assert.Null(proof.Resolve("full-beta", Scope with { User = null, ExpiresAt = null }, _device, null, dayTwentyNine, elapsed));
        Assert.Null(proof.Resolve("full-beta", Scope, _device, "binding", end, Elapsed + 30 * 86_400_000L));
        Assert.Null(Issue(device with { Membership = device.Membership with { AppleStoreKitLifetime = false } }));
        Assert.NotNull(Issue(device with { Membership = device.Membership with { AppleStoreKitLifetime = false, ManualLifetime = true } }));
        Assert.Null(Issue(device with { Devices = [] }));
        Assert.Null(Issue(Active("free")));
    }

    [Fact]
    public void OfflineOpeningRaisesProClockFloorButOnlyOnlineCheckCanRenew()
    {
        var device = Active("lifetime");
        var original = Assert.IsType<IOSLocalEntitlement>(Issue(device));
        var dayThree = Now.AddDays(3);
        var uptime = Elapsed + 3 * 86_400_000L;
        // Observe a modest forward wall adjustment; rolling it back later would
        // otherwise pass the original checked-at monotonic floor.
        var seen = dayThree.AddMinutes(1);
        var observed = original.Observe(seen, uptime);
        Assert.Equal(seen, observed.SeenAt);
        Assert.Equal(original.CheckedAt, observed.CheckedAt);
        Assert.Equal(original.UptimeMs, observed.UptimeMs);
        Assert.Equal(original.Until, observed.Until);
        Assert.Null(observed.Resolve("full-beta", Scope, _device, "binding", dayThree, uptime));
        Assert.Null(observed.Resolve("full-beta", Scope, _device, "binding", seen.AddMinutes(1), uptime - 1));
        Assert.Same(observed, observed.Observe(seen.AddSeconds(1), uptime + 1000));
        Assert.Equal(original.Until, observed.Resolve("full-beta", Scope, _device, "binding", seen, uptime));
        // Offline reopen on day 29 does not renew the prior deadline.
        var dayTwentyNine = Now.AddDays(29);
        var later = observed.Observe(dayTwentyNine, Elapsed + 29 * 86_400_000L);
        Assert.Equal(original.Until, later.Until);
        Assert.Equal(original.CheckedAt, later.CheckedAt);

        var renewed = IOSLocalEntitlement.FromVerifiedDevice("full-beta", Scope, device, _device, "binding",
            dayThree, uptime, dayThree.AddSeconds(-1));
        Assert.Equal(dayThree.AddDays(30).AddSeconds(-1), renewed?.Until);
        Assert.Null(IOSLocalEntitlement.FromVerifiedDevice("full-beta", Scope, device, _device, "binding", dayThree, uptime, null));
        Assert.Null(IOSLocalEntitlement.FromVerifiedDevice("full-beta", Scope, device, _device, "binding",
            dayThree, uptime, dayThree.AddMinutes(3)));
    }

    [Fact]
    public void ProSurvivesOnlyExactNaturalTokenExpiryWithoutRenewingOrAuthenticating()
    {
        var device = Active("lifetime");
        var sessionEnd = Now.AddHours(4);
        var shortScope = Scope with { ExpiresAt = sessionEnd };
        var proof = Assert.IsType<IOSLocalEntitlement>(IOSLocalEntitlement.FromVerifiedDevice(
            "full-beta", shortScope, device, _device, "binding", Now, Elapsed, Now));
        var cutoff = Now.AddDays(30);
        Assert.Equal(cutoff, proof.Until);
        var atSessionEnd = Elapsed + 4 * 3_600_000L;
        var signedOut = shortScope with { User = null, ExpiresAt = null };
        Assert.Null(proof.Resolve("full-beta", shortScope, _device, "binding", sessionEnd, atSessionEnd));
        Assert.Null(proof.Resolve("full-beta", signedOut, _device, null, sessionEnd, atSessionEnd));
        Assert.Null(proof.Detach(null, null, sessionEnd, atSessionEnd));
        Assert.Null(proof.Detach(shortScope, "different", sessionEnd, atSessionEnd));
        Assert.Null(proof.Detach(shortScope, "binding", Now, Elapsed));
        Assert.Null(proof.Detach(shortScope with { User = new(Guid.NewGuid(), "other") },
            "binding", sessionEnd, atSessionEnd));
        var detached = Assert.IsType<IOSLocalEntitlement>(proof.Detach(shortScope, "binding", sessionEnd, atSessionEnd));
        Assert.Equal(cutoff, detached.Until);
        Assert.Equal(proof.CheckedAt, detached.CheckedAt);
        Assert.Equal(proof.UptimeMs, detached.UptimeMs);
        Assert.Equal(cutoff, detached.Resolve("full-beta", signedOut, _device, null, sessionEnd, atSessionEnd));
        Assert.Equal(cutoff, detached.Resolve("full-beta", signedOut, _device, null,
            Now.AddDays(29), Elapsed + 29 * 86_400_000L));
        Assert.Null(detached.Resolve("full-beta", signedOut, _device, null, cutoff, Elapsed + 30 * 86_400_000L));
        Assert.Null(detached.Resolve("full-beta", Scope, _device, "binding", sessionEnd, atSessionEnd));
        Assert.Null(detached.Resolve("production", signedOut, _device, null, sessionEnd, atSessionEnd));
        Assert.Null(detached.Resolve("full-beta", signedOut, Guid.NewGuid(), null, sessionEnd, atSessionEnd));
        Assert.Null(detached.Resolve("full-beta", signedOut, _device, null, Now, atSessionEnd));

        // Old schema had a local CheckedAt but no server-derived Until, session
        // fingerprint or elapsed anchor. Even a same-day legacy record needs validation.
        var legacy = proof with { Until = null, SessionBinding = null, UptimeMs = 0, SeenAt = null, SeenUptimeMs = 0 };
        Assert.Null(legacy.Resolve("full-beta", shortScope, _device, "binding", Now, Elapsed));
        Assert.Null(legacy.Detach(shortScope, "binding", sessionEnd, atSessionEnd));
        Assert.Null((legacy with { Detached = true }).Resolve("full-beta", signedOut, _device, null, sessionEnd, atSessionEnd));
        Assert.Null((proof with { Until = Now.AddDays(31) }).Resolve("full-beta", shortScope, _device, "binding", Now, Elapsed));
        Assert.Null((proof with { Kind = "trial" }).Detach(shortScope, "binding", sessionEnd, atSessionEnd));
        Assert.Null((proof with { Kind = "cloud" }).Detach(shortScope, "binding", sessionEnd, atSessionEnd));
    }

    [Fact]
    public void LocalCloudExpiryIsNotTheRetentionDate()
    {
        var end = Now.AddMinutes(30);
        var window = new OfficialCloudRetention("cloud_subscription", end, 30, end.AddDays(30), "active", null);
        var cloud = new OfficialCloudStorageStatus(OfficialCloudStorageState.Available,
            QuotaBytes: 100, ExpiresAt: end, Plan: "cloud", Retention: window);
        var free = Active("free");
        Assert.Null(Issue(free, cloud)); // Manual capacity is not functional Pro.
        Assert.Null(Issue(free, cloud with { Retention = window with { CloudDataStatus = "readonly" } }));
        Assert.Null(Issue(free, cloud with { State = OfficialCloudStorageState.Expired }));
        Assert.Null(Issue(free, cloud with { Plan = "trial" }));
        Assert.Null(IOSLocalEntitlement.FromVerifiedDevice("full-beta", Scope, free, _device, "binding",
            Now, Elapsed, Now.AddHours(1), cloud));
        var trial = Active("trial");
        Assert.Equal(end, Issue(trial with { Membership = trial.Membership with { EntitlementExpiresAt = end } })!.Until);
    }
}
