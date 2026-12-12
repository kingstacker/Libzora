#if LIBZORA_SWIFT_UI
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    private S3SyncSettings? _syncDraft;

    private async Task<object> DispatchSyncSettingsAsync(string command, JsonElement args, CancellationToken token,
        MobileDataCoordinator.OperationLease operation)
    {
        var modules = _shell.Modules;
        // Keep the initiating account alive across async validation, picker and
        // deletion prompts. The engine still authorizes after its transfer gate.
        using var syncScope = command is "settings.sync.get" or "settings.sync.local" ? null
            : await modules.Accounts.Membership.TrackSyncAsync(_syncDraft?.Provider ?? SyncProvider.S3, token);
        if (syncScope is not null)
        {
            syncScope.RequireScope(ExpectedAccountScope(args));
            token = syncScope.Token;
            if (command is "settings.sync.access" or "settings.sync.import" or "settings.sync.export")
            {
                var profile = await modules.Sync.Service.LoadSettingsAsync(token);
                syncScope.RequireOwner(profile.Settings);
                await syncScope.AuthorizeAsync();
            }
        }
        switch (command)
        {
            case "settings.sync.access":
                return Data();
            case "settings.sync.local":
            {
                // Never apply provider fields from a locked form. Backups share
                // the local encryption key and must work without a membership.
                var local = await modules.Sync.Service.LoadSettingsAsync(token);
                var account = await modules.Accounts.Service.GetStatusAsync(cancellationToken: token);
                if (account.SessionGeneration != args.GetProperty("expectedSessionGeneration").GetInt64())
                    throw new DeviceFeatureRequiredException(SyncBuyoutSession.SignIn);
                var updated = local.Settings with { Enabled = false };
                if (args.TryGetProperty("encryptionKey", out var key))
                {
                    if (local.Suspended || local.Settings.Enabled || !Flag(args, "encryptionKeyConfirmed"))
                        throw new InvalidOperationException(UiText.Get("请先确认同步密钥。"));
                    updated = updated with { EncryptionKey = key.GetString() ?? throw new InvalidOperationException() };
                }
                await modules.Sync.Service.SaveSettingsAsync(local.DeviceId, updated, token);
                return Data();
            }
            case "settings.sync.get":
                var stored = await Task.Run(() => modules.Sync.Service.LoadSettingsAsync(token), token);
                _syncDraft = stored.Settings;
                return Data(("settings", stored.Settings), ("suspended", stored.Suspended), ("summary", await Task.Run(() => SyncSummaryAsync(stored, token), token)),
                    ("providers", modules.Sync.Service.AvailableProviders.Select(provider =>
                        Data(("provider", (int)provider.Provider), ("displayName", provider.DisplayName))).ToArray()));
            case "settings.sync.readiness":
                // Recheck only the existing draft: LoadSettingsAsync can bind a system account
                // synchronously and must not run before the bounded background readiness probe.
                return await modules.Sync.Service.CheckProviderReadinessAsync(
                    ReadSyncSettings(args, _syncDraft ?? new S3SyncSettings()), token);
            case "settings.sync.save":
            case "settings.sync.test":
            case "settings.sync.run":
                var current = await modules.Sync.Service.LoadSettingsAsync(token);
                var settings = ReadSyncSettings(args, _syncDraft ?? current.Settings);
                // Saving this form records the user's explicit provider choice.
                settings = settings with { AccountRegion = modules.DataRegion, ProviderChosenByUser = true };
                if (command == "settings.sync.run") settings = settings with { Enabled = true };
                if ((settings.Enabled || command != "settings.sync.save") && settings.Validate() is { } invalid)
                    throw new InvalidOperationException(invalid);
                if (command == "settings.sync.test")
                {
                    await modules.Sync.Service.TestConnectionAsync(settings, token);
                    return Data(("message", UiText.Get("连接成功")));
                }
                if (!string.Equals(settings.EncryptionKey, current.Settings.EncryptionKey, StringComparison.Ordinal)
                    && !Flag(args, "encryptionKeyConfirmed"))
                    throw new InvalidOperationException(UiText.Get("请先确认同步密钥。"));
                await modules.Sync.Service.SaveSettingsAsync(current.DeviceId, settings, token);
                // Platform account bindings are added by the service on save.
                settings = (await modules.Sync.Service.LoadSettingsAsync(token)).Settings;
                _syncDraft = settings;
                if (command == "settings.sync.save") return Data();
                await modules.Library.Books.InitializeAsync(token);
                await _shell.EnsureReaderDataAsync();
                var result = await _shell.Sync.RunAsync(new S3SyncStoredSettings(current.DeviceId, settings),
                    new Progress<string>(message => Publish(Data(("type", "status"), ("channel", "sync"), ("message", UiText.Localize(message))))),
                    (exception, _) => ConfirmAsync(UiText.Get("确认同步删除"), UiText.Get("{0}\n\n继续后，这些删除会同步到其他设备。", UiText.Localize(exception.Message)), UiText.Get("同步这些删除")), token, operation);
                return Data(("message", result is null ? UiText.Get("已取消，未同步删除。") : result.IsPartial
                    ? UiText.Get("同步未完成：新增 {0} 本书，下载 {1} 个文件；请重试。", result.BooksAdded, result.FilesDownloaded)
                    : result.Changed ? UiText.Get("同步完成：新增 {0} 本，下载 {1} 个文件，应用 {2} 条批注。", result.BooksAdded, result.FilesDownloaded, result.AnnotationsApplied)
                    : UiText.Get("同步完成，当前已是最新。")), ("warning", result?.Warning is { } warning ? UiText.Localize(warning) : null));
            case "settings.sync.import":
                var syncCurrent = await modules.Sync.Service.LoadSettingsAsync(token);
                var importDraft = ReadSyncSettings(args, _syncDraft ?? syncCurrent.Settings);
                var files = await _shell.Services.ImportSource.PickFilesAsync(token);
                try
                {
                    if (files.Count == 0) return importDraft;
                    if (files.Count != 1) throw new InvalidOperationException(UiText.Get("请选择一个同步参数文件。"));
                    _syncDraft = await SyncConnectionProfileService.ImportAsync(files[0], importDraft, token);
                    return _syncDraft;
                }
                finally { _shell.Services.ImportSource.ReleaseFiles(files); }
            case "settings.sync.export":
                var exportCurrent = await modules.Sync.Service.LoadSettingsAsync(token);
                await ExportSyncProfileAsync(ReadSyncSettings(args, _syncDraft ?? exportCurrent.Settings), token);
                break;
            default: throw new InvalidOperationException(UiText.Get("未知设置操作：{0}", command));
        }
        return Data();
    }

    private static string SyncAccessMessage(string source) => source switch
    {
        SyncBuyoutSession.Requirement => UiText.Get("本地阅读和备份免费，多端同步需永久买断。"),
        SyncBuyoutSession.WrongAccount => UiText.Get("请登录保存此连接的原 Libzora 账号。"),
        SyncBuyoutSession.Unbound => UiText.Get("同步已暂停。请确认并保存设置，将此连接绑定至当前账号。"),
        SyncBuyoutSession.Unavailable => UiText.Get("此区域的账号同步功能尚未开放，本地阅读不受影响。"),
        SyncBuyoutSession.SignIn => UiText.Get("请先登录当前区域的 Libzora 账号以验证同步权益。"),
        _ => UiText.Localize(source)
    };

    private async Task<string> SyncSummaryAsync(S3SyncStoredSettings stored, CancellationToken token)
    {
        if (_shell.Services.RequireSyncBuyout)
        {
            var account = await _shell.Modules.Accounts.Service.GetStatusAsync(cancellationToken: token);
            if (!AccountAvailability.IsAccountAvailable(account.Region)) return SyncAccessMessage(SyncBuyoutSession.Unavailable);
            if (account.RequiresDataRestart) return UiText.Get("区域已切换，请重新打开应用后使用该区域的独立书库和同步。");
            if (!account.IsLoggedIn) return SyncAccessMessage(SyncBuyoutSession.SignIn);
            if (stored.Suspended && stored.Settings.AccountUserId == Guid.Empty)
                return SyncAccessMessage(SyncBuyoutSession.Unbound);
        }
        if (!stored.Settings.IsConfigured) return UiText.Get("选择同步方式并保存后可与其他设备同步");
        var status = await _shell.Modules.Sync.Service.GetStatusAsync(stored.DeviceId, stored.Settings, token);
        return status.LastSyncAt is { } last
            ? UiText.Get("上次同步 {0:yyyy/MM/dd HH:mm} · {1} 本", last.LocalDateTime, status.SnapshotBookCount)
                + (status.PendingFileDownloadCount > 0 ? UiText.Get(" · {0} 个文件待下载", status.PendingFileDownloadCount) : "")
            : UiText.Get("尚未同步");
    }

    private S3SyncSettings ReadSyncSettings(JsonElement args, S3SyncSettings current)
    {
        var draft = Read(args.GetProperty("settings"), current, IOSNativeJsonContext.Default.S3SyncSettings);
        if (draft.Provider == SyncProvider.AccountServer)
            throw new InvalidOperationException(MemberEntitlements.AccountCloudRequirement);
        if (!_shell.Modules.Sync.Service.AvailableProviders.Any(provider => provider.Provider == draft.Provider))
            throw new InvalidOperationException(UiText.Get("当前平台不支持此同步方式。"));
        // Preserve service settings the phone doesn't edit, including fields
        // loaded by an imported connection profile.
        return S3SyncSettings.Normalize(current with
        {
            Provider = draft.Provider, Enabled = draft.Enabled, AutomaticSyncEnabled = draft.AutomaticSyncEnabled,
            DownloadBookFilesOnSync = draft.DownloadBookFilesOnSync, Endpoint = draft.Endpoint,
            AccessKey = draft.AccessKey, SecretKey = draft.SecretKey, WebDavEndpoint = draft.WebDavEndpoint,
            WebDavUsername = draft.WebDavUsername, WebDavPassword = draft.WebDavPassword,
            Bucket = draft.Bucket, Region = draft.Region, PathStyle = draft.PathStyle,
            SkipTlsVerify = draft.SkipTlsVerify, Prefix = draft.Prefix, EncryptionKey = draft.EncryptionKey,
            AccountRegion = current.AccountRegion, AccountServerUrl = current.AccountServerUrl, AccountUserId = current.AccountUserId
        });
    }
}
#endif
