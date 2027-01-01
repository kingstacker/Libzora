using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Libzora.Core;

namespace Libzora.Infrastructure;

internal sealed partial class OfficialCloudWorkerUpload
{
    private async Task<HttpResponseMessage> ControlAsync(AccountChangeScope scope,
        HttpMethod method, string route, HttpContent? content, CancellationToken token)
    {
        try { return await _accounts.SendOfficialCloudUploadControlAsync(scope, _accountOrigin, method, route, content, token,
            syncGeneration: _syncGeneration); }
        catch (Exception error) when (error is HttpRequestException || error is OperationCanceledException && !token.IsCancellationRequested)
        { throw TransportFailure(error, "control"); }
    }

    private static HttpContent EncodeControl<T>(T value, JsonTypeInfo<T> type)
    {
        // The VPS requires a known Content-Length for control POSTs. JsonContent
        // otherwise may use chunked encoding with a non-buffering HTTP handler.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, type);
        if (bytes.Length > 4096) throw InvalidWire();
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Headers.ContentLength = bytes.Length;
        return content;
    }

    internal async Task<long> ReadCapabilityAsync(AccountChangeScope scope, CancellationToken token)
    {
        await _accounts.RequireOfficialCloudUploadScopeAsync(scope, _accountOrigin, token);
        await _capabilityGate.WaitAsync(token);
        try
        {
            if (Volatile.Read(ref _capability) is { } cached)
            {
                if (cached.Scope != scope || cached.ExpiresAt <= _clock.GetUtcNow())
                    throw new SyncAuthExpiredException("Official cloud capability expired or account changed.");
                return cached.MaxBytes;
            }
            return await ReadCapabilityCoreAsync(scope, token);
        }
        finally { _capabilityGate.Release(); }
    }

    private async Task<long> ReadCapabilityCoreAsync(AccountChangeScope scope, CancellationToken token)
    {
        using var response = await ControlAsync(scope, HttpMethod.Get, "status", null, token);
        RequireStatus(response);
        if (response.StatusCode != HttpStatusCode.OK) throw InvalidWire();
        var status = await AccountService.ReadOfficialCloudUploadControlAsync(response, CloudWorkerJson.Default.CloudWorkerCapability, token);
        if (status.Version != 1 || status.UploadEnabled != true || status.UploadTransport != "worker"
            || status.UploadHost != _workerRoute.Host || status.MaxObjectBytes is not (> 0 and <= MaxObjectBytes))
            throw new InvalidOperationException("Official cloud Worker upload is not enabled for this app and server.");
        var expiry = status.NeverExpires == true
            ? (await _accounts.GetStatusAsync(cancellationToken: token)).ExpiresAt
            : status.ExpiresAt;
        if (status.QuotaBytes is not > 0 || expiry is not { } expires || expires <= _clock.GetUtcNow())
            throw new SyncQuotaExceededException("No active official cloud storage entitlement.");
        UseVerifiedCapability(scope, status.MaxObjectBytes.Value, expires);
        return status.MaxObjectBytes.Value;
    }

    private async Task<CloudWorkerStatus> StatusAsync(AccountChangeScope scope, Guid id, long bytes, CancellationToken token,
        bool useServerTime = true)
    {
        using var response = await ControlAsync(scope, HttpMethod.Get, "uploads/status?uploadId=" + id.ToString("D"), null, token);
        return await ReadStatusAsync(response, bytes, id, token, useServerTime);
    }

