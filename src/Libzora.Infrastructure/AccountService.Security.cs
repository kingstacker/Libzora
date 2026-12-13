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

    /// <summary>A purpose-bound digest for matching device-protected offline perks to the same session after restart.</summary>
    public async Task<string?> GetLocalPerksSessionBindingAsync(AccountChangeScope scope, CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            if (!MatchesAccountScope(scope) || _session is null) return null;
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes("libzora:local-member-perks:v1|" + _session.Token)));
        }
        finally { _gate.Release(); }
    }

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
