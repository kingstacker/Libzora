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
    private const long FullBetaCloudQuotaBytes = 500_000_000;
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

    private readonly InFlightQuery<AccountChangeScope, OfficialCloudStorageStatus> _cloudReads = new();
    private sealed record CloudTransportProof(AccountChangeScope Scope, long MaxBytes, DateTimeOffset ExpiresAt);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<OfficialCloudStorageStatus, CloudTransportProof> _cloudProofs = new();

    internal bool TryGetCloudTransportProof(OfficialCloudStorageStatus status, out AccountChangeScope scope,
        out long maxBytes, out DateTimeOffset expires)
    {
        if (_cloudProofs.TryGetValue(status, out var proof))
        { scope = proof.Scope; maxBytes = proof.MaxBytes; expires = proof.ExpiresAt; return true; }
        scope = null!; maxBytes = 0; expires = default; return false;
    }

    public async Task<OfficialCloudStorageStatus> GetOfficialCloudStorageAsync(AccountChangeScope? expectedScope, CancellationToken token)
    {
        if (_appleStoreKitSandbox) return CloudNotApplicable;
        var initial = await GetStatusAsync(cancellationToken: token);
        var scope = new AccountChangeScope(initial.User?.Id ?? Guid.Empty, initial.Region, initial.ServerUrl, initial.SessionGeneration);
        if (!initial.IsLoggedIn || expectedScope is not null && (scope.AccountId != expectedScope.AccountId
            || scope.Region != expectedScope.Region || scope.ServerUrl != expectedScope.ServerUrl
            || expectedScope.SessionGeneration is { } generation && generation != scope.SessionGeneration)) return CloudNotApplicable;
        var result = await _cloudReads.RunAsync(scope, ct => ReadOfficialCloudStorageAsync(scope, ct), token);
        var current = await GetStatusAsync(cancellationToken: token);
        return current.IsLoggedIn && current.User?.Id == scope.AccountId && current.Region == scope.Region
            && current.ServerUrl == scope.ServerUrl && current.SessionGeneration == scope.SessionGeneration
            ? result : CloudNotApplicable;
    }

    private async Task<OfficialCloudStorageStatus> ReadOfficialCloudStorageAsync(AccountChangeScope? expectedScope, CancellationToken token)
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
            using (var response = await SendControlAsync(request, ct))
            {
                OfficialCloudStorageStatus result;
                if (response.StatusCode == HttpStatusCode.ServiceUnavailable && TryGetHeaderErrorCode(response) == "cloud_disabled")
                    result = new(OfficialCloudStorageState.Disabled);
                else if (!response.IsSuccessStatusCode)
                    result = CloudUnavailable;
                else
                {
                    var wire = await ReadAsync(response, OfficialCloudStorageJsonContext.Default.OfficialCloudStorageReply,
                        ct, maximumBytes: 4096);
                    result = ReadOfficialCloudStatus(wire, _clock.GetUtcNow(),
                        _officialCloudProduct && scope.ServerUrl == OfficialCloudProductOrigin, _officialCloudProductSandbox);
                    if (result.SyncAvailable && result.ExpiresAt is { } end && wire.MaxObjectBytes is { } max)
                        _cloudProofs.Add(result, new(scope, max, end));
                }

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
            legacy = legacy with { SyncOffered = false, UsedBytes = reply.UsedBytes!.Value };
        }
        Guid? reminder = null;
        if (reply.CloudDataStatus == "readonly" && reply.RetentionNotice is { } notice && notice.Id != Guid.Empty
            && (days == 7 ? notice.Day is 0 or 5 or 6 : notice.Day is 0 or 23 or 29)
            && notice.DueAt - end == TimeSpan.FromDays(notice.Day) && notice.DueAt <= now && now < cutoff)
            reminder = notice.Id;
        return legacy with { Retention = new(reply.MembershipType!, end, days, cutoff, reply.CloudDataStatus,
            reply.DeletedAt, reminder) };
    }

    internal async Task<DateTimeOffset> RequireCloudReadWindowAsync(AccountChangeScope scope, CancellationToken token) =>
        (await ReadCloudExportWindowAsync(scope, token)).EndsAt;

    /// Current authenticated read window used to reconfirm native sharing.
    public async Task<(DateTimeOffset EndsAt, bool RetentionOnly)> GetCurrentOfficialCloudExportWindowAsync(
        AccountChangeScope scope, CancellationToken token)
    {
        var window = await ReadCloudExportWindowAsync(scope, token);
        return (window.EndsAt, window.RetentionOnly);
    }

    internal async Task<CloudExportWindow> ReadCloudExportWindowAsync(AccountChangeScope scope, CancellationToken token)
    {
        var status = await GetOfficialCloudStorageAsync(scope, token);
        var now = _clock.GetUtcNow();
        if (status.Retention is { } window && window.MayRead(now)) return new(window.RetentionExpiresAt, RetentionOnly: true);
        // Only the existing invited Beta export supports active accounts and pre-policy servers.
        if (FullBeta && OfficialCloudUsesSandbox && status.State is OfficialCloudStorageState.Available or OfficialCloudStorageState.Expired
            && status.Retention is null or { CloudDataStatus: "active" })
        {
            var beta = await GetBetaAccessAsync(scope, token);
            if (beta.MayExport(_clock.GetUtcNow())) return new(beta.BetaExportUntil!.Value,
                RetentionOnly: beta.BetaState == "read_only");
        }
        throw new SyncAuthExpiredException("Cloud export unavailable.");
    }

    private static OfficialCloudStorageStatus ReadQuota(OfficialCloudStorageReply reply, DateTimeOffset now,
        bool allowProduct, bool sandbox)
    {
        var trialEnabled = reply.TrialEnabled == true;
        var trialOffer = allowProduct && trialEnabled && reply.TrialOfferQuotaBytes is > 0 &&
            (!sandbox || reply.TrialOfferQuotaBytes <= FullBetaCloudQuotaBytes) ? reply.TrialOfferQuotaBytes : null;
        var configuredQuotas = allowProduct && reply.PaidPlanQuotas is { Count: 2 } limits &&
            limits.TryGetValue("cloud", out var basic) && limits.TryGetValue("cloud_plus", out var plus) &&
            basic > 0 && plus > 0 && (!sandbox || basic <= FullBetaCloudQuotaBytes && plus <= FullBetaCloudQuotaBytes)
                ? new Dictionary<string, long> { ["cloud"] = basic, ["cloud_plus"] = plus } : null;
        var offered = allowProduct && OfficialCloudEndpoints.SupportsWorker(reply.UploadEnabled, reply.UploadTransport,
            reply.UploadHost, reply.MaxObjectBytes, sandbox);
        var inBillingRetry = allowProduct && reply.HasHistory == true
            && reply.SubscriptionInBillingRetry is { ValueKind: JsonValueKind.True };
        if (reply.QuotaBytes == 0)
        {
            if (reply.Plan is not null || reply.ExpiresAt is not null) return CloudUnavailable;
            return new(reply.HasHistory == true ? OfficialCloudStorageState.Expired : OfficialCloudStorageState.NotEnrolled,
                TrialEnabled: trialEnabled, SyncOffered: offered,
                TrialOfferQuotaBytes: trialOffer, PaidPlanQuotas: configuredQuotas,
                SubscriptionInBillingRetry: reply.HasHistory == true && inBillingRetry);
        }

        if (string.IsNullOrWhiteSpace(reply.Plan) || reply.ExpiresAt is not { } expiry) return CloudUnavailable;
        if (expiry <= now) return new(OfficialCloudStorageState.Expired, TrialEnabled: trialEnabled, SyncOffered: offered,
                TrialOfferQuotaBytes: trialOffer, PaidPlanQuotas: configuredQuotas,
                SubscriptionInBillingRetry: inBillingRetry);
        // Unknown future tiers may still report quota, but do not label them with network-supplied copy.
        var plan = reply.Plan is "trial" or "cloud" or "cloud_plus" ? reply.Plan : null;
        // The quota may have been granted manually and cannot prove a subscription.
        // Only explicit evidence from the canonical environment may certify the
        // effective entitlement, and it does not grant local sync privileges.
        string? subscriptionSource = null;
        bool? subscriptionAutoRenew = null;
        var subscriptionInGracePeriod = false;
        if (allowProduct && reply.HasHistory == true && plan is ("cloud" or "cloud_plus")
            && reply.SubscriptionSource is { ValueKind: JsonValueKind.String } source)
        {
            subscriptionSource = source.GetString() switch
            {
                "app_store_sandbox" when sandbox => "app_store_sandbox",
                "app_store" when !sandbox => "app_store",
                _ => null
            };
            if (subscriptionSource is not null)
            {
                if (reply.SubscriptionAutoRenew is { ValueKind: JsonValueKind.True or JsonValueKind.False } autoRenew)
                    subscriptionAutoRenew = autoRenew.GetBoolean();
                if (reply.SubscriptionInGracePeriod is { ValueKind: JsonValueKind.True })
                    subscriptionInGracePeriod = true;
            }
        }
        // Additive, optional and display-only. A malformed future field must
        // not deny the already-confirmed current plan or appear in Production.
        DateTimeOffset? pendingUpgradeUntil = null;
        if (subscriptionSource == "app_store_sandbox" && plan == "cloud"
            && reply.PendingUpgradePlan is { ValueKind: JsonValueKind.String } target && target.GetString() == "cloud_plus"
            && reply.PendingUpgradeExpiresAt is { ValueKind: JsonValueKind.String } term
            && term.TryGetDateTimeOffset(out var deadline) && deadline.Offset == TimeSpan.Zero
            && deadline > now && deadline <= now.AddMinutes(20))
            pendingUpgradeUntil = deadline;
        return new(OfficialCloudStorageState.Available, reply.QuotaBytes!.Value,
            reply.UsedBytes!.Value, reply.PendingBytes!.Value, expiry, plan, trialEnabled, offered,
            SubscriptionSource: subscriptionSource, TrialOfferQuotaBytes: trialOffer, PaidPlanQuotas: configuredQuotas,
            PendingUpgradeExpiresAt: pendingUpgradeUntil, SubscriptionAutoRenew: subscriptionAutoRenew,
            SubscriptionInGracePeriod: subscriptionInGracePeriod, MaxObjectBytes: offered ? reply.MaxObjectBytes : null);
    }
}

