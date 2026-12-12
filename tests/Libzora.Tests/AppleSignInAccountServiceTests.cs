using System.Net;
using System.Text;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class AppleSignInAccountServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "libzora-apple-auth-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { }
    }

    [Fact]
    public async Task SignInBindAndUnbindApple_UseExpectedEndpointsAndPersistState()
    {
        var userId = Guid.NewGuid();
        var token = new string('A', 43);
        var requests = new List<(string Path, string? Region, string? Bearer, string Body)>();

        using var handler = new StubHandler(async request =>
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync();
            var region = request.Headers.TryGetValues("X-Libzora-Region", out var values) ? values.FirstOrDefault() : null;
            requests.Add((request.RequestUri!.AbsolutePath, region, request.Headers.Authorization?.Parameter, body));

            if (request.RequestUri.AbsolutePath.EndsWith("/api/accounts/apple/login", StringComparison.Ordinal))
            {
                var payload = JsonSerializer.Serialize(new AccountSessionResponse
                {
                    Region = AccountRegion.International,
                    User = new AccountUser(userId, "apple_reader", "reader@privaterelay.appleid.com", true, AppleLinked: true),
                    Token = token,
                    ExpiresAt = DateTimeOffset.UtcNow.AddDays(7)
                }, AccountJsonContext.Default.AccountSessionResponse);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            }

            if (request.RequestUri.AbsolutePath.EndsWith("/api/accounts/apple/unbind", StringComparison.Ordinal))
            {
                var payload = JsonSerializer.Serialize(
                    new AccountSessionResponse { Region = AccountRegion.International, User = new AccountUser(userId, "apple_reader", "reader@privaterelay.appleid.com", true, AppleLinked: false),
                        Token = new string('B', 43), ExpiresAt = DateTimeOffset.UtcNow.AddDays(1) },
                    AccountJsonContext.Default.AccountSessionResponse);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            }

            if (request.RequestUri.AbsolutePath.EndsWith("/api/accounts/apple/bind", StringComparison.Ordinal))
            {
                var payload = JsonSerializer.Serialize(
                    new AccountSessionResponse { Region = AccountRegion.International, User = new AccountUser(userId, "apple_reader", "reader@privaterelay.appleid.com", true, AppleLinked: true),
                        Token = new string('C', 43), ExpiresAt = DateTimeOffset.UtcNow.AddDays(1) },
                    AccountJsonContext.Default.AccountSessionResponse);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var service = new AccountService(new AppPaths(_root), new PassThroughProtector(), http);

        var signedIn = await service.SignInWithAppleAsync("https://accounts.example.test", new AppleSignInCredential
        {
            IdentityToken = "jwt.header.payload",
            AuthorizationCode = "code-123",
            Nonce = "nonce-xyz",
            Email = "reader@privaterelay.appleid.com",
            DisplayName = "Reader"
        });

        Assert.True(signedIn.IsLoggedIn);
        Assert.Equal("apple_reader", signedIn.User?.Username);
        Assert.True(signedIn.User?.AppleLinked);

        var unbound = await service.UnbindAppleAsync("fixture-password");
        Assert.False(unbound.User?.AppleLinked);

        var rebound = await service.BindAppleAsync(new AppleSignInCredential
        {
            IdentityToken = "jwt.header.payload.2",
            Nonce = "nonce-456", AuthorizationCode = "fixture-code"
        }, "fixture-password");
        Assert.True(rebound.User?.AppleLinked);

        Assert.Equal(3, requests.Count);
        Assert.Equal("/api/accounts/apple/login", requests[0].Path);
        Assert.Equal("international", requests[0].Region);
        Assert.Null(requests[0].Bearer);
        Assert.Contains("\"identityToken\":\"jwt.header.payload\"", requests[0].Body);

        Assert.Equal("/api/accounts/apple/unbind", requests[1].Path);
        Assert.Equal(token, requests[1].Bearer);

        Assert.Equal("/api/accounts/apple/bind", requests[2].Path);
        Assert.Equal(new string('B', 43), requests[2].Bearer);
        Assert.All(requests.Skip(1), row => Assert.Contains("currentPassword", row.Body));
        Assert.Contains("\"identityToken\":\"jwt.header.payload.2\"", requests[2].Body);
    }

    [Fact]
    public async Task SignInWithApple_ReturnsFriendlyMessageWhenServerNotUpdatedYet()
    {
        using var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
        using var http = new HttpClient(handler);
        using var service = new AccountService(new AppPaths(_root), new PassThroughProtector(), http);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SignInWithAppleAsync("https://accounts.example.test", new AppleSignInCredential
            {
                IdentityToken = "jwt.token", Nonce = "fixture-nonce", AuthorizationCode = "fixture-code"
            }));

        Assert.Contains("Apple 登录", error.Message);
    }

    [Fact]
    public async Task PasswordlessAppleAccount_CanSetPasswordAndReauthForProfileAndClosure()
    {
        var userId = Guid.NewGuid();
        var token = new string('B', 43);
        var requests = new List<(string Path, string Body)>();

        using var handler = new StubHandler(async request =>
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync();
            requests.Add((request.RequestUri!.AbsolutePath, body));

            if (request.RequestUri.AbsolutePath.EndsWith("/api/accounts/apple/login", StringComparison.Ordinal))
            {
                var payload = JsonSerializer.Serialize(new AccountSessionResponse
                {
                    Region = AccountRegion.International,
                    User = new AccountUser(userId, "apple_only", "apple_only@privaterelay.appleid.com", true, AppleLinked: true, HasPassword: false),
                    Token = token,
                    ExpiresAt = DateTimeOffset.UtcNow.AddDays(7)
                }, AccountJsonContext.Default.AccountSessionResponse);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            }

            if (request.RequestUri.AbsolutePath.EndsWith("/api/accounts/profile", StringComparison.Ordinal))
            {
                var payload = JsonSerializer.Serialize(
                    new AccountUser(userId, "apple_renamed", "apple_only@privaterelay.appleid.com", true, AppleLinked: true, HasPassword: false),
                    AccountJsonContext.Default.AccountUser);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            }

            if (request.RequestUri.AbsolutePath.EndsWith("/api/accounts/password", StringComparison.Ordinal))
            {
                var payload = JsonSerializer.Serialize(new AccountSessionResponse
                {
                    Region = AccountRegion.International,
                    User = new AccountUser(userId, "apple_renamed", "apple_only@privaterelay.appleid.com", true, AppleLinked: true, HasPassword: true),
                    Token = new string('C', 43),
                    ExpiresAt = DateTimeOffset.UtcNow.AddDays(7)
                }, AccountJsonContext.Default.AccountSessionResponse);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            }

            if (request.RequestUri.AbsolutePath.EndsWith("/api/accounts/close", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.Accepted);

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var service = new AccountService(new AppPaths(_root), new PassThroughProtector(), http);

        var status = await service.SignInWithAppleAsync("https://accounts.example.test", new AppleSignInCredential
        {
            IdentityToken = "jwt.initial", Nonce = "fixture-nonce", AuthorizationCode = "fixture-code"
        });
        Assert.False(status.User?.HasPassword);

        // Updating username or closing without Apple re-auth is rejected on passwordless accounts.
        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateProfileAsync("apple_renamed", ""));
        await Assert.ThrowsAsync<ArgumentException>(() => service.CloseAccountAsync("", "停用账号"));

        // Updating username with Apple re-auth succeeds without a password.
        var renamed = await service.UpdateProfileAsync("apple_renamed", "", appleCredential: new AppleSignInCredential
        {
            IdentityToken = "jwt.reauth.profile",
            Nonce = "nonce-profile"
        });
        Assert.Equal("apple_renamed", renamed.User?.Username);
        Assert.False(renamed.User?.HasPassword);

        // Closing passwordless account via Apple re-auth before setting a password sends token + auth code.
        await service.CloseAccountAsync("", "停用账号", appleCredential: new AppleSignInCredential
        {
            IdentityToken = "jwt.reauth.close",
            AuthorizationCode = "code-close",
            Nonce = "nonce-close"
        });
        Assert.False((await service.GetStatusAsync()).IsLoggedIn);

        // Signing back in as passwordless and setting an initial password clears the passwordless state.
        await service.SignInWithAppleAsync("https://accounts.example.test", new AppleSignInCredential
        {
            IdentityToken = "jwt.initial.2", Nonce = "fixture-nonce", AuthorizationCode = "fixture-code"
        });
        await Assert.ThrowsAsync<ArgumentException>(() => service.ChangePasswordAsync("", "newpass12345"));
        var withPassword = await service.ChangePasswordAsync("", "newpass12345", appleCredential: new AppleSignInCredential
            { IdentityToken = "fixture-token", Nonce = "fixture-nonce" });
        Assert.True(withPassword.User?.HasPassword);

        Assert.Contains(requests, item => item.Path.EndsWith("/api/accounts/profile", StringComparison.Ordinal)
            && item.Body.Contains("\"appleIdentityToken\":\"jwt.reauth.profile\"", StringComparison.Ordinal)
            && item.Body.Contains("\"appleNonce\":\"nonce-profile\"", StringComparison.Ordinal));
        Assert.Contains(requests, item => item.Path.EndsWith("/api/accounts/close", StringComparison.Ordinal)
            && item.Body.Contains("\"appleIdentityToken\":\"jwt.reauth.close\"", StringComparison.Ordinal)
            && item.Body.Contains("\"appleAuthorizationCode\":\"code-close\"", StringComparison.Ordinal));
        Assert.Contains(requests, item => item.Path.EndsWith("/api/accounts/password", StringComparison.Ordinal)
            && item.Body.Contains("\"currentPassword\":\"\"", StringComparison.Ordinal)
            && item.Body.Contains("\"newPassword\":\"newpass12345\"", StringComparison.Ordinal));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request);
    }

    private sealed class PassThroughProtector : ISecretProtector
    {
        public byte[] Protect(byte[] data) => data;
        public byte[] Unprotect(byte[] data) => data;
    }
}
