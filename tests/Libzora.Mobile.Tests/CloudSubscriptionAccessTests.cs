using System.Net;
using System.Net.Http.Json;
using Libzora.Core;
using Libzora.iOSHead;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed class CloudSubscriptionAccessTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyLiveBetaDeviceProofUnlocksPaidCloudFeaturesAndKeepsIndependentTrial(bool independentTrial)
    {
        var now = DateTimeOffset.UtcNow;
        var account = Guid.NewGuid();
        var cloudEnd = now.AddHours(1);
        var trialEnd = independentTrial ? now.AddHours(2) : (DateTimeOffset?)null;
        var member = new AccountMembership(account, AccountRegion.International, "pro", true, null,
            MemberEntitlements.DeviceLimit, 1, 1, 0, 0, 0, 0, 0, 0, 0, null,
            TrialClaimed: independentTrial, TrialClaimedAt: trialEnd?.AddDays(-14), TrialExpiresAt: trialEnd,
            EntitlementExpiresAt: trialEnd ?? cloudEnd, TrialDays: 14,
            CloudProExpiresAt: cloudEnd, IndependentTrialProExpiresAt: trialEnd);
        var path = Directory.CreateTempSubdirectory("cloud-device-proof-").FullName;
        try
        {
            Guid device = Guid.Empty;
            var current = member;
            using var http = new HttpClient(new Handler(async (request, token) =>
            {
                var route = request.RequestUri!.AbsolutePath;
                HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
                HttpResponseMessage result;
                if (route == "/api/accounts/full-beta") result = new(HttpStatusCode.NoContent);
                else if (route == "/api/accounts/login")
                {
                    var login = (await request.Content!.ReadFromJsonAsync(AccountJsonContext.Default.AccountCredentials, token))!;
                    device = login.DeviceId;
                    result = Json(new AccountSessionResponse { User = new(account, "fixture_reader"),
                        Region = AccountRegion.International, Token = new string('T', 43), ExpiresAt = now.AddDays(1) });
                }
                else
                {
                    Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                    Assert.Equal("/api/accounts/devices/" + device, route);
                    result = Json(new DeviceFeatureStatus(current,
                        [new(device, "fixture", "iOS", "active", now, now)], device));
                }
                result.Headers.Add("X-Libzora-Full-Beta", "1");
                result.Headers.Date = DateTimeOffset.UtcNow;
                return result;
            }));
            using var accounts = new AccountService(new(path), new Protector(), http,
                dataRegion: AccountRegion.International, officialCloudProduct: true, officialCloudProductSandbox: true);
            var scope = await accounts.SignInAsync(AccountServerEndpoints.AppleStoreKitSandboxServerUrl,
                "fixture_reader", "fictional-test-password");
            var access = new DeviceMembershipService(accounts) { RequireSyncBuyout = true };
            var raw = new DeviceFeatureStatus(member, [new(device, "fixture", "iOS", "active", now, now)], device);
            Assert.False(SyncBuyoutSession.IncludesVerifiedSync(raw, now, scope));
            Assert.Null(IOSLocalEntitlement.FromVerifiedDevice("full-beta", scope, raw, device, "binding", now, 1000, now));
            if (!AccountServerEndpoints.IsFullBetaBuild) return;

            var verified = await access.RefreshAsync();
            Assert.True(SyncBuyoutSession.IncludesVerifiedSync(verified, now, scope));
            Assert.False(SyncBuyoutSession.IncludesVerifiedSync(verified with { }, now, scope));
            Assert.False(SyncBuyoutSession.IncludesVerifiedSync(verified, now, scope with { SessionGeneration = scope.SessionGeneration + 1 }));
            var proof = IOSLocalEntitlement.FromVerifiedDevice("full-beta", scope, verified, device,
                "binding", now, 1000, now);
            Assert.Equal("cloud", proof?.Kind);
            Assert.Equal(trialEnd ?? cloudEnd, proof?.Until);
            using var running = await access.TrackSyncAsync(SyncProvider.ICloud, default);
            Assert.Equal(trialEnd ?? cloudEnd, await running.AuthorizeAsync());
            foreach (var feature in new[] { DeviceFeature.ICloud, DeviceFeature.CustomS3, DeviceFeature.CustomWebDav })
                await access.EnsureFeatureAsync(feature);
            Assert.Equal(independentTrial, SyncBuyoutSession.IncludesVerifiedSync(verified, cloudEnd, scope));
            Assert.False(SyncBuyoutSession.IncludesVerifiedSync(verified, trialEnd ?? cloudEnd, scope));

            current = member with { Tier = "free", HasLifetimeFeatures = false, ActivatedDeviceCount = 0,
                EntitlementExpiresAt = null, CloudProExpiresAt = null, IndependentTrialProExpiresAt = null };
            await access.RefreshAsync();
            Assert.True(running.Token.IsCancellationRequested);
            await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => access.EnsureFeatureAsync(DeviceFeature.ICloud));
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    private sealed class Protector : ISecretProtector
    {
        public byte[] Protect(byte[] data) => data.ToArray();
        public byte[] Unprotect(byte[] data) => data.ToArray();
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }
}
