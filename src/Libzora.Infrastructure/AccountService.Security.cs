using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    // Called only while _gate is held, before any authenticated mutation is sent.
    private bool MatchesAccountScope(AccountChangeScope expected) =>
        _session?.User.Id == expected.AccountId && _region == expected.Region
        && (expected.SessionGeneration is null || expected.SessionGeneration == _sessionGeneration)
        && string.Equals(_serverUrl, AccountValidation.ServerUri(expected.ServerUrl).AbsoluteUri.TrimEnd('/'), StringComparison.Ordinal);

    private void RequireAccountScope(AccountChangeScope? expected)
    {
        if (expected is not null && !MatchesAccountScope(expected))
            throw new InvalidOperationException("请先登录当前区域的账号。");
    }

    // Serialize the final local replacement with sign-out, sign-in and region changes.
    // Do not use the presentation status cache here or call account APIs while holding the lease.
    internal async Task<IDisposable> AcquireCloudRestoreScopeAsync(AccountChangeScope scope, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            if (scope.SessionGeneration is null || scope.Region != AccountRegion.International
                || (_dataRegion is { } region && region != scope.Region) || !MatchesAccountScope(scope)
                || _session is null || _session.ExpiresAt <= _clock.GetUtcNow())
                throw new DeviceFeatureRequiredException(SyncBuyoutSession.SignIn);
            return new RestoreScopeLease(_gate);
        }
        catch { _gate.Release(); throw; }
    }

    private sealed class RestoreScopeLease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    /// <summary>A purpose-bound digest for matching device-protected offline perks to the same session after restart.</summary>
    public async Task<string?> GetLocalPerksSessionBindingAsync(AccountChangeScope scope, CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            if (!MatchesAccountScope(scope) || _session is null) return null;
            return LocalPerksSessionBinding();
        }
        finally { _gate.Release(); }
    }

    /// <summary>Local-only activation marker. A new login requires explicitly resuming sync.</summary>
    internal async Task<string?> GetSyncSessionBindingAsync(AccountChangeScope scope, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            if (!MatchesAccountScope(scope) || _session is null) return null;
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(
                    $"libzora:sync-activation:v1|{(int)_region}|{_serverUrl}|{_session.User.Id:N}|{_session.Token}")));
        }
        finally { _gate.Release(); }
    }

    // Called under the account lock while this verified session is still in memory.
    // It is a purpose-bound digest, never a credential or an authorization.
    private string LocalPerksSessionBinding() =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(
                $"libzora:local-member-perks:v2|{AccountRegions.Slug(_region)}|{_serverUrl}|{_session!.User.Id:N}|{_session.Token}")));

    /// <summary>Clear a revoked, passwordless Apple session locally, including while offline.
    /// The expected identity prevents a delayed platform callback from signing out another account.</summary>
    public async Task<AccountStatus> InvalidateAppleCredentialAsync(Guid accountId, AccountRegion region,
        CancellationToken token = default, AccountChangeScope? expectedScope = null)
    {
        if (accountId == Guid.Empty) throw new ArgumentOutOfRangeException(nameof(accountId));
        if (!Enum.IsDefined(region)) throw new ArgumentOutOfRangeException(nameof(region));
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            if (_region == region && _session?.User is { AppleLinked: true, HasPassword: false } user
                && user.Id == accountId && (expectedScope is null || MatchesAccountScope(expectedScope)))
                await InvalidateAsync(CancellationToken.None);
            return Status();
        }
        finally { _gate.Release(); }
    }
}
