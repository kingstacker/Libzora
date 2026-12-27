using System.Net.Http.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    // Submit only the edited role: an edit on one device cannot replace a different role.
    public async Task<AccountStatus> UpdateCompanionNameAsync(string role, string? name,
        AccountChangeScope scope, CancellationToken token = default)
    {
        if (!CompanionNames.IsRole(role)) throw new ArgumentException("没有找到匹配项", nameof(role));
        var canonical = CompanionNames.Normalize(name);
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            await RefreshMutationConnectionAsync(token);
            RequireAccountScope(scope);
            var session = _session ?? throw new InvalidOperationException("请先登录当前区域的账号。");
            token.ThrowIfCancellationRequested();
            var connection = _connections.GetValueOrDefault(_region);
            using var request = Request(HttpMethod.Post, _serverUrl, "companion-name", session.Token);
            request.Content = JsonContent.Create(new AccountCompanionNameUpdate(role, canonical),
                AccountJsonContext.Default.AccountCompanionNameUpdate);
            using var response = await SendAsync(request, CancellationToken.None);
            // Never pretend a local write synced, including when an old server lacks the route.
            await EnsureAccountChangeSuccessAsync(response, CancellationToken.None);
            var user = await ReadAsync(response, AccountJsonContext.Default.AccountUser, CancellationToken.None);
            if (user.Id != session.User.Id || !AccountValidation.IsUsername(user.Username)
                || !CompanionNames.Valid(user.CompanionNames) || user.CompanionNames!.GetValueOrDefault(role) != canonical)
                throw new InvalidOperationException("账号服务返回了无效的账号资料。");
            await PersistVerifiedUserAsync(new AccountSessionResponse { Region = _region, User = user,
                Token = session.Token, ExpiresAt = session.ExpiresAt }, connection);
            RequireAccountScope(scope);
            return Status();
        }
        finally { _gate.Release(); }
    }
}
