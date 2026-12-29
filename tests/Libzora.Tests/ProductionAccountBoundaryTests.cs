using System.Net;
using System.Net.Http.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;
using Xunit;

namespace Libzora.Tests;

public sealed class ProductionAccountBoundaryTests : IDisposable
{
    private const string Production = "https://api.libzora.org";
    private const string Sandbox = "https://sandbox.libzora.org";
    private const string ProdToken = "PPPPPPPPPPPPPPPPPPPPPPPPPPPPPPPPPPPPPPPPPPP";
    private const string SandboxToken = "SSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSS";
    private const string Product = "fixture.libzora.lifetime";
    private readonly AppPaths _paths = new(TestHelpers.CreateTempDirectory());
    private readonly Guid _owner = Guid.NewGuid();

    [Fact]
    public async Task InPlaceSandboxSessionIsNeverUnwrappedOrForwardedAndPrivateStorageRemains()
    {
        var sandboxProtector = new Protector();
        using var sandboxHttp = new HttpClient(new Fixture(_owner, Sandbox, SandboxToken));
        using var legacy = new AccountService(_paths, sandboxProtector, sandboxHttp,
            dataRegion: AccountRegion.International, defaultServerUrl: _ => Sandbox);
        await legacy.SelectRegionAsync(AccountRegion.International);
        var oldStatus = await legacy.SignInAsync(Sandbox, "fixture_reader", AccountHttpHandler.TestPassword);
        var legacyFile = Path.Combine(_paths.Data, "account-session.json");
        var legacyBytes = await File.ReadAllBytesAsync(legacyFile);

        var localPaths = AccountRegionPaths.ForRegion(_paths, AccountRegion.International);
        localPaths.EnsureDirectories();
        var localMarker = Path.Combine(localPaths.Library, "synthetic-book.txt");
        await File.WriteAllTextAsync(localMarker, "synthetic library data");
        var officialBefore = new S3SyncSettings
        {
            Provider = SyncProvider.WebDav, AccountRegion = AccountRegion.International, Enabled = true,
            ProviderChosenByUser = true, WebDavEndpoint = "https://reader-storage.example.invalid/dav",
            WebDavUsername = "private-user", WebDavPassword = "fixture-local-secret", Prefix = "private-books",
            EncryptionKey = "fixture-user-key"
        };
        var syncSettings = new S3SyncSettingsStore(localPaths, sandboxProtector);
        await syncSettings.SaveAsync(Guid.NewGuid().ToString("N"), officialBefore);
        var syncBytes = await File.ReadAllBytesAsync(syncSettings.SettingsPath);

        var transport = new Fixture(_owner, Production, ProdToken);
        using var productionHttp = new HttpClient(transport);
        var productionProtector = new Protector();
        using var production = ProductionAccounts(productionHttp, productionProtector);
        var startup = await production.GetStatusAsync(validateSession: true);
        Assert.Equal(Production, startup.ServerUrl);
        Assert.Equal(AccountRegion.International, startup.Region);
        Assert.False(startup.IsLoggedIn);
        Assert.Empty(transport.Paths);
        Assert.Equal(0, productionProtector.UnprotectCount);
        Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(legacyFile));

        var oldScope = Scope(oldStatus);
        Assert.Null(await production.GetLocalPerksSessionBindingAsync(oldScope));
        Assert.Equal(OfficialCloudStorageState.NotApplicable, (await production.GetOfficialCloudStorageAsync(oldScope, default)).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => production.GetStoreKitConfigurationAsync(oldScope));
        await Assert.ThrowsAsync<InvalidOperationException>(() => production.SignInAsync(Sandbox, "fixture_reader", AccountHttpHandler.TestPassword));
        await Assert.ThrowsAsync<InvalidOperationException>(() => production.GetCaptchaRequestAsync("https://other.example.invalid", "login"));
        Assert.Empty(transport.Paths);

