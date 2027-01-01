using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class AccountCaptchaTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "libzora-captcha-tests-" + Guid.NewGuid().ToString("N"));
    private const string Endpoint = "https://accounts.example.invalid/prefix";
    private const string Password = "fixture-password";

    [Fact]
    public async Task ChallengeIsOpenedOnlyOnServerDemandAndRetriedOnTheOriginalOrigin()
    {
        var requests = 0;
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.Equal(Endpoint + "/api/accounts/register", request.RequestUri!.AbsoluteUri);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var args = json.RootElement;
            Assert.Equal("fictional-reader", args.GetProperty("username").GetString());
            Assert.Equal(Password, args.GetProperty("password").GetString());
            if (++requests == 1)
            {
                Assert.False(args.TryGetProperty("turnstileToken", out _));
                return Error(HttpStatusCode.BadRequest, "CAPTCHA_REQUIRED");
            }
            Assert.Equal("synthetic-proof", args.GetProperty("turnstileToken").GetString());
            var pending = new AccountRegistrationPending(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(5)) { RetryAfterSeconds = 73 };
            return new(HttpStatusCode.Accepted) { Content = JsonContent.Create(pending, AccountJsonContext.Default.AccountRegistrationPending) };
        }));
        using var accounts = new AccountService(new(_root), new Protector(), http);
        var opened = 0;
        accounts.CaptchaProvider = (page, _) =>
        {
            opened++;
            Assert.Equal(Endpoint + "/account-challenge", page.GetLeftPart(UriPartial.Path));
            Assert.Contains("action=register&language=", page.Query);
            Assert.DoesNotContain("fictional-reader", page.AbsoluteUri);
            return Task.FromResult<string?>("synthetic-proof");
        };
        var result = await accounts.BeginRegistrationAsync(Endpoint, "fictional-reader", Password, "fictional-reader@example.invalid", Password);
        Assert.Equal(73, result.RetryAfterSeconds);
        Assert.Equal(2, requests); Assert.Equal(1, opened);
        var progress = new AccountRegistrationProgress();
        var now = DateTimeOffset.UtcNow;
        progress.Update(result, now); progress.ApplyRetryAfter(90, now);
        Assert.Equal(30, progress.ResendSeconds(now.AddMinutes(1)));
        Assert.False((await accounts.GetStatusAsync()).IsLoggedIn);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationOrInvalidReplacementNeverLoops(bool cancel)
    {
        var requests = 0;
        using var http = new HttpClient(new Handler((_, _) =>
        {
            requests++;
            return Task.FromResult(Error(HttpStatusCode.BadRequest, requests == 1 ? "CAPTCHA_REQUIRED" : "CAPTCHA_INVALID"));
        }));
        using var accounts = new AccountService(new(_root), new Protector(), http);
        accounts.CaptchaProvider = (_, _) => Task.FromResult(cancel ? null : "synthetic-proof");
        var result = await Assert.ThrowsAsync<AccountApiException>(() => accounts.RequestPasswordResetAsync(Endpoint, "fictional-reader"));
        Assert.Equal(cancel ? "CAPTCHA_CANCELLED" : "CAPTCHA_INVALID", result.Code);
        Assert.Equal(cancel ? 1 : 2, requests);
    }

    [Fact]
    public async Task RateLimitCarriesServerCooldownWithoutOpeningChallenge()
    {
        using var http = new HttpClient(new Handler((_, _) =>
        {
            var response = Error(HttpStatusCode.TooManyRequests, "EMAIL_COOLDOWN");
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(47));
            return Task.FromResult(response);
        }));
        using var accounts = new AccountService(new(_root), new Protector(), http);
        accounts.CaptchaProvider = (_, _) => throw new InvalidOperationException("Unexpected challenge");
        var result = await Assert.ThrowsAsync<AccountApiException>(() => accounts.RequestPasswordResetAsync(Endpoint, "fictional-reader"));
        Assert.Equal("EMAIL_COOLDOWN", result.Code);
        Assert.Equal(47, result.RetryAfterSeconds);
    }

    [Fact]
    public async Task RegionChangesCanProceedDuringChallengeAndPreventStaleRetry()
    {
        var calls = 0;
        using var http = new HttpClient(new Handler((_, _) =>
        {
            calls++;
            return Task.FromResult(Error(HttpStatusCode.BadRequest, "CAPTCHA_REQUIRED"));
        }));
        using var accounts = new AccountService(new(_root), new Protector(), http);
        accounts.CaptchaProvider = async (_, token) =>
        {
            // Other account operations must not block for the lifetime of the challenge sheet.
            await accounts.SelectRegionAsync(AccountRegion.China, token);
            return "stale-synthetic-proof";
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await Assert.ThrowsAsync<AccountApiException>(() => accounts.RequestPasswordResetAsync(Endpoint, "fictional-reader", deadline.Token));
        Assert.Equal("CAPTCHA_CANCELLED", result.Code);
        Assert.Equal(AccountRegion.China, (await accounts.GetStatusAsync()).Region);
        Assert.Equal(1, calls);
    }

    private static HttpResponseMessage Error(HttpStatusCode status, string code)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Add("X-Libzora-Error", code);
        return response;
    }
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => callback(request, token);
    }
    private sealed class Protector : ISecretProtector
    { public byte[] Protect(byte[] data) => data; public byte[] Unprotect(byte[] data) => data; }
}
