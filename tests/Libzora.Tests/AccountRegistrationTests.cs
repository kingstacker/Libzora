using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;

namespace Libzora.Tests;

public sealed class AccountRegistrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "libzora-registration-" + Guid.NewGuid().ToString("N"));
    private readonly AccountHttpHandler _handler = new();
    private readonly HttpClient _http;
    private readonly AccountService _service;
    private readonly AppPaths _paths;
    public AccountRegistrationTests()
    {
        _http = new(_handler); _paths = new(_root);
        _service = new(_paths, new Protector(), _http);
    }
    private Task<AccountRegistrationPending> Begin() => _service.BeginRegistrationAsync("https://accounts.example.test",
        AccountHttpHandler.TestUsername, AccountHttpHandler.TestPassword, "reader@example.invalid", AccountHttpHandler.TestPassword);

    [Fact]
    public async Task ReopenAndConfirmWithTheOriginalCode()
    {
        var pending = await Begin();
        _service.Dispose();
        using var restarted = new AccountService(_paths, new Protector(), _http);
        var count = _handler.RequestCount;
        var resumed = await restarted.TryResumeRegistrationAsync(Server + "/", " Reader@example.invalid ");
        Assert.NotNull(resumed);
        Assert.Equal(pending.RegistrationId, resumed.RegistrationId);
        Assert.Equal(pending.ExpiresAt, resumed.ExpiresAt);
        Assert.InRange(resumed.RetryAfterSeconds!.Value, 1, 60);
        Assert.False((await restarted.GetStatusAsync()).IsLoggedIn);
        Assert.Equal(count, _handler.RequestCount);
        var status = await restarted.ConfirmRegistrationAsync(resumed.RegistrationId, AccountHttpHandler.RegistrationCode);
        Assert.True(status.IsLoggedIn);
        Assert.Equal(count + 1, _handler.RequestCount);
        Assert.Empty(Directory.EnumerateFiles(RegistrationFolder));
    }

    private const string Server = "https://accounts.example.test";
    private const string Email = "reader@example.invalid";
    private string RegistrationFolder => Path.Combine(_root, "account-registration");

    [Fact]
    public async Task ResumeIsBoundToOriginalAddressEndpointRegionGenerationAndDevice()
    {
        var pending = await Begin();
        var count = _handler.RequestCount;
        using var service = new AccountService(_paths, new Protector(), _http,
            defaultServerUrl: _ => Server, enforceRegionalAvailability: false);
        var first = await service.GetStatusAsync();
        Assert.Null(await service.TryResumeRegistrationAsync(Server, "another@example.invalid"));
        Assert.Null(await service.TryResumeRegistrationAsync(Server + "/another", Email));
        await service.SelectRegionAsync(AccountRegion.China);
        Assert.Null(await service.TryResumeRegistrationAsync(Server, Email));
        var current = await service.SelectRegionAsync(AccountRegion.International);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.TryResumeRegistrationAsync(Server, Email,
            expectedRegion: first.Region, expectedSessionGeneration: first.SessionGeneration));
        var resumed = await service.TryResumeRegistrationAsync(Server, Email, expectedRegion: current.Region,
            expectedSessionGeneration: current.SessionGeneration);
        Assert.NotNull(resumed);
        Assert.Equal(pending.RegistrationId, resumed.RegistrationId);
        File.Delete(Path.Combine(_paths.Data, "device-identity.bin"));
        using var replacement = new AccountService(_paths, new Protector(), _http);
        Assert.Null(await replacement.TryResumeRegistrationAsync(Server, Email));
        Assert.Equal(count, _handler.RequestCount);
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task ResumeRetainsElapsedCooldownAndPurgesExpiredRegistration()
    {
        var pending = await Begin();
        using var later = new AccountService(_paths, new Protector(), _http, new Clock(DateTimeOffset.UtcNow.AddMinutes(2)));
        var resumed = await later.TryResumeRegistrationAsync(Server, Email);
        Assert.NotNull(resumed);
        Assert.Equal(0, resumed.RetryAfterSeconds);
        var progress = new AccountRegistrationProgress();
        var now = DateTimeOffset.UtcNow.AddMinutes(2);
        progress.Update(resumed, now, resumed: true);
        Assert.True(progress.CanRequestCode(now));
        Assert.True(progress.IsResumed);
        progress.InvalidatePending();
        Assert.False(progress.IsResumed);
        using var expired = new AccountService(_paths, new Protector(), _http, new Clock(pending.ExpiresAt));
        Assert.Null(await expired.TryResumeRegistrationAsync(Server, Email));
        Assert.Empty(Directory.EnumerateFiles(RegistrationFolder));
    }

    [Fact]
    public async Task ResendReplacesSavedExpiryAndServerExpiryRemovesIt()
    {
        var pending = await Begin();
        var renewed = await _service.ResendRegistrationAsync(pending.RegistrationId);
        using var restarted = new AccountService(_paths, new Protector(), _http);
        var resumed = await restarted.TryResumeRegistrationAsync(Server, Email);
        Assert.NotNull(resumed);
        Assert.Equal(renewed.ExpiresAt, resumed.ExpiresAt);
        _handler.NextRegistrationError = "registration_expired";
        await Assert.ThrowsAsync<AccountApiException>(() => restarted.ResendRegistrationAsync(resumed.RegistrationId));
        Assert.Empty(Directory.EnumerateFiles(RegistrationFolder));
    }

    [Fact]
    public async Task AbsentOrCorruptContinuationDoesNotSendOrAuthenticate()
    {
        Assert.Null(await _service.TryResumeRegistrationAsync(Server, Email));
        Assert.Equal(0, _handler.RequestCount);
        await Begin();
        var file = Assert.Single(Directory.EnumerateFiles(RegistrationFolder));
        // The test protector is deliberately transparent: inspect the exact input to protection.
        var bytes = await File.ReadAllBytesAsync(file);
        Assert.Equal(64, bytes.Length);
        var clear = System.Text.Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain(Email, clear);
        Assert.DoesNotContain(AccountHttpHandler.TestPassword, clear);
        Assert.DoesNotContain(AccountHttpHandler.RegistrationCode, clear);
        await File.WriteAllBytesAsync(file, bytes[..10]);
        using var restarted = new AccountService(_paths, new Protector(), _http);
        Assert.Null(await restarted.TryResumeRegistrationAsync(Server, Email));
        Assert.False((await restarted.GetStatusAsync()).IsLoggedIn);
        Assert.Equal(1, _handler.RequestCount);
    }

    [Fact]
    public async Task BeginAndResendNeverSignInOrPersistASession_OnlyConfirmDoes()
    {
        var pending = await Begin();
        Assert.NotEqual(Guid.Empty, pending.RegistrationId);
        Assert.False((await _service.GetStatusAsync()).IsLoggedIn);
        using (var restored = new AccountService(_paths, new Protector(), _http))
            Assert.False((await restored.GetStatusAsync()).IsLoggedIn);
        var renewed = await _service.ResendRegistrationAsync(pending.RegistrationId);
        Assert.Equal(pending.RegistrationId, renewed.RegistrationId);
        Assert.False((await _service.GetStatusAsync()).IsLoggedIn);
        var account = await _service.ConfirmRegistrationAsync(pending.RegistrationId, AccountHttpHandler.RegistrationCode);
        Assert.True(account.IsLoggedIn);
        Assert.True(account.User!.EmailVerified);
        Assert.Equal("https://accounts.example.test", account.ServerUrl);
        using var reloaded = new AccountService(_paths, new Protector(), _http);
        Assert.True((await reloaded.GetStatusAsync()).IsLoggedIn);
        Assert.Equal(1, _handler.ConfirmRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnverifiedOrMalformedConfirmedSessionCannotBePersisted(bool malformedToken)
    {
        var pending = await Begin();
        _handler.TransformRegistrationSession = session => new AccountSessionResponse
        {
            User = session.User with { EmailVerified = malformedToken }, Region = session.Region,
            Token = malformedToken ? "not-a-session-token" : session.Token, ExpiresAt = session.ExpiresAt
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ConfirmRegistrationAsync(pending.RegistrationId, AccountHttpHandler.RegistrationCode));
        Assert.False((await _service.GetStatusAsync()).IsLoggedIn);
        using var restored = new AccountService(_paths, new Protector(), _http);
        Assert.False((await restored.GetStatusAsync()).IsLoggedIn);
    }

    [Fact]
    public async Task PendingUsesItsOriginalEndpointEvenWhenTheDefaultChanges()
    {
        var endpoint = "https://first.example.test";
        using var service = new AccountService(_paths, new Protector(), _http, defaultServerUrl: _ => endpoint);
        var pending = await service.BeginRegistrationAsync((await service.GetStatusAsync()).ServerUrl, AccountHttpHandler.TestUsername,
            AccountHttpHandler.TestPassword, "reader@example.invalid", AccountHttpHandler.TestPassword);
        endpoint = "https://second.example.test";
        Assert.Equal(endpoint, (await service.GetStatusAsync()).ServerUrl);
        await service.ConfirmRegistrationAsync(pending.RegistrationId, AccountHttpHandler.RegistrationCode);
        Assert.Equal("first.example.test", _handler.LastRegistrationHost);
    }

    [Fact]
    public async Task WrongCodeCannotSignIn_ThenCorrectCodeCan()
    {
        var pending = await Begin();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ConfirmRegistrationAsync(pending.RegistrationId, "00000000"));
        Assert.Contains("注册验证码不正确", error.Message);
        Assert.False((await _service.GetStatusAsync()).IsLoggedIn);
        Assert.True((await _service.ConfirmRegistrationAsync(pending.RegistrationId, AccountHttpHandler.RegistrationCode)).IsLoggedIn);
    }

    [Theory]
    [InlineData("invalid_registration_code", "注册验证码不正确", false)]
    [InlineData("registration_expired", "注册验证已过期", true)]
    [InlineData("OTP_EXPIRED", "注册验证已过期", true)]
    [InlineData("email_rate_limited", "等待冷却", false)]
    [InlineData("registration_pending_limit", "待验证的注册过多", false)]
    [InlineData("registration_disabled", "注册暂未上线", false)]
    [InlineData("registration_not_allowed", "当前仅开放受邀邮箱注册，请联系管理员。", true)]
    [InlineData("beta_invitation_required", "此账号未获公测邀请。", true)]
    [InlineData("beta_capacity_reached", "本轮测试名额已满，仍可使用本地阅读功能。", true)]
    [InlineData("registration_already_completed", "注册已完成", true)]
    public async Task RegistrationErrorsUseTheCode_NotTheStatus(string code, string message, bool endsRegistration)
    {
        var pending = await Begin(); _handler.NextRegistrationError = code;
        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => _service.ConfirmRegistrationAsync(pending.RegistrationId, AccountHttpHandler.RegistrationCode));
        Assert.Contains(message, error.Message);
        Assert.Equal(endsRegistration, AccountApiException.EndsRegistration(code));
        if (endsRegistration)
        {
            var rejection = Assert.IsType<AccountApiException>(error);
            Assert.Equal(code, rejection.Code);
            Assert.True(rejection.RegistrationEnded);
            Assert.Empty(Directory.EnumerateFiles(RegistrationFolder));
            var requests = _handler.RequestCount;
            await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ResendRegistrationAsync(pending.RegistrationId));
            Assert.Equal(requests, _handler.RequestCount);
        }
        else Assert.Single(Directory.EnumerateFiles(RegistrationFolder));
        Assert.False((await _service.GetStatusAsync()).IsLoggedIn);
    }

    [Fact]
    public async Task EditedRegistrationRotatesContinuationAndDeliveryPendingIsRetryable()
    {
        var first = await Begin();
        Assert.Null(_handler.LastReplacedRegistrationId);
        var next = await _service.BeginRegistrationAsync(Server, AccountHttpHandler.TestUsername,
            AccountHttpHandler.TestPassword, "changed@example.invalid", AccountHttpHandler.TestPassword);
        Assert.Equal(first.RegistrationId, _handler.LastReplacedRegistrationId);
        Assert.NotEqual(first.RegistrationId, next.RegistrationId);
        _handler.NextRegistrationError = "registration_delivery_pending";
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ConfirmRegistrationAsync(next.RegistrationId, AccountHttpHandler.RegistrationCode));
        Assert.Contains("请查收邮件", error.Message);
        Assert.Single(Directory.GetFiles(RegistrationFolder));
        Assert.True((await _service.ConfirmRegistrationAsync(next.RegistrationId, AccountHttpHandler.RegistrationCode)).IsLoggedIn);
    }

    [Fact]
    public async Task ClosingFormAfterConfirmationSubmissionStillPersistsSession()
    {
        var pending = await Begin();
        using var page = new CancellationTokenSource();
        _handler.TransformRegistrationSession = session => { page.Cancel(); return session; };
        await _service.ConfirmRegistrationAsync(pending.RegistrationId, AccountHttpHandler.RegistrationCode, page.Token);
        using var restarted = new AccountService(_paths, new Protector(), _http);
        Assert.True((await restarted.GetStatusAsync()).IsLoggedIn);
    }

    [Fact]
    public async Task RegionSwitchDropsPending_AndDoesNotSendItsIdToAnotherRegion()
    {
        var pending = await Begin();
        await _service.SelectRegionAsync(AccountRegion.China);
        var count = _handler.RequestCount;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ConfirmRegistrationAsync(pending.RegistrationId, AccountHttpHandler.RegistrationCode));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ResendRegistrationAsync(pending.RegistrationId));
        Assert.Equal(count, _handler.RequestCount);
    }

    [Fact]
    public async Task LegacyImmediateRegistrationReplyAndApiFailClosed()
    {
        _handler.ReturnLegacyRegistrationSession = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Begin());
        Assert.False((await _service.GetStatusAsync()).IsLoggedIn);
        var count = _handler.RequestCount;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SignInAsync("https://accounts.example.test", AccountHttpHandler.TestUsername, AccountHttpHandler.TestPassword,
            register: true, email: "reader@example.invalid", confirmPassword: AccountHttpHandler.TestPassword));
        Assert.Equal(count, _handler.RequestCount);
    }

    [Theory]
    [InlineData("1234567")]
    [InlineData("１２３４５６７８")]
    [InlineData("1234567a")]
    public async Task InvalidCodeLengthsAndNonAsciiDigitsAreRejectedBeforeConfirm(string code)
    {
        var pending = await Begin();
        await Assert.ThrowsAsync<ArgumentException>(() => _service.ConfirmRegistrationAsync(pending.RegistrationId, code));
        Assert.Equal(0, _handler.ConfirmRequests);
    }

    [Fact]
    public async Task SixDigitCodesAreConfirmedAndRequestsCarryTheClientLanguage()
    {
        var pending = await Begin();
        Assert.Contains(_handler.LastRequestLanguage, UiText.SupportedLanguages);
        Assert.Equal(6, AccountHttpHandler.RegistrationCode.Length);
        Assert.True((await _service.ConfirmRegistrationAsync(pending.RegistrationId, AccountHttpHandler.RegistrationCode)).IsLoggedIn);
        Assert.True(AccountRegistrationProgress.IsCode("123456"));
        Assert.True(AccountRegistrationProgress.IsCode("12345678")); // Existing server codes during a rolling upgrade.
        Assert.False(AccountRegistrationProgress.IsCode("12345"));
        Assert.False(AccountRegistrationProgress.IsCode("１２３４５６"));
    }

    [Fact]
    public void ProgressHandlesCooldownExpiryAndReturnWithoutCredentials()
    {
        var now = DateTimeOffset.UtcNow;
        var progress = new AccountRegistrationProgress();
        progress.Update(new(Guid.NewGuid(), now.AddMinutes(15)), now);
        Assert.Equal(60, progress.ResendSeconds(now));
        Assert.Equal(1, progress.ResendSeconds(now.AddSeconds(59)));
        Assert.Equal(0, progress.ResendSeconds(now.AddSeconds(60)));
        Assert.Equal(900, progress.RemainingSeconds(now));
        Assert.True(progress.IsExpired(now.AddMinutes(15)));
        progress.InvalidatePending();
        Assert.Null(progress.Pending);
        Assert.False(progress.CanRequestCode(now.AddSeconds(59)));
        Assert.True(progress.CanRequestCode(now.AddSeconds(60)));
        progress.Clear(); Assert.Null(progress.Pending);
        Assert.True(progress.CanRequestCode(now));
        // A rejected first request still enforces Retry-After with no pending ID.
        progress.ApplyRetryAfter(90, now);
        Assert.Null(progress.Pending);
        Assert.False(progress.CanRequestCode(now.AddSeconds(89)));
        Assert.True(progress.CanRequestCode(now.AddSeconds(90)));
    }

    public void Dispose() { _service.Dispose(); _http.Dispose(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
    private sealed class Protector : ISecretProtector
    { public byte[] Protect(byte[] data) => data.ToArray(); public byte[] Unprotect(byte[] data) => data; }
}
