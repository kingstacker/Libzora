using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed record CloudStoreKitProduct(string ProductId, string Plan, long QuotaBytes);
public sealed record CloudStoreKitConfiguration(bool Enabled, CloudStoreKitProduct[] Products, Guid? AppAccountToken,
    string? TransactionEnvironment = null);
public sealed record CloudStoreKitEntitlement(string? Plan, long? QuotaBytes, DateTimeOffset? ExpiresAt, bool? HasHistory, bool NeverExpires = false);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(CloudStoreKitConfiguration))]
[JsonSerializable(typeof(CloudStoreKitEntitlement))]
internal sealed partial class CloudStoreKitJsonContext : JsonSerializerContext;

public sealed partial class AccountService
{
    private static readonly CloudStoreKitConfiguration CloudStoreKitDisabled = new(false, [], null);
    private static readonly CloudStoreKitProduct CloudStoreKitBasic = new(
        "com.kingstacker.libzora.cloud.annual", "cloud", FullBetaCloudQuotaBytes);
    private static readonly CloudStoreKitProduct CloudStoreKitPlus = new(
        "com.kingstacker.libzora.cloud.plus.annual", "cloud_plus", FullBetaCloudQuotaBytes);

    public async Task<CloudStoreKitConfiguration> GetCloudStoreKitConfigurationAsync(AccountChangeScope scope,
        CancellationToken token = default)
    {
        // This feature is not the Pro purchase toggle or production StoreKit integration.
        if (!IsCloudStoreKitBetaRoute(scope)) return CloudStoreKitDisabled;
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            RequireCloudStoreKitScope(scope);
            return await ReadCloudStoreKitUnderGateAsync(scope, token);
        }
        finally { _gate.Release(); }
    }

    public async Task<CloudStoreKitEntitlement> VerifyCloudStoreKitTransactionAsync(AccountChangeScope scope,
        string productId, string transactionId, string environment, CancellationToken token = default)
    {
        if (!IsCloudStoreKitBetaRoute(scope) || environment != "sandbox"
            || productId != CloudStoreKitBasic.ProductId && productId != CloudStoreKitPlus.ProductId
            || !ulong.TryParse(transactionId, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            || id == 0 || id.ToString(CultureInfo.InvariantCulture) != transactionId)
            throw new InvalidOperationException("请求已取消。");

        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            RequireCloudStoreKitScope(scope);
            var capability = await ReadCloudStoreKitUnderGateAsync(scope, token);
            if (!capability.Enabled || !capability.Products.Any(p => p.ProductId == productId))
                throw new AccountApiException("官方云订阅尚未开放。", "cloud_storekit_disabled");

            using var request = Request(HttpMethod.Post, _serverUrl, "storekit/cloud/transactions", _session!.Token);
            // Intent is never a grant. The server fetches and verifies Apple transaction claims independently.
            request.Content = JsonContent.Create(new StoreKitTransactionRequest(transactionId),
                AccountJsonContext.Default.StoreKitTransactionRequest);
            using var response = await SendControlAsync(request, token);
            var error = TryGetHeaderErrorCode(response);
            if (response.StatusCode == HttpStatusCode.Conflict && error == "transaction_account_mismatch")
                throw new AccountApiException("请登录购买时使用的 Libzora 账号和区域。", error);
            if (response.StatusCode == HttpStatusCode.Forbidden && error == "cloud_storekit_disabled")
                throw new AccountApiException("官方云订阅尚未开放。", error);
            await EnsureMemberSuccessAsync(response, token);
            RequireCloudStoreKitScope(scope);
            var state = await ReadAsync(response, CloudStoreKitJsonContext.Default.CloudStoreKitEntitlement,
                token, maximumBytes: 4096);
            RequireCloudStoreKitScope(scope);
            if (response.StatusCode != HttpStatusCode.OK || !ValidCloudStoreKitEntitlement(state))
                throw new InvalidDataException("Invalid cloud subscription acknowledgement.");
            return state;
        }
        finally { _gate.Release(); }
    }

    private bool IsCloudStoreKitBetaRoute(AccountChangeScope? scope) =>
        FullBeta && OfficialCloudProductConfigured && OfficialCloudUsesSandbox
        && scope is { Region: AccountRegion.International, SessionGeneration: not null }
        && scope.ServerUrl == OfficialCloudProductOrigin;

    private void RequireCloudStoreKitScope(AccountChangeScope scope)
    {
        if (!IsCloudStoreKitBetaRoute(scope)
            || !CanSendOfficialCloudUpload(scope, new Uri(OfficialCloudProductOrigin)))
            throw new SyncAuthExpiredException("Cloud subscription session changed.");
    }

    private async Task<CloudStoreKitConfiguration> ReadCloudStoreKitUnderGateAsync(AccountChangeScope scope,
        CancellationToken token)
    {
        RequireCloudStoreKitScope(scope);
        using var request = Request(HttpMethod.Get, _serverUrl, "storekit/cloud", _session!.Token);
        using var response = await SendControlAsync(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return CloudStoreKitDisabled;
        await EnsureMemberSuccessAsync(response, token);
        RequireCloudStoreKitScope(scope);
        var result = await ReadAsync(response, CloudStoreKitJsonContext.Default.CloudStoreKitConfiguration,
            token, maximumBytes: 4096);
        RequireCloudStoreKitScope(scope);
        if (response.StatusCode != HttpStatusCode.OK || !result.Enabled || result.TransactionEnvironment != "sandbox" || result.AppAccountToken != scope.AccountId
            || result.Products is not { Length: 2 } products || !products.Contains(CloudStoreKitBasic)
            || !products.Contains(CloudStoreKitPlus))
            return CloudStoreKitDisabled;
        // Canonical order: a recheck compares offers regardless of JSON order.
        return new(true, [CloudStoreKitBasic, CloudStoreKitPlus], scope.AccountId, "sandbox");
    }

    private static bool ValidCloudStoreKitEntitlement(CloudStoreKitEntitlement state) =>
        state.HasHistory is not null && (state.Plan, state.QuotaBytes, state.ExpiresAt) switch
        {
            (null, 0L, null) => true,
            ("trial" or "cloud" or "cloud_plus", FullBetaCloudQuotaBytes, not null) => state.HasHistory == true,
            ("cloud" or "cloud_plus", FullBetaCloudQuotaBytes, null) when state.NeverExpires => state.HasHistory == true,
            _ => false
        };
}
