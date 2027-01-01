using System.Net.Http.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    /// <summary>Asks the server to email a reset code. Unknown accounts get the same answer.</summary>
    public async Task<int?> RequestPasswordResetAsync(string serverUrl, string username, CancellationToken token = default,
        string? captcha = null, AccountRegion? expectedRegion = null, long? expectedSessionGeneration = null)
    {
        var endpoint = AccountValidation.ServerUri(serverUrl).AbsoluteUri.TrimEnd('/');
        username = username.Trim();
        if (!AccountValidation.IsLogin(username))
            throw new ArgumentException("请输入有效的用户名或邮箱。");
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            RequireAuthenticationScope(endpoint, expectedRegion, expectedSessionGeneration);
            using var request = Request(HttpMethod.Post, endpoint, "password-reset/request");
            var device = await _identity.GetAsync(token);
            request.Content = JsonContent.Create(new AccountPasswordResetRequest { Username = username, TurnstileToken = captcha, DeviceId = device.DeviceId },
                AccountJsonContext.Default.AccountPasswordResetRequest);
            using var response = await SendAsync(request, token);
            EnsureSuccess(response, AccountErrorContext.PasswordReset);
            _pendingPasswordReset = new(endpoint, _region, username, _clock.GetUtcNow().AddMinutes(30));
            return RetrySeconds(response);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Confirms an emailed code and sets a new password. The server revokes every session.</summary>
    public async Task<AccountUser> ResetPasswordAsync(string serverUrl, string username, string code,
        string newPassword, string confirmPassword, CancellationToken token = default)
    {
        var endpoint = AccountValidation.ServerUri(serverUrl).AbsoluteUri.TrimEnd('/');
        username = username.Trim();
        code = code.Trim();
        if (!AccountValidation.IsLogin(username)) throw new ArgumentException("请输入有效的用户名或邮箱。");
        if (!IsEmailCode(code)) throw new ArgumentException("请输入邮件中的验证码。");
        if (!AccountValidation.IsPassword(newPassword)) throw new ArgumentException("密码需为 8–128 位，且不能全部为空格。");
        if (newPassword != confirmPassword) throw new ArgumentException("两次输入的密码不一致。");
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            EnsureRegionAvailable(_region);
            if (_pendingPasswordReset is not { } resetScope || resetScope.ExpiresAt <= _clock.GetUtcNow()
                    || resetScope.Region != _region
                    || !string.Equals(resetScope.Endpoint, endpoint, StringComparison.Ordinal)
                    || !string.Equals(resetScope.Identifier, username, StringComparison.Ordinal))
            {
                _pendingPasswordReset = null;
                throw new InvalidOperationException("找回密码信息已变更，请重新获取验证码。");
            }
            using var request = Request(HttpMethod.Post, endpoint, "password-reset/confirm");
            request.Content = JsonContent.Create(new AccountPasswordResetConfirm
            {
                Username = username, Code = code, NewPassword = newPassword, ConfirmPassword = confirmPassword
            }, AccountJsonContext.Default.AccountPasswordResetConfirm);
            using var response = await SendAsync(request, token);
            EnsureSuccess(response, AccountErrorContext.PasswordReset);
            var user = await ReadAsync(response, AccountJsonContext.Default.AccountUser, token);
            if (user.Id == Guid.Empty || !AccountValidation.IsUsername(user.Username))
                throw new InvalidOperationException("账号服务返回了无效的账号资料。");
            _pendingPasswordReset = null;
            // Resetting revokes every server session; drop this device's stored token for that account.
            if (_session is { } session && session.User.Id == user.Id && string.Equals(_serverUrl, endpoint, StringComparison.Ordinal))
                await SetAsync(_serverUrl, null, CancellationToken.None);
            return user;
        }
        finally { _gate.Release(); }
    }

    public Task<int?> RequestEmailVerificationAsync(CancellationToken token = default, string? captcha = null,
        AccountChangeScope? expectedScope = null) => RequestEmailCaptchaAsync(captcha, token, expectedScope);

    /// <summary>Confirms the emailed code and marks the registered email as verified.</summary>
    public async Task<AccountStatus> ConfirmEmailVerificationAsync(string code, CancellationToken token = default,
        AccountChangeScope? expectedScope = null)
    {
        code = code.Trim();
        if (!IsEmailCode(code)) throw new ArgumentException("请输入邮件中的验证码。");
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            await RefreshMutationConnectionAsync(token);
            var current = _session ?? throw new InvalidOperationException("请先登录当前区域的账号。");
            RequireAccountScope(expectedScope);
            token.ThrowIfCancellationRequested();
            token = CancellationToken.None; // Persist the result even if the code view closes after submission.
            var mutationConnection = _connections.GetValueOrDefault(_region);
            using var request = Request(HttpMethod.Post, _serverUrl, "email/verify", current.Token);
            request.Content = JsonContent.Create(new AccountEmailVerificationConfirm { Code = code },
                AccountJsonContext.Default.AccountEmailVerificationConfirm);
            using var response = await SendAsync(request, token);
            await EnsureAccountChangeSuccessAsync(response, token, AccountErrorContext.EmailVerification);
            var (user, hasAvatarField) = await ReadWithAvatarPresenceAsync(response, AccountJsonContext.Default.AccountUser, token);
            if (user.Id != current.User.Id || !AccountValidation.IsUsername(user.Username) || !user.EmailVerified)
                throw new InvalidOperationException("账号服务返回了无效的账号资料。");
            var canonicalUser = hasAvatarField ? user : user with { AvatarId = current.User.AvatarId };
            await PersistVerifiedUserAsync(new AccountSessionResponse
            {
                Region = _region, User = canonicalUser, Token = current.Token, ExpiresAt = current.ExpiresAt
            }, mutationConnection);
            await SyncLocalAvatarCacheAsync(_region, canonicalUser.Id, canonicalUser.AvatarId, hasAvatarField, CancellationToken.None);
            return Status();
        }
        finally { _gate.Release(); }
    }

    private static bool IsEmailCode(string code) => AccountRegistrationProgress.IsCode(code);
}
