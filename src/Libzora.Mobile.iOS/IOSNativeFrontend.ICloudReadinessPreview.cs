#if LIBZORA_SWIFT_UI && DEBUG
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    private readonly DateTimeOffset _historyPreviewTime = DateTimeOffset.UtcNow;
    private bool _historyPreviewLoaded;
    private int _iCloudPreviewRechecks;
    private bool _previewBackupKeySaved;
    private bool _previewSyncEnabled;
    private bool _previewSyncResumed;
    private bool _previewLibraryConfirmed;

    private bool NeedsPreviewSyncConfirmation(string command, JsonElement args) =>
        Foundation.NSBundle.MainBundle.BundleIdentifier == "com.kingstacker.libzora.nativepreview"
        && Foundation.NSProcessInfo.ProcessInfo.Arguments.Contains("--libzora-test-cloud-sync=new-account")
        && !_previewLibraryConfirmed && args.TryGetProperty("settings", out var draft)
        && (command == "settings.sync.test" || command == "settings.sync.save" && Flag(draft, "enabled"));
    private SyncProvider _previewSyncProvider;
    private readonly AccountUser _syncPreviewUser = new(Guid.NewGuid(), "sync_preview");

    // Memory-only UI states, isolated from real iCloud, account credentials and sync settings.
    private bool TryICloudReadinessPreview(string command, JsonElement args, out object result)
    {
        result = null!;
        var historyDemo = Foundation.NSBundle.MainBundle.BundleIdentifier == "com.kingstacker.libzora.nativepreview.history";
        if (!historyDemo && Foundation.NSBundle.MainBundle.BundleIdentifier != "com.kingstacker.libzora.nativepreview") return false;
        var arguments = Foundation.NSProcessInfo.ProcessInfo.Arguments;
        var memberMode = arguments.FirstOrDefault(value => value.StartsWith("--libzora-test-cloud-sync=", StringComparison.Ordinal))
            ?.Split('=', 2)[1];
        var fakeICloud = arguments.Contains("--libzora-test-icloud-readiness");
        if (!fakeICloud && memberMode is not ("free" or "paid" or "paid-no-key" or "signed-out" or "paused" or "new-account" or "cloud-enabled")) return false;
        var cloud = memberMode == "cloud-enabled";
        if (cloud && !_previewSyncResumed) { _previewSyncEnabled = true; _previewSyncProvider = SyncProvider.OfficialCloud; _previewSyncResumed = true; }
        var paused = memberMode == "paused" && !_previewSyncResumed;
        var paid = memberMode is "paid" or "paid-no-key" or "paused" or "new-account";
        var hasKey = cloud || memberMode is "paid" or "paused" or "new-account" || _previewBackupKeySaved;
        var generation = memberMode is not null ? 50L : 0L;
        if (memberMode is not null && command == "settings.account.get")
        {
            result = new AccountStatus("https://account.example.invalid",
                memberMode == "signed-out" ? null : _syncPreviewUser, DateTimeOffset.UtcNow.AddHours(1))
                { SessionGeneration = generation, Region = AccountRegion.International };
            return true;
        }
        if (cloud && command == "settings.sync.official")
        {
            var until = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
            result = Data(("state", "available"), ("quotaBytes", 1_000_000_000L), ("remainingBytes", 1_000_000_000L),
                ("usedBytes", 0L), ("pendingBytes", 0L), ("plan", "cloud"), ("syncOffered", true),
                ("expiresAtMs", until), ("sessionExpiresAtMs", until), ("syncUntil", until));
            return true;
        }
        if (historyDemo && cloud && command.StartsWith("settings.sync.history.", StringComparison.Ordinal))
        {
            // Isolated simulator fixture. Exercise progress and the real confirmation
            // without touching any account, connection or library.
            result = PreviewHistoryAsync();
            async Task<object> PreviewHistoryAsync()
            {
                if (command == "settings.sync.history.list")
                {
                    // Simulate a new remote snapshot arriving between initial load and pull-to-refresh.
                    var firstLoad = !_historyPreviewLoaded;
                    _historyPreviewLoaded = true;
                    var items = new[] { "manual", "auto", "protection" }.Select((kind, index) => Data(
                        ("id", new Guid(index + 1, 0, 0, new byte[8]).ToString("N")), ("kind", kind),
                        ("timestamp", _historyPreviewTime.AddHours(-index * 3).ToUnixTimeMilliseconds())));
                    return Data(("cursor", firstLoad ? 6L : 7L), ("epoch", 0L), ("needsLocalRestore", false),
                        ("items", items.Skip(firstLoad ? 1 : 0).ToArray()));
                }
                if (command == "settings.sync.history.pin")
                {
                    await Task.Delay(2000, _requestToken.Value);
                    return Data();
                }
                if (command == "settings.sync.history.preview")
                {
                    await Task.Delay(350, _requestToken.Value);
                    return new CloudHistorySummary(new(128, 125, 2, 5, 0), new(346, 334, 3, 15, 4),
                        new(42, 42, 1, 1, 0), new(12, 12, 0, 0, 0));
                }
                if (command == "settings.sync.history.restore" && Text(args, "mode") == "Replace"
                    && !await ConfirmCloudRestoreAsync(args, CloudRestoreMode.Replace, _requestToken.Value))
                    return Data(("restored", false));
                throw new InvalidOperationException(UiText.Get("此页面使用合成数据，仅供界面预览。"));
            }
            return true;
        }
        if (cloud && command == "settings.sync.reset.info")
        {
            result = Data(("supported", false), ("syncGeneration", 0L));
            return true;
        }
        if (command == "settings.sync.get")
        {
            result = Data(("settings", SyncFormData(new S3SyncSettings
            {
                Provider = fakeICloud || paused ? SyncProvider.ICloud : _previewSyncProvider, Prefix = "preview",
                ProviderChosenByUser = paused || _previewSyncResumed,
                AutomaticSyncEnabled = paid || cloud, Enabled = _previewSyncEnabled
            })), ("suspended", paused), ("summary", paused ? UiText.Get("同步已暂停，原配置已保留。请手动恢复同步。")
                : memberMode == "new-account" && !_previewSyncEnabled ? UiText.Get("尚未启用同步")
                : paid || cloud ? "" : memberMode == "free" ? UiText.Get("需要试用会员或永久会员。")
                    : SyncAccessMessage(SyncBuyoutSession.SignIn)),
                ("hasKey", hasKey), ("enabled", _previewSyncEnabled), ("officialCandidate", cloud), ("sessionGeneration", generation),
                ("access", paid ? Data(("syncUntil", 0L)) : null), ("providers", new[]
            {
                Data(("provider", 0), ("providerId", "s3"), ("displayName", "S3")),
                Data(("provider", 1), ("providerId", "webdav"), ("displayName", "WebDAV")),
                Data(("provider", 3), ("providerId", "icloud"), ("displayName", "iCloud")),
                Data(("provider", 4), ("providerId", "future-one"), ("displayName", "Future One")),
                Data(("provider", 4), ("providerId", "future-two"), ("displayName", "Future Two"))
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
        if ((paid || cloud) && hasKey && command is ("settings.sync.access" or "settings.sync.test" or "settings.sync.run" or "settings.sync.save"))
        {
            if (command == "settings.sync.run")
            {
                var saved = new S3SyncSettings { Enabled = _previewSyncEnabled, Provider = _previewSyncProvider };
                if (args.TryGetProperty("settings", out _) || !IOSNativeRequestPolicy.MayRunSavedSync(saved, OptionalText(args, "providerId")))
                    throw new InvalidOperationException("Manual preview run requires an enabled saved connection.");
                result = Data(("message", UiText.Get("同步完成，当前已是最新。")), ("success", true));
                return true;
            }
            var payload = args.GetProperty("settings");
            var provider = (SyncProvider)payload.GetProperty("provider").GetInt32();
            if ((provider == SyncProvider.ICloud && payload.TryGetProperty("prefix", out _))
                || payload.TryGetProperty("encryptionKey", out _)
                || (provider != SyncProvider.S3 && payload.TryGetProperty("secretKey", out _))
                || (provider != SyncProvider.WebDav && payload.TryGetProperty("webDavPassword", out _)))
                throw new InvalidOperationException("Unexpected credential in cloud sync payload.");
            if (command == "settings.sync.save")
            {
                _previewSyncEnabled = Flag(payload, "enabled");
                _previewSyncProvider = provider;
                _previewSyncResumed = true;
            }
            result = command == "settings.sync.access" ? Data(("syncUntil", 0L)) : Data(("message", UiText.Get("连接成功")));
            return true;
        }
        if (command == "settings.sync.readiness")
        {
            if (memberMode == "paused")
            {
                result = new SyncProviderReadiness(SyncProviderReadinessState.Ready);
                return true;
            }
            if (Flag(args, "recheck")) _iCloudPreviewRechecks++;
            result = _iCloudPreviewRechecks switch
            {
                0 => new SyncProviderReadiness(SyncProviderReadinessState.SignedOut,
                    UiText.Get("请在系统设置中登录 Apple 账户并开启 iCloud 云盘。")),
                1 => new SyncProviderReadiness(SyncProviderReadinessState.Ready),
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
