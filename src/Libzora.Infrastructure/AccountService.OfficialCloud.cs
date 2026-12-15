using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    // A scoped server-observed downgrade can revoke a local cache immediately.
    // Called under the session lock; observers must not re-enter AccountService.
    public event Action<AccountChangeScope, OfficialCloudStorageStatus>? OfficialCloudChecked;
    private static readonly OfficialCloudStorageStatus CloudNotApplicable = new(OfficialCloudStorageState.NotApplicable);
    private static readonly OfficialCloudStorageStatus CloudUnavailable = new(OfficialCloudStorageState.Unavailable);
    internal bool OfficialCloudProductConfigured => _officialCloudProduct;
    internal bool OfficialCloudUsesSandbox => _officialCloudProductSandbox;
    internal string OfficialCloudProductOrigin => OfficialCloudEndpoints.Control(_officialCloudProductSandbox);
    internal bool IsOfficialCloudProductAccount(AccountStatus status) => _officialCloudProduct
        && status is { Region: AccountRegion.International, RequiresDataRestart: false }
        && status.ServerUrl == OfficialCloudProductOrigin;

    /// <summary>Reads server-reported official cloud capacity; does not configure, enable or trigger sync.</summary>
    public Task<OfficialCloudStorageStatus> GetOfficialCloudStorageAsync(CancellationToken token = default) =>
        GetOfficialCloudStorageAsync(expectedScope: null, token);

    public async Task<OfficialCloudStorageStatus> GetOfficialCloudStorageAsync(AccountChangeScope? expectedScope, CancellationToken token)
    {
        if (_appleStoreKitSandbox) return CloudNotApplicable;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var ct = deadline.Token;
        try
        {
            AccountChangeScope scope;
            HttpRequestMessage request;
            await _gate.WaitAsync(ct);
            try
            {
                await LoadAsync(ct);
                if (_region != AccountRegion.International || (_dataRegion is { } dataRegion && dataRegion != _region)
                    || _session is not { } session
                    || session.ExpiresAt <= _clock.GetUtcNow()
                    || (expectedScope is not null && !MatchesAccountScope(expectedScope)))
                    return CloudNotApplicable;
                scope = new(session.User.Id, _region, _serverUrl, _sessionGeneration);

                if (_officialCloudProduct && scope.ServerUrl != OfficialCloudProductOrigin) return CloudNotApplicable;
                var endpoint = AccountValidation.ServerUri(_serverUrl);
                if ((_enforceRegionalAvailability && endpoint.Scheme != Uri.UriSchemeHttps)
                    || !AllowsAccountEndpoint(_region, endpoint))
                    return CloudUnavailable;
                request = new(HttpMethod.Get, new Uri(endpoint, "api/cloud-sync/status"));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
                request.Headers.Add("X-Libzora-Region", AccountRegions.Slug(_region));
                request.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue(UiText.CurrentLanguage));
            }
            finally { _gate.Release(); }

            // Do not hold the account lock over I/O or send through the CAPTCHA retry flow.
            // The read does not mutate membership/session even if an old endpoint is misconfigured.
            using (request)
            using (var response = await SendCloudControlAsync(scope, request, ct, token))
            {
                OfficialCloudStorageStatus result;
                if (response.StatusCode == HttpStatusCode.ServiceUnavailable && TryGetHeaderErrorCode(response) == "cloud_disabled")
                    result = new(OfficialCloudStorageState.Disabled);
                else if (!response.IsSuccessStatusCode)
                    result = CloudUnavailable;
                else
                    result = ReadOfficialCloudStatus(
                        await ReadAsync(response, OfficialCloudStorageJsonContext.Default.OfficialCloudStorageReply,
                            ct, maximumBytes: 4096), _clock.GetUtcNow(),
                        _officialCloudProduct && scope.ServerUrl == OfficialCloudProductOrigin, _officialCloudProductSandbox);

                await _gate.WaitAsync(ct);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (!MatchesAccountScope(scope) || _session is null || _session.ExpiresAt <= _clock.GetUtcNow())
                        return CloudNotApplicable;
                    if (result.State is OfficialCloudStorageState.Expired or OfficialCloudStorageState.NotEnrolled
                        or OfficialCloudStorageState.Available)
                        OfficialCloudChecked?.Invoke(scope, result);
                    return result;
                }
                finally { _gate.Release(); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is InvalidOperationException or HttpRequestException or ArgumentException
            or JsonException or IOException or OperationCanceledException) { return CloudUnavailable; }
    }

    private static OfficialCloudStorageStatus ReadOfficialCloudStatus(OfficialCloudStorageReply reply, DateTimeOffset now,
        bool allowProduct, bool sandbox)
    {
        if (reply is not { Version: 1, QuotaBytes: >= 0, UsedBytes: >= 0, PendingBytes: >= 0, HasHistory: not null })
            return CloudUnavailable;

        var legacy = ReadQuota(reply, now, allowProduct, sandbox);
        if (reply.CloudDataStatus is null && reply.MembershipType is null && reply.MembershipExpiresAt is null
            && reply.RetentionDays is null && reply.RetentionExpiresAt is null && reply.DeletedAt is null
            && reply.DeletionScheduledAt is null) return legacy; // Pre-retention server.
        var days = reply.MembershipType switch { "trial" => 7, "cloud_subscription" => 30, _ => 0 };
        if (days == 0 || reply.RetentionDays != days || reply.HasHistory != true
            || reply.MembershipExpiresAt is not { } end || reply.RetentionExpiresAt is not { } cutoff
            || cutoff - end != TimeSpan.FromDays(days)
            || reply.CloudDataStatus is not ("active" or "readonly" or "deletion_pending" or "deleted"))
            return CloudUnavailable;
        if (reply.CloudDataStatus == "active")
        {
            if (legacy.State != OfficialCloudStorageState.Available || legacy.ExpiresAt != end
                || (days == 7 ? legacy.Plan != "trial" : legacy.Plan is not ("cloud" or "cloud_plus"))
                || reply.DeletedAt is not null) return CloudUnavailable;
        }
        else
        {
            if (reply.QuotaBytes != 0 || legacy.State != OfficialCloudStorageState.Expired || reply.UploadEnabled == true
                || (reply.CloudDataStatus == "deleted") != (reply.DeletedAt is not null)) return CloudUnavailable;
            legacy = new(OfficialCloudStorageState.Expired);
        }
        Guid? reminder = null;
        if (reply.CloudDataStatus == "readonly" && reply.RetentionNotice is { } notice && notice.Id != Guid.Empty
            && (days == 7 ? notice.Day is 0 or 5 or 6 : notice.Day is 0 or 23 or 29)
            && notice.DueAt - end == TimeSpan.FromDays(notice.Day) && notice.DueAt <= now && now < cutoff)
            reminder = notice.Id;
        return legacy with { Retention = new(reply.MembershipType!, end, days, cutoff, reply.CloudDataStatus,
            reply.DeletedAt, reminder) };
    }

    internal async Task<DateTimeOffset> RequireCloudReadWindowAsync(AccountChangeScope scope, CancellationToken token)
    {
        var status = await GetOfficialCloudStorageAsync(scope, token);
        var now = _clock.GetUtcNow();
        if (status.Retention is { } window && window.MayRead(now)) return window.RetentionExpiresAt;
        // Only the existing invited Beta export supports active accounts and pre-policy servers.
        if (FullBeta && OfficialCloudUsesSandbox && status.State is OfficialCloudStorageState.Available or OfficialCloudStorageState.Expired
            && status.Retention is null or { CloudDataStatus: "active" })
        {
            var beta = await GetBetaAccessAsync(scope, token);
            if (beta.MayExport(_clock.GetUtcNow())) return beta.BetaExportUntil!.Value;
        }
        throw new SyncAuthExpiredException("Cloud export unavailable.");
    }

    private static OfficialCloudStorageStatus ReadQuota(OfficialCloudStorageReply reply, DateTimeOffset now,
        bool allowProduct, bool sandbox)
    {
        var trialEnabled = reply.TrialEnabled == true;
        var offered = allowProduct && OfficialCloudEndpoints.SupportsWorker(reply.UploadEnabled, reply.UploadTransport,
            reply.UploadHost, reply.MaxObjectBytes, sandbox);
        if (reply.QuotaBytes == 0)
        {
            if (reply.Plan is not null || reply.ExpiresAt is not null) return CloudUnavailable;
            return new(reply.HasHistory == true ? OfficialCloudStorageState.Expired : OfficialCloudStorageState.NotEnrolled,
                TrialEnabled: trialEnabled, SyncOffered: offered);
        }

        if (string.IsNullOrWhiteSpace(reply.Plan) || reply.ExpiresAt is not { } expiry) return CloudUnavailable;
        if (expiry <= now) return new(OfficialCloudStorageState.Expired, TrialEnabled: trialEnabled, SyncOffered: offered);
        // Unknown future tiers may still report quota, but do not label them with network-supplied copy.
        var plan = reply.Plan is "trial" or "cloud" or "cloud_plus" ? reply.Plan : null;
        return new(OfficialCloudStorageState.Available, reply.QuotaBytes!.Value,
            reply.UsedBytes!.Value, reply.PendingBytes!.Value, expiry, plan, trialEnabled, offered);
    }
}

// Nullable required numeric fields guard against mistaking an incompatible reply for no membership.
internal sealed record OfficialCloudStorageReply(
    int? Version, string? Plan, long? QuotaBytes, long? UsedBytes, long? PendingBytes, DateTimeOffset? ExpiresAt,
    bool? HasHistory, bool? TrialEnabled = null, bool? UploadEnabled = null, string? UploadTransport = null,
    string? UploadHost = null, long? MaxObjectBytes = null, string? MembershipType = null,
    DateTimeOffset? MembershipExpiresAt = null, int? RetentionDays = null, DateTimeOffset? RetentionExpiresAt = null,
    string? CloudDataStatus = null, DateTimeOffset? DeletionScheduledAt = null, DateTimeOffset? DeletedAt = null,
    OfficialCloudNoticeReply? RetentionNotice = null);

internal sealed record OfficialCloudNoticeReply(Guid Id, int Day, DateTimeOffset DueAt);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(OfficialCloudStorageReply))]
internal sealed partial class OfficialCloudStorageJsonContext : JsonSerializerContext;
