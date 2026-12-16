using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;

namespace Libzora.Tests;

public sealed class AppleRefundConsentTests : IDisposable
{
    private const string Endpoint = AccountServerEndpoints.InternationalDefaultServerUrl;
    private readonly AppPaths _paths = new(TestHelpers.CreateTempDirectory());

    [Fact]
    public async Task GrantAndWithdrawUseOnlyExplicitPreferenceAndExactAccountScope()
    {
        using var transport = new Fixture();
        using var http = new HttpClient(transport);
        using var service = Accounts(http);
        var scope = await SignInAsync(service);

        Assert.Equal(new(true, false, 2), await service.ReadAppleRefundConsentAsync(scope));
        Assert.Equal(new(true, true, 2), await service.SetAppleRefundConsentAsync(scope, true, 2));

        transport.Available = false;
        // Withdrawal must not be hidden or rejected merely because new consent is unavailable.
        Assert.Equal(new(false, true, 2), await service.ReadAppleRefundConsentAsync(scope));
        Assert.Equal(new(false, false, 2), await service.SetAppleRefundConsentAsync(scope, false, 2));
        Assert.Equal(new[] { "GET", "PUT", "GET", "PUT" }, transport.Calls);
        Assert.Equal(new[] { true, false }, transport.Decisions);
    }

    [Fact]
    public async Task LegacyServerReadHidesFeatureButWriteCannotBeMistakenForWithdrawal()
    {
        using var transport = new Fixture { Reply = () => new(HttpStatusCode.NotFound) };
        using var http = new HttpClient(transport);
        using var service = Accounts(http);
        var scope = await SignInAsync(service);
        Assert.Equal(new(false, false, 2), await service.ReadAppleRefundConsentAsync(scope));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetAppleRefundConsentAsync(scope, false, 2));
        Assert.Equal(new[] { "GET", "PUT" }, transport.Calls);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.NoContent)]
    [InlineData("{\"available\":true,\"consented\":true,\"policyVersion\":1}", HttpStatusCode.OK)]
    [InlineData("{\"available\":true,\"consented\":true}", HttpStatusCode.OK)]
    [InlineData("{\"available\":true,\"policyVersion\":2}", HttpStatusCode.OK)]
    [InlineData("{\"available\":true,\"consented\":false,\"policyVersion\":2}", HttpStatusCode.OK)]
    [InlineData("{\"available\":false,\"consented\":true,\"policyVersion\":2}", HttpStatusCode.OK)]
    [InlineData(null, HttpStatusCode.ServiceUnavailable)]
    public async Task FailedOrContradictoryAcknowledgementNeverConfirmsGrant(string? body, HttpStatusCode code)
    {
        using var transport = new Fixture { Reply = () => new(code) { Content = new StringContent(body ?? "") } };
        using var http = new HttpClient(transport);
        using var service = Accounts(http);
        var scope = await SignInAsync(service);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetAppleRefundConsentAsync(scope, true, 2));
        Assert.Equal(new[] { "PUT" }, transport.Calls); // no retry or synthetic ACK
    }

    [Fact]
    public async Task StaleScopeOrDifferentPolicyDoesNotSendAnything()
    {
        using var transport = new Fixture();
        using var http = new HttpClient(transport);
        using var service = Accounts(http);
        var scope = await SignInAsync(service);
        var stale = scope with { SessionGeneration = scope.SessionGeneration!.Value + 1 };
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReadAppleRefundConsentAsync(stale));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetAppleRefundConsentAsync(scope, true, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetAppleRefundConsentAsync(
            scope with { ServerUrl = "https://other.example.invalid" }, false, 2));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetAppleRefundConsentAsync(
            scope with { Region = AccountRegion.China }, false, 2));
        Assert.Empty(transport.Calls);
    }

    private AccountService Accounts(HttpClient http) =>
        new(_paths, new Protector(), http, dataRegion: AccountRegion.International, requireProductionAccounts: true);

    private static async Task<AccountChangeScope> SignInAsync(AccountService service)
    {
        var status = await service.SignInAsync(Endpoint, "fixture_reader", AccountHttpHandler.TestPassword);
        return new(status.User!.Id, status.Region, status.ServerUrl, status.SessionGeneration);
    }

    private sealed class Fixture : HttpMessageHandler
    {
        private static readonly string Session = new('A', 43);
        private readonly Guid _owner = Guid.NewGuid();
        private bool _consented;
        public bool Available { get; set; } = true;
        public Func<HttpResponseMessage>? Reply { get; set; }
        public List<string> Calls { get; } = [];
        public List<bool> Decisions { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(Endpoint, request.RequestUri!.GetLeftPart(UriPartial.Authority));
            Assert.Equal("international", Assert.Single(request.Headers.GetValues("X-Libzora-Region")));
            if (request.RequestUri.AbsolutePath == "/api/accounts/login")
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new AccountSessionResponse
                    {
                        Token = Session, Region = AccountRegion.International, User = new(_owner, "fixture_reader"),
                        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                    }),
                };

            Assert.Equal("/api/accounts/privacy/apple-refund-consumption", request.RequestUri.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(Session, request.Headers.Authorization?.Parameter);
            Assert.False(request.Headers.Contains("Cookie"));
            Calls.Add(request.Method.Method);
            if (request.Method == HttpMethod.Put)
            {
                using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                Assert.Equal(new[] { "consented", "policyVersion" }, payload.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
                Assert.Equal(2, payload.RootElement.GetProperty("policyVersion").GetInt32());
                _consented = payload.RootElement.GetProperty("consented").GetBoolean();
                Decisions.Add(_consented);
            }
            else
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Null(request.Content);
            }
            return Reply?.Invoke() ?? new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { available = Available, consented = _consented, policyVersion = 2 }),
            };
        }
    }

    private sealed class Protector : ISecretProtector
    {
        public byte[] Protect(byte[] bytes) => bytes.ToArray();
        public byte[] Unprotect(byte[] bytes) => bytes.ToArray();
    }

    public void Dispose() => Directory.Delete(_paths.Root, recursive: true);
}
