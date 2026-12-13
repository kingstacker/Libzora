#if LIBZORA_SWIFT_UI
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    private async Task<object> DispatchSyncSettingsAsync(string command, JsonElement args, CancellationToken token,
        MobileDataCoordinator.OperationLease operation)
    {
        var modules = _shell.Modules;
        if (modules.Sync.Service is not S3SyncService service) throw new InvalidOperationException();
        if (command is "settings.sync.local.get" or "settings.sync.local")
        {
            // Never send a saved key or any provider credentials to the offline form.
            if (command == "settings.sync.local.get")
            {
                var state = await service.LocalBackupStateAsync(token);
                return Data(("hasKey", state.HasKey), ("enabled", state.Enabled), ("generation", state.Generation));
            }
            string? key = null;
            if (args.TryGetProperty("encryptionKey", out var supplied))
            {
                if (!Flag(args, "encryptionKeyConfirmed"))
                    throw new InvalidOperationException(UiText.Get("请先确认同步密钥。"));
                key = supplied.GetString() ?? throw new InvalidOperationException();
            }
            await service.SaveLocalBackupAsync(args.GetProperty("expectedSessionGeneration").GetInt64(), key, token);
            return Data();
        }
        // Preview uses a recent in-memory device observation for this exact
        // session. It never calls the membership API or contacts storage.
        if (command == "settings.sync.get")
            return await ReadSyncPageAsync(service, token);

        var expected = ExpectedAccountScope(args);
        var current = await service.LoadLocalConnectionProfileAsync(token);
        var settings = ReadSyncSettings(args, current.Settings);
        using var syncScope = await modules.Accounts.Membership.TrackSyncAsync(settings.Provider, token);
        syncScope.RequireScope(expected);
        token = syncScope.Token;
        syncScope.RequireOwner(current.Settings with { AccountRegion = modules.DataRegion });
        settings = settings with { AccountRegion = modules.DataRegion, ProviderChosenByUser = true };
        switch (command)
        {
            case "settings.sync.access":
                var deadline = await syncScope.AuthorizeAsync();
                return Data(("syncUntil", deadline?.ToUnixTimeMilliseconds() ?? 0L));
            case "settings.sync.readiness":
                // The raw local snapshot never probes or binds the Apple account.
                return await service.CheckProviderReadinessAsync(settings, token);
            case "settings.sync.save":
            case "settings.sync.test":
            case "settings.sync.run":
                if (command == "settings.sync.test")
                {
                    await service.TestConnectionUsingLocalKeyAsync(settings, token);
                    return Data(("message", UiText.Get("连接成功")));
                }
                if (command == "settings.sync.run") settings = settings with { Enabled = true };
                settings = await service.SaveConnectionUsingLocalKeyAsync(current.DeviceId, settings, token);
                if (command == "settings.sync.save")
                    return Data(("resumesAutomaticServices", settings.Enabled && settings.AutomaticSyncEnabled));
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
                await syncScope.AuthorizeAsync();
                var importDraft = settings with { EncryptionKey = string.Empty };
                var files = await _shell.Services.ImportSource.PickFilesAsync(token);
                try
                {
                    if (files.Count == 0) return SyncFormData(importDraft);
                    if (files.Count != 1) throw new InvalidOperationException(UiText.Get("请选择一个同步参数文件。"));
                    var imported = await SyncConnectionProfileService.ImportAsync(files[0], importDraft, token);
                    return SyncFormData(imported);
                }
                finally { _shell.Services.ImportSource.ReleaseFiles(files); }
            case "settings.sync.export":
                await syncScope.AuthorizeAsync();
                await ExportSyncProfileAsync(settings with { EncryptionKey = string.Empty }, token);
                break;
            default: throw new InvalidOperationException(UiText.Get("未知设置操作：{0}", command));
        }
        return Data();
    }

    private static string SyncAccessMessage(string source) => source switch
    {
        SyncBuyoutSession.Requirement => UiText.Get("本地阅读和备份免费。7 天试用期内与永久买断享有相同的多端同步功能。"),
        SyncBuyoutSession.WrongAccount => UiText.Get("请登录保存此连接的原 Libzora 账号。"),
        SyncBuyoutSession.Unbound => UiText.Get("同步已暂停。请确认并保存设置，将此连接绑定至当前账号。"),
        SyncBuyoutSession.Unavailable => UiText.Get("此区域的账号同步功能尚未开放，本地阅读不受影响。"),
        SyncBuyoutSession.SignIn => UiText.Get("请先登录当前区域的 Libzora 账号以验证同步权益。"),
        _ => UiText.Localize(source)
    };

    private async Task<object> ReadSyncPageAsync(S3SyncService service, CancellationToken token)
    {
        var account = await _shell.Modules.Accounts.Service.GetStatusAsync(cancellationToken: token);
        var now = DateTimeOffset.UtcNow;
        var available = service.AvailableProviders.Select(provider =>
            Data(("provider", (int)provider.Provider), ("displayName", provider.DisplayName))).ToArray();
        object Preview(AccountStatus status, string message) =>
            Data(("settings", SyncFormData(new S3SyncSettings())), ("hasKey", false),
                ("enabled", false), ("summary", message), ("providers", available),
                ("sessionGeneration", status.SessionGeneration));
        if (account.RequiresDataRestart || account.Region != _shell.Modules.DataRegion)
            return Preview(account, SyncAccessMessage(SyncBuyoutSession.Unavailable));
        var stored = await service.LoadLocalConnectionProfileAsync(token);
        var profile = stored.Settings;
        var bound = profile.AccountUserId != Guid.Empty || profile.AccountServerUrl.Length != 0;
        var owner = !bound || (profile.AccountUserId == account.User?.Id && profile.AccountServerUrl == account.ServerUrl
            && profile.AccountRegion == account.Region);
        var verified = SameMemberScope(_perkScope, account)
            ? BoundedPerkDeadline(account, _perkStatus, _verifiedAt, now) : null;
        var summary = !AccountAvailability.IsAccountAvailable(account.Region) ? SyncAccessMessage(SyncBuyoutSession.Unavailable)
            : !account.IsLoggedIn ? SyncAccessMessage(SyncBuyoutSession.SignIn)
            : verified is null ? UiText.Get("需要 7 天试用会员或永久会员。")
            : !owner ? SyncAccessMessage(SyncBuyoutSession.WrongAccount)
            : await Task.Run(() => SyncSummaryAsync(stored, token), token);
        // Reading the local profile and sync baseline can suspend. Never
        // bridge a previous session's credentials if scope changed meanwhile.
        var latest = await _shell.Modules.Accounts.Service.GetStatusAsync(cancellationToken: token);
        if (!SameMemberScope(account, latest) || latest.RequiresDataRestart)
            return Preview(latest, SyncAccessMessage(SyncBuyoutSession.SignIn));
        var access = owner && AccountAvailability.IsAccountAvailable(latest.Region) && SameMemberScope(_perkScope, latest)
            ? BoundedPerkDeadline(latest, _perkStatus, _verifiedAt, DateTimeOffset.UtcNow) : null;
        if (verified is not null && owner && access is null)
            summary = UiText.Get("需要 7 天试用会员或永久会员。");
        var showProfile = access is not null;
        var provider = service.AvailableProviders.Any(item => item.Provider == profile.Provider) ? profile.Provider : SyncProvider.S3;
        var draft = showProfile ? profile with { Provider = provider, Enabled = profile.Enabled && profile.Provider == provider }
            : new S3SyncSettings { Provider = provider };
        return Data(("settings", SyncFormData(draft)), ("hasKey", showProfile && !string.IsNullOrWhiteSpace(profile.EncryptionKey)),
            ("enabled", profile.Enabled), ("summary", summary), ("providers", available),
            ("sessionGeneration", account.SessionGeneration),
            ("access", access is { } deadline ? Data(("syncUntil", deadline.ToUnixTimeMilliseconds())) : null));
    }

    // Explicit UI allowlist: never serialize the encryption key, account
    // binding, or hidden provider secret bags through the settings bridge.
    private static object SyncFormData(S3SyncSettings value) => Data(
        ("provider", (int)value.Provider), ("providerChosenByUser", value.ProviderChosenByUser),
        ("enabled", value.Enabled), ("automaticSyncEnabled", value.AutomaticSyncEnabled),
        ("downloadBookFilesOnSync", value.DownloadBookFilesOnSync), ("endpoint", value.Endpoint),
        ("accessKey", value.AccessKey), ("secretKey", value.SecretKey), ("webDavEndpoint", value.WebDavEndpoint),
        ("webDavUsername", value.WebDavUsername), ("webDavPassword", value.WebDavPassword),
        ("bucket", value.Bucket), ("region", value.Region), ("pathStyle", value.PathStyle),
        ("skipTlsVerify", value.SkipTlsVerify), ("prefix", value.Prefix));

    private async Task<string> SyncSummaryAsync(S3SyncStoredSettings stored, CancellationToken token)
    {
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
            SkipTlsVerify = draft.SkipTlsVerify, Prefix = draft.Prefix,
            AccountRegion = current.AccountRegion, AccountServerUrl = current.AccountServerUrl, AccountUserId = current.AccountUserId
        });
    }
}
#endif
