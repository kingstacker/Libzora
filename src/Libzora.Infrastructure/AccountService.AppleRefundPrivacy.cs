using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed record AppleRefundConsumptionConsent(
    [property: JsonRequired] bool Available,
    [property: JsonRequired] bool Consented,
    [property: JsonRequired] int PolicyVersion);

internal sealed record AppleRefundConsumptionConsentChange(bool Consented, int PolicyVersion);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(AppleRefundConsumptionConsent))]
[JsonSerializable(typeof(AppleRefundConsumptionConsentChange))]
internal sealed partial class AppleRefundPrivacyJsonContext : JsonSerializerContext;

public sealed partial class AccountService
{
    public const int AppleRefundConsumptionPolicyVersion = 2;
    private const string AppleRefundPrivacyRoute = "privacy/apple-refund-consumption";
    private static readonly Lazy<HttpClient> AppleRefundPrivacyHttp = new(() =>
        new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(15) });

    public async Task<AppleRefundConsumptionConsent> ReadAppleRefundConsentAsync(AccountChangeScope scope,
        CancellationToken token = default) =>
        await AppleRefundConsentAsync(scope, null, AppleRefundConsumptionPolicyVersion, token);

    public async Task<AppleRefundConsumptionConsent> SetAppleRefundConsentAsync(AccountChangeScope scope,
        bool consented, int displayedPolicyVersion, CancellationToken token = default) =>
        await AppleRefundConsentAsync(scope, consented, displayedPolicyVersion, token);

    private async Task<AppleRefundConsumptionConsent> AppleRefundConsentAsync(AccountChangeScope scope,
        bool? consented, int policyVersion, CancellationToken token)
    {
        if (scope.Region != AccountRegion.International || policyVersion != AppleRefundConsumptionPolicyVersion)
            throw new InvalidOperationException(UiText.Get("请求已取消。"));

        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            RequireStoreKitScope(scope);
            // Do not negotiate this privacy contract with retired QA or user-selected account services.
            var authority = FullBeta ? AccountServerEndpoints.AppleStoreKitSandboxServerUrl
                : AccountServerEndpoints.Resolve(AccountRegion.International, environmentOverride: null);
            if (!string.Equals(_serverUrl, authority, StringComparison.Ordinal))
                throw new InvalidOperationException(UiText.Get("请求已取消。"));

            using var request = Request(consented is null ? HttpMethod.Get : HttpMethod.Put,
                _serverUrl, AppleRefundPrivacyRoute, _session!.Token);
            if (consented is bool decision)
                request.Content = JsonContent.Create(new AppleRefundConsumptionConsentChange(decision, policyVersion),
                    AppleRefundPrivacyJsonContext.Default.AppleRefundConsumptionConsentChange);

            // The account gate pins the session for this request. The transport never automatically
            // resends a write, follows redirects, or accepts a Beta reply without its route marker.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = FullBeta
                ? await SendControlAsync(request, deadline.Token)
                : await (_ownsHttp ? AppleRefundPrivacyHttp.Value : _http)
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode == HttpStatusCode.NotFound && consented is null)
                return new(false, false, policyVersion);
            await EnsureAccountChangeSuccessAsync(response, deadline.Token);
            RequireStoreKitScope(scope);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new InvalidOperationException(UiText.Get("账号服务返回了无效的响应。"));
            var result = await ReadAsync(response, AppleRefundPrivacyJsonContext.Default.AppleRefundConsumptionConsent,
                deadline.Token, maximumBytes: 4096);
            RequireStoreKitScope(scope);
            if (result.PolicyVersion != policyVersion
                || consented is bool expected && (result.Consented != expected || expected && !result.Available))
                throw new InvalidOperationException(UiText.Get("账号服务返回了无效的响应。"));
            return result;
        }
        catch (HttpRequestException)
        { throw new InvalidOperationException(UiText.Get("无法连接账号服务，请检查服务地址和网络。")); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new InvalidOperationException(UiText.Get("账号服务连接超时，请稍后重试。")); }
        finally { _gate.Release(); }
    }
}
