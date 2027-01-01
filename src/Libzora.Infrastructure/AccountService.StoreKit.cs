using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    // Synchronous observers run under the session lock: invalidate active operations only.
    // Do not call back into AccountService here or defer revocation until a second network request.
    public event Action<AccountStatus, AccountMembership>? StoreKitMembershipVerified;

    public async Task<StoreKitConfiguration> GetStoreKitConfigurationAsync(AccountChangeScope scope,
        CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            RequireStoreKitScope(scope);
            return await ReadStoreKitConfigurationAsync(token);
        }
        finally { _gate.Release(); }
    }

    // Revalidate the exact session and server-selected product under the same lock as the POST.
    // The server fetches and verifies Apple's transaction; never submit a local grant or price.
    public async Task<AccountMembership> VerifyStoreKitTransactionAsync(AccountChangeScope scope,
        string productId, string transactionId, CancellationToken token = default, string? storeKitEnvironment = null)
    {
        if (_productionAccounts && storeKitEnvironment != "production"
            || (_appleStoreKitSandbox || FullBeta) && storeKitEnvironment != "sandbox")
            throw new InvalidOperationException("请求已取消。");
        if (!ulong.TryParse(transactionId, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            || id == 0 || id.ToString(CultureInfo.InvariantCulture) != transactionId)
            throw new ArgumentException("请求已取消。");
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            RequireStoreKitScope(scope);
            var config = await ReadStoreKitConfigurationAsync(token);
            if (!config.Enabled || config.ProductId != productId) throw new InvalidOperationException("请求已取消。");

            using var request = Request(HttpMethod.Post, _serverUrl, "storekit/transactions", _session!.Token);
            request.Content = JsonContent.Create(new StoreKitTransactionRequest(transactionId),
                AccountJsonContext.Default.StoreKitTransactionRequest);
            using var response = await SendAsync(request, token);
            await EnsureMemberSuccessAsync(response, token);
            var member = await ReadAsync(response, AccountJsonContext.Default.AccountMembership, token);
            if (response.StatusCode != HttpStatusCode.OK || member.AccountId != scope.AccountId
                || member.Region != scope.Region || member.Tier is not ("free" or "trial" or "pro" or "lifetime")
                || (member.Tier == "lifetime" && !member.HasLifetimeFeatures)
                || ((member.AppleStoreKitLifetime || member.ManualLifetime) && member.Tier != "lifetime"))
                throw new InvalidOperationException("账号服务返回了无效的会员或设备状态。");
            // Ignore any similarly named JSON fields. Only the exact transaction's
            // authenticated response headers can certify delivery/revocation.
            var receiptId = response.Headers.TryGetValues("X-Libzora-StoreKit-Transaction-Id", out var ids)
                ? ids.ToArray() : [];
            var receiptState = response.Headers.TryGetValues("X-Libzora-StoreKit-Transaction-State", out var states)
                ? states.ToArray() : [];
            if (receiptId.Length != 0 || receiptState.Length != 0)
            {
                if (receiptId is not [var confirmed] || confirmed != transactionId
                    || receiptState is not ["active" or "revoked"])
                    throw new InvalidDataException("Invalid StoreKit transaction acknowledgement.");
                member = member with { StoreKitTransactionId = transactionId,
                    StoreKitTransactionRevoked = receiptState[0] == "revoked" };
            }
            else member = member with { StoreKitTransactionId = null, StoreKitTransactionRevoked = null };
            // StoreKit may invalidate a cached grant, but cannot issue a device proof.
            if (member.StoreKitTransactionRevoked == true || !member.HasLifetimeFeatures || member.Tier != "lifetime")
                _personalSync.Clear();
            StoreKitMembershipVerified?.Invoke(Status(), member);
            return member;
        }
        finally { _gate.Release(); }
    }

    private void RequireStoreKitScope(AccountChangeScope scope)
    {
        if (scope?.SessionGeneration is null || scope.AccountId == Guid.Empty || !MatchesAccountScope(scope)
            // Dedicated R2 QA accounts/service never exchange Apple transactions.
            // Old Apple sandbox tests are separate, explicit development builds.
            || (IsOfficialCloudSandbox && !FullBeta) || !string.Equals(_serverUrl, DefaultEndpoint(scope.Region), StringComparison.Ordinal)
            || !AllowsAccountEndpoint(scope.Region, AccountValidation.ServerUri(_serverUrl))
            || Status().RequiresDataRestart) throw new InvalidOperationException("请求已取消。");
    }

    private async Task<StoreKitConfiguration> ReadStoreKitConfigurationAsync(CancellationToken token)
    {
        using var request = Request(HttpMethod.Get, _serverUrl, "storekit", _session!.Token);
        using var response = await SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return new(false, null, null);
        await EnsureMemberSuccessAsync(response, token);
        var config = await ReadAsync(response, AccountJsonContext.Default.StoreKitConfiguration, token);
        if (response.StatusCode != HttpStatusCode.OK || !config.Enabled || config.AppAccountToken != _session!.User.Id
            || config.ProductId is not { Length: > 0 and <= 100 } sku
            || !sku.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            return new(false, null, null);
        return config with { ClientEnvironment = StoreKitClientEnvironment() };
    }

    private string? StoreKitClientEnvironment()
    {
        if (_productionAccounts || _serverUrl == OfficialCloudEndpoints.Control(sandbox: false))
            return "production";
        if (_serverUrl == OfficialCloudEndpoints.Control(sandbox: true))
            return "sandbox"; // Both Full Beta and the legacy Apple-only sandbox.
#if DEBUG
        // Only an explicitly configured Debug verifier can receive an Xcode
        // fixture. Neither first-party production nor R2 QA accepts it.
        return "xcode";
#else
        return null;
#endif
    }
}
