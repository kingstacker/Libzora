using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    public async Task<OfficialCloudResetInfo> GetOfficialCloudResetInfoAsync(AccountChangeScope scope,
        CancellationToken token = default)
    {
        RequireCloudResetOrigin(scope);
        using var response = await SendOfficialCloudUploadControlAsync(scope, new(OfficialCloudProductOrigin + "/"),
            HttpMethod.Get, "status", null, token);
        OfficialCloudWorkerUpload.RequireStatus(response);
        if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException(UiText.Get("无法检查云端重置状态，请稍后重试。"));
        var reply = await ReadOfficialCloudUploadControlAsync(response, CloudResetJsonContext.Default.CloudResetCapabilityReply, token);
        if (reply.ResetSupported is null && reply.SyncGeneration is null) return new(false, 0);
        if (reply.Version != 1 || reply.ResetSupported != true || reply.SyncGeneration is not { } generation || generation < 0)
            return new(false, 0);
        return new(true, generation);
    }

    internal async Task<OfficialCloudResetResult> ResetOfficialCloudDataAsync(AccountChangeScope scope,
        OfficialCloudResetRequest request, CancellationToken token)
    {
        RequireCloudResetOrigin(scope);
        if (request.RequestId == Guid.Empty || request.ExpectedGeneration < 0
            || request.ExpectedGeneration == long.MaxValue
            || request.Confirmation != OfficialCloudResetRequest.ConfirmationToken
            || request.CurrentPassword.Length > 128 || request.AppleIdentityToken?.Length > 16 * 1024
            || request.AppleNonce?.Length > 256 || request.AppleAuthorizationCode?.Length > 4096
            || (string.IsNullOrEmpty(request.CurrentPassword)
                && (string.IsNullOrEmpty(request.AppleIdentityToken) || string.IsNullOrEmpty(request.AppleNonce))))
            throw new InvalidOperationException(UiText.Get("请完成账号验证并确认重置云端数据。"));
        // Capability only: no key, sync enablement or paid storage entitlement.
        var info = await GetOfficialCloudResetInfoAsync(scope, token);
        if (!info.Supported) throw new InvalidOperationException(UiText.Get("当前服务暂不支持重置云端同步数据。"));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, CloudResetJsonContext.Default.OfficialCloudResetRequest);
        if (bytes.Length > 16 * 1024) throw new InvalidOperationException(UiText.Get("请完成账号验证并确认重置云端数据。"));
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new("application/json");
        content.Headers.ContentLength = bytes.Length;
        using var response = await SendOfficialCloudUploadControlAsync(scope, new(OfficialCloudProductOrigin + "/"),
            HttpMethod.Post, "reset", content, token);
        RequireCloudResetSuccess(response);
        if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException(UiText.Get("无法确认云端重置结果，请使用同一次请求重试。"));
        var result = await ReadOfficialCloudUploadControlAsync(response, CloudResetJsonContext.Default.CloudResetResultReply, token);
        if (result.Version != 1 || result.RequestId != request.RequestId
            || result.SyncGeneration != request.ExpectedGeneration + 1 || result.CleanupPending is not { } pending)
            throw new InvalidDataException(UiText.Get("无法确认云端重置结果，请使用同一次请求重试。"));
        return new(1, request.RequestId, result.SyncGeneration.Value, pending);
    }

    private static void RequireCloudResetSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var code = TryGetHeaderErrorCode(response);
        var message = code switch
        {
            "cloud_sync_generation_mismatch" => "云端同步状态已变化，请重新检查。",
            "cloud_reset_conflict" => "这次重置请求已失效，请重新检查云端状态后再确认。",
            "current_password_incorrect" => "当前密码不正确。",
            "cloud_reset_reauth_required" or "current_password_required" => "请完成账号验证并确认重置云端数据。",
            "cloud_reset_confirmation_required" => "请完成账号验证并确认重置云端数据。",
            "apple_challenge_invalid" or "apple_token_invalid" or "apple_account_mismatch" => "请重新通过 Apple 验证身份后再继续操作。",
            "apple_login_disabled" or "apple_login_unavailable" => "Apple 登录暂不可用，请稍后重试。",
            "cloud_reset_reauth_limited" => "验证尝试过于频繁，请稍后重试。",
            _ => null
        };
        if (message is not null) throw new InvalidOperationException(UiText.Get(message));
        OfficialCloudWorkerUpload.RequireStatus(response);
    }

    private void RequireCloudResetOrigin(AccountChangeScope scope)
    {
        if (!_officialCloudProduct || scope.Region != AccountRegion.International || scope.AccountId == Guid.Empty
            || scope.ServerUrl != OfficialCloudProductOrigin || (_dataRegion is { } region && region != scope.Region))
            throw new SyncAuthExpiredException(UiText.Get("请登录原国际区账号后重试。"));
    }
}

internal sealed record CloudResetCapabilityReply(int? Version, bool? ResetSupported, long? SyncGeneration);
internal sealed record CloudResetResultReply(int? Version, Guid? RequestId, long? SyncGeneration, bool? CleanupPending);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CloudResetCapabilityReply))]
[JsonSerializable(typeof(OfficialCloudResetRequest))]
[JsonSerializable(typeof(CloudResetResultReply))]
internal partial class CloudResetJsonContext : JsonSerializerContext;
