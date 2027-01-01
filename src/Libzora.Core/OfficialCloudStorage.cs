namespace Libzora.Core;

public enum OfficialCloudStorageState { NotApplicable, Unavailable, Disabled, NotEnrolled, Expired, Available }

/// <summary>Quota for Libzora-hosted storage only. TrialEnabled is the server's new-claim
/// capability; it does not determine this account's eligibility or an existing trial's validity.</summary>
public sealed record OfficialCloudStorageStatus(
    OfficialCloudStorageState State, long QuotaBytes = 0, long UsedBytes = 0,
    long PendingBytes = 0, DateTimeOffset? ExpiresAt = null, string? Plan = null, bool TrialEnabled = false, bool SyncOffered = false,
    OfficialCloudRetention? Retention = null, string? SubscriptionSource = null,
    long? TrialOfferQuotaBytes = null, Dictionary<string, long>? PaidPlanQuotas = null,
    DateTimeOffset? PendingUpgradeExpiresAt = null, bool? SubscriptionAutoRenew = null,
    bool SubscriptionInGracePeriod = false, bool SubscriptionInBillingRetry = false,
    OfficialCloudPeriodUsage? Usage = null, bool NeverExpires = false, long? MaxObjectBytes = null,
    long SyncGeneration = 0)
{
    public bool SafeReclamationSupported { get; init; }
    public int DeltaProtocol { get; init; }
    public long RestoreEpoch { get; init; }
    public long DeltaCursor { get; init; }
    public bool SyncAvailable => (Retention is null or { CloudDataStatus: "active" }) && SyncOffered && State == OfficialCloudStorageState.Available
        && Plan is "trial" or "cloud" or "cloud_plus" && (NeverExpires || ExpiresAt is not null);
    // Subtract in two steps: an over-quota account can still have pending uploads.
    public long RemainingBytes => Math.Max(0, Math.Max(0, QuotaBytes - UsedBytes) - PendingBytes);
}

/// <summary>Authenticated logical storage requests and Worker-transferred ciphertext bytes for one membership period.</summary>
public sealed record OfficialCloudPeriodUsage(DateTimeOffset PeriodStart, DateTimeOffset? PeriodEnd,
    DateTimeOffset MeasuredSince, long PutRequests, long GetRequests, long HeadRequests,
    long ListRequests, long DeleteRequests, long DownloadBytes, bool DownloadUnlimited, long IncompleteDownloads = 0);

/// <summary>Authoritative UTC storage window, not a membership or a command to delete data.</summary>
public sealed record OfficialCloudRetention(string MembershipType, DateTimeOffset MembershipExpiresAt,
    int RetentionDays, DateTimeOffset RetentionExpiresAt, string CloudDataStatus, DateTimeOffset? DeletedAt,
    Guid? NoticeId = null)
{
    public bool MayRead(DateTimeOffset now) => CloudDataStatus == "readonly" && MembershipExpiresAt <= now
        && now < RetentionExpiresAt;
}
