#if LIBZORA_SWIFT_UI
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    private async Task<object> DispatchCloudResetAsync(string command, JsonElement args, S3SyncService service,
        CancellationToken token)
    {
        var expected = ExpectedAccountScope(args);
        var account = await _shell.Modules.Accounts.Service.GetStatusAsync(cancellationToken: token);
        if (!HasOfficialCloudProvider(service)
            || !IOSNativeRequestPolicy.MayCheckOfficialCloud(account, _shell.Modules.DataRegion, DateTimeOffset.UtcNow)
            || account.User?.Id != expected.AccountId || account.Region != expected.Region
            || account.ServerUrl != expected.ServerUrl || account.SessionGeneration != expected.SessionGeneration)
            throw new InvalidOperationException(UiText.Get("请登录原国际区账号后重试。"));
        if (command == "settings.sync.reset.info")
        {
            var info = await _shell.Modules.Accounts.Service.GetOfficialCloudResetInfoAsync(expected, token);
            var current = await service.LoadLocalConnectionProfileAsync(token);
            return Data(("supported", info.Supported), ("syncGeneration", info.SyncGeneration),
                ("requiresReconfiguration", current.Settings.Provider == SyncProvider.OfficialCloud
                    && current.Settings.OfficialCloudGeneration != info.SyncGeneration));
        }
        var confirmation = Text(args, "confirmation", "").Trim();
        if (!Flag(args, "cloudResetConfirmed") || confirmation != UiText.Get("重置云端同步"))
            throw new InvalidOperationException(UiText.Get("请完成账号验证并确认重置云端数据。"));
        var request = new OfficialCloudResetRequest
        {
            RequestId = Guid.TryParse(Text(args, "requestId", ""), out var id) ? id : Guid.Empty,
            ExpectedGeneration = args.GetProperty("expectedGeneration").GetInt64(),
            Confirmation = OfficialCloudResetRequest.ConfirmationToken, CurrentPassword = Text(args, "currentPassword", ""),
            AppleIdentityToken = OptionalText(args, "identityToken"), AppleNonce = OptionalText(args, "nonce"),
            AppleAuthorizationCode = OptionalText(args, "authorizationCode")
        };
        var progress = Guid.TryParse(Text(args, "progressChannel", ""), out var channel)
            ? new CloudResetProgress(channel) : null;
        var result = await service.ResetOfficialCloudAsync(expected, request, token, progress);
        return Data(("message", UiText.Get("云端同步已重置。本地书库已保留，请设置新密钥后重新开启同步。")),
            ("cleanupPending", result.CleanupPending), ("success", true));
    }

    // Use a transient display channel, never the reset request or its retry ID.
    private sealed class CloudResetProgress(Guid channel) : IProgress<OfficialCloudResetStage>
    {
        public void Report(OfficialCloudResetStage stage) =>
            Publish(Data(("type", "cloudResetProgress"), ("channel", channel.ToString("D")),
                ("status", stage == OfficialCloudResetStage.ResettingCloud ? "cloud" : "device")));
    }

    private async Task<bool> PrepareCloudGenerationOnSaveAsync(S3SyncService service, AccountChangeScope expected,
        S3SyncStoredSettings current, S3SyncSettings draft, CancellationToken token)
    {
        if (draft.Provider != SyncProvider.OfficialCloud || !draft.Enabled) return false;
        var info = await _shell.Modules.Accounts.Service.GetOfficialCloudResetInfoAsync(expected, token);
        if (current.Settings.OfficialCloudGeneration == info.SyncGeneration) return false;
        if (!await ConfirmAsync(UiText.Get("云端同步已重置"),
            UiText.Get("本机的旧同步配置不能继续使用。本地书库会保留，请重新设置与其他设备相同的新同步密钥，再确认开启同步。"),
            UiText.Get("重新设置同步密钥"), token))
            throw new InvalidOperationException(UiText.Get("已取消，未启用同步。"));
        await service.PrepareOfficialCloudAfterResetAsync(expected, info.SyncGeneration, token);
        return true;
    }
}
#endif
