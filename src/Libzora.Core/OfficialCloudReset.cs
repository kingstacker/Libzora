namespace Libzora.Core;

/// <summary>Account-scoped reset capability, not a sync or encryption grant.</summary>
public sealed record OfficialCloudResetInfo(bool Supported, long SyncGeneration);

// Never log/retain this request or include it in a sync snapshot, backup or UI event.
public sealed class OfficialCloudResetRequest
{
    public const string ConfirmationToken = "RESET CLOUD SYNC";
    public Guid RequestId { get; init; }
    public long ExpectedGeneration { get; init; }
    public string Confirmation { get; init; } = "";
    public string CurrentPassword { get; init; } = "";
    public string? AppleIdentityToken { get; init; }
    public string? AppleNonce { get; init; }
    public string? AppleAuthorizationCode { get; init; }
}

/// <summary>Work in progress only. Completion requires a verified reset result and local finalization.</summary>
public enum OfficialCloudResetStage { ResettingCloud, UpdatingDevice }

/// <summary>Logical reset is committed; physical cleanup may still be queued.</summary>
public sealed record OfficialCloudResetResult(int Version, Guid RequestId, long SyncGeneration, bool CleanupPending);
