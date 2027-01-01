namespace Libzora.Core;

public sealed record OfficialCloudBackgroundUploadRequest(
    Uri TargetUrl,
    string CiphertextSlicePath,
    long ContentLength,
    string UploadTicket,
    string PartSha256Hex,
    TimeSpan IdleTimeout,
    TimeSpan ResponseTimeout);

public sealed record OfficialCloudBackgroundUploadResult(
    int StatusCode,
    string? ErrorCode,
    TimeSpan? RetryAfter);

/// <summary>
/// Platform-native background uploader for a single already-encrypted ciphertext slice
/// (for example iOS NSUrlSession background upload tasks that survive screen lock).
/// Implementations must never follow redirects, attach cookies/credentials, or persist
/// credentials beyond the ephemeral slice transfer.
/// </summary>
public interface IOfficialCloudBackgroundUploader
{
    Task<OfficialCloudBackgroundUploadResult> UploadSliceAsync(
        OfficialCloudBackgroundUploadRequest request,
        Action<long> onBytesSent,
        CancellationToken cancellationToken);
}
