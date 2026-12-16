using System.Net;
using System.Net.Http.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;

namespace Libzora.Tests;

public sealed class OfficialCloudStorageTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "libzora-cloud-quota-test-" + Guid.NewGuid().ToString("N"));
    private const string Endpoint = "https://reader.example.invalid";
    private const string AlternateEndpoint = "https://another.example.invalid";
    private static readonly DateTimeOffset Future = DateTimeOffset.UtcNow.AddDays(7);

    [Fact]
    public async Task ReadsOnlyOfficialCloudCapacityFromCurrentAccountAndSubtractsReservations()
    {
        using var handler = new AccountHttpHandler
        {
            OfficialCloudReply = (request, _) =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(Endpoint + "/api/cloud-sync/status", request.RequestUri!.AbsoluteUri);
                Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
                Assert.Equal("international", Assert.Single(request.Headers.GetValues("X-Libzora-Region")));
                Assert.Null(request.Content);
                return Task.FromResult(Quota("cloud", 5_000_000_000, 1_000_000_000, 500_000_000, Future));
            }
        };
        using var client = new HttpClient(handler);
        using var accounts = new AccountService(new(_path), new Protector(), client);
        await SignInAsync(accounts);

        var result = await accounts.GetOfficialCloudStorageAsync();
        Assert.Equal(new(OfficialCloudStorageState.Available, 5_000_000_000, 1_000_000_000, 500_000_000, Future, Plan: "cloud"), result);
        Assert.Equal(3_500_000_000, result.RemainingBytes);
        Assert.Equal(0, (result with { UsedBytes = long.MaxValue, PendingBytes = long.MaxValue }).RemainingBytes);
    }

    [Theory]
    [InlineData(false, "cloud", "app_store", "app_store")]
    [InlineData(true, "cloud_plus", "app_store_sandbox", "app_store_sandbox")]
    [InlineData(true, "cloud", "app_store", null)]
    [InlineData(false, "cloud_plus", "app_store_sandbox", null)]
    [InlineData(true, "trial", "app_store_sandbox", null)]
    [InlineData(false, "cloud", "admin_grant", null)]
    [InlineData(false, "cloud", null, null)]
    [InlineData(false, "cloud", "malformed_number", null)]
    public async Task SubscriptionSourceRequiresAnExplicitProviderInTheSameTrustedEnvironment(
        bool sandbox, string plan, string? source, string? expected)
    {
        var quota = plan == "trial" ? 500_000_000L : plan == "cloud_plus" ? 20_000_000_000L : 5_000_000_000L;
        using var handler = new AccountHttpHandler
        {
            OfficialCloudReply = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { version = 1, plan, quotaBytes = quota,
                    usedBytes = 4_000_000L, pendingBytes = 1_000_000L, expiresAt = Future, hasHistory = true,
                    subscriptionSource = source == "malformed_number" ? (object)7 : source })
            })
        };
        using var client = new HttpClient(handler);
        var origin = OfficialCloudEndpoints.Control(sandbox);
        using var accounts = new AccountService(new(_path), new Protector(), client,
            dataRegion: AccountRegion.International, defaultServerUrl: _ => origin, officialCloudProduct: true, officialCloudProductSandbox: sandbox);
        await accounts.SignInAsync(origin, "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var result = await accounts.GetOfficialCloudStorageAsync();
        Assert.Equal(OfficialCloudStorageState.Available, result.State);
        Assert.Equal(expected, result.SubscriptionSource);
        Assert.Equal(4_000_000L, result.UsedBytes);
        Assert.Equal(quota - 5_000_000L, result.RemainingBytes);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("old_server")]
    [InlineData("wrong_target")]
    [InlineData("malformed_target")]
    [InlineData("malformed_deadline")]
    [InlineData("expired_hint")]
    [InlineData("overlong_hint")]
    [InlineData("plus_already_effective")]
    [InlineData("manual_grant")]
    [InlineData("production")]
    public async Task PendingUpgradeNeverChangesBasePlanQuotaOrAccess(string scenario)
    {
        var sandbox = scenario != "production";
        var presentedPlan = scenario == "plus_already_effective" ? "cloud_plus" : "cloud";
        var deadline = DateTimeOffset.UtcNow.AddMinutes(6);
        var paidSource = scenario == "manual_grant" ? "admin_grant" : sandbox ? "app_store_sandbox" : "app_store";
        using var handler = new AccountHttpHandler
        {
            OfficialCloudReply = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    version = 1, plan = presentedPlan, quotaBytes = 500_000_000L,
                    usedBytes = 4_000_000L, pendingBytes = 1_000_000L, expiresAt = Future, hasHistory = true,
                    subscriptionSource = paidSource,
                    pendingUpgradePlan = scenario switch
                    {
                        "old_server" => null, "wrong_target" => "cloud", "malformed_target" => (object)9, _ => "cloud_plus"
                    },
                    pendingUpgradeExpiresAt = scenario switch
                    {
                        "old_server" => null, "malformed_deadline" => (object)"yesterday",
                        "expired_hint" => DateTimeOffset.UtcNow.AddMinutes(-1),
                        "overlong_hint" => DateTimeOffset.UtcNow.AddMinutes(21), _ => deadline
                    }
                })
            })
        };
        using var client = new HttpClient(handler);
        var origin = OfficialCloudEndpoints.Control(sandbox);
        using var accounts = new AccountService(new(_path), new Protector(), client,
            dataRegion: AccountRegion.International, defaultServerUrl: _ => origin,
            officialCloudProduct: true, officialCloudProductSandbox: sandbox);
        await accounts.SignInAsync(origin, "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var result = await accounts.GetOfficialCloudStorageAsync();
        Assert.Equal(scenario == "valid" ? deadline : (DateTimeOffset?)null, result.PendingUpgradeExpiresAt);
        Assert.Equal(presentedPlan, result.Plan);
        Assert.Equal(Future, result.ExpiresAt);
        Assert.Equal(495_000_000L, result.RemainingBytes);
        Assert.False(result.SyncAvailable);
    }

    [Theory]
    [InlineData("trial", 500_000_000, true, true, OfficialCloudStorageState.Available, "trial")]
    [InlineData("trial", 500_000_000, false, true, OfficialCloudStorageState.Available, "trial")]
    [InlineData("cloud_plus", 20_000_000_000, true, true, OfficialCloudStorageState.Available, "cloud_plus")]
    [InlineData("future_tier", 40_000_000_000, true, true, OfficialCloudStorageState.Available, null)]
    [InlineData(null, 0, true, false, OfficialCloudStorageState.NotEnrolled, null)]
    [InlineData(null, 0, true, true, OfficialCloudStorageState.Expired, null)]
    public async Task OfficialCloudTrialCapabilityIsSeparateFromTheActivePlan(string? plan, long quota,
        bool trialEnabled, bool hasHistory, OfficialCloudStorageState expected, string? expectedPlan)
    {
        using var handler = new AccountHttpHandler
        {
            OfficialCloudReply = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { version = 1, plan, quotaBytes = quota, usedBytes = quota == 0 ? 0 : 100_000_000,
                    pendingBytes = quota == 0 ? 0 : 25_000_000, expiresAt = quota == 0 ? (DateTimeOffset?)null : Future,
                    hasHistory, trialEnabled })
            })
        };
        using var client = new HttpClient(handler);
        using var accounts = new AccountService(new(_path), new Protector(), client);
        await SignInAsync(accounts);

        var result = await accounts.GetOfficialCloudStorageAsync();
        Assert.Equal(expected, result.State);
        Assert.Equal(expectedPlan, result.Plan);
        Assert.Equal(trialEnabled, result.TrialEnabled);
        Assert.Equal(quota, result.QuotaBytes);
        Assert.Equal(quota == 0 ? 0 : quota - 125_000_000, result.RemainingBytes);
    }

    [Theory]
    [InlineData("empty", OfficialCloudStorageState.NotEnrolled)]
    [InlineData("history", OfficialCloudStorageState.Expired)]
    [InlineData("elapsed", OfficialCloudStorageState.Expired)]
    [InlineData("disabled", OfficialCloudStorageState.Disabled)]
    [InlineData("old", OfficialCloudStorageState.Unavailable)]
    [InlineData("bad-version", OfficialCloudStorageState.Unavailable)]
    [InlineData("missing-pending", OfficialCloudStorageState.Unavailable)]
    [InlineData("malformed-trial-capability", OfficialCloudStorageState.Unavailable)]
    [InlineData("negative", OfficialCloudStorageState.Unavailable)]
    [InlineData("large", OfficialCloudStorageState.Unavailable)]
    [InlineData("legacy-denied", OfficialCloudStorageState.Unavailable)]
    public async Task NonActiveReplyDoesNotInventCapacity(string scenario, OfficialCloudStorageState expected)
    {
        using var handler = new AccountHttpHandler
        {
            OfficialCloudReply = (_, _) => Task.FromResult(scenario switch
            {
                "empty" => Quota(null, 0, 0, 0, null, history: false),
                "history" => Quota(null, 0, 100, 0, null, history: true),
                "elapsed" => Quota("cloud", 5_000_000_000, 0, 0, DateTimeOffset.UtcNow.AddDays(-1)),
                "disabled" => Error(HttpStatusCode.ServiceUnavailable, "cloud_disabled"),
                "old" => new(HttpStatusCode.NotFound),
                "bad-version" => Quota(null, 0, 0, 0, null, version: 2),
                "missing-pending" => new(HttpStatusCode.OK) { Content = JsonContent.Create(new
                    { version = 1, plan = "cloud", quotaBytes = 100, usedBytes = 50, expiresAt = Future, hasHistory = true }) },
                "negative" => Quota("cloud", 100, 10, -1, Future),
                "malformed-trial-capability" => new(HttpStatusCode.OK) { Content = JsonContent.Create(new
                    { version = 1, plan = (string?)null, quotaBytes = 0, usedBytes = 0, pendingBytes = 0, hasHistory = false, trialEnabled = "true" }) },
                "large" => new(HttpStatusCode.OK) { Content = new StringContent(new string('x', 5000)) },
                _ => Error(HttpStatusCode.Forbidden, "cloud_entitlement_required")
            })
        };
        using var client = new HttpClient(handler);
        using var accounts = new AccountService(new(_path), new Protector(), client);
        await SignInAsync(accounts);
        var status = await accounts.GetOfficialCloudStorageAsync();
        Assert.Equal(new OfficialCloudStorageStatus(expected), status);
        Assert.True((await accounts.GetStatusAsync()).IsLoggedIn);
    }

    [Fact]
    public async Task SignedOutChinaAndMismatchedBackendDoNotRequestCapacity()
    {
        using var handler = new AccountHttpHandler();
        using var client = new HttpClient(handler);
        using var accounts = new AccountService(new(_path), new Protector(), client, enforceRegionalAvailability: false);
        Assert.Equal(OfficialCloudStorageState.NotApplicable, (await accounts.GetOfficialCloudStorageAsync()).State);
        var scope = await SignInAsync(accounts);
        var wrongEndpoint = new AccountChangeScope(scope.User!.Id, scope.Region, AlternateEndpoint, scope.SessionGeneration);
        Assert.Equal(OfficialCloudStorageState.NotApplicable, (await accounts.GetOfficialCloudStorageAsync(wrongEndpoint, default)).State);
        var wrongAccount = wrongEndpoint with { ServerUrl = scope.ServerUrl, AccountId = Guid.NewGuid() };
        Assert.Equal(OfficialCloudStorageState.NotApplicable, (await accounts.GetOfficialCloudStorageAsync(wrongAccount, default)).State);
        await accounts.SelectRegionAsync(AccountRegion.China);
        await SignInAsync(accounts);
        Assert.Equal(OfficialCloudStorageState.NotApplicable, (await accounts.GetOfficialCloudStorageAsync()).State);
        Assert.Equal(0, handler.OfficialCloudRequests);
    }

    [Theory]
    [InlineData("region")]
    [InlineData("backend")]
    [InlineData("cancel")]
    public async Task InFlightReplyIsNotReturnedAfterScopeChangeOrCallerCancellation(string outcome)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new AccountHttpHandler
        {
            OfficialCloudReply = async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task; // Simulate a transport that delivers even after caller cancellation.
                return Quota("cloud", 5_000_000_000, 0, 0, Future);
            }
        };
        using var client = new HttpClient(handler);
        using var accounts = new AccountService(new(_path), new Protector(), client);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await SignInAsync(accounts);
        using var caller = new CancellationTokenSource();
        var read = accounts.GetOfficialCloudStorageAsync(caller.Token);
        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            switch (outcome)
            {
                case "cancel": caller.Cancel(); break;
                case "region": await accounts.SelectRegionAsync(AccountRegion.China, deadline.Token); break;
                default:
                    await accounts.SignInAsync(AlternateEndpoint, "offline_fixture_reader", AccountHttpHandler.TestPassword,
                        cancellationToken: deadline.Token);
                    break;
            }
        }
        finally { release.TrySetResult(); }
        if (outcome == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await read; });
        else Assert.Equal(OfficialCloudStorageState.NotApplicable, (await read).State);
    }

    private static Task<AccountStatus> SignInAsync(AccountService accounts) =>
        accounts.SignInAsync(Endpoint, "offline_fixture_reader", AccountHttpHandler.TestPassword);

    private static HttpResponseMessage Quota(string? plan, long quota, long used, long pending, DateTimeOffset? expiresAt,
        bool history = true, int version = 1) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
                { version, plan, quotaBytes = quota, usedBytes = used, pendingBytes = pending, expiresAt, hasHistory = history, maxObjectBytes = 1_000_000 })
        };

    private static HttpResponseMessage Error(HttpStatusCode status, string code)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Add("X-Libzora-Error", code);
        return response;
    }

    public void Dispose() { if (Directory.Exists(_path)) Directory.Delete(_path, true); }

    private sealed class Protector : ISecretProtector
    {
        public byte[] Protect(byte[] data) => data;
        public byte[] Unprotect(byte[] data) => data;
    }
}
