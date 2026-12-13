#if LIBZORA_SWIFT_UI && DEBUG
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    private int _iCloudPreviewRechecks;
    private bool _previewBackupKeySaved;
    private bool _previewSyncEnabled;
    private readonly AccountUser _syncPreviewUser = new(Guid.NewGuid(), "sync_preview");

    // Memory-only UI states, isolated from real iCloud, account credentials and sync settings.
    private bool TryICloudReadinessPreview(string command, JsonElement args, out object result)
    {
        result = null!;
        if (Foundation.NSBundle.MainBundle.BundleIdentifier != "com.kingstacker.libzora.nativepreview") return false;
        var arguments = Foundation.NSProcessInfo.ProcessInfo.Arguments;
        var memberMode = arguments.FirstOrDefault(value => value.StartsWith("--libzora-test-cloud-sync=", StringComparison.Ordinal))
            ?.Split('=', 2)[1];
        var fakeICloud = arguments.Contains("--libzora-test-icloud-readiness");
        if (!fakeICloud && memberMode is not ("free" or "paid" or "paid-no-key" or "signed-out")) return false;
        var paid = memberMode is "paid" or "paid-no-key";
        var hasKey = memberMode == "paid" || _previewBackupKeySaved;
        var generation = memberMode is not null ? 50L : 0L;
        if (memberMode is not null && command == "settings.account.get")
        {
            result = new AccountStatus("https://account.example.invalid",
                memberMode == "signed-out" ? null : _syncPreviewUser, DateTimeOffset.UtcNow.AddHours(1))
                { SessionGeneration = generation };
            return true;
        }
        if (command == "settings.sync.get")
        {
            result = Data(("settings", SyncFormData(new S3SyncSettings
            {
                Provider = fakeICloud ? SyncProvider.ICloud : SyncProvider.S3, Prefix = "preview",
                AutomaticSyncEnabled = paid, Enabled = _previewSyncEnabled
            })), ("summary", paid ? "" : memberMode == "free" ? UiText.Get("需要 7 天试用会员或永久会员。")
                    : SyncAccessMessage(SyncBuyoutSession.SignIn)),
                ("hasKey", hasKey), ("enabled", _previewSyncEnabled), ("sessionGeneration", generation),
                ("access", paid ? Data(("syncUntil", 0L)) : null), ("providers", new[]
            {
                Data(("provider", 0), ("displayName", "S3")),
                Data(("provider", 1), ("displayName", "WebDAV")),
                Data(("provider", 3), ("displayName", "iCloud"))
            }));
            return true;
        }
        if (memberMode is not null && command == "settings.sync.local.get")
        {
            result = Data(("hasKey", hasKey), ("enabled", _previewSyncEnabled), ("generation", generation));
            return true;
        }
        if (memberMode is not null && command == "settings.sync.local")
        {
            if (args.TryGetProperty("encryptionKey", out var replacement))
            {
                if (_previewSyncEnabled || !Flag(args, "encryptionKeyConfirmed") || string.IsNullOrWhiteSpace(replacement.GetString()))
                    throw new InvalidOperationException();
                _previewBackupKeySaved = true;
            }
            else _previewSyncEnabled = false;
            result = Data();
            return true;
        }
        if (paid && hasKey && command is ("settings.sync.access" or "settings.sync.test" or "settings.sync.run" or "settings.sync.save"))
        {
            if (args.GetProperty("settings").TryGetProperty("encryptionKey", out _))
                throw new InvalidOperationException("Unexpected key in cloud sync payload.");
            if (command == "settings.sync.run") _previewSyncEnabled = true;
            if (command == "settings.sync.save") _previewSyncEnabled = Flag(args.GetProperty("settings"), "enabled");
            result = command == "settings.sync.access" ? Data(("syncUntil", 0L)) : Data(("message", UiText.Get("连接成功")));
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
