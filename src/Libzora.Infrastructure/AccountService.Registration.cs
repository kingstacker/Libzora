using System.Net;
using System.Net.Http.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    private readonly PendingRegistrationStore _registrationStore;
    private PendingRegistrationScope? _pendingRegistration;
    private sealed record PendingRegistrationScope(AccountRegistrationPending Pending, string Endpoint,
        AccountRegion Region, Guid Device, string Email, DateTimeOffset ResendAt);

    /// <summary>Explicit continuation only. A new form submission must never silently reuse old credentials.</summary>
    public async Task<AccountRegistrationPending?> TryResumeRegistrationAsync(string serverUrl, string email,
        CancellationToken cancellationToken = default, AccountRegion? expectedRegion = null, long? expectedSessionGeneration = null)
    {
        var endpoint = AccountValidation.ServerUri(serverUrl).AbsoluteUri.TrimEnd('/');
        email = email.Trim();
        if (!AccountValidation.IsEmail(email)) throw new ArgumentException("请输入有效的邮箱地址。");
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await LoadAsync(cancellationToken);
            RequireAuthenticationScope(endpoint, expectedRegion, expectedSessionGeneration);
            if (_session is not null) throw new InvalidOperationException("请先退出当前账号后再注册。");
            var device = await _identity.GetAsync(cancellationToken);
            var now = _clock.GetUtcNow();
            var pending = _registrationStore.Read(_region, endpoint, device.DeviceId, email, now);
            if (pending is null) return null;
            _pendingRegistration = new(pending, endpoint, _region, device.DeviceId, email,
                now.AddSeconds(pending.RetryAfterSeconds ?? 0));
            return pending;
        }
        finally { _gate.Release(); }
    }

    public async Task<AccountRegistrationPending> BeginRegistrationAsync(string serverUrl, string username,
        string password, string email, string confirmPassword, CancellationToken cancellationToken = default, string? captcha = null,
        AccountRegion? expectedRegion = null, long? expectedSessionGeneration = null)
    {
        var endpoint = AccountValidation.ServerUri(serverUrl).AbsoluteUri.TrimEnd('/');
        username = username.Trim(); email = email.Trim();
        if (!AccountValidation.IsUsername(username)) throw new ArgumentException("用户名需为 3–32 位字母、数字、点、下划线或连字符。");
        if (email.Length == 0) throw new ArgumentException("注册时必须填写邮箱。");
        if (!AccountValidation.IsEmail(email)) throw new ArgumentException("请输入有效的邮箱地址。");
        if (!AccountValidation.IsPassword(password)) throw new ArgumentException("密码需为 8–128 位，且不能全部为空格。");
        if (!AccountValidation.IsPassword(confirmPassword)) throw new ArgumentException("请输入确认登录密码。");
        if (password != confirmPassword) throw new ArgumentException("两次输入的密码不一致。");
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await LoadAsync(cancellationToken);
            RequireAuthenticationScope(endpoint, expectedRegion, expectedSessionGeneration);
            if (_session is not null) throw new InvalidOperationException("请先退出当前账号后再注册。");
            var device = await _identity.GetAsync(cancellationToken);
            var previous = _pendingRegistration is { } active && active.Endpoint == endpoint && active.Region == _region
                && active.Device == device.DeviceId && active.Pending.ExpiresAt > _clock.GetUtcNow()
                ? active.Pending : _registrationStore.Read(_region, endpoint, device.DeviceId, email, _clock.GetUtcNow());
            using var request = Request(HttpMethod.Post, endpoint, "register");
            request.Content = JsonContent.Create(new AccountCredentials
            {
                ReplacesRegistrationId = previous?.RegistrationId,
                Username = username, Email = email,
                Password = password, ConfirmPassword = confirmPassword, Region = _region,
                DeviceId = device.DeviceId, DeviceName = device.DeviceName, Platform = device.Platform, TurnstileToken = captcha
            }, AccountJsonContext.Default.AccountCredentials);
            using var response = await SendAsync(request, cancellationToken);
            EnsureSuccess(response, AccountErrorContext.Registration);
            // Do not accept a legacy server's immediate session response.
            if (response.StatusCode != HttpStatusCode.Accepted) throw new InvalidOperationException("账号服务返回了无效的响应。");
            var pending = await ReadAsync(response, AccountJsonContext.Default.AccountRegistrationPending, cancellationToken);
            ValidatePending(pending);
            RememberRegistration(pending, endpoint, device.DeviceId, email);
            return pending;
        }
        finally { _gate.Release(); }
    }

    public async Task<AccountStatus> ConfirmRegistrationAsync(Guid registrationId, string code,
        CancellationToken cancellationToken = default)
    {
        code = code.Trim();
        if (!AccountRegistrationProgress.IsCode(code)) throw new ArgumentException("请输入邮件中的验证码。");
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await LoadAsync(cancellationToken);
            EnsureRegionAvailable(_region);
            var scope = RegistrationScope(registrationId);
            using var request = Request(HttpMethod.Post, scope.Endpoint, "register/confirm");
            request.Content = JsonContent.Create(new AccountRegistrationConfirm { RegistrationId = registrationId, Code = code },
                AccountJsonContext.Default.AccountRegistrationConfirm);
            // The confirmation creates a one-shot session. Closing the form must not discard its response.
            cancellationToken.ThrowIfCancellationRequested();
            using var response = await SendAsync(request, CancellationToken.None);
            CheckPendingResponse(response, scope);
            var (session, hasAvatarField) = await ReadWithAvatarPresenceAsync(response, AccountJsonContext.Default.AccountSessionResponse, CancellationToken.None);
            ValidateSessionResponse(session, scope.Region);
            if (!session.User.EmailVerified || !string.Equals(session.User.Email, scope.Email, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("账号服务返回了无效的会话。");
            await SetAsync(scope.Endpoint, session, CancellationToken.None, newAuthentication: true);
            await SyncLocalAvatarCacheAsync(scope.Region, session.User.Id, session.User.AvatarId, hasAvatarField, CancellationToken.None);
            return Status();
        }
        finally { _gate.Release(); }
    }

    public async Task<AccountRegistrationPending> ResendRegistrationAsync(Guid registrationId,
        CancellationToken cancellationToken = default, string? captcha = null)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await LoadAsync(cancellationToken);
            EnsureRegionAvailable(_region);
            var scope = RegistrationScope(registrationId);
            using var request = Request(HttpMethod.Post, scope.Endpoint, "register/resend");
            request.Content = JsonContent.Create(new AccountRegistrationResend { RegistrationId = registrationId, TurnstileToken = captcha },
                AccountJsonContext.Default.AccountRegistrationResend);
            using var response = await SendAsync(request, cancellationToken);
            CheckPendingResponse(response, scope);
            var pending = await ReadAsync(response, AccountJsonContext.Default.AccountRegistrationPending, cancellationToken);
            ValidatePending(pending);
            if (pending.RegistrationId != registrationId) throw new InvalidOperationException("账号服务返回了无效的响应。");
            RememberRegistration(pending, scope.Endpoint, scope.Device, scope.Email);
            return pending;
        }
        finally { _gate.Release(); }
    }

    private void RememberRegistration(AccountRegistrationPending pending, string endpoint, Guid device, string email)
    {
        var resendAt = _clock.GetUtcNow().AddSeconds(Math.Clamp(pending.RetryAfterSeconds ?? 60, 1, 86400));
        _pendingRegistration = new(pending, endpoint, _region, device, email, resendAt);
        _registrationStore.Save(_region, endpoint, device, email, pending, resendAt);
    }

    private void ForgetRegistration()
    {
        _pendingRegistration = null;
        _registrationStore.Forget(_region);
    }

    private void CheckPendingResponse(HttpResponseMessage response, PendingRegistrationScope scope)
    {
        if (!response.IsSuccessStatusCode)
        {
            if (TryGetHeaderErrorCode(response) is { } code && AccountApiException.EndsRegistration(code))
            {
                ForgetRegistration();
                throw new AccountApiException(SecurityApiMessage(code, AccountErrorContext.Registration) ?? ApiMessage(code)!, code);
            }
            else if (RetrySeconds(response) is { } seconds)
            {
                var until = _clock.GetUtcNow().AddSeconds(Math.Clamp(seconds, 1, 86400));
                if (until > scope.ResendAt)
                {
                    _pendingRegistration = scope with { ResendAt = until };
                    _registrationStore.Save(scope.Region, scope.Endpoint, scope.Device, scope.Email, scope.Pending, until);
                }
            }
        }
        EnsureSuccess(response, AccountErrorContext.Registration);
    }

    private PendingRegistrationScope RegistrationScope(Guid id)
    {
        if (_pendingRegistration is not { } scope || id == Guid.Empty || scope.Pending.RegistrationId != id || scope.Region != _region)
            throw new InvalidOperationException("注册验证已过期，请返回修改并重新注册。");
        if (scope.Pending.ExpiresAt <= _clock.GetUtcNow())
        {
            ForgetRegistration();
            throw new InvalidOperationException("注册验证已过期，请返回修改并重新注册。");
        }
        return scope;
    }

    private void ValidatePending(AccountRegistrationPending pending)
    {
        if (pending.RegistrationId == Guid.Empty || pending.ExpiresAt <= _clock.GetUtcNow()
            || pending.ExpiresAt > _clock.GetUtcNow().AddHours(1))
            throw new InvalidOperationException("账号服务返回了无效的响应。");
    }
}
