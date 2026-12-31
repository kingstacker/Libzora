using System.Net;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    private const string BetaHeader = "X-Libzora-Full-Beta";
    private int _betaRouteVerified;

    private static bool IsBetaResponse(HttpResponseMessage response) =>
        response.Headers.TryGetValues(BetaHeader, out var values) && values.SequenceEqual(["1"]);

    // The old Apple-only and R2-only sandboxes share this host. Probe without
    // credentials before the first real request; reject unmarked replies even
    // after a successful probe. The marker selects a route, not authorization.
    private async Task<HttpResponseMessage> SendRoutedControlAsync(HttpRequestMessage request, CancellationToken token,
        HttpClient? transport = null)
    {
        var client = transport ?? _http;
        // A shared client must never supply routing headers implicitly, including on retries.
        if (client.DefaultRequestHeaders.Contains(BetaHeader) || _http.DefaultRequestHeaders.Contains(BetaHeader)
            || !FullBeta && request.Headers.Contains(BetaHeader))
            throw new HttpRequestException("Unexpected default account route.");
        if (!FullBeta) return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (request.RequestUri is not { IsAbsoluteUri: true } uri || uri.UserInfo != "" || uri.Fragment != ""
            || uri.Scheme != Uri.UriSchemeHttps || request.Headers.Host is not null
            || client.DefaultRequestHeaders.Host is not null || _http.DefaultRequestHeaders.Host is not null
            || _http.DefaultRequestHeaders.Authorization is not null || _http.DefaultRequestHeaders.Contains("Cookie")
            || !request.Headers.TryGetValues("X-Libzora-Region", out var regions)
            || !regions.SequenceEqual(["international"])
            || uri.GetLeftPart(UriPartial.Authority) != AccountServerEndpoints.AppleStoreKitSandboxServerUrl
            || !(uri.AbsolutePath.StartsWith("/api/accounts/", StringComparison.Ordinal)
                || uri.AbsolutePath.StartsWith("/api/cloud-sync/", StringComparison.Ordinal)
                || uri.AbsolutePath == "/api/reader-fonts/downloads")
            || request.Headers.Contains("X-Libzora-Official-Cloud-QA"))
        {
            var error = new HttpRequestException("Unexpected Beta account route.");
            SoftwareLog.ErrorWithoutMessage("account.beta.route", error, ("reason", "unexpected_route"));
            throw error;
        }

        await EnsureBetaRouteVerifiedAsync(token);

        // The CAPTCHA retry copies headers from the first attempt.
        request.Headers.Remove(BetaHeader);
        request.Headers.Add(BetaHeader, "1");
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (IsBetaResponse(response)) return response;
        Volatile.Write(ref _betaRouteVerified, 0);
        var statusCode = response.StatusCode;
        response.Dispose();
        // A response from an unverified route is not a connection failure.
        // Keep only its status, never its content or other headers.
        var markerError = new HttpRequestException(HttpRequestError.InvalidResponse,
            UiText.Get("账号服务暂时不可用，请稍后重试。"), statusCode: statusCode);
        SoftwareLog.ErrorWithoutMessage("account.beta.response", markerError,
            ("status", (int)statusCode),
            ("reason", "missing_marker"));
        throw markerError;
    }

    private async Task EnsureBetaRouteVerifiedAsync(CancellationToken token)
    {
        if (Volatile.Read(ref _betaRouteVerified) != 0) return;
        using var probe = new HttpRequestMessage(HttpMethod.Get,
            AccountServerEndpoints.AppleStoreKitSandboxServerUrl + "/api/accounts/full-beta");
        probe.Headers.Add("X-Libzora-Region", "international");
        probe.Headers.Add(BetaHeader, "1");
        using var result = await _http.SendAsync(probe, HttpCompletionOption.ResponseHeadersRead, token);
        if (IsBetaResponse(result)) CheckMaintenance(result, new Uri(AccountServerEndpoints.AppleStoreKitSandboxServerUrl), "international");
        if (result.StatusCode != HttpStatusCode.NoContent || !IsBetaResponse(result))
        {
            var error = new HttpRequestException(HttpRequestError.InvalidResponse,
                UiText.Get("账号服务暂时不可用，请稍后重试。"), statusCode: result.StatusCode);
            SoftwareLog.ErrorWithoutMessage("account.beta.probe", error,
                ("status", (int)result.StatusCode),
                ("marker", IsBetaResponse(result)));
            throw error;
        }
        Volatile.Write(ref _betaRouteVerified, 1);
    }
}
