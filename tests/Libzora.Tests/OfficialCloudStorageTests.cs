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

    [Theory]
    [InlineData("valid")]
    [InlineData("missing")]
    [InlineData("negative")]
    [InlineData("wrong-type")]
    [InlineData("foreign-period")]
    public async Task PeriodUsageIsOptionalValidatedAndCannotInvalidateCapacity(string scenario)
    {
        var since = DateTimeOffset.UtcNow.AddHours(-1);
        var usage = new Dictionary<string, object>
        {
            ["periodStart"] = since.AddDays(-1), ["periodEnd"] = Future, ["measuredSince"] = since,
            ["putRequests"] = 4L, ["getRequests"] = 7L, ["headRequests"] = 2L,
            ["listRequests"] = 1L, ["deleteRequests"] = 0L, ["downloadBytes"] = 1234L,
            ["downloadUnlimited"] = true
        };
        if (scenario == "missing") usage.Remove("downloadBytes");
        if (scenario == "negative") usage["getRequests"] = -1L;
        if (scenario == "wrong-type") usage["getRequests"] = "not-a-count";
        if (scenario == "foreign-period") usage["periodEnd"] = Future.AddDays(1);
        using var handler = new AccountHttpHandler { OfficialCloudReply = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { version = 1, plan = "cloud", quotaBytes = 5_000_000_000L,
                usedBytes = 100L, pendingBytes = 0L, expiresAt = Future, hasHistory = true, usage })
        }) };
        using var client = new HttpClient(handler);
        using var accounts = new AccountService(new(_path), new Protector(), client);
        await SignInAsync(accounts);
        var result = await accounts.GetOfficialCloudStorageAsync();
        Assert.Equal(OfficialCloudStorageState.Available, result.State);
        if (scenario == "valid") { Assert.Equal(1234, result.Usage!.DownloadBytes); Assert.True(result.Usage.DownloadUnlimited); }
        else Assert.Null(result.Usage);
    }

    private sealed class OfferTransport(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (!AccountServerEndpoints.IsFullBetaBuild) return await base.SendAsync(request, token);
            const string marker = "X-Libzora-Full-Beta";
            Assert.Equal("1", Assert.Single(request.Headers.GetValues(marker)));
            var reply = request.RequestUri!.AbsolutePath == "/api/accounts/full-beta"
                ? new HttpResponseMessage(HttpStatusCode.NoContent) : await base.SendAsync(request, token);
            reply.Headers.Add(marker, "1");
            return reply;
        }
    }

    [Theory]
    [InlineData("unclaimed", 5_000_000_000L, true)]
    [InlineData("unclaimed", 5_000_000_001L, false)]
    [InlineData("internal", 5_000_000_000L, false)]
    [InlineData(null, 5_000_000_000L, false)]
    [InlineData("internal", 500_000_000L, false)]
    [InlineData("internal", 1_000_000_000L, true)]
    [InlineData("internal", 1_000_000_001L, false)]
    public async Task BetaOfferIsDisplayOnlyAndNeverRaisesStoreKitCaps(string? betaState, long bytes, bool show)
    {
        using var handler = new AccountHttpHandler { OfficialCloudReply = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { version = 1, quotaBytes = 0, usedBytes = 0, pendingBytes = 0,
                hasHistory = false, trialEnabled = true, betaState, trialOfferQuotaBytes = bytes,
                paidPlanQuotas = new { cloud = 5_000_000_000L, cloud_plus = 5_000_000_000L } })
        }) };
        using var client = new HttpClient(new OfferTransport(handler));
        var origin = OfficialCloudEndpoints.Control(true);
        using var accounts = new AccountService(new(_path), new Protector(), client,
            dataRegion: AccountRegion.International, defaultServerUrl: _ => origin,
            officialCloudProduct: true, officialCloudProductSandbox: true);
        await accounts.SignInAsync(origin, "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var result = await accounts.GetOfficialCloudStorageAsync();
        Assert.Equal(show ? bytes : (long?)null, result.TrialOfferQuotaBytes);
        Assert.Equal(OfficialCloudStorageState.NotEnrolled, result.State);
        Assert.Equal(0L, result.QuotaBytes);
        Assert.False(result.SyncAvailable);
        Assert.Null(result.PaidPlanQuotas);
    }

    [Fact]
    public async Task NonExpiringCloudPlanRequiresExplicitFlagAndSupportsPeriodUsage()
    {
        var since = DateTimeOffset.UtcNow.AddHours(-1);
        var usage = new Dictionary<string, object?>
        {
            ["periodStart"] = since.AddDays(-1), ["periodEnd"] = null, ["measuredSince"] = since,
            ["putRequests"] = 1L, ["getRequests"] = 2L, ["headRequests"] = 0L,
            ["listRequests"] = 1L, ["deleteRequests"] = 0L, ["downloadBytes"] = 512L,
            ["downloadUnlimited"] = true
        };
        var neverExpires = true;
        using var handler = new AccountHttpHandler { OfficialCloudReply = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { version = 1, plan = "cloud", quotaBytes = 500_000_000L,
                usedBytes = 100L, pendingBytes = 0L, expiresAt = (DateTimeOffset?)null, neverExpires, hasHistory = true, usage })
        }) };
        using var client = new HttpClient(handler);
        using var accounts = new AccountService(new(_path), new Protector(), client);
        await SignInAsync(accounts);
        var active = await accounts.GetOfficialCloudStorageAsync();
        Assert.Equal(OfficialCloudStorageState.Available, active.State);
        Assert.Equal("cloud", active.Plan);
        Assert.True(active.NeverExpires);
        Assert.Null(active.ExpiresAt);
        Assert.Equal(500_000_000L, active.QuotaBytes);
        Assert.NotNull(active.Usage);
        Assert.Null(active.Usage!.PeriodEnd);
        Assert.Equal(512L, active.Usage.DownloadBytes);

        neverExpires = false;
        var invalid = await accounts.GetOfficialCloudStorageAsync();
        Assert.Equal(OfficialCloudStorageState.Unavailable, invalid.State);
    }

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
    [InlineData("v6-missing", false, null, null, null, OfficialCloudStorageState.Available, 0, 0)]
    [InlineData("v6-zero", true, 0, 12L, 1, OfficialCloudStorageState.Available, 0, 12)]
    [InlineData("v7", true, 7, 42L, 1, OfficialCloudStorageState.Available, 7, 42)]
    [InlineData("unknown-protocol", true, 8, 0L, 1, OfficialCloudStorageState.Unavailable, 0, 0)]
    [InlineData("negative-protocol", true, -1, 0L, 1, OfficialCloudStorageState.Unavailable, 0, 0)]
    [InlineData("v7-missing-cursor", true, 7, null, 1, OfficialCloudStorageState.Unavailable, 0, 0)]
    [InlineData("v7-negative-cursor", true, 7, -1L, 1, OfficialCloudStorageState.Unavailable, 0, 0)]
    [InlineData("v6-negative-cursor", true, 0, -1L, 1, OfficialCloudStorageState.Unavailable, 0, 0)]
    [InlineData("v7-missing-safe-reclamation", true, 7, 0L, null, OfficialCloudStorageState.Unavailable, 0, 0)]
    [InlineData("v7-unknown-safe-reclamation", true, 7, 0L, 2, OfficialCloudStorageState.Unavailable, 0, 0)]
    [InlineData("v7-non-product", false, 7, 0L, 1, OfficialCloudStorageState.Unavailable, 0, 0)]
    public async Task DeltaNegotiationRequiresVerifiedProductCapabilityAndNonnegativeCursor(
        string scenario, bool product, int? deltaProtocol, long? deltaCursor, int? safeReclamationVersion,
        OfficialCloudStorageState expectedState, int expectedProtocol, long expectedCursor)
    {
        Assert.NotEmpty(scenario);
        var sandbox = product;
        var origin = product ? OfficialCloudEndpoints.Control(sandbox) : Endpoint;
        using var handler = new AccountHttpHandler
        {
            OfficialCloudReply = (_, _) =>
            {
                var body = new Dictionary<string, object?>
                {
                    ["version"] = 1,
                    ["plan"] = "cloud",
                    ["quotaBytes"] = 500_000_000L,
                    ["usedBytes"] = 0L,
                    ["pendingBytes"] = 0L,
                    ["expiresAt"] = Future,
                    ["hasHistory"] = true,
                    ["uploadEnabled"] = true,
                    ["uploadTransport"] = "worker",
                    ["uploadHost"] = OfficialCloudEndpoints.Worker(sandbox),
                    ["maxObjectBytes"] = 1_000_000L
                };
                if (deltaProtocol is not null) body["deltaProtocol"] = deltaProtocol.Value;
                if (deltaCursor is not null) body["deltaCursor"] = deltaCursor.Value;
                if (safeReclamationVersion is not null) body["safeReclamationVersion"] = safeReclamationVersion.Value;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(body)
                });
            }
        };
        using var client = new HttpClient(handler);
        using var accounts = new AccountService(new(_path), new Protector(), client,
            dataRegion: AccountRegion.International, defaultServerUrl: _ => origin,
            officialCloudProduct: product, officialCloudProductSandbox: sandbox);
        await accounts.SignInAsync(origin, "offline_fixture_reader", AccountHttpHandler.TestPassword);

        var result = await accounts.GetOfficialCloudStorageAsync();

        Assert.Equal(expectedState, result.State);
        Assert.Equal(expectedProtocol, result.DeltaProtocol);
        Assert.Equal(expectedCursor, result.DeltaCursor);
        Assert.Equal(expectedState == OfficialCloudStorageState.Available && product && safeReclamationVersion == 1,
            result.SafeReclamationSupported);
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
    [InlineData(true, "app_store_sandbox", true, false, "app_store_sandbox", true, false)]
    [InlineData(true, "app_store_sandbox", false, true, "app_store_sandbox", false, true)]
    [InlineData(false, "app_store_sandbox", false, true, null, null, false)]
    [InlineData(true, "admin_grant", false, true, null, null, false)]
    public async Task RenewalAndGraceStatusRequireMatchingTrustedSubscriptionSource(
        bool sandbox, string? source, bool autoRenew, bool inGrace,
        string? expectedSource, bool? expectedAutoRenew, bool expectedGrace)
    {
        using var handler = new AccountHttpHandler
        {
            OfficialCloudReply = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    version = 1,
                    plan = "cloud",
                    quotaBytes = 500_000_000L,
                    usedBytes = 10_000_000L,
                    pendingBytes = 0L,
                    expiresAt = Future,
                    hasHistory = true,
                    maxObjectBytes = 1_000_000,
                    subscriptionSource = source,
                    subscriptionAutoRenew = autoRenew,
                    subscriptionInGracePeriod = inGrace
                })
            })
        };
        var origin = OfficialCloudEndpoints.Control(sandbox);
        using var client = new HttpClient(handler);
        using var accounts = new AccountService(new(_path), new Protector(), client,
            dataRegion: AccountRegion.International, defaultServerUrl: _ => origin,
            officialCloudProduct: true, officialCloudProductSandbox: sandbox);
        await accounts.SignInAsync(origin, "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var result = await accounts.GetOfficialCloudStorageAsync();
        Assert.Equal(OfficialCloudStorageState.Available, result.State);
        Assert.Equal(expectedSource, result.SubscriptionSource);
        Assert.Equal(expectedAutoRenew, result.SubscriptionAutoRenew);
        Assert.Equal(expectedGrace, result.SubscriptionInGracePeriod);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public async Task BillingRetryRequiresProductAndPaidHistoryAndGrantsNoQuota(
        bool hasHistory, bool inBillingRetry, bool expected)
    {
        using var handler = new AccountHttpHandler
        {
            OfficialCloudReply = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    version = 1,
                    plan = (string?)null,
                    quotaBytes = 0L,
                    usedBytes = 0L,
                    pendingBytes = 0L,
                    expiresAt = (DateTimeOffset?)null,
                    hasHistory,
                    maxObjectBytes = 1_000_000,
                    subscriptionInBillingRetry = inBillingRetry
                })
            })
        };
        var origin = OfficialCloudEndpoints.Control(sandbox: true);
        using var client = new HttpClient(handler);
        using var accounts = new AccountService(new(_path), new Protector(), client,
            dataRegion: AccountRegion.International, defaultServerUrl: _ => origin,
            officialCloudProduct: true, officialCloudProductSandbox: true);
        await accounts.SignInAsync(origin, "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var result = await accounts.GetOfficialCloudStorageAsync();
        Assert.Equal(hasHistory ? OfficialCloudStorageState.Expired : OfficialCloudStorageState.NotEnrolled, result.State);
        Assert.False(result.SyncAvailable);
        Assert.Equal(0L, result.QuotaBytes);
        Assert.Null(result.SubscriptionSource);
        Assert.Equal(expected, result.SubscriptionInBillingRetry);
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

    [Fact]
    public async Task InFlightSessionValidationAndMembershipGetDoNotBlockConcurrentOfficialCloudReads()
    {
        var sessionEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var membershipEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var inner = new AccountHttpHandler
        {
            OfficialCloudReply = (_, _) => Task.FromResult(Quota("cloud", 500_000_000, 0, 0, Future))
        };
        Guid accountId = Guid.Empty;
        using var gateObserver = new RoutingHandler(inner, async (request, innerSend, token) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/accounts/session")
            {
                sessionEntered.TrySetResult();
                await release.Task.WaitAsync(token);
                return await innerSend(request, token);
            }
            if (path == "/api/accounts/membership")
            {
                membershipEntered.TrySetResult();
                await release.Task.WaitAsync(token);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new AccountMembership(accountId, AccountRegion.International,
                        "free", false, null, 3, 1, 1, 0, 0, 0, 0, 0, 0, 0, null), AccountJsonContext.Default.AccountMembership)
                };
            }
            return await innerSend(request, token);
        });
        using var client = new HttpClient(gateObserver);
        using var accounts = new AccountService(new(_path), new Protector(), client);
        var membership = new DeviceMembershipService(accounts);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var signed = await SignInAsync(accounts);
        accountId = signed.User!.Id;
        var scope = new AccountChangeScope(accountId, signed.Region, signed.ServerUrl, signed.SessionGeneration);

        var sessionCheck = accounts.GetStatusAsync(validateSession: true, deadline.Token);
        var summaryCheck = membership.ReadSummaryAsync(scope, deadline.Token);
        try
        {
            await Task.WhenAll(sessionEntered.Task, membershipEntered.Task).WaitAsync(deadline.Token);
            var cloud = await accounts.GetOfficialCloudStorageAsync(scope, deadline.Token);
            Assert.Equal(OfficialCloudStorageState.Available, cloud.State);
            Assert.Equal(500_000_000, cloud.QuotaBytes);
        }
        finally { release.TrySetResult(); }

        Assert.True((await sessionCheck).IsLoggedIn);
        var summary = await summaryCheck;
        Assert.Equal(accountId, summary.AccountId);
    }

    [Fact]
    public async Task StaleInFlightSessionValidationAndMembershipGetDoNotAffectSubsequentSession()
    {
        var sessionEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var membershipEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var inner = new AccountHttpHandler();
        Guid originalAccount = Guid.Empty;
        using var handler = new RoutingHandler(inner, async (request, innerSend, token) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/accounts/session")
            {
                sessionEntered.TrySetResult();
                await release.Task.WaitAsync(token);
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }
            if (path == "/api/accounts/membership")
            {
                membershipEntered.TrySetResult();
                await release.Task.WaitAsync(token);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new AccountMembership(originalAccount, AccountRegion.International,
                        "free", false, null, 3, 1, 1, 0, 0, 0, 0, 0, 0, 0, null), AccountJsonContext.Default.AccountMembership)
                };
            }
            return await innerSend(request, token);
        });
        using var client = new HttpClient(handler);
        using var accounts = new AccountService(new(_path), new Protector(), client);
        var membership = new DeviceMembershipService(accounts);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = await SignInAsync(accounts);
        originalAccount = first.User!.Id;
        var firstScope = new AccountChangeScope(originalAccount, first.Region, first.ServerUrl, first.SessionGeneration);

        var staleSession = accounts.GetStatusAsync(validateSession: true, deadline.Token);
        var staleSummary = membership.ReadSummaryAsync(firstScope, deadline.Token);
        AccountStatus second;
        try
        {
            await Task.WhenAll(sessionEntered.Task, membershipEntered.Task).WaitAsync(deadline.Token);
            second = await accounts.SignInAsync(AlternateEndpoint, "offline_fixture_reader", AccountHttpHandler.TestPassword,
                cancellationToken: deadline.Token);
        }
        finally { release.TrySetResult(); }

        var afterStaleSession = await staleSession;
        Assert.True(afterStaleSession.IsLoggedIn);
        Assert.Equal(second.SessionGeneration, afterStaleSession.SessionGeneration);
        Assert.Equal(AlternateEndpoint, afterStaleSession.ServerUrl);
        await Assert.ThrowsAsync<InvalidOperationException>(() => staleSummary);
        var current = await accounts.GetStatusAsync(cancellationToken: deadline.Token);
        Assert.True(current.IsLoggedIn);
        Assert.Equal(second.SessionGeneration, current.SessionGeneration);
    }

    private sealed class RoutingHandler(HttpMessageHandler inner,
        Func<HttpRequestMessage, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>, CancellationToken, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _invoker = new(inner, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handle(request, (req, ct) => _invoker.SendAsync(req, ct), cancellationToken);
        protected override void Dispose(bool disposing)
        {
            if (disposing) _invoker.Dispose();
            base.Dispose(disposing);
        }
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
