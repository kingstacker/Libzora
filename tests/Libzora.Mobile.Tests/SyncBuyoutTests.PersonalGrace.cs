using System.Net;
using System.Net.Http.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed partial class SyncBuyoutTests
{
    private sealed class DatedDeviceRoute(MembershipHttpHandler inner) : DelegatingHandler(inner)
    {
        public int Requests { get; private set; }
        public HttpStatusCode? Failure { get; set; }
        public bool Timeout { get; set; }
        public TimeSpan Skew { get; set; }
        public bool Delay { get; set; }
        public TaskCompletionSource Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (!request.RequestUri!.AbsolutePath.Contains("/devices/")) return await base.SendAsync(request, token);
            Requests++;
            if (Timeout) throw new TaskCanceledException();
            if (Failure is { } failure)
            {
                var response = new HttpResponseMessage(failure);
                if (failure == HttpStatusCode.ServiceUnavailable)
                {
                    response.Headers.Add("X-Libzora-Error", "maintenance");
                    response.Headers.RetryAfter = new(TimeSpan.FromMinutes(10));
                }
                return response;
            }
            var reply = await base.SendAsync(request, token);
            reply.Headers.Date = inner.Now + Skew;
            if (Delay)
            {
                Received.TrySetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            }
            return reply;
        }
    }

    private HttpClient DatedClient(out DatedDeviceRoute route, bool manual = false)
    {
        _server.UseMinimalMembershipContract = false;
        _server.TransformStatus = s => s with { Membership = s.Membership with
        {
            ManualLifetime = manual && s.Membership.Tier == "lifetime",
            AppleStoreKitLifetime = !manual && s.Membership.Tier == "lifetime",
            EntitlementExpiresAt = s.Membership.Tier == "trial" ? s.Membership.TrialExpiresAt : null
        } };
        route = new(_server);
        return new(route);
    }

    private AccountService Reopen(HttpClient http) => new(_root, new Protector(), http, _clock, dataRegion: Region);
    private static DeviceMembershipService Gated(AccountService service) => new(service) { RequireSyncBuyout = true };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DailyPersonalProofIsSharedByThreeProvidersButNotOfficialCloud(bool manual)
    {
        await Login();
        using var http = DatedClient(out var route, manual);
        using var accounts = Reopen(http);
        var access = Gated(accounts);
        await access.EnsureFeatureAsync(DeviceFeature.ICloud);
        _clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));
        await access.EnsureFeatureAsync(DeviceFeature.CustomS3);
        await access.EnsureFeatureAsync(DeviceFeature.CustomWebDav);
        Assert.Equal(1, route.Requests);
        using var reopened = Reopen(http);
        await Gated(reopened).EnsureFeatureAsync(DeviceFeature.CustomS3);
        Assert.Equal(1, route.Requests);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await Gated(reopened).EnsureFeatureAsync(DeviceFeature.CustomWebDav);
        Assert.Equal(2, route.Requests);
        _server.Offline = true;
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => access.EnsureFeatureAsync(DeviceFeature.OfficialR2Sync));
        await Assert.ThrowsAsync<InvalidOperationException>(() => access.RefreshAsync());
        await access.EnsureFeatureAsync(DeviceFeature.ICloud);
    }

    [Fact]
    public async Task OutageNeverSlidesSevenDayDeadlineAndRunningWorkStopsAtBoundary()
    {
        await Login();
        using var http = DatedClient(out var route);
        using (var original = Reopen(http)) await Gated(original).EnsureFeatureAsync(DeviceFeature.CustomS3);
        _clock.Advance(TimeSpan.FromDays(1));
        route.Failure = HttpStatusCode.ServiceUnavailable;
        using var restarted = Reopen(http);
        await Gated(restarted).EnsureFeatureAsync(DeviceFeature.ICloud);
        Assert.True(restarted.InMaintenance);
        var paused = await Assert.ThrowsAsync<AccountApiException>(() => Gated(restarted).RefreshAsync());
        Assert.Equal("maintenance", paused.Code);
        Assert.Equal(600, paused.RetryAfterSeconds);
        Assert.Equal(2, route.Requests);
        _clock.Advance(TimeSpan.FromMinutes(9));
        await Gated(restarted).EnsureFeatureAsync(DeviceFeature.CustomWebDav);
        Assert.Equal(2, route.Requests);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Gated(restarted).EnsureFeatureAsync(DeviceFeature.CustomS3);
        Assert.Equal(3, route.Requests);
        _clock.Advance(TimeSpan.FromDays(6) - TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        route.Failure = null;
        _server.Offline = true;
        using var later = Reopen(http);
        using var run = await Gated(later).TrackSyncAsync(SyncProvider.S3, default);
        await run.AuthorizeAsync();
        Assert.False(run.Token.IsCancellationRequested);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(run.Token.IsCancellationRequested);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Gated(later).EnsureFeatureAsync(DeviceFeature.ICloud));
        _server.Offline = false;
        await Gated(later).EnsureFeatureAsync(DeviceFeature.ICloud);
    }

    [Fact]
    public async Task SavedProviderSurvivesRestartAndStopsBeforeOpeningAtHardExpiry()
    {
        await Login();
        using var http = DatedClient(out var route);
        S3SyncService Service(AccountService account) => new(AccountRegionPaths.ForRegion(_root, Region),
            new Protector(), account, Region, Gated(account), SyncProviderRegistry.CreateDefault().Register(_store));
        using (var first = Reopen(http))
        {
            var sync = Service(first);
            await sync.SaveSettingsAsync((await sync.LoadSettingsAsync()).DeviceId, _settings);
        }
        _clock.Advance(TimeSpan.FromDays(2));
        route.Failure = HttpStatusCode.ServiceUnavailable;
        using var current = Reopen(http);
        var service = Service(current);
        var profile = (await service.LoadSettingsAsync()).Settings;
        _store.Finish.TrySetResult();
        await service.TestConnectionAsync(profile);
        Assert.Equal(1, _store.Opens);
        var account = await current.GetStatusAsync();
        var scope = new AccountChangeScope(account.User!.Id, account.Region, account.ServerUrl, account.SessionGeneration);
        Assert.NotNull(await current.PersonalSyncDisplayDeadlineAsync(scope, default));
        _clock.Advance(TimeSpan.FromDays(5));
        var expired = await Assert.ThrowsAsync<AccountApiException>(() => service.TestConnectionAsync(profile));
        Assert.Equal("maintenance", expired.Code);
        Assert.Null(await current.PersonalSyncDisplayDeadlineAsync(scope, default));
        Assert.Equal(1, _store.Opens);
        Assert.Equal(profile, (await service.LoadSettingsAsync()).Settings);
    }

    [Fact]
    public async Task TrialRechecksAtOneDayAndCannotOutliveOriginalExpiry()
    {
        await Login();
        using var http = DatedClient(out var route);
        using var accounts = Reopen(http);
        var access = Gated(accounts);
        _server.LifetimeFeatures = false;
        _server.TrialAvailable = true;
        await access.ClaimTrialAsync();
        await access.EnsureFeatureAsync(DeviceFeature.CustomWebDav);
        _server.Offline = true;
        _clock.Advance(TimeSpan.FromHours(23));
        await access.EnsureFeatureAsync(DeviceFeature.CustomS3);
        Assert.Equal(1, route.Requests);
        _clock.Advance(TimeSpan.FromHours(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => access.EnsureFeatureAsync(DeviceFeature.CustomS3));
        _server.Offline = false;
        _clock.Advance(TimeSpan.FromHours(143));
        await access.EnsureFeatureAsync(DeviceFeature.ICloud);
        _server.Offline = true;
        _clock.Advance(TimeSpan.FromHours(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => access.EnsureFeatureAsync(DeviceFeature.ICloud));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task ExplicitFailureCannotBecomeGraceOnNextNetworkError(HttpStatusCode failure)
    {
        await Login();
        using var http = DatedClient(out var route);
        using var accounts = Reopen(http);
        var access = Gated(accounts);
        await access.EnsureFeatureAsync(DeviceFeature.CustomWebDav);
        _clock.Advance(TimeSpan.FromDays(1));
        route.Failure = failure;
        var error = await Record.ExceptionAsync(() => access.EnsureFeatureAsync(DeviceFeature.CustomWebDav));
        if (failure == HttpStatusCode.Unauthorized)
        {
            // Session invalidation can cancel the transfer before the HTTP error arrives.
            Assert.True(error is OperationCanceledException or DeviceFeatureRequiredException);
            Assert.False((await accounts.GetStatusAsync()).IsLoggedIn);
        }
        else Assert.IsAssignableFrom<InvalidOperationException>(error);
        route.Failure = null;
        _server.Offline = true;
        using var restarted = Reopen(http);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Gated(restarted).EnsureFeatureAsync(DeviceFeature.CustomS3));
    }

    [Theory]
    [InlineData("clock")]
    [InlineData("refund")]
    [InlineData("new-login")]
    [InlineData("invalid-reply")]
    [InlineData("corrupt")]
    [InlineData("skew")]
    public async Task PersonalGrantNeverSurvivesInvalidEvidence(string change)
    {
        await Login();
        using var http = DatedClient(out var route);
        using var accounts = Reopen(http);
        var access = Gated(accounts);
        await access.EnsureFeatureAsync(DeviceFeature.CustomS3);
        _clock.Advance(TimeSpan.FromDays(2));
        route.Timeout = true;
        await access.EnsureFeatureAsync(DeviceFeature.ICloud);
        route.Timeout = false;
        switch (change)
        {
            case "clock": _clock.Advance(TimeSpan.FromHours(-36)); break;
            case "refund": _server.LifetimeFeatures = false; await access.RefreshAsync(); break;
            case "new-login": await accounts.SignOutAsync(); await Login(); break;
            case "invalid-reply":
                _server.TransformStatus = s => s with { CurrentDeviceId = Guid.NewGuid() };
                await Assert.ThrowsAsync<InvalidOperationException>(() => access.RefreshAsync());
                break;
            case "corrupt":
                await File.WriteAllBytesAsync(Directory.GetFiles(_root.Root, "personal-sync-v1.bin", SearchOption.AllDirectories).Single(), [1, 2]);
                break;
            case "skew": route.Skew = TimeSpan.FromHours(1); await access.RefreshAsync(); break;
        }
        using var restarted = Reopen(http);
        _server.Offline = true;
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Gated(restarted).EnsureFeatureAsync(DeviceFeature.ICloud));
    }

    [Fact]
    public async Task DelayedDeviceReplyCannotReissueProofAfterVerifiedStoreKitRefund()
    {
        await Login();
        using var http = DatedClient(out var route);
        using var accounts = Reopen(http);
        var access = Gated(accounts);
        await access.EnsureFeatureAsync(DeviceFeature.ICloud);
        var status = await accounts.GetStatusAsync();
        var scope = new AccountChangeScope(status.User!.Id, status.Region, status.ServerUrl, status.SessionGeneration);
        route.Delay = true;
        var checking = access.RefreshAsync();
        await route.Received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _server.StoreKitReply = (request, member) => new(HttpStatusCode.OK) { Content = request.Method == HttpMethod.Get
            ? JsonContent.Create(new StoreKitConfiguration(true, "test.sync", scope.AccountId))
            : JsonContent.Create(member with { Tier = "free", HasLifetimeFeatures = false, AppleStoreKitLifetime = false }) };
        await accounts.VerifyStoreKitTransactionAsync(scope, "test.sync", "123");
        route.Resume.TrySetResult();
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => checking);
        _server.Offline = true;
        using var reopened = Reopen(http);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Gated(reopened).EnsureFeatureAsync(DeviceFeature.ICloud));
    }
}