    private async Task<CloudWorkerStatus> ReadStatusAsync(HttpResponseMessage response, long bytes, Guid? expectedId, CancellationToken token,
        bool useServerTime = true)
    {
        if (expectedId is not null && response.StatusCode == HttpStatusCode.NotFound)
            throw new CloudUploadTerminatedException();
        RequireStatus(response);
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created)) throw InvalidWire();
        var status = await AccountService.ReadOfficialCloudUploadControlAsync(response, CloudWorkerJson.Default.CloudWorkerStatus, token);
        if (!IsValidPartBytes(status.PartBytes)) throw InvalidWire();
        var count = PartCount(bytes, status.PartBytes);
        if (status.UploadId == Guid.Empty || expectedId is { } id && status.UploadId != id
            || status.Transport != "worker" || status.PartCount != count || status.Bytes != bytes
            || status.ExpiresAt is null || status.CompleteBy is null || status.CompletedParts is not { } received
            || received.Length > count || received.Distinct().Count() != received.Length || received.Any(x => x < 1 || x > count)
            || status.State is not ("pending" or "completing" or "ready" or "retired") || status.State == "ready" && received.Length != count)
            throw InvalidWire();
        // Abort may discard a checkpoint only on server-confirmed expiry.
        // A missing Date header cannot prove expiry, and a fast local clock
        // must never orphan an upload that is still live on the server.
        var now = useServerTime ? response.Headers.Date : _clock.GetUtcNow();
        if (status.State == "retired" || status.State != "ready" && status.CompleteBy <= now)
            throw new CloudUploadTerminatedException();
        return status;
    }

    private async Task CompleteAsync(AccountChangeScope scope, Guid id, long bytes, CancellationToken token)
    {
        var remainingWait = MaxRecoveryWait;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var response = await ControlAsync(scope, HttpMethod.Post, "uploads/complete",
                    EncodeControl(new CloudWorkerId(id), CloudWorkerJson.Default.CloudWorkerId), token);
                RequireStatus(response, reconcilingCompletion: attempt > 0);
                if (response.StatusCode != HttpStatusCode.NoContent || !IsStrongObjectETag(response.Headers.ETag?.ToString()))
                    throw InvalidWire();
                return;
            }
            catch (TransientUploadException error) when (!token.IsCancellationRequested)
            {
                // A not-ready response can leave a 30s completion lease. Respect
                // Retry-After before even querying status. Never resend the parts.
                while (true)
                {
                    if (error.RetryAfter is { } retry)
                    {
                        var wait = RecoveryWait(retry, attempt);
                        if (wait > remainingWait) throw;
                        await Task.Delay(wait, _clock, token);
                        remainingWait -= wait;
                    }
                    var state = await StatusAsync(scope, id, bytes, token);
                    if (state.State == "ready") return;
                    if (attempt >= (error.RetryAfter is null ? 1 : 4)) throw;
                    if (state.CompletedParts!.Length == state.PartCount) break;
                    if (error.RetryAfter is null || state.State != "pending") throw;
                    // A part receipt can still be settling. Poll within the same
                    // retry budget instead of completing a known-incomplete upload.
                    attempt++;
                }
            }
        }
    }

    private static readonly TimeSpan MaxRecoveryWait = TimeSpan.FromMinutes(1);
    private static TimeSpan RecoveryWait(TimeSpan minimum, int attempt)
    {
        var backoff = TimeSpan.FromSeconds(2 << Math.Min(3, attempt));
        return backoff > minimum ? backoff : minimum;
    }

    private sealed class MultipartRecoveryPendingException(TimeSpan retryAfter)
        : IOException(UiText.Get("云端对象正在处理，请稍后重试。"))
    {
        internal TimeSpan RetryAfter { get; } = retryAfter;
    }

    internal static void RequireStatus(HttpResponseMessage response, bool reconcilingCompletion = false, bool uploadingPart = false)
    {
        if (response.IsSuccessStatusCode) return;
        SoftwareLog.ErrorWithoutMessage("sync.official.response", null, ("status", (int)response.StatusCode));
        var code = response.Headers.TryGetValues("X-Libzora-Error", out var values) ? values.FirstOrDefault() : null;
        if (code == "cloud_sync_generation_mismatch")
            throw new InvalidOperationException(UiText.Get("云端同步已重置，请设置新密钥并重新确认同步。"));
        var retry = response.Headers.RetryAfter;
        TimeSpan? delay = retry?.Delta ?? (retry?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;

        // These are per-upload waits, not an account-wide throttle. A true 429
        // or an unrelated conflict still follows the normal backoff path.
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            if (uploadingPart && code == "cloud_object_busy" && delay is { } lease)
                throw new CloudPartLeaseException(lease);
            if (code == "cloud_multipart_recovery_pending")
                throw new MultipartRecoveryPendingException(delay ?? TimeSpan.Zero);
            if (delay is not null && (code == "cloud_upload_not_ready" || reconcilingCompletion && code == "cloud_object_busy"))
                throw new TransientUploadException(UiText.Get("云端对象正在处理，请稍后重试。"), delay);
        }
        if (response.StatusCode == HttpStatusCode.TooManyRequests ||
            delay is not null && (int)response.StatusCode >= 400 && response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
            throw new SyncRateLimitedException(code switch
            {
                "cloud_upload_quota_exceeded" => CloudUploadPeriodLimit,
                "cloud_download_quota_exceeded" => CloudDownloadPeriodLimit,
                _ => "Official cloud upload is temporarily limited."
            }, delay);
        if (response.StatusCode == HttpStatusCode.PreconditionFailed) throw new CloudObjectAlreadyExistsException();
        if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
            || response.StatusCode == HttpStatusCode.Conflict && code is ("cloud_object_busy" or "cloud_upload_not_ready"))
            throw ServiceFailure(response.StatusCode, code);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new SyncAuthExpiredException("Official cloud upload requires a current account.");
        if (response.StatusCode == HttpStatusCode.InsufficientStorage || code is "cloud_storage_quota" or "cloud_entitlement_required")
            throw new SyncQuotaExceededException("No available official cloud storage for this upload.");
        // Do not use remote bodies, headers or ticket text in messages.
        throw new IOException("Official cloud upload was rejected.");
    }

    internal const string CloudUploadPeriodLimit = "官方云上传已达到本周期安全上限，请等待冷却结束后重试。";
    internal const string CloudDownloadPeriodLimit = "官方云下载已达到本周期安全上限，请等待冷却结束后重试。";

    internal static int PartCount(long bytes, int partBytes = PartBytes) => bytes is > 0 and <= MaxObjectBytes && IsValidPartBytes(partBytes)
        ? (int)((bytes + partBytes - 1) / partBytes) : throw InvalidPayload();

    internal static bool IsStrongObjectETag(string? value) => value is { Length: 34 } && value[0] == '"' && value[^1] == '"'
        && Guid.TryParseExact(value.AsSpan(1, 32), "N", out _);

    private static void ValidateArguments(Guid id, string key, bool createOnly, string? ifMatch)
    {
        if (id == Guid.Empty || key is not { Length: > 0 and <= 480 }
            || key.Any(ch => ch is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '.' or '-' or '/'))
            || key.Split('/').Any(part => part is "" or "." or "..")
            || createOnly == (ifMatch is not null)
            || ifMatch is not null && !IsStrongObjectETag(ifMatch))
            throw new ArgumentException("Invalid official cloud upload request.");
    }
}

