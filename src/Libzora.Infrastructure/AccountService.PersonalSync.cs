using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    private readonly PersonalSyncGrantStore _personalSync;
    internal long PersonalSyncVersion => _personalSync.Version;

    // A typed, sanitized cause keeps the public API's InvalidOperationException
    // contract without classifying localized error text or arbitrary failures.
    internal sealed class TemporaryAccountOutage(int? retrySeconds = null) : Exception
    {
        internal TimeSpan RetryAfter { get; } = TimeSpan.FromSeconds(retrySeconds ?? 300);
    }

    private PersonalSyncOwner? PersonalOwner(AccountChangeScope scope, Guid device)
    {
        if (scope.SessionGeneration is null || scope.Region != AccountRegion.International
            || !MatchesAccountScope(scope) || _dataRegion is { } region && region != scope.Region
            || device == Guid.Empty || _session is null || _session.ExpiresAt <= _clock.GetUtcNow()
            || _connections.GetValueOrDefault(_region)?.AuthenticationRevision is not { Length: > 0 } revision
            || (FullBeta ? !IsOfficialCloudProductAccount(Status())
                : _serverUrl != AccountServerEndpoints.InternationalDefaultServerUrl)) return null;
        var channel = FullBeta ? "full-beta" : _productionAccounts ? "production" : _appleStoreKitSandbox ? "apple-sandbox" : "development";
        return new(channel, _serverUrl, _region, scope.AccountId, device, revision);
    }

    internal async Task ObservePersonalSyncAsync(AccountChangeScope scope, long version,
        DeviceFeatureStatus status, DateTimeOffset? date, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (PersonalOwner(scope, status.CurrentDeviceId) is { } owner)
                _personalSync.Replace(version, owner, Status(), status, date, _clock.GetUtcNow());
        }
        finally { _gate.Release(); }
    }

    internal async Task ForgetPersonalSyncAsync(AccountChangeScope scope)
    {
        await _gate.WaitAsync();
        try { if (MatchesAccountScope(scope)) _personalSync.Clear(); }
        finally { _gate.Release(); }
    }

    internal async Task<PersonalSyncGrant?> ReadPersonalSyncAsync(AccountChangeScope scope, CancellationToken token,
        TimeSpan? retryAfter = null)
    {
        var device = await GetDeviceAsync(token);
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            if (PersonalOwner(scope, device.DeviceId) is not { } owner) return null;
            if (!_personalSync.HasProof) return null;
            // A background composition may have signed out or replaced this login.
            var (region, sessions) = await _store.LoadAsync(token);
            if (region != owner.Region || sessions.GetValueOrDefault(region) is not { Session: { } session } saved
                || saved.AuthenticationRevision != owner.AuthenticationRevision || session.Token != _session?.Token
                || saved.ServerUrl != owner.Origin || session.ExpiresAt <= _clock.GetUtcNow())
                throw new DeviceFeatureRequiredException(SyncBuyoutSession.SignIn);
            return _personalSync.Read(owner, _clock.GetUtcNow(), retryAfter);
        }
        finally { _gate.Release(); }
    }

    // Presentation only. This never initiates a request or authorizes a transfer.
    public async Task<DateTimeOffset?> PersonalSyncDisplayDeadlineAsync(AccountChangeScope scope, CancellationToken token) =>
        (await ReadPersonalSyncAsync(scope, token))?.Until;
}
