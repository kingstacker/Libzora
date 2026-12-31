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
            calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/accounts/beta-access", request.RequestUri!.AbsolutePath);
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
                betaState = state is "prior_trial" or "missing_days" ? "unclaimed" : state is "past" or "malformed" ? "active" : state,
                betaExpiresAt = state is "internal" or "unclaimed" or "prior_trial" or "missing_days" ? (DateTimeOffset?)null : now.AddHours(state == "past" ? -2 : 1),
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
            Assert.Equal(expected == "internal", await accounts.HasInternalBetaCloudSyncAccessAsync(scope, default));
        if (expected is not null and not "internal")
        {
            var membership = new DeviceMembershipService(accounts);
            foreach (var provider in new[] { SyncProvider.ICloud, SyncProvider.OfficialCloud })
            {
                using var sync = await membership.TrackSyncAsync(provider, default);
                var denied = await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => sync.AuthorizeAsync());
                Assert.Equal(AccountService.InternalBetaSyncRequirement, denied.Message);
            }
        }
    }
}
