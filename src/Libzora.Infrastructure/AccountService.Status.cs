using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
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
            var invalidated = IsSessionInvalidationFailure(response);
            AccountSessionInfo? info = null;
            if (!invalidated)
            {
                EnsureSuccess(response, AccountErrorContext.General);
                info = await ReadAsync(response, AccountJsonContext.Default.AccountSessionInfo, cancellationToken);
                if (info.Region != scope.Region || info.User is null || info.User.Id != scope.AccountId
                    || !AccountValidation.IsUsername(info.User.Username) || info.ExpiresAt <= _clock.GetUtcNow())
                    throw new InvalidOperationException("账号服务返回了无效的会话。");
            }
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (!MatchesAccountScope(scope)) return Status();
                if (invalidated) await InvalidateAsync(cancellationToken);
                else await SetAsync(scope.ServerUrl, new AccountSessionResponse
                {
                    User = info!.User!, Token = sessionToken, ExpiresAt = info.ExpiresAt, Region = scope.Region
                }, cancellationToken, newAuthentication: false, expectedConnection: expectedConnection);
                return Status();
            }
            finally { _gate.Release(); }
        }
    }
}
