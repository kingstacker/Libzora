#if LIBZORA_SWIFT_UI && DEBUG
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    private int _iCloudPreviewRechecks;

    // Memory-only UI states, isolated from real iCloud, account credentials and sync settings.
    private bool TryICloudReadinessPreview(string command, JsonElement args, out object result)
    {
        result = null!;
        if (Foundation.NSBundle.MainBundle.BundleIdentifier != "com.kingstacker.libzora.nativepreview"
            || !Foundation.NSProcessInfo.ProcessInfo.Arguments.Contains("--libzora-test-icloud-readiness")) return false;
        if (command == "settings.sync.get")
        {
            result = Data(("settings", new S3SyncSettings
            {
                Provider = SyncProvider.ICloud, Prefix = "preview", EncryptionKey = "fictional-preview-key",
                AccountRegion = _shell.Modules.DataRegion, AutomaticSyncEnabled = false
            }), ("summary", ""), ("providers", new[]
            {
                Data(("provider", 0), ("displayName", "S3")),
                Data(("provider", 1), ("displayName", "WebDAV")),
                Data(("provider", 3), ("displayName", "iCloud"))
            }));
            return true;
        }
        if (command == "settings.sync.readiness")
        {
            if (Flag(args, "recheck")) _iCloudPreviewRechecks++;
            result = _iCloudPreviewRechecks switch
            {
                0 => new SyncProviderReadiness(SyncProviderReadinessState.SignedOut,
                    UiText.Get("请在系统设置中登录 Apple 账户并开启 iCloud 云盘。")),
                1 => new SyncProviderReadiness(SyncProviderReadinessState.Ready,
                    UiText.Get("iCloud 同步使用系统 Apple 账户，无需登录 Libzora 账号。")),
                _ => new SyncProviderReadiness(SyncProviderReadinessState.Unavailable,
                    UiText.Get("当前应用无法访问 iCloud 云盘，请检查 iCloud 设置和应用权限。"))
            };
            return true;
        }
        if (command.StartsWith("settings.sync.", StringComparison.Ordinal))
            throw new InvalidOperationException(UiText.Get("当前应用无法访问 iCloud 云盘，请检查 iCloud 设置和应用权限。"));
        return false;
    }
}
#endif
