using System.Net.Http.Headers;
using System.Text.Json.Serialization.Metadata;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    internal async Task RequireOfficialCloudUploadScopeAsync(AccountChangeScope scope, Uri accountOrigin, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            if (!CanSendOfficialCloudUpload(scope, accountOrigin))
                throw new SyncAuthExpiredException("Official cloud upload account changed or expired.");
        }
        finally { _gate.Release(); }
    }

    internal async Task<HttpResponseMessage> SendOfficialCloudUploadControlAsync(
        AccountChangeScope scope, Uri accountOrigin, HttpMethod method, string route, HttpContent? content, CancellationToken token, string? ifMatch = null,
        bool retentionExport = false, Guid? retainedExportId = null, long? syncGeneration = null)
    {
        if (retainedExportId is not null && (!retentionExport || retainedExportId == Guid.Empty))
            throw new InvalidOperationException("Invalid export authorization.");
        using var request = new HttpRequestMessage(method, new Uri(accountOrigin, "api/cloud-sync/" + route)) { Content = content };
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            if (!CanSendOfficialCloudUpload(scope, accountOrigin))
                throw new SyncAuthExpiredException("Official cloud upload account changed or expired.");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session!.Token);
            request.Headers.Add("X-Libzora-Region", "international");
            if (method == HttpMethod.Get && route.StartsWith("object?key=", StringComparison.Ordinal))
                request.Headers.Add("X-Libzora-Download-Metering", "1");
            if (retentionExport)
            {
                if (!(method == HttpMethod.Get || method == HttpMethod.Head) || content is not null
                    || !(route.StartsWith("object?key=", StringComparison.Ordinal)
                        || route.StartsWith("objects?prefix=", StringComparison.Ordinal)))
                    throw new InvalidOperationException("Invalid read-only cloud operation.");
                request.Headers.Add("X-Libzora-Retention-Export", "1");
                if (retainedExportId is { } id) request.Headers.Add("X-Libzora-Retention-Export-Id", id.ToString("D"));
            }
            if (syncGeneration is { } generation)
            {
                if (generation < 0) throw new InvalidOperationException("Invalid cloud generation.");
                request.Headers.Add("X-Libzora-Sync-Generation", generation.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            if (ifMatch is not null) request.Headers.IfMatch.ParseAdd(ifMatch);
        }
        finally { _gate.Release(); }

        // AccountService owns a non-redirecting HTTP handler. Never use this client for the Worker.
        HttpResponseMessage response;
        try { response = await SendControlAsync(request, token); }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException(UiText.Get("官方云连接超时，请检查网络或代理设置后重试。"), ex);
        }
        try
        {
            await RequireOfficialCloudUploadScopeAsync(scope, accountOrigin, token);
            return response;
        }
        catch { response.Dispose(); throw; }
    }

    private bool CanSendOfficialCloudUpload(AccountChangeScope scope, Uri accountOrigin) =>
        !_appleStoreKitSandbox && (!FullBeta || _officialCloudProductSandbox)
        && scope is { Region: AccountRegion.International, AccountId: var accountId, SessionGeneration: not null }
        && accountId != Guid.Empty && _region == AccountRegion.International
        && (_dataRegion is null || _dataRegion == AccountRegion.International)
        && accountOrigin.Scheme == Uri.UriSchemeHttps && AccountValidation.ServerUri(_serverUrl) == accountOrigin
        && AllowsAccountEndpoint(_region, accountOrigin)
        && (IsOfficialCloudSandbox
            ? accountOrigin.AbsoluteUri == OfficialCloudEndpoints.Control(sandbox: true) + "/"
            : accountOrigin.AbsoluteUri == OfficialCloudEndpoints.Control(sandbox: false) + "/"
              || !_officialCloudProduct && accountOrigin.AbsoluteUri == OfficialCloudEndpoints.Control(sandbox: true) + "/")
        && _session?.ExpiresAt > _clock.GetUtcNow() && MatchesAccountScope(scope);

    internal static Task<T> ReadOfficialCloudUploadControlAsync<T>(HttpResponseMessage reply, JsonTypeInfo<T> metadata, CancellationToken token) =>
        ReadAsync(reply, metadata, token, maximumBytes: 16 * 1024);

    private bool CanOpenProfileEvents(AccountChangeScope scope, Uri origin) =>
        scope.SessionGeneration is not null && MatchesAccountScope(scope)
        && _session?.ExpiresAt > _clock.GetUtcNow() && (_dataRegion is null || _dataRegion == scope.Region)
        && AccountValidation.ServerUri(_serverUrl) == origin && AllowsAccountEndpoint(scope.Region, origin)
        && (origin.Scheme == "https" || !_enforceRegionalAvailability && AccountValidation.IsAllowedPlainHttpHost(origin));

    internal async Task<HttpResponseMessage> OpenOfficialCloudEventsAsync(
        AccountChangeScope scope, Uri accountOrigin, CancellationToken token, bool profileOnly = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(accountOrigin, profileOnly ? "api/accounts/profile-events" : "api/cloud-sync/events"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            if (profileOnly ? !CanOpenProfileEvents(scope, accountOrigin) : !CanSendOfficialCloudUpload(scope, accountOrigin))
                throw new SyncAuthExpiredException("Official cloud events account changed or expired.");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session!.Token);
            request.Headers.Add("X-Libzora-Region", AccountRegions.Slug(scope.Region));
            if (profileOnly && IsOfficialCloudSandbox && !FullBeta) request.Headers.Add("X-Libzora-Official-Cloud-QA", "1");
        }
        finally { _gate.Release(); }

        if (FullBeta)
        {
            await EnsureBetaRouteVerifiedAsync(token);
            request.Headers.Remove(BetaHeader);
            request.Headers.Add(BetaHeader, "1");
        }

        // Use a dedicated infinite-timeout streaming client when AccountService owns its HTTP handler.
        using var streamClient = _ownsHttp ? OfficialCloudHttpPool.For(this).Events() : null;
        var client = streamClient ?? _http;
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        try
        {
            if (FullBeta && !IsBetaResponse(response))
            {
                Volatile.Write(ref _betaRouteVerified, 0);
                throw new HttpRequestException("Unexpected Beta response.");
            }
            if (profileOnly)
            {
                await _gate.WaitAsync(token);
                try { if (!CanOpenProfileEvents(scope, accountOrigin)) throw new OperationCanceledException("Profile scope changed."); }
                finally { _gate.Release(); }
            }
            else await RequireOfficialCloudUploadScopeAsync(scope, accountOrigin, token);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}
