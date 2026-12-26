using System.Net;
using System.Net.Http.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    /// <summary>Requests a single-use server challenge nonce for an Apple authorization action.</summary>
    public async Task<AppleChallengeResponse> RequestAppleChallengeAsync(
        string action,
        string? serverUrl = null,
        CancellationToken cancellationToken = default,
        AccountRegion? expectedRegion = null,
        long? expectedSessionGeneration = null,
        AccountChangeScope? expectedScope = null)
    {
        if (action is not ("login" or "bind" or "password" or "profile" or "close" or "delete" or "cloud-reset"))
            throw new ArgumentException("无效的 Apple 验证操作。", nameof(action));
        var isLogin = action == "login";
        string? normalizedServer = null;
        if (isLogin)
            normalizedServer = AccountValidation.ServerUri(serverUrl).AbsoluteUri.TrimEnd('/');

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await LoadAsync(cancellationToken);
            string endpoint;
            string? bearer = null;
            if (isLogin)
            {
                endpoint = normalizedServer!;
                RequireAuthenticationScope(endpoint, expectedRegion, expectedSessionGeneration);
            }
            else
            {
                var current = _session ?? throw new InvalidOperationException("请先登录当前区域的账号。");
                RequireAccountScope(expectedScope);
                endpoint = _serverUrl;
                bearer = current.Token;
            }
            using var request = Request(HttpMethod.Post, endpoint, "apple/challenge", bearer);
            request.Content = JsonContent.Create(new AppleChallengeRequest { Action = action },
                AccountJsonContext.Default.AppleChallengeRequest);
            using var response = await SendAsync(request, cancellationToken);
            if (!isLogin)
                await EnsureAppleAccountChangeSuccessAsync(response, cancellationToken, AccountErrorContext.AppleChallenge);
            else
                EnsureAppleSuccess(response, AccountErrorContext.AppleChallenge);
            var challenge = await ReadAsync(response, AccountJsonContext.Default.AppleChallengeResponse, cancellationToken);
            if (string.IsNullOrWhiteSpace(challenge.Nonce) || challenge.ExpiresAt <= _clock.GetUtcNow()
                || challenge.ExpiresAt > _clock.GetUtcNow().AddMinutes(5).AddSeconds(30))
                throw new InvalidOperationException("Apple 验证请求已过期或无效，请重试。");
            return challenge;
        }
        finally { _gate.Release(); }
    }

    public async Task<AccountStatus> SignInWithAppleAsync(
        string serverUrl,
        AppleSignInCredential credential,
        CancellationToken cancellationToken = default,
        AccountRegion? expectedRegion = null,
        long? expectedSessionGeneration = null)
    {
        ArgumentNullException.ThrowIfNull(credential);
        var endpoint = AccountValidation.ServerUri(serverUrl).AbsoluteUri.TrimEnd('/');
        var identityToken = credential.IdentityToken?.Trim() ?? "";
        var authorizationCode = credential.AuthorizationCode?.Trim() ?? "";
        var nonce = credential.Nonce?.Trim() ?? "";
        if (string.IsNullOrEmpty(identityToken))
            throw new ArgumentException("Apple 身份验证无效，请重试。", nameof(credential));
        if (string.IsNullOrEmpty(authorizationCode))
            throw new ArgumentException("未能获取 Apple 授权码，请重试。", nameof(credential));
        if (string.IsNullOrEmpty(nonce))
            throw new ArgumentException("Apple 验证请求已过期或无效，请重试。", nameof(credential));

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await LoadAsync(cancellationToken);
            RequireAuthenticationScope(endpoint, expectedRegion, expectedSessionGeneration);
            var device = await _identity.GetAsync(cancellationToken);
            using var request = Request(HttpMethod.Post, endpoint, "apple/login");
            request.Content = JsonContent.Create(new AppleSignInRequest
            {
                Region = _region,
                IdentityToken = identityToken,
                AuthorizationCode = authorizationCode,
                Nonce = nonce,
                Email = string.IsNullOrWhiteSpace(credential.Email) ? null : credential.Email.Trim(),
                DisplayName = string.IsNullOrWhiteSpace(credential.DisplayName) ? null : credential.DisplayName.Trim(),
                DeviceId = device.DeviceId,
                DeviceName = device.DeviceName,
                Platform = device.Platform
            }, AccountJsonContext.Default.AppleSignInRequest);
            using var response = await SendAsync(request, cancellationToken);
            EnsureAppleSuccess(response, AccountErrorContext.Login);
            var (session, hasAvatarField) = await ReadWithAvatarPresenceAsync(response, AccountJsonContext.Default.AccountSessionResponse, cancellationToken);
            ValidateSessionResponse(session, _region);
            await SetAsync(endpoint, session, cancellationToken, newAuthentication: true);
            await SyncLocalAvatarCacheAsync(_region, session.User.Id, session.User.AvatarId, hasAvatarField, CancellationToken.None);
            return Status();
        }
        finally { _gate.Release(); }
    }

    public async Task<AccountStatus> BindAppleAsync(
        AppleSignInCredential credential,
        string currentPassword,
        CancellationToken cancellationToken = default,
        AccountChangeScope? expectedScope = null)
    {
        ArgumentNullException.ThrowIfNull(credential);
        var identityToken = credential.IdentityToken?.Trim() ?? "";
        var authorizationCode = credential.AuthorizationCode?.Trim() ?? "";
        var nonce = credential.Nonce?.Trim() ?? "";
        if (string.IsNullOrEmpty(identityToken))
            throw new ArgumentException("Apple 身份验证无效，请重试。", nameof(credential));
        if (string.IsNullOrEmpty(authorizationCode))
            throw new ArgumentException("未能获取 Apple 授权码，请重试。", nameof(credential));
        if (string.IsNullOrEmpty(nonce))
            throw new ArgumentException("Apple 验证请求已过期或无效，请重试。", nameof(credential));
        if (!AccountValidation.IsPassword(currentPassword))
            throw new ArgumentException("请输入当前密码。", nameof(currentPassword));

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await LoadAsync(cancellationToken);
            await RefreshMutationConnectionAsync(cancellationToken);
            var current = _session ?? throw new InvalidOperationException("请先登录当前区域的账号。");
            RequireAccountScope(expectedScope);
            cancellationToken.ThrowIfCancellationRequested();
            cancellationToken = CancellationToken.None;
            using var request = Request(HttpMethod.Post, _serverUrl, "apple/bind", current.Token);
            request.Content = JsonContent.Create(new AppleBindRequest
            {
                IdentityToken = identityToken,
                AuthorizationCode = authorizationCode,
                Nonce = nonce,
                CurrentPassword = currentPassword
            }, AccountJsonContext.Default.AppleBindRequest);
            using var response = await SendAsync(request, cancellationToken);
            await EnsureAppleAccountChangeSuccessAsync(response, cancellationToken, AccountErrorContext.General);
            var (session, hasAvatarField) = await ReadWithAvatarPresenceAsync(response, AccountJsonContext.Default.AccountSessionResponse, cancellationToken);
            ValidateSessionResponse(session, _region, expectedUserId: current.User.Id);
            if (session.Token == current.Token || session.User.AppleLinked != true)
                throw new InvalidOperationException("账号服务返回了无效的会话。");
            var canonicalUser = hasAvatarField ? session.User : session.User with { AvatarId = current.User.AvatarId };
            await SetAsync(_serverUrl, new AccountSessionResponse
            {
                Region = session.Region, User = canonicalUser, Token = session.Token, ExpiresAt = session.ExpiresAt
            }, cancellationToken);
            await SyncLocalAvatarCacheAsync(_region, canonicalUser.Id, canonicalUser.AvatarId, hasAvatarField, CancellationToken.None);
            return Status();
        }
        finally { _gate.Release(); }
    }

    public async Task<AccountStatus> UnbindAppleAsync(
        string currentPassword,
        CancellationToken cancellationToken = default,
        AccountChangeScope? expectedScope = null)
    {
        if (!AccountValidation.IsPassword(currentPassword))
            throw new ArgumentException("请输入当前密码。", nameof(currentPassword));

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await LoadAsync(cancellationToken);
            await RefreshMutationConnectionAsync(cancellationToken);
            var current = _session ?? throw new InvalidOperationException("请先登录当前区域的账号。");
            RequireAccountScope(expectedScope);
            cancellationToken.ThrowIfCancellationRequested();
            cancellationToken = CancellationToken.None;
            using var request = Request(HttpMethod.Post, _serverUrl, "apple/unbind", current.Token);
            request.Content = JsonContent.Create(new AppleUnbindRequest { CurrentPassword = currentPassword },
                AccountJsonContext.Default.AppleUnbindRequest);
            using var response = await SendAsync(request, cancellationToken);
            await EnsureAppleAccountChangeSuccessAsync(response, cancellationToken, AccountErrorContext.General);
            var (session, hasAvatarField) = await ReadWithAvatarPresenceAsync(response, AccountJsonContext.Default.AccountSessionResponse, cancellationToken);
            ValidateSessionResponse(session, _region, expectedUserId: current.User.Id);
            if (session.Token == current.Token || session.User.AppleLinked != false)
                throw new InvalidOperationException("账号服务返回了无效的会话。");
            var canonicalUser = hasAvatarField ? session.User : session.User with { AvatarId = current.User.AvatarId };
            await SetAsync(_serverUrl, new AccountSessionResponse
            {
                Region = session.Region, User = canonicalUser, Token = session.Token, ExpiresAt = session.ExpiresAt
            }, cancellationToken);
            await SyncLocalAvatarCacheAsync(_region, canonicalUser.Id, canonicalUser.AvatarId, hasAvatarField, CancellationToken.None);
            return Status();
        }
        finally { _gate.Release(); }
    }

    private async Task EnsureAppleAccountChangeSuccessAsync(
        HttpResponseMessage response,
        CancellationToken token,
        AccountErrorContext context = AccountErrorContext.General)
    {
        if (IsSessionInvalidationFailure(response))
        {
            await InvalidateAsync(token);
            if (TryGetHeaderErrorCode(response) == "account_banned")
                throw new InvalidOperationException("此账号已被封禁，请联系管理员。");
            if (TryGetHeaderErrorCode(response) == "device_mismatch")
                throw new InvalidOperationException("本机设备身份已改变，请重新登录。");
            throw new InvalidOperationException("会话已失效，请重新登录。");
        }
        EnsureAppleSuccess(response, context);
    }

    private void EnsureAppleSuccess(HttpResponseMessage response, AccountErrorContext context = AccountErrorContext.General)
    {
        if (response.IsSuccessStatusCode) return;
        var code = TryGetHeaderErrorCode(response);
        if (code is null && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented or HttpStatusCode.MethodNotAllowed)
            throw new InvalidOperationException("当前账号服务暂未开启 Apple 登录，请待服务端更新后再试。");
        EnsureSuccess(response, context);
    }

    private void ValidateSessionResponse(AccountSessionResponse session, AccountRegion expectedRegion, Guid? expectedUserId = null)
    {
        if (session.Region != expectedRegion)
            throw new InvalidOperationException("账号服务区域不匹配，请检查所选区域和服务地址。");
        if (session.User is null || session.User.Id == Guid.Empty
            || (expectedUserId is { } userId && session.User.Id != userId)
            || !AccountValidation.IsUsername(session.User.Username)
            || session.Token is not { Length: 43 }
            || !session.Token.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
            || session.ExpiresAt <= _clock.GetUtcNow())
            throw new InvalidOperationException("账号服务返回了无效的会话。");
    }
}