        var current = await production.SignInAsync(Production, "fixture_reader", AccountHttpHandler.TestPassword);
        Assert.True(current.IsLoggedIn);
        Assert.Equal(new[] { "/api/accounts/login" }, transport.Paths);
        Assert.StartsWith("https://api.libzora.org", current.ServerUrl);
        Assert.True(File.Exists(Path.Combine(_paths.Data, "account-session-production.json")));
        Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(legacyFile));
        Assert.NotNull(await production.GetLocalPerksSessionBindingAsync(Scope(current)));
        Assert.Null(await production.GetLocalPerksSessionBindingAsync(oldScope with { SessionGeneration = current.SessionGeneration }));
        Assert.Equal(syncBytes, await File.ReadAllBytesAsync(syncSettings.SettingsPath));
        Assert.Equal("synthetic library data", await File.ReadAllTextAsync(localMarker));
        var resumed = (await syncSettings.LoadAsync()).Settings;
        Assert.Equal(officialBefore.WebDavEndpoint, resumed.WebDavEndpoint);
        Assert.Equal(officialBefore.WebDavPassword, resumed.WebDavPassword);
        Assert.True(resumed.Enabled);
    }

    [Fact]
    public async Task ProductionRejectsASeededForeignConnectionAndKeepsChinaOffline()
    {
        var lease = new Protector();
        var staged = new AccountSessionStore(_paths, lease, production: true);
        await staged.SaveAsync(AccountRegion.International, new Dictionary<AccountRegion, RegionalAccountConnection>
        {
            [AccountRegion.International] = new(Sandbox, new AccountSessionResponse
            {
                User = new(_owner, "fixture_reader"), Region = AccountRegion.International, Token = SandboxToken,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
            })
        }, default);
        var transport = new Fixture(_owner, Production, ProdToken);
        using var client = new HttpClient(transport);
        using var service = ProductionAccounts(client, lease);
        Assert.False((await service.GetStatusAsync(validateSession: true)).IsLoggedIn);
        Assert.Equal(0, lease.UnprotectCount);
        Assert.Empty(transport.Paths);

        await service.SelectRegionAsync(AccountRegion.China);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SignInAsync(Production, "fixture_reader", AccountHttpHandler.TestPassword));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SignInAsync(AccountServerEndpoints.ChinaDefaultServerUrl, "fixture_reader", AccountHttpHandler.TestPassword));
        Assert.Equal(OfficialCloudStorageState.NotApplicable, (await service.GetOfficialCloudStorageAsync()).State);
        Assert.Empty(transport.Paths);
    }

    [Fact]
    public async Task VerifiedOfficialMembershipAndStoreKitUseOnlyTheCurrentProductionScope()
    {
        var transport = new Fixture(_owner, Production, ProdToken);
        using var client = new HttpClient(transport);
        using var service = ProductionAccounts(client, new Protector());
        var signedIn = await service.SignInAsync(Production, "fixture_reader", AccountHttpHandler.TestPassword);
        var current = Scope(signedIn);

        // Same user and generation cannot move a pending receipt across environments.
        var stale = current with { ServerUrl = Sandbox };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.VerifyStoreKitTransactionAsync(stale, Product, "711", storeKitEnvironment: "production"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.VerifyStoreKitTransactionAsync(current, Product, "711", storeKitEnvironment: "sandbox"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.VerifyStoreKitTransactionAsync(current, Product, "711"));
        Assert.Equal(new[] { "/api/accounts/login" }, transport.Paths);

        using var plan = await new DeviceMembershipService(service).TrackSyncAsync(SyncProvider.OfficialCloud, default);
        Assert.NotNull(await plan.AuthorizeAsync());
        Assert.True(plan.VerifiedOfficialCloud?.SyncAvailable);
        await Assert.ThrowsAsync<SyncAuthExpiredException>(() => service.RequireOfficialCloudUploadScopeAsync(current, new Uri(Sandbox + "/"), default));
        await service.RequireOfficialCloudUploadScopeAsync(current, new Uri(Production + "/"), default);
        Assert.Equal("production", (await service.GetStoreKitConfigurationAsync(current)).ClientEnvironment);
        Assert.DoesNotContain("/api/accounts/storekit/transactions", transport.Paths);
        var verified = await service.VerifyStoreKitTransactionAsync(current, Product, "812", storeKitEnvironment: "production");
        Assert.True(verified.AppleStoreKitLifetime);
        Assert.Equal("/api/accounts/storekit/transactions", transport.Paths.Last());
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("812", "revoked", false)]
    [InlineData("812", "active", false)]
    [InlineData("813", "revoked", true)]
    [InlineData("812", "unknown", true)]
    [InlineData(null, "revoked", true)]
    public async Task StoreKitDeliveryAcceptsOnlyExactAuthenticatedReceiptHeaders(string? receiptId, string? state, bool rejected)
    {
        var transport = new Fixture(_owner, Production, ProdToken) { ReceiptId = receiptId, ReceiptState = state };
        using var client = new HttpClient(transport);
        using var service = ProductionAccounts(client, new Protector());
        var current = Scope(await service.SignInAsync(Production, "fixture_reader", AccountHttpHandler.TestPassword));
        Task<AccountMembership> Verify() => service.VerifyStoreKitTransactionAsync(current, Product, "812", storeKitEnvironment: "production");
        if (rejected) await Assert.ThrowsAsync<InvalidDataException>(Verify);
        else
        {
            var result = await Verify();
            Assert.Equal(receiptId, result.StoreKitTransactionId);
            Assert.Equal(state is null ? (bool?)null : state == "revoked", result.StoreKitTransactionRevoked);
        }
    }

    [Fact]
    public async Task DedicatedR2SandboxDoesNotHonorInjectedProductionEndpointOrApplePurchaseRoutes()
    {
        var transport = new Fixture(_owner, Sandbox, SandboxToken, officialR2Qa: true);
        using var client = new HttpClient(transport);
        using var service = new AccountService(_paths, new Protector(), client, dataRegion: AccountRegion.International,
            defaultServerUrl: _ => Production, officialCloudProduct: true, officialCloudProductSandbox: true);
        Assert.Equal(Sandbox, (await service.GetStatusAsync()).ServerUrl);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SignInAsync(Production, "fixture_reader", AccountHttpHandler.TestPassword));
        var signedIn = await service.SignInAsync(Sandbox, "fixture_reader", AccountHttpHandler.TestPassword);
        using var plan = await new DeviceMembershipService(service).TrackSyncAsync(SyncProvider.OfficialCloud, default);
        Assert.NotNull(await plan.AuthorizeAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetStoreKitConfigurationAsync(Scope(signedIn)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.VerifyStoreKitTransactionAsync(Scope(signedIn), Product, "711", storeKitEnvironment: "sandbox"));
        Assert.DoesNotContain("/api/accounts/storekit", transport.Paths);
        Assert.Throws<InvalidOperationException>(() => new AccountService(_paths, new Protector(), client,
            dataRegion: AccountRegion.International, officialCloudProduct: true,
            officialCloudProductSandbox: true, requireProductionAccounts: true));
    }

    [Fact]
    public async Task AppleStoreKitSandboxUsesOnlyItsOwnSandboxAccountAndNeverTheR2Transport()
    {
        _paths.EnsureDirectories();
        var previousRegion = Path.Combine(_paths.Data, "account-session.json");
        const string oldSelection = "{\"activeRegion\":1}";
        await File.WriteAllTextAsync(previousRegion, oldSelection);
        var localPaths = AccountRegionPaths.ForRegion(_paths, AccountRegion.International);
        localPaths.EnsureDirectories();
        var previousBook = Path.Combine(_paths.Root, "synthetic-previous-book.txt");
        await File.WriteAllTextAsync(previousBook, "existing local book");
        var existingShelf = new SqliteBookLibraryService(localPaths, new BookMetadataService());
        await existingShelf.InitializeAsync();
        await existingShelf.ImportAsync([previousBook]);
        var previousId = Assert.Single(await existingShelf.SearchAsync()).Id;
        var transport = new Fixture(_owner, Sandbox, SandboxToken);
        using var client = new HttpClient(transport);
        using var service = new AccountService(_paths, new Protector(), client, dataRegion: AccountRegion.International,
            defaultServerUrl: _ => Production, requireAppleStoreKitSandbox: true);
        var status = await service.GetStatusAsync();
        Assert.Equal(Sandbox, status.ServerUrl);
        Assert.Equal(AccountRegion.International, status.Region);
        Assert.False(status.RequiresDataRestart);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SignInAsync(Production, "fixture_reader", AccountHttpHandler.TestPassword));
        var signedIn = await service.SignInAsync(Sandbox, "fixture_reader", AccountHttpHandler.TestPassword);
        var scope = Scope(signedIn);
        Assert.True(File.Exists(Path.Combine(_paths.Data, "account-session-apple-sandbox.json")));
        Assert.Equal(oldSelection, await File.ReadAllTextAsync(previousRegion));
        var afterUpgradeRegion = AccountRegionPaths.ReadActiveRegion(_paths, production: false, appleSandbox: true);
        var sameShelf = new SqliteBookLibraryService(AccountRegionPaths.ForRegion(_paths, afterUpgradeRegion), new BookMetadataService());
        await sameShelf.InitializeAsync();
        Assert.Equal(previousId, Assert.Single(await sameShelf.SearchAsync()).Id);
        Assert.False(File.Exists(Path.Combine(_paths.Data, "account-session-production.json")));
        Assert.Equal(OfficialCloudStorageState.NotApplicable, (await service.GetOfficialCloudStorageAsync()).State);
        await Assert.ThrowsAsync<SyncAuthExpiredException>(() => service.RequireOfficialCloudUploadScopeAsync(scope, new Uri(Sandbox + "/"), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.VerifyStoreKitTransactionAsync(scope, Product, "813", storeKitEnvironment: "production"));
        Assert.Equal(new[] { "/api/accounts/login" }, transport.Paths);
        Assert.Equal("sandbox", (await service.GetStoreKitConfigurationAsync(scope)).ClientEnvironment);
        Assert.True((await service.VerifyStoreKitTransactionAsync(scope, Product, "813",
            storeKitEnvironment: "sandbox")).AppleStoreKitLifetime);
        Assert.Throws<InvalidOperationException>(() => new AccountService(_paths, new Protector(), client,
            dataRegion: AccountRegion.International, officialCloudProduct: true, officialCloudProductSandbox: true,
            requireAppleStoreKitSandbox: true));
    }

#if DEBUG
    [Fact]
    public async Task ExplicitNonOfficialDebugVerifierCanStillUseItsLocalXcodeFixture()
    {
        const string fixture = "https://apple-fixture.example.invalid";
        var transport = new Fixture(_owner, fixture, SandboxToken);
        using var client = new HttpClient(transport);
        using var development = new AccountService(_paths, new Protector(), client,
            dataRegion: AccountRegion.International, defaultServerUrl: _ => fixture);
        var signedIn = await development.SignInAsync(fixture, "fixture_reader", AccountHttpHandler.TestPassword);
        Assert.Equal("xcode", (await development.GetStoreKitConfigurationAsync(Scope(signedIn))).ClientEnvironment);
        Assert.DoesNotContain("/api/accounts/storekit/transactions", transport.Paths);
    }
#endif

    [Fact]
    public async Task CompiledProductionFlagOverridesEnvironmentAndDoesNotRequireCallerOptIn()
    {
        if (!AccountServerEndpoints.IsProductionBuild) return;
        Assert.Equal(Production, AccountServerEndpoints.DefaultServerUrl(AccountRegion.International));
        var transport = new Fixture(_owner, Production, ProdToken);
        using var client = new HttpClient(transport);
        using var service = new AccountService(_paths, new Protector(), client, dataRegion: AccountRegion.International,
            defaultServerUrl: _ => Sandbox, enforceRegionalAvailability: false, officialCloudProduct: true);
        Assert.Equal(Production, (await service.GetStatusAsync()).ServerUrl);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SignInAsync(Sandbox, "fixture_reader", AccountHttpHandler.TestPassword));
        Assert.Empty(transport.Paths);
        client.DefaultRequestHeaders.Add("X-Libzora-Full-Beta", "1");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SignInAsync(Production, "fixture_reader", AccountHttpHandler.TestPassword));
        Assert.Empty(transport.Paths);
        client.DefaultRequestHeaders.Remove("X-Libzora-Full-Beta");
        await service.SignInAsync(Production, "fixture_reader", AccountHttpHandler.TestPassword);
        Assert.True(File.Exists(Path.Combine(_paths.Data, "account-session-production.json")));
        Assert.False(File.Exists(Path.Combine(_paths.Data, "account-session.json")));
    }

    [Fact]
    public async Task CompiledFullBetaPinsBothServicesAndRejectsProductionTransactions()
    {
        if (!AccountServerEndpoints.IsFullBetaBuild) return;
        Assert.False(AccountServerEndpoints.IsProductionBuild);
        Assert.Equal(Sandbox, AccountServerEndpoints.DefaultServerUrl(AccountRegion.International));
        Assert.Equal("iCloud.com.kingstacker.libzora.beta", ICloudSyncContainer.Identifier);
        Assert.Equal("uploads-beta.libzora.org", OfficialCloudEndpoints.Worker(true));
        Assert.Equal("example-r2-direct-beta", OfficialCloudEndpoints.OfflineFixtureBetaBucket);
        Assert.True(OfficialCloudEndpoints.AllowsReadPath(
            "/example-r2-direct-beta/official/v3/international/00000000000000000000000000000001", sandbox: true, offlineFixture: true));
        Assert.False(OfficialCloudEndpoints.SupportsWorker(true, "worker", "uploads.legacy.example.invalid", 999, true));
        Assert.False(OfficialCloudEndpoints.SupportsWorker(true, "worker", "uploads.libzora.org", 999, true));
        _paths.EnsureDirectories();
        var protector = new Protector();
        var legacy = Path.Combine(_paths.Data, AccountRegionPaths.LegacySessionFile);
        const string previous = "{\"activeRegion\":1}";
        await File.WriteAllTextAsync(legacy, previous);
        var foreign = new AccountSessionStore(_paths, protector, production: true);
        await foreign.SaveAsync(AccountRegion.International, new Dictionary<AccountRegion, RegionalAccountConnection>
        {
            [AccountRegion.International] = new(Production, new AccountSessionResponse
            {
                User = new(_owner, "fixture_reader"), Region = AccountRegion.International, Token = ProdToken,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
            })
        }, default);
        var bytes = await File.ReadAllBytesAsync(foreign.SettingsPath);
        var transport = new Fixture(_owner, Sandbox, SandboxToken);
        using var client = new HttpClient(transport);
        using var beta = new AccountService(_paths, protector, client, dataRegion: AccountRegion.International,
            defaultServerUrl: _ => Production, officialCloudProduct: true, officialCloudProductSandbox: true);
        Assert.False((await beta.GetStatusAsync(validateSession: true)).IsLoggedIn);
        Assert.Equal(0, protector.UnprotectCount);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            beta.SignInAsync(Production, "fixture_reader", AccountHttpHandler.TestPassword));
        Assert.Empty(transport.Paths);
        client.DefaultRequestHeaders.Host = "api.libzora.org";
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            beta.SignInAsync(Sandbox, "fixture_reader", AccountHttpHandler.TestPassword));
        Assert.Empty(transport.Paths);
        client.DefaultRequestHeaders.Host = null;
        transport.SkipBetaMarker = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            beta.SignInAsync(Sandbox, "fixture_reader", AccountHttpHandler.TestPassword));
        Assert.Equal(new[] { "/api/accounts/full-beta" }, transport.Paths);
        transport.SkipBetaMarker = false;
        var scope = Scope(await beta.SignInAsync(Sandbox, "fixture_reader", AccountHttpHandler.TestPassword));
        Assert.Equal("sandbox", (await beta.GetStoreKitConfigurationAsync(scope)).ClientEnvironment);
        foreach (var forbidden in new string?[] { "production", "xcode", null })
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                beta.VerifyStoreKitTransactionAsync(scope, Product, "813", storeKitEnvironment: forbidden));
        Assert.DoesNotContain("/api/accounts/storekit/transactions", transport.Paths);
        Assert.True((await beta.VerifyStoreKitTransactionAsync(scope, Product, "813",
            storeKitEnvironment: "sandbox")).AppleStoreKitLifetime);
        Assert.True((await beta.GetOfficialCloudStorageAsync(scope, default)).SyncAvailable);
        await beta.RequireOfficialCloudUploadScopeAsync(scope, new Uri(Sandbox), default);
        transport.SkipBetaMarker = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => beta.OpenOfficialCloudEventsAsync(scope, new Uri(Sandbox), default));
        transport.SkipBetaMarker = false;
        using var events = await beta.OpenOfficialCloudEventsAsync(scope, new Uri(Sandbox), default);
        Assert.Equal(new[] { "/api/cloud-sync/events", "/api/accounts/full-beta", "/api/cloud-sync/events" }, transport.Paths.TakeLast(3));
        await Assert.ThrowsAsync<SyncAuthExpiredException>(() =>
            beta.RequireOfficialCloudUploadScopeAsync(scope, new Uri(Production), default));
        Assert.True(File.Exists(Path.Combine(_paths.Data, AccountRegionPaths.FullBetaSessionFile)));
        Assert.Equal(previous, await File.ReadAllTextAsync(legacy));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(foreign.SettingsPath));
        Assert.Throws<InvalidOperationException>(() => new AccountService(_paths, protector, client, requireProductionAccounts: true));
        Assert.Throws<InvalidOperationException>(() => new AccountService(_paths, protector, client, officialCloudProduct: true));
    }

    private AccountService ProductionAccounts(HttpClient client, Protector protector) =>
        new(_paths, protector, client, dataRegion: AccountRegion.International, defaultServerUrl: _ => Sandbox,
            enforceRegionalAvailability: false, officialCloudProduct: true, requireProductionAccounts: true);

    private static AccountChangeScope Scope(AccountStatus status) =>
        new(status.User!.Id, status.Region, status.ServerUrl, status.SessionGeneration);

    private sealed class Protector : ISecretProtector
    {
        public int UnprotectCount { get; private set; }
        public byte[] Protect(byte[] data) => data.ToArray();
        public byte[] Unprotect(byte[] data) { UnprotectCount++; return data.ToArray(); }
    }

    private sealed class Fixture(Guid owner, string expectedOrigin, string tokenValue, bool officialR2Qa = false) : HttpMessageHandler
    {
        public List<string> Paths { get; } = new();
        public bool SkipBetaMarker { get; set; }
        public string? ReceiptId { get; init; }
        public string? ReceiptState { get; init; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(expectedOrigin, request.RequestUri!.GetLeftPart(UriPartial.Authority));
            Assert.Equal("international", Assert.Single(request.Headers.GetValues("X-Libzora-Region")));
            Assert.Equal(AccountServerEndpoints.IsFullBetaBuild, request.Headers.Contains("X-Libzora-Full-Beta"));
            if (AccountServerEndpoints.IsFullBetaBuild)
                Assert.Equal("1", Assert.Single(request.Headers.GetValues("X-Libzora-Full-Beta")));
            var path = request.RequestUri.AbsolutePath;
            Paths.Add(path);
            if (path.StartsWith("/api/accounts/", StringComparison.Ordinal))
                Assert.Equal(officialR2Qa, request.Headers.Contains("X-Libzora-Official-Cloud-QA"));
            var today = DateTimeOffset.UtcNow;
            HttpResponseMessage Mark(HttpResponseMessage response)
            {
                if (AccountServerEndpoints.IsFullBetaBuild && !SkipBetaMarker) response.Headers.Add("X-Libzora-Full-Beta", "1");
                return response;
            }
            if (path == "/api/accounts/full-beta")
            {
                Assert.Null(request.Headers.Authorization);
                Assert.Null(request.Content);
                return Task.FromResult(Mark(new(HttpStatusCode.NoContent)));
            }
            HttpResponseMessage Json<T>(T value) => Mark(new(HttpStatusCode.OK) { Content = JsonContent.Create(value) });
            if (path == "/api/accounts/login")
            {
                Assert.Null(request.Headers.Authorization);
                return Task.FromResult(Json(new AccountSessionResponse
                {
                    User = new(owner, "fixture_reader"), Token = tokenValue, ExpiresAt = today.AddHours(1), Region = AccountRegion.International
                }));
            }

            Assert.Equal(tokenValue, request.Headers.Authorization?.Parameter);
            if (path == "/api/accounts/storekit")
                // A spoofed response cannot select an alternate receipt environment.
                return Task.FromResult(Json(new StoreKitConfiguration(true, Product, owner) { ClientEnvironment = "xcode" }));
            if (path == "/api/accounts/storekit/transactions")
            {
                var reply = Json(new AccountMembership(owner, AccountRegion.International, "lifetime", true, null,
                    MemberEntitlements.DeviceLimit, 1, 1, 0, 0, 0, 0, 0, 0, 0, null, AppleStoreKitLifetime: true)
                    { StoreKitTransactionId = "forged-json-id", StoreKitTransactionRevoked = true });
                if (ReceiptId is not null) reply.Headers.Add("X-Libzora-StoreKit-Transaction-Id", ReceiptId);
                if (ReceiptState is not null) reply.Headers.Add("X-Libzora-StoreKit-Transaction-State", ReceiptState);
                return Task.FromResult(reply);
            }
            if (path == "/api/cloud-sync/events")
                return Task.FromResult(Mark(new(HttpStatusCode.OK)));
            if (path == "/api/cloud-sync/status")
                return Task.FromResult(Json(new
                {
                    version = 1, plan = "cloud", quotaBytes = 5_000_000_000L, usedBytes = 0, pendingBytes = 0, hasHistory = true,
                    expiresAt = today.AddDays(1), uploadEnabled = true, uploadTransport = "worker",
                    uploadHost = expectedOrigin == Production ? "uploads.libzora.org"
                        : "uploads-beta.libzora.org",
                    maxObjectBytes = 1_000_000_000
                }));
            Assert.StartsWith("/api/accounts/devices/", path);
            var device = Guid.Parse(path["/api/accounts/devices/".Length..]);
            var membership = new AccountMembership(owner, AccountRegion.International, "free", false, null,
                MemberEntitlements.DeviceLimit, 1, 0, 0, 0, 0, 0, 0, 0, 0, null);
            return Task.FromResult(Json(new DeviceFeatureStatus(membership, [new(device, "fixture", "fixture", "active", today, today)], device)));
        }
    }

    public void Dispose() => TestHelpers.TryDelete(_paths.Root);
}
