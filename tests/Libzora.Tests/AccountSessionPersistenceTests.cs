using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class AccountSessionPersistenceTests : IDisposable
{
    private readonly AppPaths _paths = new(TestHelpers.CreateTempDirectory());
    private readonly Protector _protector = new();
    private readonly AccountUser _user = new(Guid.NewGuid(), "fixture_reader", Email: "reader@example.invalid");
    private string FilePath => Path.Combine(_paths.Data, "account-session.json");
    private string MarkerPath => FilePath + ".international.cleared";

    [Theory]
    [InlineData(AccountRegion.International)]
    [InlineData(AccountRegion.China)]
    public async Task StaleRegionSelectionNeverRestoresAnExternallySignedOutToken(AccountRegion selection)
    {
        using var http = new HttpClient(new Handler(request => Session(request)));
        using var first = Create(http);
        await first.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        using var stale = Create(http);
        Assert.True((await stale.GetStatusAsync()).IsLoggedIn);
        await first.SignOutAsync(revokeRemote: false);

        var selected = await stale.SelectRegionAsync(selection);
        Assert.False(selected.IsLoggedIn);
        Assert.False((await stale.SelectRegionAsync(AccountRegion.International)).IsLoggedIn);
        Assert.Equal("", Entry(AccountRegion.International)["protectedSession"]!.GetValue<string>());
        using var restarted = Create(http);
        Assert.False((await restarted.GetStatusAsync()).IsLoggedIn);
    }

    [Fact]
    public async Task StaleProfileUpdatePublishesTheMergedSignedOutSessionNotItsOldInput()
    {
        using var http = new HttpClient(new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/profile")
            ? new(HttpStatusCode.OK) { Content = JsonContent.Create(_user with { Username = "updated_reader" }, AccountJsonContext.Default.AccountUser) }
            : Session(request)));
        using var first = Create(http);
        await first.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        using var stale = Create(http);
        var old = await stale.GetStatusAsync();
        await first.SignOutAsync(revokeRemote: false);
        AccountStatus? published = null;
        stale.StatusChanged += (_, status) => published = status;

        var result = await stale.UpdateProfileAsync("updated_reader", "fixture-password");

        Assert.False(result.IsLoggedIn);
        Assert.False(published!.IsLoggedIn);
        Assert.True(result.SessionGeneration > old.SessionGeneration);
        Assert.False((await stale.GetStatusAsync()).IsLoggedIn);
        using var restarted = Create(http);
        Assert.False((await restarted.GetStatusAsync()).IsLoggedIn);
    }

    [Fact]
    public async Task RevocationRevisionRejectsAnOldProfileEvenWhenFreshLoginReusesTheToken()
    {
        var username = _user.Username;
        using var http = new HttpClient(new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/profile")
            ? new(HttpStatusCode.OK) { Content = JsonContent.Create(_user with { Username = "stale_reader" }, AccountJsonContext.Default.AccountUser) }
            : Session(request, _user with { Username = username })));
        using var first = Create(http);
        await first.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        using var stale = Create(http);
        Assert.True((await stale.GetStatusAsync()).IsLoggedIn);
        var oldRevision = Entry(AccountRegion.International)["revision"]!.GetValue<string>();
        await first.SignOutAsync(revokeRemote: false);
        username = "fresh_reader";
        var fresh = await first.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        var newCiphertext = Entry(AccountRegion.International)["protectedSession"]!.GetValue<string>();
        Assert.NotEqual(oldRevision, Entry(AccountRegion.International)["revision"]!.GetValue<string>());

        var result = await stale.UpdateProfileAsync("stale_reader", "fixture-password");

        Assert.Equal(fresh.User, result.User);
        Assert.Equal("fresh_reader", result.User!.Username);
        Assert.Equal(newCiphertext, Entry(AccountRegion.International)["protectedSession"]!.GetValue<string>());
        using var restarted = Create(http);
        Assert.Equal("fresh_reader", (await restarted.GetStatusAsync()).User!.Username);
    }

    [Fact]
    public async Task LaterProfileMutationRefreshesItsVersionBeforeSubmitting()
    {
        var updated = "first_reader";
        using var http = new HttpClient(new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/profile")
            ? new(HttpStatusCode.OK) { Content = JsonContent.Create(_user with { Username = updated }, AccountJsonContext.Default.AccountUser) }
            : Session(request)));
        using var first = Create(http);
        await first.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        using var stale = Create(http);
        await stale.GetStatusAsync();
        await first.UpdateProfileAsync(updated, "fixture-password");
        updated = "late_reader";
        Assert.Equal("late_reader", (await stale.UpdateProfileAsync(updated, "fixture-password")).User!.Username);
        using var restarted = Create(http);
        Assert.Equal("late_reader", (await restarted.GetStatusAsync()).User!.Username);
    }

    [Fact]
    public async Task LateSessionRefreshAfterAnotherInstanceSignsOutCannotRestoreLogin()
    {
        using var loginHttp = new HttpClient(new Handler(request => Session(request)));
        using var first = Create(loginHttp);
        await first.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        using var refreshHttp = new HttpClient(new AsyncHandler(async _ =>
        {
            await first.SignOutAsync(revokeRemote: false);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new AccountSessionInfo(_user, DateTimeOffset.UtcNow.AddDays(7), AccountRegion.International),
                    AccountJsonContext.Default.AccountSessionInfo)
            };
        }));
        using var stale = Create(refreshHttp);
        await stale.GetStatusAsync();
        AccountStatus? published = null;
        stale.StatusChanged += (_, status) => published = status;

        Assert.False((await stale.GetStatusAsync(validateSession: true)).IsLoggedIn);
        Assert.False(published!.IsLoggedIn);
        using var restarted = Create(loginHttp);
        Assert.False((await restarted.GetStatusAsync()).IsLoggedIn);
    }

    [Fact]
    public async Task ClearingOneRegionPreservesTheLatestOtherRegionCiphertextByteForByte()
    {
        using var http = new HttpClient(new Handler(request => Session(request)));
        using var first = Create(http);
        await first.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        await first.SelectRegionAsync(AccountRegion.China);
        await first.SignInAsync(AccountRegions.DefaultServerUrl(AccountRegion.China), _user.Username, "fixture-password");
        using var stale = Create(http);
        await stale.GetStatusAsync();
        await first.SelectRegionAsync(AccountRegion.International);
        await first.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        var latest = Entry(AccountRegion.International).ToJsonString();

        await stale.SignOutAsync(revokeRemote: false);

        Assert.Equal(latest, Entry(AccountRegion.International).ToJsonString());
        Assert.Equal("", Entry(AccountRegion.China)["protectedSession"]!.GetValue<string>());
        Assert.True((await stale.SelectRegionAsync(AccountRegion.International)).IsLoggedIn);
    }

    [Fact]
    public async Task SelectingARegionWithoutASessionDoesNotFallBackToAnotherRegionsSession()
    {
        using var http = new HttpClient(new Handler(request => Session(request)));
        using var accounts = Create(http);
        await accounts.SelectRegionAsync(AccountRegion.China);
        await accounts.SignInAsync(AccountRegions.DefaultServerUrl(AccountRegion.China), _user.Username, "fixture-password");
        Assert.False((await accounts.SelectRegionAsync(AccountRegion.International)).IsLoggedIn);
        using var restarted = Create(http);
        var status = await restarted.GetStatusAsync();
        Assert.Equal(AccountRegion.International, status.Region);
        Assert.False(status.IsLoggedIn);
        Assert.True((await restarted.SelectRegionAsync(AccountRegion.China)).IsLoggedIn);
    }

    [Fact]
    public async Task CachedStoreSnapshotCannotAuthenticateAfterItsRevocationMarkerIsRemovedByFreshLogin()
    {
        var store = new AccountSessionStore(_paths, _protector);
        var fresh = SessionValue();
        await store.SaveAsync(AccountRegion.International, new Dictionary<AccountRegion, RegionalAccountConnection>
        {
            [AccountRegion.International] = new(AccountService.DefaultServerUrl, fresh)
        }, CancellationToken.None);
        var (_, stale) = await store.LoadAsync(CancellationToken.None);
        store.MarkCleared(AccountRegion.International);
        await store.SaveAsync(AccountRegion.International, new Dictionary<AccountRegion, RegionalAccountConnection>
        {
            [AccountRegion.International] = new(AccountService.DefaultServerUrl, null)
        }, CancellationToken.None, newAuthentication: false);
        await store.SaveAsync(AccountRegion.International, new Dictionary<AccountRegion, RegionalAccountConnection>
        {
            [AccountRegion.International] = new(AccountService.DefaultServerUrl, SessionValue(_user with { Username = "fresh_reader" }))
        }, CancellationToken.None, newAuthentication: true);
        Assert.False(File.Exists(MarkerPath));
        var saved = await store.SaveAsync(AccountRegion.International, stale, CancellationToken.None);
        Assert.Equal("fresh_reader", saved[AccountRegion.International].Session!.User.Username);
    }

    [Fact]
    public async Task BlockedMarkerWriteStillClearsMemoryNotifiesAndPersistsATombstone()
    {
        var actions = new List<string>();
        using var http = new HttpClient(new Handler(request =>
        {
            actions.Add(request.RequestUri!.AbsolutePath);
            return Session(request);
        }));
        using var accounts = Create(http);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        Directory.CreateDirectory(MarkerPath);
        AccountStatus? published = null;
        accounts.StatusChanged += (_, status) => published = status;

        Assert.True(await accounts.SignOutAsync());
        Assert.False(published!.IsLoggedIn);
        Assert.False(accounts.HasPendingLocalClear);
        Assert.Contains("/api/accounts/logout", actions);
        Assert.Equal("", Entry(AccountRegion.International)["protectedSession"]!.GetValue<string>());
        // Even if the obstruction disappears, the session file itself is durably cleared.
        Directory.Delete(MarkerPath);
        using var restarted = Create(http);
        Assert.False((await restarted.GetStatusAsync()).IsLoggedIn);
    }

    [Fact]
    public async Task BlockedMarkerAndSessionWritesReportFailureButStillNotifyAndRevokeRemote()
    {
        var actions = new List<string>();
        using var http = new HttpClient(new Handler(request =>
        {
            actions.Add(request.RequestUri!.AbsolutePath);
            return Session(request);
        }));
        using var accounts = Create(http);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        var previous = await File.ReadAllBytesAsync(FilePath);
        File.Move(FilePath, FilePath + ".previous");
        Directory.CreateDirectory(FilePath);
        Directory.CreateDirectory(MarkerPath);
        AccountStatus? published = null;
        var invalidated = 0;
        accounts.StatusChanged += (_, status) => published = status;
        accounts.DeviceInvalidated += (_, _) => invalidated++;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => accounts.SignOutAsync());
        Assert.IsType<AggregateException>(failure.InnerException);
        Assert.True(accounts.HasPendingLocalClear);
        Assert.False(published!.IsLoggedIn);
        Assert.Equal(1, invalidated);
        Assert.Contains("/api/accounts/logout", actions);
        Assert.False((await accounts.GetStatusAsync()).IsLoggedIn);
        Directory.Delete(FilePath);
        File.Move(FilePath + ".previous", FilePath);
        Assert.Equal(previous, await File.ReadAllBytesAsync(FilePath));
        using var restarted = Create(http);
        Assert.False((await restarted.GetStatusAsync()).IsLoggedIn);
        Assert.False((await accounts.GetStatusAsync()).IsLoggedIn);
        Assert.False(accounts.HasPendingLocalClear);
        Assert.Equal("", Entry(AccountRegion.International)["protectedSession"]!.GetValue<string>());
    }

    [Fact]
    public async Task MarkerWriteFailureIsNotSilentlySwallowed()
    {
        _paths.EnsureDirectories();
        Directory.CreateDirectory(MarkerPath);
        var store = new AccountSessionStore(_paths, _protector);
        var error = Record.Exception(() => store.MarkCleared(AccountRegion.International));
        Assert.True(error is IOException or UnauthorizedAccessException);
    }

    [Fact]
    public async Task LockedRegionSelectionFailsClosedWithoutRewritingTheSource()
    {
        using var http = new HttpClient(new Handler(request => Session(request)));
        using var first = Create(http);
        await first.SelectRegionAsync(AccountRegion.China);
        await first.SignInAsync(AccountRegions.DefaultServerUrl(AccountRegion.China), _user.Username, "fixture-password");
        var before = await File.ReadAllBytesAsync(FilePath);
        using (var locked = new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var store = new AccountSessionStore(_paths, _protector);
            var (region, connections) = await store.LoadAsync(CancellationToken.None);
            Assert.Equal(AccountRegion.International, region);
            Assert.Empty(connections);
            using var accounts = Create(http);
            Assert.False((await accounts.GetStatusAsync()).IsLoggedIn);
        }
        Assert.Equal(before, await File.ReadAllBytesAsync(FilePath));
    }

    [Fact]
    public async Task UnreadableSessionSourceCannotBeReplacedByASaveOfACachedSnapshot()
    {
        _paths.EnsureDirectories();
        const string corrupt = "{ not a complete account document";
        await File.WriteAllTextAsync(FilePath, corrupt);
        var store = new AccountSessionStore(_paths, _protector);
        await Assert.ThrowsAsync<JsonException>(() => store.SaveAsync(AccountRegion.International,
            new Dictionary<AccountRegion, RegionalAccountConnection>
            {
                [AccountRegion.International] = new(AccountService.DefaultServerUrl, SessionValue())
            }, CancellationToken.None));
        Assert.Equal(corrupt, await File.ReadAllTextAsync(FilePath));
    }

    private static HttpClient AdmissionClient(Func<HttpRequestMessage, Task<HttpResponseMessage>> reply) =>
        new(new AsyncHandler(async request =>
        {
            var response = request.RequestUri!.AbsolutePath == "/api/accounts/full-beta"
                ? new HttpResponseMessage(HttpStatusCode.NoContent) : await reply(request);
            if (AccountServerEndpoints.IsFullBetaBuild) response.Headers.Add("X-Libzora-Full-Beta", "1");
            return response;
        }));

    private static HttpResponseMessage Denied(string code, HttpStatusCode status = HttpStatusCode.Forbidden)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Add("X-Libzora-Error", code);
        return response;
    }

    [Theory]
    [InlineData("beta_invitation_required", "此账号未获公测邀请。")]
    [InlineData("beta_account_access_expired", "测试资格已到期，仍可使用本地阅读功能。")]
    public async Task BetaAdmissionDenialClearsOnlyTheValidatedSavedSession(string code, string message)
    {
        using var http = AdmissionClient(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/accounts/login") return Task.FromResult(Session(request));
            Assert.Equal("/api/accounts/session", request.RequestUri.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            return Task.FromResult(Denied(code));
        });
        using (var first = Create(http))
            await first.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        using var accounts = Create(http);
        var saved = await accounts.GetStatusAsync();
        Assert.True(saved.IsLoggedIn);
        var changes = new List<AccountStatus>();
        var notices = new List<string>();
        accounts.StatusChanged += (_, status) => changes.Add(status);
        accounts.DeviceInvalidated += (_, args) => notices.Add(args.Message);

        var result = await accounts.GetStatusAsync(validateSession: true);

        Assert.False(result.IsLoggedIn);
        Assert.True(result.SessionGeneration > saved.SessionGeneration);
        Assert.Equal(result, Assert.Single(changes));
        Assert.Equal(message, Assert.Single(notices));
        using var restarted = Create(http);
        Assert.False((await restarted.GetStatusAsync()).IsLoggedIn);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedBetaDenialCannotClearAnotherAccountOrReusedTokenLogin(bool sameAccount)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var user = _user;
        using var http = AdmissionClient(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/accounts/login") return Task.FromResult(Session(request, user));
            started.TrySetResult();
            return reply.Task;
        });
        using var accounts = Create(http);
        var old = await accounts.SignInAsync(AccountService.DefaultServerUrl, user.Username, "fixture-password");
        var notices = 0;
        accounts.DeviceInvalidated += (_, _) => notices++;
        var refresh = accounts.GetStatusAsync(validateSession: true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (!sameAccount) user = user with { Id = Guid.NewGuid(), Username = "another_reader" };
        var current = await accounts.SignInAsync(AccountService.DefaultServerUrl, user.Username, "fixture-password");
        Assert.True(current.SessionGeneration > old.SessionGeneration);
        reply.SetResult(Denied("beta_account_access_expired"));

        Assert.Equal(current, await refresh);
        Assert.Equal(0, notices);
        using var restarted = Create(http);
        Assert.Equal(user, (await restarted.GetStatusAsync()).User);
    }

    [Theory]
    [InlineData("beta_invitation_required", "此账号未获公测邀请。")]
    [InlineData("beta_account_access_expired", "测试资格已到期，仍可使用本地阅读功能。")]
    [InlineData("beta_capacity_reached", "本轮测试名额已满，仍可使用本地阅读功能。")]
    [InlineData("registration_not_allowed", "当前仅开放受邀邮箱注册，请联系管理员。")]
    public async Task RejectedLoginOrProfileChangePreservesCurrentSession(string code, string message)
    {
        var reject = false;
        using var http = AdmissionClient(request => Task.FromResult(reject ? Denied(code) : Session(request)));
        using var accounts = Create(http);
        var saved = await accounts.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        reject = true;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            accounts.SignInAsync(AccountService.DefaultServerUrl, "another_reader", "fixture-password"));
        Assert.Equal(message, error.Message);
        Assert.Equal(saved, await accounts.GetStatusAsync());
        var denied = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            accounts.UpdateProfileAsync("another_reader", "fixture-password"));
        Assert.Equal(message, denied.Message);
        Assert.Equal(saved, await accounts.GetStatusAsync());
        using var restarted = Create(http);
        Assert.Equal(_user, (await restarted.GetStatusAsync()).User);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "beta_expired")]
    [InlineData(HttpStatusCode.Forbidden, "beta_read_only")]
    [InlineData(HttpStatusCode.Forbidden, "beta_capacity_reached")]
    [InlineData(HttpStatusCode.Forbidden, "registration_not_allowed")]
    [InlineData(HttpStatusCode.Forbidden, "membership_required")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limited")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "beta_invitation_required")]
    [InlineData(HttpStatusCode.BadGateway, "beta_account_access_expired")]
    [InlineData(HttpStatusCode.RequestTimeout, null)]
    public async Task NonAdmissionFailuresKeepTheValidatedSession(HttpStatusCode status, string? code)
    {
        using var http = AdmissionClient(request => Task.FromResult(request.Headers.Authorization is null
            ? Session(request) : code is null ? throw new HttpRequestException() : Denied(code, status)));
        using var accounts = Create(http);
        var saved = await accounts.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        var failure = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => accounts.GetStatusAsync(validateSession: true));
        if (status == HttpStatusCode.TooManyRequests) Assert.Equal(code, Assert.IsType<AccountApiException>(failure).Code);
        Assert.Equal(saved, await accounts.GetStatusAsync());
        using var restarted = Create(http);
        Assert.Equal(_user, (await restarted.GetStatusAsync()).User);
    }

    [Fact]
    public async Task BetaAdmissionDenialInvalidatesOnDeviceCheckButNotMembershipSummary()
    {
        using var http = AdmissionClient(request => Task.FromResult(request.Headers.Authorization is null
            ? Session(request) : Denied("beta_invitation_required")));
        using var accounts = Create(http);
        var saved = await accounts.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        var scope = new AccountChangeScope(_user.Id, saved.Region, saved.ServerUrl, saved.SessionGeneration);
        var membership = new DeviceMembershipService(accounts);
        await Assert.ThrowsAsync<InvalidOperationException>(() => membership.ReadSummaryAsync(scope));
        Assert.Equal(saved, await accounts.GetStatusAsync());
        var error = await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => membership.RefreshAsync(expectedScope: scope));
        Assert.Equal("此账号未获公测邀请。", error.Message);
        Assert.False((await accounts.GetStatusAsync()).IsLoggedIn);
        using var restarted = Create(http);
        Assert.False((await restarted.GetStatusAsync()).IsLoggedIn);
    }

    [Fact]
    public async Task CompiledFullBetaAccessDistinguishesExportExpiryFromAdmissionDenial()
    {
        if (!AccountServerEndpoints.IsFullBetaBuild) return;
        var code = "beta_expired";
        using var http = AdmissionClient(request => Task.FromResult(request.Headers.Authorization is null
            ? Session(request) : Denied(code)));
        using var accounts = new AccountService(_paths, _protector, http, dataRegion: AccountRegion.International,
            officialCloudProduct: true, officialCloudProductSandbox: true);
        var saved = await accounts.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        var scope = new AccountChangeScope(_user.Id, saved.Region, saved.ServerUrl, saved.SessionGeneration);
        Assert.Equal("expired", (await accounts.GetBetaAccessAsync(scope, default)).BetaState);
        Assert.Equal(saved, await accounts.GetStatusAsync());
        code = "beta_account_access_expired";
        var error = await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => accounts.GetBetaAccessAsync(scope, default));
        Assert.Equal("测试资格已到期，仍可使用本地阅读功能。", error.Message);
        Assert.False((await accounts.GetStatusAsync()).IsLoggedIn);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("beta_invitation_required")]
    [InlineData("beta_account_access_expired")]
    public async Task StaleInvalidationDoesNotClearANewerLogin(string? code)
    {
        using var firstHttp = AdmissionClient(request => Task.FromResult(Session(request)));
        using var first = Create(firstHttp);
        await first.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        using var staleHttp = AdmissionClient(_ => Task.FromResult(code is null
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : Denied(code)));
        using var stale = Create(staleHttp);
        Assert.True((await stale.GetStatusAsync()).IsLoggedIn);
        await first.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        var path = AccountServerEndpoints.IsFullBetaBuild ? Path.Combine(_paths.Data, AccountRegionPaths.FullBetaSessionFile) : FilePath;
        var latest = await File.ReadAllBytesAsync(path);
        Assert.False((await stale.GetStatusAsync(validateSession: true)).IsLoggedIn);
        Assert.Equal(latest, await File.ReadAllBytesAsync(path));
        using var restarted = Create(firstHttp);
        Assert.True((await restarted.GetStatusAsync()).IsLoggedIn);
    }

    [Fact]
    public async Task SuccessfulPasswordRotationSurvivesAnInterveningSameTokenRefresh()
    {
        using var http = new HttpClient(new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/password")
            ? new(HttpStatusCode.OK) { Content = JsonContent.Create(new AccountSessionResponse { User = _user, Region = AccountRegion.International, Token = new string('T', 43), ExpiresAt = DateTimeOffset.UtcNow.AddDays(7) }, AccountJsonContext.Default.AccountSessionResponse) }
            : request.RequestUri.AbsolutePath.EndsWith("/session")
                ? new(HttpStatusCode.OK) { Content = JsonContent.Create(new AccountSessionInfo(_user, DateTimeOffset.UtcNow.AddDays(7), AccountRegion.International), AccountJsonContext.Default.AccountSessionInfo) }
                : Session(request)));
        using var first = Create(http);
        await first.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        using var second = Create(http);
        await second.GetStatusAsync();
        await first.GetStatusAsync(validateSession: true);
        Assert.True((await second.ChangePasswordAsync("fixture-password", "different-password")).IsLoggedIn);
        var store = new AccountSessionStore(_paths, _protector);
        var (_, saved) = await store.LoadAsync(default);
        Assert.Equal(new string('T', 43), saved[AccountRegion.International].Session!.Token);
    }

    [Fact]
    public async Task LogoutDoesNotNeedToDecryptTheOtherRegionWhenKeychainIsUnavailable()
    {
        using var http = new HttpClient(new Handler(request => Session(request)));
        using var first = Create(http);
        await first.SelectRegionAsync(AccountRegion.China);
        await first.SignInAsync(AccountRegions.DefaultServerUrl(AccountRegion.China), _user.Username, "fixture-password");
        await first.SelectRegionAsync(AccountRegion.International);
        await first.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        var other = Entry(AccountRegion.China).ToJsonString();
        _protector.Unavailable = true;
        await first.SignOutAsync(revokeRemote: false);
        Assert.Equal("", Entry(AccountRegion.International)["protectedSession"]!.GetValue<string>());
        Assert.Equal(other, Entry(AccountRegion.China).ToJsonString());
        _protector.Unavailable = false;
        using var restarted = Create(http);
        Assert.False((await restarted.GetStatusAsync()).IsLoggedIn);
    }

    [Fact]
    public async Task ProcessLocalRevocationDoesNotMaskANewerExternallyPublishedRevision()
    {
        using var http = new HttpClient(new Handler(request => Session(request)));
        using var first = Create(http);
        await first.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        var old = Entry(AccountRegion.International)["revision"]!.GetValue<string>();
        await first.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        var store = new AccountSessionStore(_paths, _protector);
        store.MarkCleared(AccountRegion.International, old);
        File.Delete(MarkerPath); // A different process removed only its durable marker after fresh authentication.
        var (_, loaded) = await store.LoadAsync(default);
        Assert.NotNull(loaded[AccountRegion.International].Session);
    }

    [Fact]
    public async Task AccountWriteWaitsForTheOsLeaseAndCancellationLeavesTheSourceUntouched()
    {
        using var http = new HttpClient(new Handler(request => Session(request)));
        using var accounts = Create(http);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        var before = await File.ReadAllBytesAsync(FilePath);
        using var held = new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => accounts.SelectRegionAsync(AccountRegion.China, cancel.Token));
        Assert.Equal(before, await File.ReadAllBytesAsync(FilePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstDeviceIdentityCreationUsesTheValidatedWinnerOfAPublicationRace(bool invalid)
    {
        var winner = Guid.NewGuid();
        var path = Path.Combine(_paths.Data, "device-identity.bin");
        var encoded = _protector.Protect(winner.ToByteArray());
        if (invalid) encoded = new byte[17];
        var racing = new RacingProtector(_protector, () => File.WriteAllBytes(path, encoded));
        using var accounts = new AccountService(_paths, racing);
        if (invalid) await Assert.ThrowsAnyAsync<Exception>(() => accounts.GetDeviceAsync());
        else Assert.Equal(winner, (await accounts.GetDeviceAsync()).DeviceId);
        Assert.Equal(encoded, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task DelayedStatusReplyCannotOverwriteASameInstanceProfileMutation()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new AsyncHandler(async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/session"))
            {
                started.TrySetResult();
                await release.Task;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new AccountSessionInfo(_user, DateTimeOffset.UtcNow.AddDays(7), AccountRegion.International), AccountJsonContext.Default.AccountSessionInfo) };
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/profile"))
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(_user with { Username = "new_reader" }, AccountJsonContext.Default.AccountUser) };
            return Session(request);
        }));
        using var accounts = Create(http);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        var refresh = accounts.GetStatusAsync(validateSession: true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("new_reader", (await accounts.UpdateProfileAsync("new_reader", "fixture-password")).User!.Username);
        release.TrySetResult();
        Assert.Equal("new_reader", (await refresh).User!.Username);
        using var restarted = Create(http);
        Assert.Equal("new_reader", (await restarted.GetStatusAsync()).User!.Username);
    }

    [Fact]
    public async Task LogoutFencesSameProcessReadersEvenWhenTheOsLockCannotBeOpened()
    {
        using var http = new HttpClient(new Handler(request => Session(request)));
        using var accounts = Create(http);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        File.Delete(FilePath + ".lock");
        Directory.CreateDirectory(FilePath + ".lock");
        await Assert.ThrowsAsync<InvalidOperationException>(() => accounts.SignOutAsync(revokeRemote: false));
        using var restarted = Create(http);
        Assert.False((await restarted.GetStatusAsync()).IsLoggedIn);
        Assert.True(accounts.HasPendingLocalClear);
    }

    [Fact]
    public async Task FreshLoginSupersedesAnObstructedMarkerWithoutDeletingTheDirectory()
    {
        using var http = new HttpClient(new Handler(request => Session(request)));
        using var accounts = Create(http);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        Directory.CreateDirectory(MarkerPath);
        var preserved = Path.Combine(MarkerPath, "preserved.txt");
        await File.WriteAllTextAsync(preserved, "synthetic obstruction");
        await accounts.SignOutAsync(revokeRemote: false);
        Assert.True((await accounts.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password")).IsLoggedIn);
        using var restarted = Create(http);
        Assert.True((await restarted.GetStatusAsync()).IsLoggedIn);
        Assert.Equal("synthetic obstruction", await File.ReadAllTextAsync(preserved));
        await accounts.SignOutAsync(revokeRemote: false);
        using var cleared = Create(http);
        Assert.False((await cleared.GetStatusAsync()).IsLoggedIn);
    }

    private sealed class RacingProtector(ISecretProtector inner, Action publish) : ISecretProtector
    {
        public byte[] Protect(byte[] value) { var result = inner.Protect(value); publish(); return result; }
        public byte[] Unprotect(byte[] value) => inner.Unprotect(value);
    }

    private AccountService Create(HttpClient http) => new(_paths, _protector, http, enforceRegionalAvailability: false);
    private JsonNode Entry(AccountRegion region) => JsonNode.Parse(File.ReadAllText(FilePath))!["connections"]!.AsArray()
        .Single(entry => entry?["region"]?.GetValue<int>() == (int)region)!;
    private AccountSessionResponse SessionValue(AccountUser? user = null, AccountRegion region = AccountRegion.International) => new()
    {
        User = user ?? _user, Region = region, Token = new string('S', 43), ExpiresAt = DateTimeOffset.UtcNow.AddDays(7)
    };
    private HttpResponseMessage Session(HttpRequestMessage request, AccountUser? user = null) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(SessionValue(user, request.Headers.GetValues("X-Libzora-Region").Single() == "china"
            ? AccountRegion.China : AccountRegion.International), AccountJsonContext.Default.AccountSessionResponse)
    };
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(reply(request));
    }
    private sealed class AsyncHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => reply(request);
    }
    private sealed class Protector : ISecretProtector
    {
        public bool Unavailable { get; set; }
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        public byte[] Protect(byte[] value)
        {
            var encrypted = new byte[value.Length + 28];
            RandomNumberGenerator.Fill(encrypted.AsSpan(0, 12));
            using var aes = new AesGcm(_key, 16);
            aes.Encrypt(encrypted.AsSpan(0, 12), value, encrypted.AsSpan(28), encrypted.AsSpan(12, 16));
            return encrypted;
        }
        public byte[] Unprotect(byte[] value)
        {
            if (Unavailable) throw new SecretStoreUnavailableException("Synthetic unavailable key store.");
            var clear = new byte[value.Length - 28];
            using var aes = new AesGcm(_key, 16);
            aes.Decrypt(value.AsSpan(0, 12), value.AsSpan(28), value.AsSpan(12, 16), clear);
            return clear;
        }
    }
    public void Dispose() => TestHelpers.TryDelete(_paths.Root);
}
