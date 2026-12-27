using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    // JSON deserialization creates a new dictionary. Use map contents when fencing a profile write.
    private static bool SameProfile(AccountUser a, AccountUser b) =>
        (a with { CompanionNames = null }) == (b with { CompanionNames = null })
        && (ReferenceEquals(a.CompanionNames, b.CompanionNames)
            || a.CompanionNames is { } x && b.CompanionNames is { } y && x.Count == y.Count
            && x.All(entry => y.TryGetValue(entry.Key, out var name) && name == entry.Value));

    // Profile changes and consumed email codes share the same content-version fence.
    // Never retry a submitted mutation; reconcile a competing same-authentication
    // profile once with the server instead, without borrowing a newer login's token.
    private async Task PersistVerifiedUserAsync(AccountSessionResponse submitted, RegionalAccountConnection? expected)
    {
        await SetAsync(_serverUrl, submitted, CancellationToken.None, expectedConnection: expected);
        var current = _connections.GetValueOrDefault(_region);
        if (_session is not { } canonical || SameProfile(canonical.User, submitted.User)
            || canonical.Token != submitted.Token || canonical.User.Id != submitted.User.Id
            || current?.ServerUrl != expected?.ServerUrl || current?.AuthenticationRevision != expected?.AuthenticationRevision)
            return;

        using var request = Request(HttpMethod.Get, _serverUrl, "session", canonical.Token);
        using var response = await SendAsync(request, CancellationToken.None);
        await EnsureAccountChangeSuccessAsync(response, CancellationToken.None);
        var (info, hasAvatarField) = await ReadWithAvatarPresenceAsync(response, AccountJsonContext.Default.AccountSessionInfo, CancellationToken.None);
        if (info.Region != _region || info.User?.Id != submitted.User.Id || !AccountValidation.IsUsername(info.User.Username)
            || info.ExpiresAt <= _clock.GetUtcNow() || submitted.User.EmailVerified && !info.User.EmailVerified)
            throw new InvalidOperationException("账号服务返回了无效的账号资料。");
        var reconciledUser = hasAvatarField ? info.User : info.User with { AvatarId = submitted.User.AvatarId };
        await SetAsync(_serverUrl, new AccountSessionResponse { Region = _region, User = reconciledUser,
            Token = canonical.Token, ExpiresAt = info.ExpiresAt }, CancellationToken.None, expectedConnection: current);
        await SyncLocalAvatarCacheAsync(_region, reconciledUser.Id, reconciledUser.AvatarId, hasAvatarField, CancellationToken.None);
        if (_session is { } latest && latest.Token == canonical.Token && !latest.User.EmailVerified && submitted.User.EmailVerified
            && _connections.GetValueOrDefault(_region)?.AuthenticationRevision == current?.AuthenticationRevision)
            throw new InvalidOperationException("请求已取消。"); // Another writer won even the reconciliation; do not claim success.
    }
}
