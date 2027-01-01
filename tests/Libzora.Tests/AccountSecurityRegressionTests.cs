using System.Net;
using System.Net.Http.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class AccountSecurityRegressionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "libzora-account-security-" + Guid.NewGuid().ToString("N"));
    private static readonly AppleSignInCredential Credential = new() { IdentityToken = "fictional.apple.token", AuthorizationCode = "fictional-code", Nonce = "fictional-nonce" };

    [Theory]
    [InlineData("profile", "apple_token_invalid", true)]
    [InlineData("close", "apple_token_invalid", true)]
    [InlineData("bind", "apple_token_invalid", true)]
    [InlineData("profile", "apple_reauth_required", true)]
    [InlineData("close", "apple_account_mismatch", true)]
    [InlineData("profile", null, false)]
    [InlineData("close", null, false)]
    [InlineData("bind", null, false)]
    [InlineData("profile", "invalid_session", false)]
    public async Task UnauthorizedAppleReauthPreservesSessionButInvalidBearerStillSignsOut(
        string action, string? errorCode, bool remainsSignedIn)
    {
        var user = new AccountUser(Guid.NewGuid(), "apple_reader", AppleLinked: true, HasPassword: false);
        using var handler = new Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/apple/login")) return Session(user);
            var error = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (errorCode is not null) error.Headers.Add("X-Libzora-Error", errorCode);
            return error;
        });
        using var http = new HttpClient(handler);
        var paths = new AppPaths(_root);
        using var service = new AccountService(paths, new Protector(), http);
        await service.SignInWithAppleAsync("https://accounts.example.test", Credential);
        var sessionFile = Path.Combine(paths.Data, "account-session.json");
        var before = await File.ReadAllBytesAsync(sessionFile);
        var invalidations = 0;
        service.DeviceInvalidated += (_, _) => invalidations++;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => action switch
        {
            "profile" => service.UpdateProfileAsync("updated_reader", "", appleCredential: Credential),
            "close" => service.CloseAccountAsync("", "停用账号", appleCredential: Credential),
            _ => service.BindAppleAsync(Credential, "fixture-password")
        });
        Assert.Equal(remainsSignedIn, (await service.GetStatusAsync()).IsLoggedIn);
        using var restored = new AccountService(paths, new Protector(), http);
        Assert.Equal(remainsSignedIn, (await restored.GetStatusAsync()).IsLoggedIn);
        Assert.Equal(remainsSignedIn ? 0 : 1, invalidations);
        if (remainsSignedIn)
        {
            Assert.DoesNotContain("会话已失效", error.Message);
            Assert.Equal(before, await File.ReadAllBytesAsync(sessionFile));
        }
    }

    [Theory]
    [InlineData(false, true, true, true, false)]
    [InlineData(true, true, true, true, true)]
    [InlineData(false, false, true, true, true)]
    [InlineData(false, true, false, true, true)]
    [InlineData(false, true, true, false, true)]
    public async Task AppleRevocationIsLocalAndOnlyClearsTheMatchingPasswordlessAccount(
        bool hasPassword, bool linked, bool matchingId, bool matchingRegion, bool remainsSignedIn)
    {
        var user = new AccountUser(Guid.NewGuid(), "apple_reader", AppleLinked: linked, HasPassword: hasPassword);
        using var handler = new Handler(_ => Session(user));
        using var http = new HttpClient(handler);
        var paths = new AppPaths(_root);
        using var service = new AccountService(paths, new Protector(), http);
        await service.SignInWithAppleAsync("https://accounts.example.test", Credential);
        var invalidations = 0;
        service.DeviceInvalidated += (_, _) => invalidations++;
        handler.Offline = true;
        var requests = handler.Requests;

        var status = await service.InvalidateAppleCredentialAsync(matchingId ? user.Id : Guid.NewGuid(),
            matchingRegion ? AccountRegion.International : AccountRegion.China);
        Assert.Equal(remainsSignedIn, status.IsLoggedIn);
        Assert.Equal(requests, handler.Requests); // No session validation or logout request, even offline.
        Assert.Equal(remainsSignedIn ? 0 : 1, invalidations);
        using var restored = new AccountService(paths, new Protector(), http);
        Assert.Equal(remainsSignedIn, (await restored.GetStatusAsync()).IsLoggedIn);
    }

    [Fact]
    public async Task RevocationDoesNotCopyOrClearTheOtherRegionsSession()
    {
        var user = new AccountUser(Guid.NewGuid(), "apple_reader", AppleLinked: true, HasPassword: false);
        using var handler = new Handler(request => Session(user,
            request.Headers.GetValues("X-Libzora-Region").Single() == "china" ? AccountRegion.China : AccountRegion.International));
        using var http = new HttpClient(handler);
        using var service = new AccountService(new AppPaths(_root), new Protector(), http, enforceRegionalAvailability: false);
        await service.SignInWithAppleAsync("https://international.example.test", Credential);
        await service.SelectRegionAsync(AccountRegion.China);
        await service.SignInWithAppleAsync("https://china.example.test", Credential);
        Assert.False((await service.InvalidateAppleCredentialAsync(user.Id, AccountRegion.China)).IsLoggedIn);
        Assert.True((await service.SelectRegionAsync(AccountRegion.International)).IsLoggedIn);
        Assert.True((await service.InvalidateAppleCredentialAsync(user.Id, AccountRegion.China)).IsLoggedIn);
    }

    [Fact]
    public async Task ProfileCommitSurvivesCancellationAfterSuccessfulResponse()
    {
        var user = new AccountUser(Guid.NewGuid(), "apple_reader", AppleLinked: true, HasPassword: false);
        using var handler = new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/apple/login")
            ? Session(user) : new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(user with { Username = "updated_reader" }, AccountJsonContext.Default.AccountUser) });
        using var http = new HttpClient(handler);
        using var cancellation = new CancellationTokenSource();
        var protector = new Protector();
        var paths = new AppPaths(_root);
        using var service = new AccountService(paths, protector, http);
        await service.SignInWithAppleAsync("https://accounts.example.test", Credential);
        protector.OnProtect = cancellation.Cancel;
        var updated = await service.UpdateProfileAsync("updated_reader", "", cancellation.Token, Credential);
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal("updated_reader", updated.User!.Username);
        using var restored = new AccountService(paths, new Protector(), http);
        Assert.Equal("updated_reader", (await restored.GetStatusAsync()).User!.Username);
    }

    [Fact]
    public async Task SuccessfulClosureNotifiesNativeObserversWithoutNeedingAnotherStatusRequest()
    {
        var user = new AccountUser(Guid.NewGuid(), "apple_reader", AppleLinked: true, HasPassword: false);
        using var handler = new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/apple/login")
            ? Session(user) : new HttpResponseMessage(HttpStatusCode.Accepted));
        using var http = new HttpClient(handler);
        using var service = new AccountService(new AppPaths(_root), new Protector(), http);
        await service.SignInWithAppleAsync("https://accounts.example.test", Credential);
        var invalidations = 0;
        AccountStatus? published = null;
        service.DeviceInvalidated += (_, _) => invalidations++;
        service.StatusChanged += (_, status) => published = status;
        await service.CloseAccountAsync("", "停用账号", appleCredential: Credential);
        Assert.Equal(0, invalidations); // A user-requested closure must not trigger a device-error popup.
        Assert.NotNull(published);
        Assert.False(published.IsLoggedIn);
        Assert.Equal(AccountRegion.International, published.Region);
        Assert.Equal("https://accounts.example.test", published.ServerUrl);
        Assert.False((await service.GetStatusAsync()).IsLoggedIn);
    }

    [Theory]
    [InlineData("password", "account")]
    [InlineData("profile", "account")]
    [InlineData("close", "account")]
    [InlineData("bind", "account")]
    [InlineData("unbind", "account")]
    [InlineData("password", "region")]
    [InlineData("profile", "region")]
    [InlineData("close", "region")]
    [InlineData("password", "server")]
    [InlineData("profile", "server")]
    [InlineData("close", "server")]
    public async Task SecurityChangesRejectStaleTargetBeforeSendingAnAuthenticatedRequest(string action, string mismatch)
    {
        var user = new AccountUser(Guid.NewGuid(), "apple_reader", AppleLinked: true, HasPassword: false);
        using var handler = new Handler(_ => Session(user));
        using var http = new HttpClient(handler);
        using var service = new AccountService(new AppPaths(_root), new Protector(), http);
        await service.SignInWithAppleAsync("https://accounts.example.test", Credential);
        var expected = new AccountChangeScope(mismatch == "account" ? Guid.NewGuid() : user.Id,
            mismatch == "region" ? AccountRegion.China : AccountRegion.International,
            mismatch == "server" ? "https://other.example.test" : "https://accounts.example.test");
        var requests = handler.Requests;
        await Assert.ThrowsAsync<InvalidOperationException>(() => action switch
        {
            "password" => service.ChangePasswordAsync("", "fictional-new-password", expectedScope: expected),
            "profile" => service.UpdateProfileAsync("updated_reader", "", appleCredential: Credential, expectedScope: expected),
            "close" => service.CloseAccountAsync("", "停用账号", appleCredential: Credential, expectedScope: expected),
            "bind" => service.BindAppleAsync(Credential, "fixture-password", expectedScope: expected),
            _ => service.UnbindAppleAsync("fixture-password", expectedScope: expected)
        });
        Assert.Equal(requests, handler.Requests);
        Assert.Equal(user, (await service.GetStatusAsync()).User);
        Assert.True((await service.InvalidateAppleCredentialAsync(user.Id, AccountRegion.International,
            expectedScope: expected)).IsLoggedIn);
        Assert.Equal(requests, handler.Requests);
    }

    [Fact]
    public async Task ChineseAccountClosurePublishesSignedOutChinaEndpointWithoutInvalidationPopup()
    {
        var user = new AccountUser(Guid.NewGuid(), "apple_reader", AppleLinked: true, HasPassword: false);
        using var handler = new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/apple/login")
            ? Session(user, AccountRegion.China) : new HttpResponseMessage(HttpStatusCode.Accepted));
        using var http = new HttpClient(handler);
        using var service = new AccountService(new AppPaths(_root), new Protector(), http, enforceRegionalAvailability: false);
        await service.SelectRegionAsync(AccountRegion.China);
        await service.SignInWithAppleAsync("https://china.example.test", Credential);
        AccountStatus? published = null;
        service.StatusChanged += (_, status) => published = status;
        await service.CloseAccountAsync("", "停用账号", appleCredential: Credential);
        Assert.NotNull(published);
        Assert.False(published.IsLoggedIn);
        Assert.Equal(AccountRegion.China, published.Region);
        // Keep the explicitly chosen endpoint after the session is removed.
        Assert.Equal("https://china.example.test", published.ServerUrl);
    }

    [Fact]
    public async Task DelayedRevocationCannotSignOutANewSessionForTheSameAccount()
    {
        var user = new AccountUser(Guid.NewGuid(), "apple_reader", AppleLinked: true, HasPassword: false);
        var logins = 0;
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new AccountSessionResponse
            {
                Region = AccountRegion.International, User = user, Token = new string(++logins == 1 ? 'A' : 'B', 43),
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(7)
            }, AccountJsonContext.Default.AccountSessionResponse)
        });
        using var http = new HttpClient(handler);
        using var service = new AccountService(new AppPaths(_root), new Protector(), http);
        var old = await service.SignInWithAppleAsync("https://accounts.example.test", Credential);
        var expected = new AccountChangeScope(user.Id, old.Region, old.ServerUrl, old.SessionGeneration);
        var current = await service.SignInWithAppleAsync("https://accounts.example.test", Credential);
        Assert.True(current.SessionGeneration > old.SessionGeneration);
        Assert.True((await service.InvalidateAppleCredentialAsync(user.Id, old.Region, expectedScope: expected)).IsLoggedIn);
        Assert.Equal(current.SessionGeneration, (await service.GetStatusAsync()).SessionGeneration);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ChangePasswordAsync("", "fictional-new-password", expectedScope: expected));
        Assert.Equal(2, logins);
    }

    [Theory]
    [InlineData("password")]
    [InlineData("profile")]
    [InlineData("close")]
    [InlineData("bind")]
    [InlineData("unbind")]
    public async Task SubmittedSecurityMutationPersistsDespiteViewCancellation(string action)
    {
        var user = new AccountUser(Guid.NewGuid(), "apple_reader", AppleLinked: true, HasPassword: false);
        using var cancellation = new CancellationTokenSource();
        using var handler = new Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/apple/login")) return Session(user);
            cancellation.Cancel(); // Simulate removing the calling view after server submission.
            return action switch
            {
                "close" => new HttpResponseMessage(HttpStatusCode.Accepted),
                "password" => Session(user with { HasPassword = true }),
                "profile" => new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = JsonContent.Create(user with { Username = "updated_reader" }, AccountJsonContext.Default.AccountUser) },
                _ => Session(user with { AppleLinked = action == "bind" }, rotated: true)
            };
        });
        using var http = new HttpClient(handler);
        var paths = new AppPaths(_root);
        using var service = new AccountService(paths, new Protector(), http);
        await service.SignInWithAppleAsync("https://accounts.example.test", Credential);
        Task operation = action switch
        {
            "password" => service.ChangePasswordAsync("", "fictional-new-password", cancellation.Token, appleCredential: Credential),
            "profile" => service.UpdateProfileAsync("updated_reader", "", cancellation.Token, Credential),
            "close" => service.CloseAccountAsync("", "停用账号", cancellation.Token, Credential),
            "bind" => service.BindAppleAsync(Credential, "fixture-password", cancellation.Token),
            _ => service.UnbindAppleAsync("fixture-password", cancellation.Token)
        };
        await operation;
        Assert.True(cancellation.IsCancellationRequested);
        using var restored = new AccountService(paths, new Protector(), http);
        var status = await restored.GetStatusAsync();
        Assert.Equal(action != "close", status.IsLoggedIn);
        if (action == "password") Assert.True(status.User!.HasPassword);
        if (action == "profile") Assert.Equal("updated_reader", status.User!.Username);
        if (action == "unbind") Assert.False(status.User!.AppleLinked);
    }

    [Theory]
    [InlineData("account_banned", false)]
    [InlineData("device_mismatch", false)]
    [InlineData("current_password_incorrect", true)]
    [InlineData("apple_challenge_invalid", true)]
    [InlineData("apple_exchange_unavailable", true)]
    public async Task ExplicitInvalidationAndTemporaryFailuresAreDistinct(string code, bool keep)
    {
        var user = new AccountUser(Guid.NewGuid(), "fixture_reader");
        using var handler = new Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/login")) return Session(user);
            var response = new HttpResponseMessage(code == "apple_exchange_unavailable" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Forbidden);
            response.Headers.Add("X-Libzora-Error", code);
            return response;
        });
        using var http = new HttpClient(handler);
        using var service = new AccountService(new AppPaths(_root), new Protector(), http);
        await service.SignInAsync(AccountService.DefaultServerUrl, user.Username, "fixture-password");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RequestAppleChallengeAsync("bind"));
        Assert.Equal(keep, (await service.GetStatusAsync()).IsLoggedIn);
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task RestoreSkipsNullEntriesAndRejectsRedirectedCiphertext()
    {
        var paths = new AppPaths(_root);
        using var handler = new Handler(_ => Session(new AccountUser(Guid.NewGuid(), "fixture_reader")));
        using var http = new HttpClient(handler);
        using var service = new AccountService(paths, new Protector(), http);
        await service.SignInAsync(AccountService.DefaultServerUrl, "fixture_reader", "fixture-password");
        var file = Path.Combine(paths.Data, "account-session.json");
        var document = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(file))!;
        var entries = document["connections"]!.AsArray();
        entries.Add((System.Text.Json.Nodes.JsonNode?)null);
        await File.WriteAllTextAsync(file, document.ToJsonString());
        using var valid = new AccountService(paths, new Protector(), http);
        Assert.True((await valid.GetStatusAsync()).IsLoggedIn);
        entries[0]!["serverUrl"] = "https://other.example.invalid";
        await File.WriteAllTextAsync(file, document.ToJsonString());
        using var changed = new AccountService(paths, new Protector(), http);
        Assert.False((await changed.GetStatusAsync(true)).IsLoggedIn);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task FailedRemovalStillClearsMemoryAndSuppressesOldSessionOnRestart()
    {
        var paths = new AppPaths(_root);
        using var handler = new Handler(_ => Session(new AccountUser(Guid.NewGuid(), "fixture_reader")));
        using var http = new HttpClient(handler);
        using var service = new AccountService(paths, new Protector(), http);
        await service.SignInAsync(AccountService.DefaultServerUrl, "fixture_reader", "fixture-password");
        var file = Path.Combine(paths.Data, "account-session.json");
        File.Move(file, file + ".previous");
        Directory.CreateDirectory(file);
        AccountStatus? published = null;
        service.StatusChanged += (_, value) => published = value;
        handler.Offline = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SignOutAsync());
        Assert.True(service.HasPendingLocalClear);
        Assert.False(published!.IsLoggedIn);
        Directory.Delete(file);
        File.Move(file + ".previous", file);
        using var restarted = new AccountService(paths, new Protector(), http);
        Assert.False((await restarted.GetStatusAsync()).IsLoggedIn);
        Assert.False((await service.GetStatusAsync()).IsLoggedIn);
        Assert.False(service.HasPendingLocalClear);
    }

    [Fact]
    public async Task StaleRegionEndpointAndResetContextNeverSendCredentials()
    {
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.Accepted));
        using var http = new HttpClient(handler);
        using var service = new AccountService(new AppPaths(_root), new Protector(), http);
        var initial = await service.GetStatusAsync();
        await service.RequestPasswordResetAsync(initial.ServerUrl, "fixture_reader");
        foreach (var name in new[] { "other_reader", "fixture_reader" })
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResetPasswordAsync(initial.ServerUrl, name,
                "123456", "fixture-password", "fixture-password"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SignInAsync("https://other.example.invalid", "fixture_reader",
            "fixture-password", expectedRegion: initial.Region, expectedSessionGeneration: initial.SessionGeneration));
        await service.SelectRegionAsync(AccountRegion.China);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SignInAsync(initial.ServerUrl, "fixture_reader", "fixture-password"));
        await service.SelectRegionAsync(AccountRegion.International);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SignInAsync(initial.ServerUrl, "fixture_reader",
            "fixture-password", expectedRegion: initial.Region, expectedSessionGeneration: initial.SessionGeneration));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SignInAsync("http://127.0.0.1:5089", "fixture_reader", "fixture-password"));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task DateRetryAfterOnUntyped429IsBoundedAndDoesNotMentionEmailForLogin()
    {
        using var handler = new Handler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new(DateTimeOffset.UtcNow.AddDays(2));
            return response;
        });
        using var http = new HttpClient(handler);
        using var service = new AccountService(new AppPaths(_root), new Protector(), http);
        var failure = await Assert.ThrowsAsync<AccountApiException>(() => service.SignInAsync(AccountService.DefaultServerUrl,
            "fixture_reader", "fixture-password"));
        Assert.Equal(86400, failure.RetryAfterSeconds);
        Assert.DoesNotContain("验证码", failure.Message);
    }

    [Theory]
    [InlineData("login")]
    [InlineData("bind")]
    [InlineData("password")]
    [InlineData("profile")]
    [InlineData("close")]
    [InlineData("delete")]
    public async Task AppleChallengeUsesActionRegionAndBearerWithoutInventingNonce(string action)
    {
        var user = new AccountUser(Guid.NewGuid(), "fixture_reader");
        var nonce = "server-issued-fictional-challenge";
        using var handler = new Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/login")) return Session(user);
            Assert.Equal("/api/accounts/apple/challenge", request.RequestUri.AbsolutePath);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("international", request.Headers.GetValues("X-Libzora-Region").Single());
            Assert.Equal(action == "login" ? null : new string('S', 43), request.Headers.Authorization?.Parameter);
            using var body = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.Equal(action, body.RootElement.GetProperty("action").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new AppleChallengeResponse(nonce, DateTimeOffset.UtcNow.AddMinutes(5)),
                    AccountJsonContext.Default.AppleChallengeResponse)
            };
        });
        using var http = new HttpClient(handler);
        using var service = new AccountService(new AppPaths(_root), new Protector(), http);
        if (action != "login")
            await service.SignInAsync(AccountService.DefaultServerUrl, user.Username, "fixture-password");
        var challenge = await service.RequestAppleChallengeAsync(action, AccountService.DefaultServerUrl);
        Assert.Equal(nonce, challenge.Nonce);
        Assert.Equal(action == "login" ? 1 : 2, handler.Requests);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(600)]
    public async Task InvalidAppleChallengeExpiryFailsClosedWithoutRetry(int seconds)
    {
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new AppleChallengeResponse("fictional-nonce", DateTimeOffset.UtcNow.AddSeconds(seconds)),
                AccountJsonContext.Default.AppleChallengeResponse)
        });
        using var http = new HttpClient(handler);
        using var service = new AccountService(new AppPaths(_root), new Protector(), http);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RequestAppleChallengeAsync("login", AccountService.DefaultServerUrl));
        Assert.Equal(1, handler.Requests);
        Assert.False((await service.GetStatusAsync()).IsLoggedIn);
    }

    [Fact]
    public async Task MissingAppleChallengeEndpointFailsClosedWithoutLegacyAuthorizationFallback()
    {
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var http = new HttpClient(handler);
        using var service = new AccountService(new AppPaths(_root), new Protector(), http);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.RequestAppleChallengeAsync("login", AccountService.DefaultServerUrl));
        Assert.Contains("服务端更新", error.Message);
        Assert.Equal(1, handler.Requests);
    }


    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 91)]
    [InlineData(true, 30)]
    [InlineData(true, -1)]
    public async Task DeletionUnavailableOrChangedPolicyNeverFallsBackToClose(bool enabled, int days)
    {
        var user = new AccountUser(Guid.NewGuid(), "reader");
        using var handler = new Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/login")) return Session(user);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.EndsWith("/deletion-request", request.RequestUri.AbsolutePath);
            return days == -1 ? new(HttpStatusCode.NotFound) : Policy(enabled, days);
        });
        using var http = new HttpClient(handler);
        using var service = new AccountService(new AppPaths(_root), new Protector(), http);
        var signedIn = await service.SignInAsync(AccountService.DefaultServerUrl, user.Username, "fixture-password");
        var scope = new AccountChangeScope(user.Id, signedIn.Region, signedIn.ServerUrl, signedIn.SessionGeneration);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RequestDeletionAsync(scope, 7, "申请删除账号", "fixture-password"));
        Assert.True((await service.GetStatusAsync()).IsLoggedIn);
        Assert.False(service.HasDeletionReceipt(signedIn));
        Assert.Equal(2, handler.Requests);
    }

    [Theory]
    [InlineData("deleted", false, true)]
    [InlineData("review", true, true)]
    [InlineData("pending", true, false)]
    [InlineData("unknown", false, true)]
    public async Task DeletionScopesReauthAndReceiptRecoveryWithoutReplayingMutation(string outcome, bool apple, bool password)
    {
        var user = new AccountUser(Guid.NewGuid(), "reader", AppleLinked: apple, HasPassword: password);
        var mutations = 0;
        var checks = 0;
        var receipt = Guid.Empty;
        var finished = false;
        using var handler = new Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/login")) return Session(user);
            Assert.Equal("international", request.Headers.GetValues("X-Libzora-Region").Single());
            if (request.Method == HttpMethod.Get) return Policy(true, 7);
            using var body = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var data = body.RootElement;
            if (path.EndsWith("/deletion-status"))
            {
                checks++;
                Assert.Null(request.Headers.Authorization);
                Assert.Single(data.EnumerateObject());
                Assert.Equal(receipt, data.GetProperty("requestId").GetGuid());
                return finished ? Result("deleted") : new(HttpStatusCode.NotFound);
            }
            Assert.EndsWith("/deletion-request", path);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            mutations++;
            receipt = data.GetProperty("requestId").GetGuid();
            Assert.Equal(4, receipt.Version);
            Assert.Equal("申请删除账号", data.GetProperty("confirmation").GetString());
            Assert.Equal(password ? "fixture-password" : "", data.GetProperty("currentPassword").GetString());
            if (apple)
            {
                Assert.Equal(Credential.AuthorizationCode, data.GetProperty("appleAuthorizationCode").GetString());
                Assert.Equal(Credential.IdentityToken, data.GetProperty("appleIdentityToken").GetString());
                Assert.Equal(Credential.Nonce, data.GetProperty("appleNonce").GetString());
            }
            if (outcome == "unknown") throw new HttpRequestException();
            return Result(outcome);
        });
        using var http = new HttpClient(handler);
        var paths = new AppPaths(_root);
        using var service = new AccountService(paths, new Protector(), http);
        var state = await service.SignInAsync(AccountService.DefaultServerUrl, user.Username, "fixture-password");
        var scope = new AccountChangeScope(user.Id, state.Region, state.ServerUrl, state.SessionGeneration);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RequestDeletionAsync(scope with { SessionGeneration = -1 }, 7, "申请删除账号", "fixture-password", Credential));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RequestDeletionAsync(scope, 7, "停用账号", "fixture-password", Credential));
        if (apple)
            await Assert.ThrowsAsync<ArgumentException>(() =>
                service.RequestDeletionAsync(scope, 7, "申请删除账号", "fixture-password"));
        if (password)
            await Assert.ThrowsAsync<ArgumentException>(() =>
                service.RequestDeletionAsync(scope, 7, "申请删除账号", "", Credential));
        Assert.Equal(1, handler.Requests);

        Assert.Equal(outcome, await service.RequestDeletionAsync(scope, 7, "申请删除账号",
            password ? "fixture-password" : "", apple ? Credential : null));
        Assert.Equal(outcome == "unknown", (await service.GetStatusAsync()).IsLoggedIn);
        Assert.Equal(outcome == "unknown" ? 1 : 0, checks);
        finished = true;
        using var restored = new AccountService(paths, new Protector(), http);
        var current = await restored.GetStatusAsync();
        Assert.Equal(outcome != "deleted", restored.HasDeletionReceipt(current));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            restored.CheckDeletionStatusAsync(AccountRegion.China, current.ServerUrl, current.SessionGeneration));
        if (outcome != "deleted")
            Assert.Equal("deleted", Assert.Single(await restored.CheckDeletionStatusAsync(current.Region,
                current.ServerUrl, current.SessionGeneration)));
        Assert.False((await restored.GetStatusAsync()).IsLoggedIn);
        Assert.False(restored.HasDeletionReceipt(current));
        Assert.Equal(1, mutations);
    }

    [Theory]
    [InlineData("apple_credential_refresh_required", "重新登录")]
    [InlineData("erasure_apple_operation_pending", "解绑")]
    [InlineData("cloud_purge_pending", "清理云数据")]
    public async Task RejectedDeletionPreconditionsNeverCreateAPhantomReceipt(string code, string message)
    {
        var user = new AccountUser(Guid.NewGuid(), "reader", HasPassword: true);
        using var handler = new Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/login")) return Session(user);
            Assert.EndsWith("/deletion-request", request.RequestUri.AbsolutePath);
            if (request.Method == HttpMethod.Get) return Policy(true, 7);
            var failure = new HttpResponseMessage(HttpStatusCode.Conflict);
            failure.Headers.Add("X-Libzora-Error", code);
            return failure;
        });
        using var http = new HttpClient(handler);
        using var service = new AccountService(new AppPaths(_root), new Protector(), http);
        var state = await service.SignInAsync(AccountService.DefaultServerUrl, user.Username, "fixture-password");
        var scope = new AccountChangeScope(user.Id, state.Region, state.ServerUrl, state.SessionGeneration);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RequestDeletionAsync(scope, 7, "申请删除账号", "fixture-password"));
        Assert.Contains(message, error.Message);
        Assert.True((await service.GetStatusAsync()).IsLoggedIn);
        Assert.False(service.HasDeletionReceipt(state));
    }

    [Fact]
    public async Task HeldDeletionCanBeCheckedAfterSignOutAndRejectionDoesNotRevokeANewerLogin()
    {
        var user = new AccountUser(Guid.NewGuid(), "reader", HasPassword: true);
        var submissions = 0;
        var checks = 0;
        using var handler = new Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/login")) return Session(user);
            if (request.Method == HttpMethod.Get) return Policy(true, 14);
            if (path.EndsWith("/deletion-status"))
            {
                Assert.Null(request.Headers.Authorization);
                return ++checks == 1 ? new(HttpStatusCode.Accepted)
                {
                    Content = JsonContent.Create(new AccountDeletionResult("review", true), AccountJsonContext.Default.AccountDeletionResult)
                } : Result("rejected");
            }
            submissions++;
            return Result("review");
        });
        using var http = new HttpClient(handler);
        using var service = new AccountService(new AppPaths(_root), new Protector(), http);
        var state = await service.SignInAsync(AccountService.DefaultServerUrl, user.Username, "fixture-password");
        var scope = new AccountChangeScope(user.Id, state.Region, state.ServerUrl, state.SessionGeneration);
        Assert.Equal("review", await service.RequestDeletionAsync(scope, 14, "申请删除账号", "fixture-password"));
        var signedOut = await service.GetStatusAsync();
        Assert.True(service.HasDeletionReceipt(signedOut));
        Assert.Equal("attention", Assert.Single(await service.CheckDeletionStatusAsync(signedOut.Region,
            signedOut.ServerUrl, signedOut.SessionGeneration)));
        var later = await service.SignInAsync(AccountService.DefaultServerUrl, user.Username, "fixture-password");
        Assert.Equal("rejected", Assert.Single(await service.CheckDeletionStatusAsync(later.Region,
            later.ServerUrl, later.SessionGeneration)));
        Assert.Equal(later.SessionGeneration, (await service.GetStatusAsync()).SessionGeneration);
        Assert.True((await service.GetStatusAsync()).IsLoggedIn);
        Assert.False(service.HasDeletionReceipt(later));
        Assert.Equal(1, submissions);
        Assert.Equal(2, checks);
    }

    private static HttpResponseMessage Policy(bool enabled, int days) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new AccountDeletionCapability(enabled, days),
            AccountJsonContext.Default.AccountDeletionCapability)
    };

    private static HttpResponseMessage Result(string status) =>
        new(status is "deleted" or "rejected" ? HttpStatusCode.OK : HttpStatusCode.Accepted)
        {
            Content = JsonContent.Create(new AccountDeletionResult(status), AccountJsonContext.Default.AccountDeletionResult)
        };

    private static HttpResponseMessage Session(AccountUser user, AccountRegion region = AccountRegion.International, bool rotated = false) =>
        new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new AccountSessionResponse
            {
                Region = region, User = user, Token = new string(rotated ? 'R' : 'S', 43), ExpiresAt = DateTimeOffset.UtcNow.AddDays(7)
            }, AccountJsonContext.Default.AccountSessionResponse)
        };

    private sealed class MaintenanceClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task MaintenancePausesWritesAndOnlyAnExplicitReadyProbeResumesWithoutReplayingAnything()
    {
        var clock = new MaintenanceClock();
        var user = new AccountUser(Guid.NewGuid(), "fixture_reader");
        var probes = 0;
        var handler = new Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/login")) return Session(user);
            if (request.RequestUri.AbsolutePath == "/api/accounts/availability")
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Null(request.Headers.Authorization);
                Assert.Null(request.Content);
                var online = new HttpResponseMessage(HttpStatusCode.NoContent);
                if (++probes == 2) online.Headers.Add("X-Libzora-Available", "1");
                return online;
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            response.Headers.Add("X-Libzora-Error", "maintenance");
            response.Headers.Add("Retry-After", "90");
            return response;
        });
        using var http = new HttpClient(handler);
        var paths = new AppPaths(_root);
        using var service = new AccountService(paths, new Protector(), http, clock);
        var events = new List<bool>();
        service.MaintenanceChanged += events.Add;
        await service.SignInAsync(AccountService.DefaultServerUrl, user.Username, "fixture-password");
        var error = await Assert.ThrowsAsync<AccountApiException>(() => service.GetStatusAsync(validateSession: true));
        Assert.Equal("maintenance", error.Code);
        Assert.Equal(90, error.RetryAfterSeconds);
        await Assert.ThrowsAsync<AccountApiException>(() => service.SignInAsync(AccountService.DefaultServerUrl, user.Username, "fixture-password"));
        Assert.Equal(2, handler.Requests);
        Assert.True((await service.GetStatusAsync()).IsLoggedIn);
        using var restarted = new AccountService(paths, new Protector(), http, clock);
        Assert.True((await restarted.GetStatusAsync()).IsLoggedIn);
        clock.Now = clock.Now.AddSeconds(91);
        using var stop = new CancellationTokenSource();
        var watching = service.WatchAvailabilityAsync(stop.Token);
        await service.WatchAvailabilityAsync(stop.Token);
        Assert.True(service.InMaintenance);
        await stop.CancelAsync();
        await watching;
        Assert.Equal(1, probes);
        clock.Now = clock.Now.AddSeconds(6);
        await service.WatchAvailabilityAsync(default).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(service.InMaintenance);
        Assert.Equal(new[] { true, false }, events);
        Assert.Equal(4, handler.Requests);
        Assert.True((await service.GetStatusAsync()).IsLoggedIn);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public bool Offline { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            if (Offline) throw new HttpRequestException("Offline fixture");
            return Task.FromResult(respond(request));
        }
    }

    private sealed class Protector : ISecretProtector
    {
        public Action? OnProtect { get; set; }
        public byte[] Protect(byte[] data) { OnProtect?.Invoke(); return data; }
        public byte[] Unprotect(byte[] data) => data;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
