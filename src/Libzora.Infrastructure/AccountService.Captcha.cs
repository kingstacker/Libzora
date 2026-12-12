using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Libzora.Core;

namespace Libzora.Infrastructure;

internal enum AccountErrorContext
{
    General,
    Login,
    Registration,
    PasswordReset,
    EmailVerification,
    AppleChallenge
}

public sealed partial class AccountService
{
    /// <summary>Device-local UI callback. Called only when the server requires a challenge, never for ordinary sync/login.</summary>
    public Func<Uri, CancellationToken, Task<string?>>? CaptchaProvider { get; set; }

    public async Task<AccountCaptchaRequest> GetCaptchaRequestAsync(string serverUrl, string action,
        CancellationToken token = default, Guid? registrationId = null)
    {
        if (action is not ("register" or "register_resend" or "reset_password" or "verify_email" or "login"))
            throw new ArgumentException("Invalid challenge action.");
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            if (action is "register" or "register_resend" or "reset_password" or "login")
                EnsureRegionAvailable(_region);
            var endpoint = AccountValidation.ServerUri(action switch
            {
                "register_resend" => RegistrationScope(registrationId ?? Guid.Empty).Endpoint,
                "verify_email" => _serverUrl,
                _ => serverUrl
            });
            using var request = Request(HttpMethod.Get, endpoint.AbsoluteUri, "captcha");
            using var response = await SendAsync(request, token);
            // Older servers do not advertise this optional capability. Their own API must still enforce its policy.
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                return new(false, "");
            EnsureSuccess(response, AccountErrorContext.General);
            var config = await ReadAsync(response, AccountJsonContext.Default.AccountCaptchaConfiguration, token);
            return new(config.Enabled, config.Enabled ? ChallengeUri(endpoint, action).AbsoluteUri : "");
        }
        finally { _gate.Release(); }
    }

    private async Task<int?> RequestEmailCaptchaAsync(string? captcha, CancellationToken token, AccountChangeScope? expectedScope)
    {
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            var session = _session ?? throw new InvalidOperationException("请先登录当前区域的账号。");
            RequireAccountScope(expectedScope);
            using var request = Request(HttpMethod.Post, _serverUrl, "email/verify/request", session.Token);
            if (!string.IsNullOrWhiteSpace(captcha)) request.Headers.Add("X-Libzora-Captcha", captcha);
            using var response = await SendAsync(request, token);
            await EnsureMemberSuccessAsync(response, token, AccountErrorContext.EmailVerification);
            return RetrySeconds(response);
        }
        finally { _gate.Release(); }
    }

    private static Uri ChallengeUri(Uri endpoint, string action) => new(endpoint,
        "account-challenge?action=" + action + "&language=" + Uri.EscapeDataString(UiText.CurrentLanguage));

    private async Task<HttpResponseMessage> SendCaptchaAwareAsync(HttpRequestMessage request, CancellationToken token)
    {
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (request.RequestUri is not { } uri || CaptchaProvider is not { } provider
            || !response.Headers.TryGetValues("X-Libzora-Error", out var codes)
            || !codes.Any(code => code is "CAPTCHA_REQUIRED" or "CAPTCHA_INVALID"))
            return response;
        var marker = uri.AbsolutePath.LastIndexOf("/api/accounts/", StringComparison.Ordinal);
        var route = marker < 0 ? "" : uri.AbsolutePath[(marker + "/api/accounts/".Length)..];
        var action = route switch
        {
            "register" => "register", "register/resend" => "register_resend", "password-reset/request" => "reset_password",
            "email/verify/request" => "verify_email", "login" => "login", _ => null
        };
        if (action is null) return response;
        var endpoint = AccountValidation.ServerUri(uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath[..(marker + 1)]);
        response.Dispose();
        // Every protected account action reaches here with _gate held. Release it during the
        // interactive challenge so heartbeat/sync and a deliberate region change can proceed.
        var scope = (_region, _serverUrl, _sessionGeneration, _pendingRegistration);
        string? captcha;
        _gate.Release();
        try { captcha = await provider(ChallengeUri(endpoint, action), token); }
        finally { await _gate.WaitAsync(CancellationToken.None); } // The caller still owns one release.
        token.ThrowIfCancellationRequested();
        await LoadAsync(token);
        if (scope != (_region, _serverUrl, _sessionGeneration, _pendingRegistration))
            throw new AccountApiException("请求已取消。", "CAPTCHA_CANCELLED");
        if (string.IsNullOrWhiteSpace(captcha)) throw new AccountApiException("请求已取消。", "CAPTCHA_CANCELLED");
        if (captcha.Length > 2048) throw new AccountApiException("人机验证无效或已过期，请重试。", "CAPTCHA_INVALID");
        using var retry = new HttpRequestMessage(request.Method, uri);
        foreach (var header in request.Headers) retry.Headers.TryAddWithoutValidation(header.Key, header.Value);
        if (request.Content is not null)
        {
            var json = JsonNode.Parse(await request.Content.ReadAsStringAsync(token)) as JsonObject
                ?? throw new InvalidOperationException("账号服务返回了无效的响应。");
            json["turnstileToken"] = captcha;
            retry.Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json");
        }
        else retry.Headers.TryAddWithoutValidation("X-Libzora-Captcha", captcha);
        // Exactly one fresh challenge/retry; never loop or resubmit mail after a timeout.
        return await _http.SendAsync(retry, HttpCompletionOption.ResponseHeadersRead, token);
    }

    private int? RetrySeconds(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is not { } retryAfter) return null;
        if (retryAfter.Delta is { } delta)
            return (int)Math.Clamp(Math.Ceiling(delta.TotalSeconds), 1, 86400);
        if (retryAfter.Date is { } date)
        {
            var seconds = Math.Ceiling((date - _clock.GetUtcNow()).TotalSeconds);
            if (seconds > 0)
                return (int)Math.Clamp(seconds, 1, 86400);
        }
        return null;
    }

    private static string? SecurityApiMessage(string? code, AccountErrorContext context) => code switch
    {
        "CAPTCHA_REQUIRED" => "请完成人机验证后再继续。",
        "CAPTCHA_INVALID" => "人机验证无效或已过期，请重试。",
        "EMAIL_COOLDOWN" => "验证码发送过于频繁，请等待冷却结束后重试。",
        "RATE_LIMITED" => context switch
        {
            AccountErrorContext.Login or AccountErrorContext.AppleChallenge or AccountErrorContext.General => "尝试次数过多，请稍后再试。",
            _ => "验证码发送过于频繁，请等待冷却结束后重试。"
        },
        "EMAIL_QUOTA_EXCEEDED" => "邮件服务暂不可用，请稍后再试。",
        "OTP_EXPIRED" => context switch
        {
            AccountErrorContext.PasswordReset => "验证码已过期，请重新获取重置密码验证码。",
            AccountErrorContext.EmailVerification => "邮箱验证码已过期，请重新发送验证码。",
            _ => "注册验证已过期，请返回修改并重新注册。"
        },
        "OTP_INVALID" => "验证码无效或已过期，请重新获取。",
        "OTP_ATTEMPTS_EXCEEDED" => "验证码尝试次数过多，请稍后重新获取。",
        "EMAIL_SERVICE_UNAVAILABLE" => "邮件服务暂不可用，请稍后再试。",
        _ => null
    };
}
