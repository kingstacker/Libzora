using System.Net;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;

namespace Libzora.Tests;

public sealed partial class OfficialCloudQaObjectStoreTests
{
    private const string AppleCloudBasic = "com.kingstacker.libzora.cloud.annual";
    private const string AppleCloudPlus = "com.kingstacker.libzora.cloud.plus.annual";

    private static CloudStoreKitConfiguration AppleCloudConfiguration(Guid token) => new(true,
    [
        new(AppleCloudPlus, "cloud_plus", 500_000_000),
        new(AppleCloudBasic, "cloud", 500_000_000)
    ], token, "sandbox");

    [Theory]
    [InlineData("internal", "enabled", true)]
    [InlineData("internal", "disabled", false)]
    [InlineData("internal", "old_server", false)]
    [InlineData("internal", "wrong_account", false)]
    [InlineData("internal", "duplicate_sku", false)]
    [InlineData("internal", "wrong_quota", false)]
    [InlineData("internal", "wrong_environment", false)]
    [InlineData("internal", "missing_environment", false)]
    [InlineData("unclaimed", "enabled", false)]
    [InlineData("active", "enabled", false)]
    [InlineData("read_only", "enabled", false)]
    public async Task CompiledFullBetaCloudStoreKitOffersOnlyExactProductsForInternalAccounts(string beta, string shape, bool allowed)
    {
        if (!AccountServerEndpoints.IsFullBetaBuild) return;
        var id = Guid.NewGuid();
        var capabilityCalls = 0;
        using var client = CreateAccountClient(id, (request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("international", Assert.Single(request.Headers.GetValues("X-Libzora-Region")));
            if (request.RequestUri!.AbsolutePath == "/api/accounts/beta-access")
            {
                var now = DateTimeOffset.UtcNow;
                var end = beta == "read_only" ? now.AddMinutes(-1) : now.AddHours(1);
                return Task.FromResult(Reply(new BetaAccess(beta, beta is "active" or "read_only" ? end : null,
                    beta is "active" or "read_only" ? end.AddDays(7) : null, 14)));
            }
            Assert.Equal("/api/accounts/storekit/cloud", request.RequestUri.AbsolutePath);
            capabilityCalls++;
            var config = AppleCloudConfiguration(id);
            return Task.FromResult(shape switch
            {
                "old_server" => new HttpResponseMessage(HttpStatusCode.NotFound),
                "disabled" => Reply(new CloudStoreKitConfiguration(false, [], null)),
                "wrong_account" => Reply(config with { AppAccountToken = Guid.NewGuid() }),
                "duplicate_sku" => Reply(config with { Products = [config.Products[0], config.Products[0]] }),
                "wrong_environment" => Reply(config with { TransactionEnvironment = "production" }),
                "missing_environment" => Reply(config with { TransactionEnvironment = null }),
                "wrong_quota" => Reply(config with { Products = [config.Products[0], config.Products[1] with { QuotaBytes = 1L }] }),
                _ => Reply(config)
            });
        });
        using var accounts = ProductAccount(new(_root), new TestHelpers.PlaintextSecretProtector(), client, true);
        var signed = await accounts.SignInAsync(OfficialCloudEndpoints.Control(true), "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var scope = OfficialCloudQaObjectStore.ValidateAccount(signed, Enabled(signed));

        Assert.False((await accounts.GetCloudStoreKitConfigurationAsync(scope with { Region = AccountRegion.China })).Enabled);
        Assert.False((await accounts.GetCloudStoreKitConfigurationAsync(
            scope with { ServerUrl = OfficialCloudEndpoints.Control(false) })).Enabled);
        await Assert.ThrowsAsync<SyncAuthExpiredException>(() => accounts.GetCloudStoreKitConfigurationAsync(
            scope with { SessionGeneration = scope.SessionGeneration + 1 }));
        Assert.Equal(0, capabilityCalls);
        var reply = await accounts.GetCloudStoreKitConfigurationAsync(scope);
        Assert.Equal(allowed, reply.Enabled);
        Assert.Equal(beta == "internal" ? 1 : 0, capabilityCalls);
        if (allowed)
        {
            Assert.Equal(id, reply.AppAccountToken);
            Assert.Equal(new[] { AppleCloudBasic, AppleCloudPlus }, reply.Products.Select(p => p.ProductId));
        }
        else
        {
            Assert.Null(reply.AppAccountToken);
            Assert.Empty(reply.Products);
        }
    }

    [Theory]
    [InlineData("cloud")]
    [InlineData("cloud_plus")]
    [InlineData("trial")]
    [InlineData("inactive")]
    [InlineData("bad_reply")]
    [InlineData("server_disabled")]
    [InlineData("account_mismatch")]
    [InlineData("transient")]
    public async Task CompiledFullBetaCloudStoreKitRechecksOfferAndUsesOnlyServerTransactionId(string ack)
    {
        if (!AccountServerEndpoints.IsFullBetaBuild) return;
        var id = Guid.NewGuid();
        var sendingAllowed = true;
        var posts = 0;
        var end = DateTimeOffset.UtcNow.AddDays(1);
        using var client = CreateAccountClient(id, async (request, token) =>
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/accounts/beta-access": return Reply(new BetaAccess("internal", null, null, 14));
                case "/api/accounts/storekit/cloud": return Reply(sendingAllowed
                    ? AppleCloudConfiguration(id) : new(false, [], null));
                case "/api/accounts/storekit/cloud/transactions":
                    posts++;
                    Assert.Equal(HttpMethod.Post, request.Method);
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token)))
                    {
                        var field = Assert.Single(body.RootElement.EnumerateObject());
                        Assert.Equal("transactionId", field.Name);
                        Assert.Equal("789", field.Value.GetString());
                    }
                    return ack switch
                    {
                        "cloud" => Reply(new CloudStoreKitEntitlement("cloud", 500_000_000, end, true)),
                        "cloud_plus" => Reply(new CloudStoreKitEntitlement("cloud_plus", 500_000_000, end, true)),
                        "trial" => Reply(new CloudStoreKitEntitlement("trial", 500_000_000, end, true)),
                        "inactive" => Reply(new CloudStoreKitEntitlement(null, 0, null, true)),
                        "bad_reply" => Reply(new CloudStoreKitEntitlement("cloud_plus", 5_000_000_000, end, false)),
                        "server_disabled" => Refusal(HttpStatusCode.Forbidden, "cloud_storekit_disabled"),
                        "account_mismatch" => Refusal(HttpStatusCode.Conflict, "transaction_account_mismatch"),
                        _ => new(HttpStatusCode.ServiceUnavailable)
                    };
                default: throw new InvalidOperationException("unexpected test route");
            }
        });
        using var accounts = ProductAccount(new(_root), new TestHelpers.PlaintextSecretProtector(), client, true);
        var signed = await accounts.SignInAsync(OfficialCloudEndpoints.Control(true), "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var scope = OfficialCloudQaObjectStore.ValidateAccount(signed, Enabled(signed));
        Assert.True((await accounts.GetCloudStoreKitConfigurationAsync(scope)).Enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => accounts.VerifyCloudStoreKitTransactionAsync(
            scope, AppleCloudBasic, "789", "production"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => accounts.VerifyCloudStoreKitTransactionAsync(
            scope, AppleCloudBasic, "789", "xcode"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => accounts.VerifyCloudStoreKitTransactionAsync(
            scope, AppleCloudBasic, "0789", "sandbox"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => accounts.VerifyCloudStoreKitTransactionAsync(
            scope, "com.kingstacker.libzora.sync.lifetime", "789", "sandbox"));
        await Assert.ThrowsAsync<SyncAuthExpiredException>(() => accounts.VerifyCloudStoreKitTransactionAsync(
            scope with { AccountId = Guid.NewGuid() }, AppleCloudBasic, "789", "sandbox"));
        sendingAllowed = false;
        var withdrawn = await Assert.ThrowsAsync<AccountApiException>(() => accounts.VerifyCloudStoreKitTransactionAsync(
            scope, AppleCloudBasic, "789", "sandbox"));
        Assert.Equal("cloud_storekit_disabled", withdrawn.Code);
        Assert.Equal(0, posts);
        sendingAllowed = true;

        Task<CloudStoreKitEntitlement> Deliver() =>
            accounts.VerifyCloudStoreKitTransactionAsync(scope, AppleCloudBasic, "789", "sandbox");
        if (ack == "bad_reply") await Assert.ThrowsAsync<InvalidDataException>(Deliver);
        else if (ack is "server_disabled" or "account_mismatch")
        {
            var refusal = await Assert.ThrowsAsync<AccountApiException>(Deliver);
            Assert.Equal(ack == "server_disabled" ? "cloud_storekit_disabled" : "transaction_account_mismatch", refusal.Code);
        }
        else if (ack == "transient") await Assert.ThrowsAsync<InvalidOperationException>(Deliver);
        else
        {
            var effective = await Deliver();
            Assert.Equal(ack == "inactive" ? null : ack, effective.Plan);
            Assert.True(effective.HasHistory);
        }
        Assert.Equal(1, posts);
    }

    private static HttpResponseMessage Refusal(HttpStatusCode status, string code)
    {
        var reply = new HttpResponseMessage(status);
        reply.Headers.Add("X-Libzora-Error", code);
        return reply;
    }

    [Fact]
    public async Task CloudStoreKitDoesNotTouchServerOutsideFullBeta()
    {
        if (AccountServerEndpoints.IsFullBetaBuild) return;
        using var client = CreateAccountClient(Guid.NewGuid(), (_, _) => throw new InvalidOperationException("unexpected Cloud StoreKit request"));
        using var accounts = new AccountService(new(_root), new TestHelpers.PlaintextSecretProtector(), client,
            dataRegion: AccountRegion.International);
        var scope = new AccountChangeScope(Guid.NewGuid(), AccountRegion.International, OfficialCloudEndpoints.Control(true), 1);
        Assert.False((await accounts.GetCloudStoreKitConfigurationAsync(scope)).Enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => accounts.VerifyCloudStoreKitTransactionAsync(
            scope, AppleCloudBasic, "789", "sandbox"));
    }
}
