using System.Net;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;

namespace Libzora.Tests;

public sealed partial class OfficialCloudQaObjectStoreTests
{
    private static AccountMembership TrialFor(Guid account, DateTimeOffset end, int days = 14) =>
        new(account, AccountRegion.International, "trial", true, null,
            MemberEntitlements.DeviceLimit, 1, 1, 0, 0, 0, 0, 0, 0, 0, null,
            TrialClaimed: true, TrialClaimedAt: end.AddDays(-days), TrialExpiresAt: end, EntitlementExpiresAt: end);

    [Fact]
    public void InvitationCannotBeInferredFromTrialOrCopiedIntoProduction()
    {
        var now = DateTimeOffset.UtcNow;
        var end = now.AddHours(1);
        var account = Guid.NewGuid();
        var device = Guid.NewGuid();
        var member = TrialFor(account, end);
        var status = new DeviceFeatureStatus(member, [new(device, "fixture", "iOS", "active", now, now)], device);
        Assert.False(SyncBuyoutSession.IncludesSync(member, now));
        Assert.False(SyncBuyoutSession.IncludesVerifiedSync(status, now));
        Assert.True(SyncBuyoutSession.IncludesSync(TrialFor(account, end, 7), now));
        Assert.False(SyncBuyoutSession.IncludesSync(TrialFor(account, end, 8), now));
        Assert.False(SyncBuyoutSession.IncludesSync(TrialFor(account, end, 7), end));
    }

    [Theory]
    [InlineData("active", true)]
    [InlineData("seven", true)]
    [InlineData("configured_internal", true)]
    [InlineData("configured_short", true)]
    [InlineData("configured_long", true)]
    [InlineData("configured_seven", true)]
    [InlineData("wrong_days", false)]
    [InlineData("wrong_trial_end", false)]
    [InlineData("internal", false)]
    [InlineData("read_only", false)]
    [InlineData("expired", false)]
    [InlineData("mismatched_deadline", false)]
    [InlineData("mismatched_export", false)]
    [InlineData("mismatched_feature", false)]
    [InlineData("inactive_device", false)]
    [InlineData("wrong_activated_count", false)]
    [InlineData("wrong_account", false)]
    [InlineData("wrong_region", false)]
    [InlineData("no_endpoint", false)]
    [InlineData("past", false)]
    [InlineData("future", false)]
    public async Task CompiledFullBetaValidatesDeviceAndInvitationBeforePersonalSync(string scenario, bool grant)
    {
        if (!AccountServerEndpoints.IsFullBetaBuild) return;
        var now = DateTimeOffset.UtcNow;
        var end = scenario == "past" ? now.AddMinutes(-1) : scenario == "future" ? now.AddDays(15) : now.AddMinutes(5);
        var account = Guid.NewGuid();
        var days = scenario switch
        {
            "seven" or "configured_seven" => 7, "configured_short" => 1, "configured_long" => 30,
            "configured_internal" => 12, _ => 14
        };
        var member = TrialFor(account, end, days) with { TrialDays = scenario == "seven" ? null : days };
        member = scenario switch
        {
            "mismatched_feature" => member with { EntitlementExpiresAt = end.AddMinutes(-1) },
            "inactive_device" => member with { LoggedInDeviceCount = 0, ActivatedDeviceCount = 0 },
            "wrong_activated_count" => member with { ActivatedDeviceCount = 0 },
            "wrong_account" => member with { AccountId = Guid.NewGuid() },
            "wrong_region" => member with { Region = AccountRegion.China },
            _ => member
        };
        var proofs = 0;
        var readOnly = false;
        using var http = CreateAccountClient(account, (request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(OfficialCloudEndpoints.Control(true), request.RequestUri!.GetLeftPart(UriPartial.Authority));
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            if (request.RequestUri.AbsolutePath == "/api/accounts/beta-access")
            {
                proofs++;
                if (scenario == "no_endpoint") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                if (scenario == "expired")
                {
                    var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
                    response.Headers.Add("X-Libzora-Error", "beta_expired");
                    return Task.FromResult(response);
                }
                return Task.FromResult(Reply(new
                {
                    trialDays = scenario == "wrong_days" ? 10 : days,
                    trialExpiresAt = scenario == "wrong_trial_end" ? end.AddSeconds(1)
                        : scenario == "internal" ? (DateTimeOffset?)null : end,
                    betaState = scenario is "internal" or "configured_internal" ? "internal" : readOnly || scenario == "read_only" ? "read_only" : "active",
                    betaExpiresAt = scenario is "internal" or "configured_internal" ? (DateTimeOffset?)null : scenario == "mismatched_deadline" ? end.AddSeconds(1) : end,
                    betaExportUntil = scenario is "internal" or "configured_internal" ? (DateTimeOffset?)null : end.AddDays(scenario == "mismatched_export" ? 8 : 7)
                }));
            }
            Assert.StartsWith("/api/accounts/devices/", request.RequestUri.AbsolutePath);
            var device = Guid.Parse(request.RequestUri.Segments[^1]);
            var state = scenario == "inactive_device" ? "blocked" : "active";
            return Task.FromResult(Reply(new DeviceFeatureStatus(member,
                [new(device, "fixture", "iOS", state, now, now)], device)));
        });
        using var accounts = ProductAccount(new(_root), new TestHelpers.PlaintextSecretProtector(), http, true);
        var scope = await accounts.SignInAsync(OfficialCloudEndpoints.Control(true), "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var service = new DeviceMembershipService(accounts) { RequireSyncBuyout = true };
        if (scenario is "wrong_account" or "wrong_region" or "wrong_activated_count" or "no_endpoint")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RefreshAsync());
            Assert.Equal(scenario == "no_endpoint" ? 1 : 0, proofs);
            return;
        }
        var status = await service.RefreshAsync();
        Assert.Equal(grant, SyncBuyoutSession.IncludesVerifiedSync(status, now, scope));
        Assert.False(SyncBuyoutSession.IncludesVerifiedSync(status, end, scope));
        if (scenario == "active")
        {
            Assert.False(SyncBuyoutSession.IncludesSync(status.Membership, now));
            Assert.False(SyncBuyoutSession.IncludesVerifiedSync(status with { }, now));
            Assert.False(SyncBuyoutSession.IncludesVerifiedSync(status, now, scope with { SessionGeneration = scope.SessionGeneration + 1 }));
            Assert.False(SyncBuyoutSession.IncludesVerifiedSync(status, now, scope with { Region = AccountRegion.China }));
            Assert.False(SyncBuyoutSession.IncludesVerifiedSync(status, now, scope with { ServerUrl = AccountServerEndpoints.InternationalDefaultServerUrl }));
            Assert.False(SyncBuyoutSession.IncludesVerifiedSync(status, now, scope with { User = new(Guid.NewGuid(), "other") }));
        }
        foreach (var provider in new[] { SyncProvider.ICloud, SyncProvider.S3, SyncProvider.WebDav })
        {
            using var session = await service.TrackSyncAsync(provider, default);
            if (grant) Assert.Equal(end, await session.AuthorizeAsync());
            else await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => session.AuthorizeAsync());
        }
        if (scenario == "seven") Assert.Equal(0, proofs);
        if (scenario != "active") return;
        Assert.Equal(4, proofs); // No reuse across providers or operations.
        using var running = await service.TrackSyncAsync(SyncProvider.ICloud, default);
        await running.AuthorizeAsync();
        readOnly = true;
        await service.RefreshAsync();
        Assert.True(running.Token.IsCancellationRequested);
    }
}
