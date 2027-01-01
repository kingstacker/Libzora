using System.Net;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;

namespace Libzora.Tests;

public sealed partial class OfficialCloudQaObjectStoreTests
{
    [Theory]
    [InlineData("internal", "internal")]
    [InlineData("unclaimed", "unclaimed")]
    [InlineData("prior_trial", "unclaimed")]
    [InlineData("missing_days", null)]
    [InlineData("active", "active")]
    [InlineData("read_only", "read_only")]
    [InlineData("export_only", "read_only")]
    [InlineData("past", "expired")]
    [InlineData("expired", "expired")]
    [InlineData("unknown", null)]
    [InlineData("missing", null)]
    [InlineData("malformed", null)]
    public async Task CompiledFullBetaAccessIsExplicitAndSessionBound(string state, string? expected)
    {
        if (!AccountServerEndpoints.IsFullBetaBuild) return;
        var account = Guid.NewGuid();
        var calls = 0;
        using var client = CreateAccountClient(account, (request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            // Device and quota preflights can run concurrently with the Beta check.
            if (request.RequestUri!.AbsolutePath.StartsWith("/api/accounts/devices/", StringComparison.Ordinal)
                || request.RequestUri.AbsolutePath == "/api/cloud-sync/status")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            calls++;
            Assert.Equal("/api/accounts/beta-access", request.RequestUri.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            var now = DateTimeOffset.UtcNow;
            if (state is "expired" or "missing")
            {
                var status = new HttpResponseMessage(state == "expired" ? HttpStatusCode.Forbidden : HttpStatusCode.NotFound);
                if (state == "expired") status.Headers.Add("X-Libzora-Error", "beta_expired");
                return Task.FromResult(status);
            }
            return Task.FromResult(Reply(new
            {
                trialDays = state == "missing_days" ? (int?)null : 14,
                trialExpiresAt = state == "prior_trial" ? (DateTimeOffset?)now.AddDays(2) : null,
                betaState = state is "prior_trial" or "missing_days" ? "unclaimed" : state is "past" or "malformed" or "export_only" ? "active" : state,
                betaExpiresAt = state is "internal" or "unclaimed" or "prior_trial" or "missing_days" ? (DateTimeOffset?)null : now.AddHours(state is "past" or "export_only" ? -2 : 1),
                betaExportUntil = state is "internal" or "malformed" or "unclaimed" or "prior_trial" or "missing_days" ? (DateTimeOffset?)null : now.AddHours(state == "past" ? -1 : 2)
            }));
        });
        using var accounts = new AccountService(new(_root), new TestHelpers.PlaintextSecretProtector(), client,
            dataRegion: AccountRegion.International, officialCloudProduct: true, officialCloudProductSandbox: true,
            requireInternalBetaForCloudSync: true);
        var signed = await accounts.SignInAsync(OfficialCloudEndpoints.Control(true), "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var scope = OfficialCloudQaObjectStore.ValidateAccount(signed, Enabled(signed));
        await Assert.ThrowsAsync<SyncAuthExpiredException>(() => accounts.GetBetaAccessAsync(
            scope with { SessionGeneration = scope.SessionGeneration + 1 }, default));
        Assert.Equal(0, calls);
        if (state == "missing")
            await Assert.ThrowsAsync<InvalidOperationException>(() => accounts.GetBetaAccessAsync(scope, default));
        else if (expected == null)
            await Assert.ThrowsAsync<InvalidDataException>(() => accounts.GetBetaAccessAsync(scope, default));
        else
        {
            var reply = await accounts.GetBetaAccessAsync(scope, default);
            Assert.Equal(expected, reply.BetaState);
            if (state == "prior_trial") Assert.Null(reply.TrialExpiresAt);
            Assert.Equal(expected is "active" or "read_only", reply.MayExport(DateTimeOffset.UtcNow));
        }
        Assert.True((await accounts.GetStatusAsync()).IsLoggedIn);
        Assert.Equal(1, calls);
        if (expected is not null)
            Assert.Equal(expected is "internal" or "active", await accounts.GetBetaCloudSyncAccessAsync(scope, default) is not null);
        if (expected is not null and not ("internal" or "active"))
        {
            var membership = new DeviceMembershipService(accounts);
            foreach (var provider in new[] { SyncProvider.ICloud, SyncProvider.OfficialCloud })
            {
                using var sync = await membership.TrackSyncAsync(provider, default);
                var denied = await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => sync.AuthorizeAsync());
                Assert.Equal(AccountService.BetaSyncRequirement, denied.Message);
            }
        }
    }

    [Theory]
    [InlineData(SyncProvider.ICloud, "active")]
    [InlineData(SyncProvider.OfficialCloud, "active")]
    [InlineData(SyncProvider.ICloud, "internal")]
    [InlineData(SyncProvider.OfficialCloud, "internal")]
    [InlineData(SyncProvider.ICloud, "lifetime")]
    [InlineData(SyncProvider.ICloud, "wrong_trial")]
    [InlineData(SyncProvider.ICloud, "blocked")]
    [InlineData(SyncProvider.OfficialCloud, "blocked")]
    [InlineData(SyncProvider.OfficialCloud, "no_quota")]
    [InlineData(SyncProvider.OfficialCloud, "no_worker")]
    [InlineData(SyncProvider.OfficialCloud, "expires_during_check")]
    public async Task DesktopFullBetaCloudSyncRequiresLiveAccessAndProviderGrant(SyncProvider provider, string scenario)
    {
        if (!AccountServerEndpoints.IsFullBetaBuild) return;
        var owner = Guid.NewGuid();
        var clock = new LocalClock();
        var now = clock.Now;
        var end = now.AddMinutes(5);
        var cloudEnd = end.AddMinutes(5);
        var member = TrialFor(owner, end) with { TrialDays = 14 };
        if (scenario == "blocked") member = member with { LoggedInDeviceCount = 0, ActivatedDeviceCount = 0 };
        if (scenario == "lifetime") member = member with { Tier = "lifetime", ManualLifetime = true,
            TrialDays = null, TrialClaimed = false, TrialClaimedAt = null, TrialExpiresAt = null, EntitlementExpiresAt = null };
        var revoked = false;
        using var client = CreateAccountClient(owner, (request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/accounts/beta-access")
            {
                var access = !revoked && scenario == "internal"
                    ? new BetaAccess("internal", null, null, 14, end)
                    : new BetaAccess(revoked ? "read_only" : "active", end, end.AddDays(7),
                        scenario == "wrong_trial" ? 7 : 14, end);
                return Task.FromResult(Reply(access));
            }
            if (path == "/api/cloud-sync/status")
            {
                Assert.Equal(SyncProvider.OfficialCloud, provider);
                if (scenario == "expires_during_check") clock.Now = end;
                return Task.FromResult(Reply(new
                {
                    version = 1, uploadEnabled = scenario != "no_worker", uploadTransport = "worker",
                    uploadHost = OfficialCloudEndpoints.Worker(true), maxObjectBytes = 1_000_000_000L,
                    quotaBytes = scenario == "no_quota" ? 0 : 5_000_000_000L, usedBytes = 0, pendingBytes = 0,
                    plan = scenario == "no_quota" ? null : "trial", hasHistory = scenario != "no_quota",
                    expiresAt = scenario == "no_quota" ? (DateTimeOffset?)null : cloudEnd
                }));
            }
            Assert.StartsWith("/api/accounts/devices/", path);
            var device = Guid.Parse(request.RequestUri.Segments[^1]);
            var response = Reply(new DeviceFeatureStatus(member,
                [new(device, "fixture", "desktop", scenario == "blocked" ? "blocked" : "active", now, now)], device));
            response.Headers.Date = now;
            return Task.FromResult(response);
        });
        using var accounts = new AccountService(new(_root), new TestHelpers.PlaintextSecretProtector(), client,
            clock, AccountRegion.International, officialCloudProduct: true, officialCloudProductSandbox: true,
            requireInternalBetaForCloudSync: true);
        var signed = await accounts.SignInAsync(OfficialCloudEndpoints.Control(true), "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var scope = OfficialCloudQaObjectStore.ValidateAccount(signed, Enabled(signed));
        var service = new DeviceMembershipService(accounts);
        using (var operation = await service.TrackSyncAsync(provider, default))
        {
            if (scenario == "blocked")
            {
                // MembershipChecked cancels the transfer immediately. A parallel cloud read can
                // observe that cancellation before the explicit inactive-device check runs.
                var failure = await Record.ExceptionAsync(() => operation.AuthorizeAsync());
                Assert.True(failure is DeviceFeatureRequiredException or OperationCanceledException);
                Assert.True(operation.Token.IsCancellationRequested);
                Assert.Null(operation.VerifiedOfficialCloud);
                return;
            }
            if (scenario is "wrong_trial" or "no_quota" or "no_worker" or "expires_during_check")
            {
                await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => operation.AuthorizeAsync());
                Assert.Null(operation.VerifiedOfficialCloud);
                return;
            }
            var expected = provider == SyncProvider.OfficialCloud && scenario == "internal" ? cloudEnd : end;
            Assert.Equal(expected, await operation.AuthorizeAsync());
            Assert.Equal(provider == SyncProvider.OfficialCloud, operation.VerifiedOfficialCloud is not null);
        }

        // Revocation must win even when a prior device check populated the personal grant cache.
        Assert.NotNull(await accounts.PersonalSyncDisplayDeadlineAsync(scope, default));
        revoked = true;
        using var retry = await service.TrackSyncAsync(provider, default);
        var denied = await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => retry.AuthorizeAsync());
        Assert.Equal(AccountService.BetaSyncRequirement, denied.Message);
        Assert.Null(retry.VerifiedOfficialCloud);
    }
}