// Nullable required numeric fields guard against mistaking an incompatible reply for no membership.
internal sealed record OfficialCloudStorageReply(
    int? Version, string? Plan, long? QuotaBytes, long? UsedBytes, long? PendingBytes, DateTimeOffset? ExpiresAt,
    bool? HasHistory, bool? TrialEnabled = null, bool? UploadEnabled = null, string? UploadTransport = null,
    string? UploadHost = null, long? MaxObjectBytes = null, string? MembershipType = null,
    DateTimeOffset? MembershipExpiresAt = null, int? RetentionDays = null, DateTimeOffset? RetentionExpiresAt = null,
    string? CloudDataStatus = null, DateTimeOffset? DeletionScheduledAt = null, DateTimeOffset? DeletedAt = null,
    OfficialCloudNoticeReply? RetentionNotice = null, JsonElement? SubscriptionSource = null,
    long? TrialOfferQuotaBytes = null, Dictionary<string, long>? PaidPlanQuotas = null,
    JsonElement? PendingUpgradePlan = null, JsonElement? PendingUpgradeExpiresAt = null,
    JsonElement? SubscriptionAutoRenew = null, JsonElement? SubscriptionInGracePeriod = null,
    JsonElement? SubscriptionInBillingRetry = null);

internal sealed record OfficialCloudNoticeReply(Guid Id, int Day, DateTimeOffset DueAt);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(OfficialCloudStorageReply))]
internal sealed partial class OfficialCloudStorageJsonContext : JsonSerializerContext;
