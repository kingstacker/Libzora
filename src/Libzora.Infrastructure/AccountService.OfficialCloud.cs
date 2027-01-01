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
    private const long FullBetaCloudQuotaBytes = 1_000_000_000;
    private const long InvitedBetaOfferBytes = 5_000_000_000;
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
    private sealed record CloudTransportProof(
        AccountChangeScope Scope,
        long MaxBytes,
        DateTimeOffset ExpiresAt,
        IReadOnlyList<OfficialCloudPrefetchedSnapshot>? DeviceSnapshots = null);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<OfficialCloudStorageStatus, CloudTransportProof> _cloudProofs = new();

    internal bool TryGetCloudTransportProof(OfficialCloudStorageStatus status, out AccountChangeScope scope,
        out long maxBytes, out DateTimeOffset expires)
    {
        if (_cloudProofs.TryGetValue(status, out var proof))
        { scope = proof.Scope; maxBytes = proof.MaxBytes; expires = proof.ExpiresAt; return true; }
        scope = null!; maxBytes = 0; expires = default; return false;
    }

    internal bool TryGetCloudPrefetchedSnapshots(OfficialCloudStorageStatus status,
        out IReadOnlyList<OfficialCloudPrefetchedSnapshot> snapshots)
    {
        if (_cloudProofs.TryGetValue(status, out var proof) && proof.DeviceSnapshots is { } list)
        {
            snapshots = list;
            return true;
        }
        snapshots = [];
        return false;
    }

    public Task<OfficialCloudStorageStatus> GetOfficialCloudStorageAsync(AccountChangeScope? expectedScope, CancellationToken token) =>
        GetOfficialCloudStorageAsync(expectedScope, token, includeDeviceSnapshots: false, syncGeneration: null, excludeReadDeviceId: null);

    internal async Task<OfficialCloudStorageStatus> GetOfficialCloudStorageAsync(
        AccountChangeScope? expectedScope,
        CancellationToken token,
        bool includeDeviceSnapshots,
        long? syncGeneration = null,
        string? excludeReadDeviceId = null)
    {
        if (_appleStoreKitSandbox) return CloudNotApplicable;
        var initial = await GetStatusAsync(cancellationToken: token);
        var scope = new AccountChangeScope(initial.User?.Id ?? Guid.Empty, initial.Region, initial.ServerUrl, initial.SessionGeneration);
        if (!initial.IsLoggedIn || expectedScope is not null && (scope.AccountId != expectedScope.AccountId
            || scope.Region != expectedScope.Region || scope.ServerUrl != expectedScope.ServerUrl
            || expectedScope.SessionGeneration is { } generation && generation != scope.SessionGeneration)) return CloudNotApplicable;
        var result = includeDeviceSnapshots
            ? await ReadOfficialCloudStorageAsync(scope, token, includeDeviceSnapshots: true, syncGeneration, excludeReadDeviceId)
            : await _cloudReads.RunAsync(scope, ct => ReadOfficialCloudStorageAsync(scope, ct), token);
        var current = await GetStatusAsync(cancellationToken: token);
        return current.IsLoggedIn && current.User?.Id == scope.AccountId && current.Region == scope.Region
            && current.ServerUrl == scope.ServerUrl && current.SessionGeneration == scope.SessionGeneration
            ? result : CloudNotApplicable;
    }

    private async Task<OfficialCloudStorageStatus> ReadOfficialCloudStorageAsync(
        AccountChangeScope? expectedScope,
        CancellationToken token,
        bool includeDeviceSnapshots = false,
        long? syncGeneration = null,
        string? excludeReadDeviceId = null)
    {
        if (_appleStoreKitSandbox) return CloudNotApplicable;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var ct = deadline.Token;
        try
        {
            AccountChangeScope scope;
            DateTimeOffset sessionExpiresAt;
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
                sessionExpiresAt = session.ExpiresAt;

                if (_officialCloudProduct && scope.ServerUrl != OfficialCloudProductOrigin) return CloudNotApplicable;
                var endpoint = AccountValidation.ServerUri(_serverUrl);
                if ((_enforceRegionalAvailability && endpoint.Scheme != Uri.UriSchemeHttps)
                    || !AllowsAccountEndpoint(_region, endpoint))
                    return CloudUnavailable;
                var statusRoute = includeDeviceSnapshots
                    ? "api/cloud-sync/status?includeDeviceSnapshots=1&includeReadUrls=1"
                        + (!string.IsNullOrWhiteSpace(excludeReadDeviceId)
                            ? "&excludeReadDeviceId=" + Uri.EscapeDataString(excludeReadDeviceId.Trim())
                            : "")
                    : "api/cloud-sync/status";
                request = new(HttpMethod.Get, new Uri(endpoint, statusRoute));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
                request.Headers.Add("X-Libzora-Region", AccountRegions.Slug(_region));
                request.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue(UiText.CurrentLanguage));
                if (includeDeviceSnapshots)
                {
                    request.Headers.Add("X-Libzora-Download-Metering", "1");
                    if (syncGeneration is >= 0)
                        request.Headers.Add("X-Libzora-Sync-Generation", syncGeneration.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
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
                        ct, maximumBytes: includeDeviceSnapshots ? 64 * 1024 : 4096);
                    result = ReadOfficialCloudStatus(wire, _clock.GetUtcNow(),
                        _officialCloudProduct && scope.ServerUrl == OfficialCloudProductOrigin, _officialCloudProductSandbox);
                    var proofEnd = result.NeverExpires ? sessionExpiresAt : result.ExpiresAt;
                    if (result.SyncAvailable && proofEnd is { } end && wire.MaxObjectBytes is { } max)
                    {
                        IReadOnlyList<OfficialCloudPrefetchedSnapshot>? prefetched = null;
                        if (includeDeviceSnapshots && wire.DeviceSnapshots is { Length: <= 16 } rawSnapshots
                            && (syncGeneration is null || syncGeneration.Value == result.SyncGeneration))
                        {
                            var valid = new List<OfficialCloudPrefetchedSnapshot>(rawSnapshots.Length);
                            var ok = true;
                            foreach (var item in rawSnapshots)
                            {
                                if (item is not { Key: { Length: > 0 } key, Bytes: > 0, ModifiedAt: { } modified, ETag: { Length: > 0 } etag })
                                {
                                    ok = false;
                                    break;
                                }
                                valid.Add(new(key, item.Bytes.Value, modified, etag, item.ReadUrl));
                            }
                            if (ok) prefetched = valid;
                        }
                        _cloudProofs.Add(result, new(scope, max, end, prefetched));
                    }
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
        var syncGeneration = reply.Version == 1 && reply.SyncGeneration is >= 0 ? reply.SyncGeneration.Value : 0L;
        if (reply is not { Version: 1, QuotaBytes: >= 0, UsedBytes: >= 0, PendingBytes: >= 0, HasHistory: not null })
            return syncGeneration > 0 ? CloudUnavailable with { SyncGeneration = syncGeneration } : CloudUnavailable;

        var deltaProtocol = reply.DeltaProtocol ?? 0;
        var deltaCursor = reply.DeltaCursor;
        if (reply.RestoreEpoch < 0 || deltaProtocol is not (0 or 7)
            || deltaCursor is < 0
            || deltaProtocol == 7 && (deltaCursor is null || !allowProduct || reply.SafeReclamationVersion != 1))
            return syncGeneration > 0 ? CloudUnavailable with { SyncGeneration = syncGeneration } : CloudUnavailable;

        var legacy = ReadQuota(reply, now, allowProduct, sandbox) with
        {
            SyncGeneration = syncGeneration,
            SafeReclamationSupported = allowProduct && reply.SafeReclamationVersion == 1,
            RestoreEpoch = reply.RestoreEpoch,
            DeltaProtocol = deltaProtocol,
            DeltaCursor = deltaCursor ?? 0
        };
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
        => (await ReadCloudExportWindowWithStatusAsync(scope, token)).Window;

    internal async Task<(CloudExportWindow Window, OfficialCloudStorageStatus Status)> ReadCloudExportWindowWithStatusAsync(
        AccountChangeScope scope, CancellationToken token)
    {
        var status = await GetOfficialCloudStorageAsync(scope, token);
        var now = _clock.GetUtcNow();
        if (status.Retention is { } window && window.MayRead(now))
            return (new CloudExportWindow(window.RetentionExpiresAt, RetentionOnly: true), status);
        // Only the existing invited Beta export supports active accounts and pre-policy servers.
        if (FullBeta && OfficialCloudUsesSandbox && status.State is OfficialCloudStorageState.Available or OfficialCloudStorageState.Expired
            && status.Retention is null or { CloudDataStatus: "active" })
        {
            var beta = await GetBetaAccessAsync(scope, token);
            if (beta.MayExport(_clock.GetUtcNow())) return (new CloudExportWindow(beta.BetaExportUntil!.Value,
                RetentionOnly: beta.BetaState == "read_only"), status);
        }
        throw new SyncAuthExpiredException("Cloud export unavailable.");
    }

    private static OfficialCloudPeriodUsage? ReadCloudPeriodUsage(JsonElement? raw, DateTimeOffset? expiry, bool neverExpires, DateTimeOffset now)
    {
        if (raw is not { ValueKind: JsonValueKind.Object } value) return null;
        try
        {
            foreach (var field in new[] { "putRequests", "getRequests", "headRequests", "listRequests", "deleteRequests", "downloadBytes" })
                if (!value.TryGetProperty(field, out var number) || number.ValueKind != JsonValueKind.Number
                    || !number.TryGetInt64(out var count) || count < 0) return null;
            foreach (var field in new[] { "periodStart", "measuredSince" })
                if (!value.TryGetProperty(field, out var date) || date.ValueKind != JsonValueKind.String
                    || !date.TryGetDateTimeOffset(out var time) || time <= DateTimeOffset.UnixEpoch) return null;
            if (!neverExpires)
            {
                if (!value.TryGetProperty("periodEnd", out var endDate) || endDate.ValueKind != JsonValueKind.String
                    || !endDate.TryGetDateTimeOffset(out var endTime) || endTime <= DateTimeOffset.UnixEpoch) return null;
            }
            var skew = now.AddMinutes(5);
            var usage = value.Deserialize(OfficialCloudStorageJsonContext.Default.OfficialCloudPeriodUsage);
            if (usage is null || usage.PeriodStart <= DateTimeOffset.UnixEpoch || usage.PeriodStart > skew
                || usage.MeasuredSince < usage.PeriodStart || usage.MeasuredSince > skew
                || usage.PutRequests < 0 || usage.GetRequests < 0 || usage.HeadRequests < 0
                || usage.ListRequests < 0 || usage.DeleteRequests < 0 || usage.DownloadBytes < 0
                || !usage.DownloadUnlimited || usage.IncompleteDownloads < 0) return null;
            if (neverExpires)
                return usage.PeriodEnd is null ? usage : null;
            return usage.PeriodEnd is { } periodEnd && usage.PeriodStart < periodEnd && periodEnd == expiry
                && usage.MeasuredSince <= periodEnd ? usage : null;
        }
        catch (JsonException) { return null; }
    }

    private static OfficialCloudStorageStatus ReadQuota(OfficialCloudStorageReply reply, DateTimeOffset now,
        bool allowProduct, bool sandbox)
    {
        var trialEnabled = reply.TrialEnabled == true;
        // This is a preview, never a storage grant. Only an unclaimed invitation can
        // advertise the larger Beta offer. StoreKit sandbox caps are independent.
        var invitedOffer = reply is { BetaState: "unclaimed", TrialOfferQuotaBytes: InvitedBetaOfferBytes,
            QuotaBytes: 0, Plan: null, HasHistory: false };
        var trialOffer = allowProduct && trialEnabled && reply.TrialOfferQuotaBytes is > 0 &&
            (!sandbox || reply.TrialOfferQuotaBytes == FullBetaCloudQuotaBytes || invitedOffer) ? reply.TrialOfferQuotaBytes : null;
        var configuredQuotas = allowProduct && reply.PaidPlanQuotas is { Count: 2 } limits &&
            limits.TryGetValue("cloud", out var basic) && limits.TryGetValue("cloud_plus", out var plus) &&
            basic > 0 && plus > 0 && (!sandbox || basic == FullBetaCloudQuotaBytes && plus == FullBetaCloudQuotaBytes)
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

        var neverExpires = reply.NeverExpires == true && reply.ExpiresAt is null;
        if (string.IsNullOrWhiteSpace(reply.Plan) || (!neverExpires && reply.ExpiresAt is null)) return CloudUnavailable;
        var expiry = reply.ExpiresAt;
        if (!neverExpires && expiry <= now) return new(OfficialCloudStorageState.Expired, TrialEnabled: trialEnabled, SyncOffered: offered,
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
            SubscriptionInGracePeriod: subscriptionInGracePeriod,
            Usage: ReadCloudPeriodUsage(reply.Usage, expiry, neverExpires, now), NeverExpires: neverExpires,
            MaxObjectBytes: offered ? reply.MaxObjectBytes : null);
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
    JsonElement? SubscriptionInBillingRetry = null, JsonElement? Usage = null, bool? NeverExpires = null,
    long? SyncGeneration = null, OfficialCloudPrefetchedSnapshotReply[]? DeviceSnapshots = null, int? SafeReclamationVersion = null,
    int? DeltaProtocol = null, long? DeltaCursor = null, long RestoreEpoch = 0, string? BetaState = null);

internal sealed record OfficialCloudPrefetchedSnapshotReply(
    string? Key, long? Bytes, DateTimeOffset? ModifiedAt, string? ETag, string? ReadUrl = null);

internal sealed record OfficialCloudPrefetchedSnapshot(
    string Key, long Bytes, DateTimeOffset ModifiedAt, string ETag, string? ReadUrl);

internal sealed record OfficialCloudNoticeReply(Guid Id, int Day, DateTimeOffset DueAt);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(OfficialCloudStorageReply))]
[JsonSerializable(typeof(OfficialCloudPeriodUsage))]
internal sealed partial class OfficialCloudStorageJsonContext : JsonSerializerContext;
