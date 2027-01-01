using System.Net;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;

namespace Libzora.Tests;

public sealed partial class OfficialCloudQaObjectStoreTests
{
    private sealed class LocalClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task ConfiguredManualClaimNaturalExpiryAndExplicitSignOutAreDistinct()
    {
        var beta = AccountServerEndpoints.IsFullBetaBuild;
        if (!beta && !AccountServerEndpoints.IsProductionBuild) return;
        var owner = Guid.NewGuid();
        var authenticatedCalls = 0;
        using var client = CreateAccountClient(owner, (_, _) =>
        {
            authenticatedCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        var clock = new LocalClock();
        using var accounts = new AccountService(new(_root), new TestHelpers.PlaintextSecretProtector(), client,
            clock, AccountRegion.International, officialCloudProduct: true, officialCloudProductSandbox: beta);
        var origin = OfficialCloudEndpoints.Control(beta);
        var signed = await accounts.SignInAsync(origin, "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var scope = new AccountChangeScope(owner, AccountRegion.International, origin, signed.SessionGeneration);
        var binding = await accounts.GetLocalPerksSessionBindingAsync(scope);
        Assert.NotNull(binding);
        // A cold restart still identifies genuine expiration of the protected
        // session, without accepting the expired credential for a server request.
        using var reopened = new AccountService(new(_root), new TestHelpers.PlaintextSecretProtector(), client,
            clock, AccountRegion.International, officialCloudProduct: true, officialCloudProductSandbox: beta);
        var observed = new List<(AccountStatus? Account, string? Binding)>();
        reopened.LocalGrantEnding += (account, fingerprint) => observed.Add((account, fingerprint));
        clock.Now = signed.ExpiresAt!.Value;
        Assert.False((await reopened.GetStatusAsync()).IsLoggedIn);
        var naturallyExpired = Assert.Single(observed);
        Assert.Equal(signed.User, naturallyExpired.Account?.User);
        Assert.Equal(signed.ServerUrl, naturallyExpired.Account?.ServerUrl);
        Assert.Equal(signed.ExpiresAt, naturallyExpired.Account?.ExpiresAt);
        Assert.Equal(binding, naturallyExpired.Binding);
        Assert.Null(await reopened.GetLocalPerksSessionBindingAsync(scope with { SessionGeneration = null }));
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() =>
            new DeviceMembershipService(reopened) { RequireSyncBuyout = true }.TrackSyncAsync(SyncProvider.OfficialCloud, default));
        Assert.Equal(0, authenticatedCalls);
        observed.Clear();
        await reopened.SignOutAsync();
        var cleared = Assert.Single(observed);
        Assert.Null(cleared.Account);
        Assert.Null(cleared.Binding);
        clock.Now = DateTimeOffset.UtcNow;
        await reopened.SignInAsync(origin, "offline_fixture_reader", AccountHttpHandler.TestPassword);
        observed.Clear();
        await reopened.SignOutAsync();
        cleared = Assert.Single(observed);
        Assert.Null(cleared.Account);
        Assert.Null(cleared.Binding);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(14)]
    [InlineData(30)]
    [InlineData(7, true)]
    public async Task ConfiguredManualClaimChecksDisplayedDaysAndKeepsOriginalDates(int days, bool legacy = false)
    {
        var beta = AccountServerEndpoints.IsFullBetaBuild;
        if (!beta && !AccountServerEndpoints.IsProductionBuild) return;
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var granted = TrialFor(owner, now.AddDays(days).AddMinutes(-1), days) with { TrialDays = legacy ? null : days };
        var claims = 0;
        var edits = false;
        using var client = CreateAccountClient(owner, (request, _) =>
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(OfficialCloudEndpoints.Control(beta), request.RequestUri!.GetLeftPart(UriPartial.Authority));
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri.AbsolutePath == "/api/accounts/beta-access")
                {
                    Assert.True(beta);
                    return Task.FromResult(Reply(new { betaState = "internal", trialDays = days, trialExpiresAt = granted.TrialExpiresAt }));
                }
                var device = Guid.Parse(request.RequestUri.Segments[^1]);
                var member = claims > 0 ? granted : granted with { Tier = "free", TrialAvailable = true,
                    TrialClaimed = false, TrialClaimedAt = null, TrialExpiresAt = null, EntitlementExpiresAt = null,
                    HasLifetimeFeatures = false, ActivatedDeviceCount = 0 };
                return Task.FromResult(Reply(new DeviceFeatureStatus(member, [new(device, "fixture", "iOS", "active", now, now)], device)));
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/accounts/trial", request.RequestUri.AbsolutePath);
            Assert.Equal(days.ToString(), Assert.Single(request.Headers.GetValues("X-Libzora-Trial-Days")));
            ++claims;
            if (!edits) return Task.FromResult(Reply(granted));
            var conflict = new HttpResponseMessage(HttpStatusCode.Conflict);
            conflict.Headers.Add("X-Libzora-Error", "trial_days_changed");
            return Task.FromResult(conflict);
        });
        using var accounts = ProductAccount(new(_root), new TestHelpers.PlaintextSecretProtector(), client, beta);
        var signed = await accounts.SignInAsync(OfficialCloudEndpoints.Control(beta), "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var scope = new AccountChangeScope(owner, signed.Region, signed.ServerUrl, signed.SessionGeneration);
        var service = new DeviceMembershipService(accounts) { RequireSyncBuyout = true };
        var free = await service.RefreshAsync();
        Assert.True(free.Membership.TrialAvailable);
        Assert.False(SyncBuyoutSession.IncludesVerifiedSync(free, now, signed));
        Assert.Equal(legacy ? (int?)null : days, free.Membership.TrialDays);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ClaimTrialAsync(default, scope with { SessionGeneration = -1 }, days));
        foreach (var invalid in new[] { 0, 31 })
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ClaimTrialAsync(default, scope, invalid));
        if (beta) await Assert.ThrowsAsync<InvalidOperationException>(() => service.ClaimTrialAsync(default, scope));
        Assert.Equal(0, claims);
        if (legacy && beta)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ClaimTrialAsync(default, scope, days));
            Assert.Equal(1, claims);
            return; // old Beta response cannot confirm the manual claim
        }
        var first = await service.ClaimTrialAsync(default, scope, days);
        Assert.Equal(1, claims);
        var active = await service.RefreshAsync();
        Assert.True(SyncBuyoutSession.IncludesVerifiedSync(active, now, signed));
        Assert.False(SyncBuyoutSession.IncludesVerifiedSync(active, granted.TrialExpiresAt!.Value, signed));
        Assert.Equal(legacy, SyncBuyoutSession.IncludesSync(active.Membership, now));
        Assert.Equal(first, await service.ClaimTrialAsync(default, scope, days));
        Assert.Equal(2, claims);
        edits = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ClaimTrialAsync(default, scope, days));
        Assert.Equal(3, claims); // never silently retry with a different offer
    }
}