// One append-only version-1 control protocol. Optional capability fields from
// older account servers are rejected by the uploader, not by read-only quota.
internal sealed record CloudWorkerCapability(int? Version, bool? UploadEnabled, string? UploadTransport, string? UploadHost,
    long? MaxObjectBytes, long? QuotaBytes, DateTimeOffset? ExpiresAt, bool? NeverExpires = null);
internal sealed record CloudWorkerInit(Guid OperationId, string Key, long Bytes, bool CreateOnly, string? IfMatch, int? PartBytes = null, bool? IncludeFirstPart = null);
internal sealed record CloudWorkerPartRequest(Guid UploadId, int PartNumber);
internal sealed record CloudWorkerId(Guid UploadId);
internal sealed record CloudWorkerStatus(Guid UploadId, string? Transport, int PartBytes, int PartCount, string? State,
    DateTimeOffset? ExpiresAt, DateTimeOffset? CompleteBy, int[]? CompletedParts, long Bytes, CloudWorkerGrant? FirstPart = null);
internal sealed record CloudWorkerGrant(string? Url, Dictionary<string, string>? Headers, int PartNumber, long Offset, int Bytes,
    DateTimeOffset? ExpiresAt);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CloudWorkerCapability))]
[JsonSerializable(typeof(CloudWorkerInit))]
[JsonSerializable(typeof(CloudWorkerPartRequest))]
[JsonSerializable(typeof(CloudWorkerId))]
[JsonSerializable(typeof(CloudWorkerStatus))]
[JsonSerializable(typeof(CloudWorkerGrant))]
[JsonSerializable(typeof(CloudWorkerResume))]
internal sealed partial class CloudWorkerJson : JsonSerializerContext;
