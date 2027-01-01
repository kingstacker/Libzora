using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    // Only the active connection that was locked on first load can be retried.
    // A successful selection, login or local clear supersedes this attempt.
    private RegionalAccountConnection? _lockedSession;

    private async Task LoadAsync(CancellationToken token)
    {
        if (_localClearPending)
        {
            try { _connections = await _store.SaveAsync(_region, _connections, token, newAuthentication: false); _localClearPending = false; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException) { }
        }
        var recovered = false;
        if (!_loaded)
        {
            (_region, _connections) = await _store.LoadAsync(token);
            if (_connections.GetValueOrDefault(_region) is { SecretUnavailable: true } locked)
                _lockedSession = locked;
            foreach (var region in _connections.Keys.ToArray())
                _connections[region] = ResolveConnection(region, _connections[region]);
            var connection = ResolveConnection(_region, _connections.GetValueOrDefault(_region));
            _connections[_region] = connection;
            _serverUrl = connection.ServerUrl; _session = connection.Session;
            AdvanceAccountSession();
            _loaded = true;
        }
        else if (_lockedSession is { } pending)
        {
            var latest = await _store.RetryLockedSessionAsync(_region, pending, token);
            if (latest is not { SecretUnavailable: true }) _lockedSession = null;
            if (latest?.Session is not null)
            {
                var connection = ResolveConnection(_region, latest);
                _connections[_region] = connection;
                _serverUrl = connection.ServerUrl;
                _session = connection.Session;
                _pendingRegistration = null;
                _pendingPasswordReset = null;
                AdvanceAccountSession();
                recovered = true;
            }
        }
        if (_session is { } session)
        {
            var malformed = session.User is null || session.Region != _region || session.Token is not { Length: 43 }
                || !session.Token.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
                || session.User.Id == Guid.Empty || !AccountValidation.IsUsername(session.User.Username);
            if (malformed || session.ExpiresAt <= _clock.GetUtcNow())
                await InvalidateAsync(token, expiredNaturally: !malformed);
        }
        if (_session is null)
        {
            var connection = ResolveConnection(_region, _connections.GetValueOrDefault(_region));
            _connections[_region] = connection;
            _serverUrl = connection.ServerUrl;
        }
        if (recovered && _session is not null) NotifyStatusChanged();
        else _ = Status();
    }

    // Only checks of an existing session, its device or its beta access can revoke
    // admission. A rejected sign-in or feature request does not establish that.
    private static string? BetaAdmissionDenial(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.Forbidden
            || !response.Headers.TryGetValues("X-Libzora-Error", out var codes) || codes.ToArray() is not [var code])
            return null;
        return code is "beta_invitation_required" or "beta_account_access_expired" ? ApiMessage(code) : null;
    }

    private async Task CheckReadSessionAsync(HttpResponseMessage response, AccountChangeScope scope,
        CancellationToken token, bool checkAdmission)
    {
        var denial = checkAdmission ? BetaAdmissionDenial(response) : null;
        if (denial is null && !IsSessionInvalidationFailure(response)) return;
        await _gate.WaitAsync(token);
        try
        {
            if (MatchesAccountScope(scope)) await InvalidateAsync(token, reason: denial);
        }
        finally { _gate.Release(); }
        throw new DeviceFeatureRequiredException(denial ?? "此设备已退出登录或账号已失效，请重新登录。");
    }

    public async Task<AccountStatus> GetStatusAsync(bool validateSession = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = Volatile.Read(ref _statusSnapshot);
        // Presentation only. Expiry still follows the locked invalidation/persistence path.
        if (!validateSession && snapshot is not null && !Volatile.Read(ref _localClearPending)
            && (snapshot.User is not null || snapshot.ServerUrl == DefaultEndpoint(snapshot.Region))
            && (snapshot.ExpiresAt is null || snapshot.ExpiresAt > _clock.GetUtcNow())) return snapshot;
        AccountChangeScope scope;
        string sessionToken;
        RegionalAccountConnection? expectedConnection;
        HttpRequestMessage request;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await LoadAsync(cancellationToken);
            if (!validateSession || (_enforceRegionalAvailability && !AccountAvailability.IsAccountAvailable(_region))
                || _session is not { } session) return Status();
            scope = new AccountChangeScope(session.User.Id, _region, _serverUrl, _sessionGeneration);
            sessionToken = session.Token;
            expectedConnection = _connections.GetValueOrDefault(_region);
            request = Request(HttpMethod.Get, _serverUrl, "session", sessionToken);
        }
        finally { _gate.Release(); }

        using (request)
        using (var response = await SendControlWithoutCaptchaAsync(request, cancellationToken))
        {
            var admissionDenial = BetaAdmissionDenial(response);
            var invalidated = admissionDenial is not null || IsSessionInvalidationFailure(response);
            AccountSessionInfo? info = null;
            var hasAvatarField = false;
            if (!invalidated)
            {
                EnsureSuccess(response, AccountErrorContext.General);
                (info, hasAvatarField) = await ReadWithAvatarPresenceAsync(response, AccountJsonContext.Default.AccountSessionInfo, cancellationToken);
                if (info.Region != scope.Region || info.User is null || info.User.Id != scope.AccountId
                    || !AccountValidation.IsUsername(info.User.Username) || info.ExpiresAt <= _clock.GetUtcNow())
                    throw new InvalidOperationException("账号服务返回了无效的会话。");
            }
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (!MatchesAccountScope(scope)) return Status();
                if (invalidated) await InvalidateAsync(cancellationToken, reason: admissionDenial);
                else
                {
                    var canonicalUser = hasAvatarField
                        ? info!.User!
                        : info!.User! with { AvatarId = _session?.User.AvatarId };
                    await SetAsync(scope.ServerUrl, new AccountSessionResponse
                    {
                        User = canonicalUser, Token = sessionToken, ExpiresAt = info.ExpiresAt, Region = scope.Region
                    }, cancellationToken, newAuthentication: false, expectedConnection: expectedConnection);
                    await SyncLocalAvatarCacheAsync(scope.Region, canonicalUser.Id, canonicalUser.AvatarId, hasAvatarField, CancellationToken.None);
                }
                return Status();
            }
            finally { _gate.Release(); }
        }
    }
}
