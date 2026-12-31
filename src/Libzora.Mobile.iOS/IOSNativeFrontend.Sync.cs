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
        if (command.StartsWith("settings.sync.history.", StringComparison.Ordinal))
            return await DispatchCloudHistoryAsync(command, args, service, token, operation);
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
            return await ReadSyncPageAsync(service, args, token);

        if (command is "settings.sync.reset.info" or "settings.sync.reset")
            return await DispatchCloudResetAsync(command, args, service, token);
        var expected = ExpectedAccountScope(args);
        // Network-backed, scoped presentation only. The ordinary settings page
        // stays local and never treats Pro or a cached quota as a transfer grant.
        if (command == "settings.sync.official")
            return await ReadOfficialCloudStorageAsync(args, token, forSync: true);

        var current = await service.LoadLocalConnectionProfileAsync(token);
        var settings = command == "settings.sync.run" ? current.Settings : ReadSyncSettings(args, current.Settings);
        if (settings.Provider == SyncProvider.OfficialCloud)
        {
            var source = command == "settings.sync.run" ? args : args.GetProperty("settings");
            if (!settings.Enabled || !IOSNativeRequestPolicy.IsOfficialCloudCommand(command, OptionalText(source, "providerId"))
                || !HasOfficialCloudProvider(service)
                || !IOSNativeRequestPolicy.MayCheckOfficialCloud(
                    await modules.Accounts.Service.GetStatusAsync(cancellationToken: token), modules.DataRegion, DateTimeOffset.UtcNow))
                throw new InvalidOperationException(UiText.Get("官方云空间暂未开放。"));
        }
        using var syncScope = await modules.Accounts.Membership.TrackSyncAsync(settings.Provider, token);
        syncScope.RequireScope(expected);
        token = syncScope.Token;
        syncScope.RequireOwner(current.Settings with { AccountRegion = modules.DataRegion });
        if (command != "settings.sync.run")
            settings = settings with { AccountRegion = modules.DataRegion, ProviderChosenByUser = true };
        if (IOSNativeRequestPolicy.RequiresLibrarySyncConfirmation(command, current.LibrarySyncConfirmed, settings))
        {
            if (!await ConfirmLibrarySyncAsync(token))
                throw new InvalidOperationException(UiText.Get("已取消，未启用同步。"));
        }
        switch (command)
        {
            case "settings.sync.access":
                var deadline = await syncScope.AuthorizeAsync();
                return Data(("syncUntil", deadline?.ToUnixTimeMilliseconds() ?? 0L));
            case "settings.sync.readiness":
                // The raw local snapshot never probes or binds the Apple account.
                return await service.CheckProviderReadinessAsync(settings, token);
            case "settings.sync.test":
                await service.TestConnectionUsingLocalKeyAsync(settings, token);
                return Data(("message", UiText.Get("连接成功")));
            case "settings.sync.save":
                if (await PrepareCloudGenerationOnSaveAsync(service, expected, current, settings, token))
                    return Data(("requiresKeySetup", true), ("resumesAutomaticServices", false));
                var saved = await service.SaveConnectionUsingLocalKeyAsync(current.DeviceId, settings, token);
                _lastBookSyncStatuses = null;
                _shell.RefreshRealtimeSyncListener();
                return Data(("resumesAutomaticServices", saved.Enabled && saved.AutomaticSyncEnabled));
            case "settings.sync.run":
                // Run never writes settings, enables sync or consumes fields
                // from a draft. The transfer gate rechecks the saved profile.
                var selected = OptionalText(args, "providerId");
                if (!IOSNativeRequestPolicy.MayRunSavedSync(settings, selected))
                    throw new InvalidOperationException(UiText.Get("请先保存并启用当前同步方式。"));
                var active = await service.LoadSettingsAsync(token);
                if (!IOSNativeRequestPolicy.MayRunSavedSync(active.Settings, selected))
                    throw new InvalidOperationException(UiText.Get("请先保存并启用当前同步方式。"));
                return await RunNativeSyncAsync(active, OptionalText(args, "syncRunId"), token, operation);
            case "settings.sync.import":
                await syncScope.AuthorizeAsync();
                var importDraft = settings with { EncryptionKey = string.Empty };
                var files = await _shell.Services.ImportSource.PickFilesAsync(token);
                try
                {
                    if (files.Count == 0) return SyncFormData(importDraft);
                    if (files.Count != 1) throw new InvalidOperationException(UiText.Get("请选择一个同步参数文件。"));
                    var imported = await SyncConnectionProfileService.ImportAsync(files[0], importDraft, token);
                    return SyncFormData(imported with { Enabled = false });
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

    private async Task<object> RunNativeSyncAsync(S3SyncStoredSettings active, string? runId,
        CancellationToken token, MobileDataCoordinator.OperationLease operation)
    {
        using var background = new IOSBackgroundWork.SyncLease(token);
        try
        {
            var syncToken = background.Token;
            var account = await _shell.Modules.Accounts.Service.GetStatusAsync(validateSession: false, cancellationToken: syncToken);
            syncToken.ThrowIfCancellationRequested();
            if (!IOSNativeRequestPolicy.MayPullSavedSync(active.Settings, account))
                throw new InvalidOperationException(SyncAccessMessage(SyncBuyoutSession.WrongAccount));
            // Publish ownership on the engine's first progress, after the shared
            // transfer gate. A queued manual/pull run must not steal progress
            // from the automatic transfer currently executing ahead of it.
            var progress = Guid.TryParse(runId, out _) ? new NativeAutomaticSyncProgress(runId!, () =>
                Publish(Data(("type", "syncRun"), ("sessionId", runId), ("providerId", active.Settings.EffectiveProviderId),
                    ("account", account), ("busy", true), ("message", UiText.Get("正在准备同步任务…")))),
                OnNativeRemoteSyncApplied) : null;
            await _shell.Modules.Library.Books.InitializeAsync(syncToken);
            await _shell.EnsureReaderDataAsync();
            var result = await _shell.Sync.RunAsync(active, progress,
                (exception, cancellationToken) => ConfirmAsync(UiText.Get("确认同步删除"),
                    UiText.Get("{0}\n\n继续后，这些删除会同步到其他设备。", UiText.Localize(exception.Message)),
                    UiText.Get("同步这些删除"), cancellationToken),
                syncToken, operation);
            if (result is not null)
                OnNativeSyncApplied(result);
            return Data(("message", result is null ? UiText.Get("已取消，未同步删除。") : result.IsPartial
                ? UiText.Get("同步未完成：新增 {0} 本书，下载 {1} 个文件；请重试。", result.BooksAdded, result.FilesDownloaded)
                : result.Changed ? UiText.Get("同步完成：新增 {0} 本，下载 {1} 个文件，应用 {2} 条批注。", result.BooksAdded, result.FilesDownloaded, result.AnnotationsApplied)
                : UiText.Get("同步完成，当前已是最新。")),
                ("warning", result?.Warning is { } warning ? UiText.Localize(warning) : null),
                ("syncRunId", runId), ("missingBookIds", result?.MissingBookIds.ToArray()),
                ("success", result is { IsPartial: false }));
        }
        catch (OperationCanceledException) when (background.Expired && !token.IsCancellationRequested)
        {
            return Data(("message", UiText.Get("后台同步已暂停。点按“继续同步”可接着处理。")), ("paused", true));
        }
        catch (CloudRestoreRequiredException exception)
        {
            PromptCloudRestoreRequired(exception.CloudEpoch, automatic: false);
            throw;
        }
        catch (SyncQuotaExceededException) when (active.Settings.Provider == SyncProvider.OfficialCloud)
        {
            throw new InvalidOperationException(UiText.Get("官方云空间不足或订阅已到期。请检查云空间后重试。"));
        }
        catch (SyncRateLimitedException exception) when (active.Settings.Provider == SyncProvider.OfficialCloud)
        {
            var seconds = Math.Max(1, (int)Math.Min(int.MaxValue, Math.Ceiling(exception.RetryAfter?.TotalSeconds ?? 30)));
            throw new InvalidOperationException(UiText.Get("官方云同步暂时繁忙，请在 {0} 秒后重试。", seconds));
        }
    }

    private sealed class NativeSyncProgress(string runId) : IProgress<string>, IProgress<S3SyncFileProgress>
    {
        private readonly IOSBookUploadProgress _uploads = new();
        private readonly object _speedGate = new();
        private readonly Queue<(long TickMs, long Bytes)> _speedWindow = new();
        private string? _speedFile;
        private long _speedTotal;
        private long _lastCompletedBytes;
        private double _smoothedBytesPerSecond;
        private string? _lastLoggedUploadFile;
        private string? _lastLoggedDownloadFile;

        public void Report(string message)
        {
            lock (_speedGate) ResetSpeedWindow();
            var localized = UiText.Localize(message);
            Send(message, null, null, null, null, string.IsNullOrWhiteSpace(localized) ? null : localized);
        }

        public void Report(S3SyncFileProgress progress)
        {
            double? fileProgress = progress.TotalBytes > 0
                ? Math.Clamp((double)progress.CompletedBytes / progress.TotalBytes, 0d, 1d)
                : null;
            if (progress.BookId is { } bookId)
            {
                if (_uploads.Update(progress) is { } upload)
                    Publish(Data(("type", "bookSyncProgress"), ("sessionId", runId), ("bookId", bookId.ToString()),
                        ("direction", "upload"), ("progress", upload.Ratio), ("status", upload.Confirmed ? "uploaded" : "uploading")));
                else if (fileProgress is { } ratio && progress.Stage is S3SyncFileStage.Downloading or S3SyncFileStage.Downloaded)
                    Publish(Data(("type", "bookSyncProgress"), ("sessionId", runId), ("bookId", bookId.ToString()),
                        ("direction", "download"), ("progress", ratio)));
            }
            var uploadBytesPerSecond = SampleUploadSpeed(progress);
            string? historyEntry = null;
            if (!string.IsNullOrWhiteSpace(progress.FileName))
            {
                if (progress.Stage == S3SyncFileStage.Uploading && !string.Equals(_lastLoggedUploadFile, progress.FileName, StringComparison.Ordinal))
                {
                    _lastLoggedUploadFile = progress.FileName;
                    var totalMb = (progress.TotalBytes > 0 ? progress.TotalBytes : progress.Bytes) / 1_000_000d;
                    historyEntry = UiText.Get("开始上传 {0}（{1:F1} MB）", progress.FileName, totalMb);
                }
                else if (progress.Stage == S3SyncFileStage.Checked && progress.Bytes > 0)
                {
                    if (string.Equals(_lastLoggedUploadFile, progress.FileName, StringComparison.Ordinal))
                        _lastLoggedUploadFile = null;
                    historyEntry = UiText.Get("已上传 {0}（{1:F1} MB）", progress.FileName, progress.Bytes / 1_000_000d);
                }
                else if (progress.Stage == S3SyncFileStage.Downloading && !string.Equals(_lastLoggedDownloadFile, progress.FileName, StringComparison.Ordinal))
                {
                    _lastLoggedDownloadFile = progress.FileName;
                    historyEntry = UiText.Get("正在下载《{0}》…", progress.FileName);
                }
                else if (progress.Stage == S3SyncFileStage.Downloaded)
                {
                    if (string.Equals(_lastLoggedDownloadFile, progress.FileName, StringComparison.Ordinal))
                        _lastLoggedDownloadFile = null;
                    historyEntry = UiText.Get("已下载《{0}》", progress.FileName);
                }
            }
            var message = progress.Stage switch
            {
                S3SyncFileStage.CheckingCloud => UiText.Get("正在检查云端是否已有 {0}…", progress.FileName),
                S3SyncFileStage.Verifying => UiText.Get("正在校验 {0}…", progress.FileName),
                S3SyncFileStage.Encrypting => UiText.Get("正在加密 {0}…", progress.FileName),
                S3SyncFileStage.Uploading when progress.TotalBytes > 0 && progress.CompletedBytes > 0 =>
                    UiText.Get("正在上传 {0}（{1:F1} / {2:F1} MB）…", progress.FileName,
                        Math.Min(progress.CompletedBytes, progress.TotalBytes) / 1_000_000d,
                        progress.TotalBytes / 1_000_000d),
                S3SyncFileStage.Uploading => UiText.Get("正在上传 {0}（{1:F1} MB）…", progress.FileName, progress.Bytes / 1_000_000d),
                S3SyncFileStage.Downloading => UiText.Get("正在下载《{0}》…", progress.FileName),
                _ => ""
            };
            Send(message, progress.Completed, progress.Total,
                progress.Stage is S3SyncFileStage.Checked or S3SyncFileStage.Downloaded ? 0d : fileProgress,
                uploadBytesPerSecond, historyEntry);
        }

        private long? SampleUploadSpeed(S3SyncFileProgress progress)
        {
            lock (_speedGate)
            {
                var isTransfer = progress.Stage is S3SyncFileStage.Uploading or S3SyncFileStage.Downloading;
                if (!isTransfer || progress.TotalBytes <= 0 || progress.CompletedBytes <= 0)
                {
                    ResetSpeedWindow();
                    return null;
                }
                var now = Environment.TickCount64;
                var completed = Math.Min(progress.CompletedBytes, progress.TotalBytes);
                if (!string.Equals(_speedFile, progress.FileName, StringComparison.Ordinal)
                    || _speedTotal != progress.TotalBytes
                    || completed < _lastCompletedBytes)
                {
                    ResetSpeedWindow();
                    _speedFile = progress.FileName;
                    _speedTotal = progress.TotalBytes;
                    _lastCompletedBytes = completed;
                    _speedWindow.Enqueue((now, completed));
                    return null;
                }
                var delta = completed - _lastCompletedBytes;
                if (delta > 4_000_000)
                {
                    // Treat large single-tick checkpoint jumps (e.g. resumed parts) as a new baseline.
                    _speedWindow.Clear();
                    _lastCompletedBytes = completed;
                    _speedWindow.Enqueue((now, completed));
                    return null;
                }
                if (delta > 0)
                {
                    _lastCompletedBytes = completed;
                    _speedWindow.Enqueue((now, completed));
                }
                while (_speedWindow.Count > 1 && now - _speedWindow.Peek().TickMs > 5_000)
                    _speedWindow.Dequeue();
                if (_speedWindow.Count < 2)
                    return _smoothedBytesPerSecond >= 1 ? (long)Math.Round(_smoothedBytesPerSecond) : null;
                var oldest = _speedWindow.Peek();
                var elapsedMs = now - oldest.TickMs;
                if (elapsedMs < 400)
                    return _smoothedBytesPerSecond >= 1 ? (long)Math.Round(_smoothedBytesPerSecond) : null;
                var windowBytes = completed - oldest.Bytes;
                if (windowBytes <= 0)
                    return _smoothedBytesPerSecond >= 1 ? (long)Math.Round(_smoothedBytesPerSecond) : null;
                var instant = windowBytes * 1000d / elapsedMs;
                _smoothedBytesPerSecond = _smoothedBytesPerSecond <= 0 ? instant : _smoothedBytesPerSecond * 0.6 + instant * 0.4;
                return (long)Math.Round(_smoothedBytesPerSecond);
            }
        }

        private void ResetSpeedWindow()
        {
            _speedWindow.Clear();
            _speedFile = null;
            _speedTotal = 0;
            _lastCompletedBytes = 0;
        }

        private void Send(string message, int? completed, int? total, double? fileProgress, long? uploadBytesPerSecond, string? historyEntry = null) =>
            Publish(Data(("type", "syncProgress"), ("sessionId", runId),
                ("message", UiText.Localize(message)),
                ("completedFiles", completed), ("totalFiles", total),
                ("progress", fileProgress),
                ("uploadBytesPerSecond", uploadBytesPerSecond),
                ("historyEntry", historyEntry is null ? null : UiText.Localize(historyEntry))));
    }

    private Task<bool> ConfirmLibrarySyncAsync(CancellationToken token) =>
        ConfirmAsync(UiText.Get("将本机书库同步至当前账号？"),
            UiText.Get("本机现有书籍、批注和阅读进度将与当前账号对应的云端书库合并，不会迁移原账号的云端数据。同步将使用「备份与恢复」中设置的密钥；其他设备需使用相同密钥。"),
            UiText.Get("确认并继续"), token);

    private static string SyncAccessMessage(string source) => source switch
    {
        SyncBuyoutSession.OfficialCloudRequirement => UiText.Get("官方云同步需要有效的云订阅或云试用。"),
        SyncBuyoutSession.Requirement => UiText.Get("本地阅读和备份免费。试用期内与永久买断享有相同的多端同步功能。"),
        SyncBuyoutSession.WrongAccount => UiText.Get("请登录保存此连接的原 Libzora 账号。"),
        SyncBuyoutSession.Unbound => UiText.Get("同步已暂停。请确认并保存设置，将此连接绑定至当前账号。"),
        SyncBuyoutSession.Unavailable => UiText.Get("此区域的账号同步功能尚未开放，本地阅读不受影响。"),
        SyncBuyoutSession.SignIn => UiText.Get("登录 Libzora 账号后可使用同步，本地阅读和备份不受影响。"),
        _ => UiText.Localize(source)
    };

    private static bool HasOfficialCloudProvider(S3SyncService service) =>
        service.AvailableProviders.Any(option => option.Provider == SyncProvider.OfficialCloud && option.Id == OfficialCloudProviderFactory.ProviderId);

    private async Task<object> ReadSyncPageAsync(S3SyncService service, JsonElement args, CancellationToken token)
    {
        var account = await _shell.Modules.Accounts.Service.GetStatusAsync(cancellationToken: token);
        var now = DateTimeOffset.UtcNow;
        // Official is appended to the Swift picker only after an authenticated
        // capability reply. Never advertise a retired/custom lookalike.
        var available = service.AvailableProviders.Where(provider => provider.Provider != SyncProvider.OfficialCloud
            && provider.Id != OfficialCloudProviderFactory.ProviderId).Select(provider =>
            Data(("provider", (int)provider.Provider), ("providerId", provider.Id), ("displayName", provider.DisplayName))).ToArray();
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
        // A cold start during maintenance may have no live perks DTO. Only the
        // separate, session-bound personal-sync proof may restore this editor.
        async Task<DateTimeOffset?> PersonalDeadline(AccountStatus current, DateTimeOffset at)
        {
            if (!owner || !current.IsLoggedIn || !IOSMemberPerks.CanVerify(current, at)) return null;
            var live = SameMemberScope(_perkScope, current)
                ? BoundedPerkDeadline(current, _perkStatus, _verifiedAt, at) : null;
            return live ?? await _shell.Modules.Accounts.Service.PersonalSyncDisplayDeadlineAsync(PerkScope(current), token);
        }
        var verified = await PersonalDeadline(account, now);
        var summary = !AccountAvailability.IsAccountAvailable(account.Region) ? SyncAccessMessage(SyncBuyoutSession.Unavailable)
            : !account.IsLoggedIn ? SyncAccessMessage(SyncBuyoutSession.SignIn)
            : verified is null ? UiText.Get("需要试用会员或永久会员。")
            : !owner ? SyncAccessMessage(SyncBuyoutSession.WrongAccount)
            : await Task.Run(() => SyncSummaryAsync(service, stored, token), token);
        // Reading the local profile and sync baseline can suspend. Never
        // bridge a previous session's credentials if scope changed meanwhile.
        var latest = await _shell.Modules.Accounts.Service.GetStatusAsync(cancellationToken: token);
        if (!SameMemberScope(account, latest) || latest.RequiresDataRestart)
            return Preview(latest, SyncAccessMessage(SyncBuyoutSession.SignIn));
        var access = await PersonalDeadline(latest, DateTimeOffset.UtcNow);
        var finalScope = await _shell.Modules.Accounts.Service.GetStatusAsync(cancellationToken: token);
        if (!SameMemberScope(latest, finalScope) || finalScope.RequiresDataRestart)
            return Preview(finalScope, SyncAccessMessage(SyncBuyoutSession.SignIn));
        if (verified is not null && owner && access is null)
            summary = UiText.Get("需要试用会员或永久会员。");
        var officialCandidate = owner && HasOfficialCloudProvider(service)
            && IOSNativeRequestPolicy.MayCheckOfficialCloud(latest, _shell.Modules.DataRegion, DateTimeOffset.UtcNow);
        var savedOfficial = officialCandidate && profile.Provider == SyncProvider.OfficialCloud;
        var showProfile = access is not null;
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("personalEditor", out var editor))
        {
            var expected = ExpectedAccountScope(args);
            if (!savedOfficial || !showProfile || expected.AccountId != latest.User?.Id || expected.Region != latest.Region
                || expected.ServerUrl != latest.ServerUrl || expected.SessionGeneration != latest.SessionGeneration)
                throw new InvalidOperationException(SyncAccessMessage(SyncBuyoutSession.WrongAccount));
            return SyncFormData(IOSNativeRequestPolicy.PersonalEditor(profile, editor.GetString()));
        }
        var catalog = service.AvailableProviders;
        var match = catalog.FirstOrDefault(option => option.Provider == profile.Provider
            && string.Equals(option.Id, profile.EffectiveProviderId, StringComparison.OrdinalIgnoreCase)
            && (option.Provider != SyncProvider.OfficialCloud || officialCandidate));
        var preferred = IOSNativeRequestPolicy.MayPreviewICloud(profile)
            ? catalog.FirstOrDefault(option => option.Provider == SyncProvider.ICloud) : null;
        var choice = preferred ?? match ?? catalog.FirstOrDefault(option => option.Provider != SyncProvider.OfficialCloud);
        var provider = choice?.Provider ?? SyncProvider.S3;
        var customId = choice is { Provider: SyncProvider.Custom } custom ? custom.Id : string.Empty;
        // A subscriber need not own a separate personal-storage buyout. For
        // official-only access expose switches, never other providers' secrets.
        var draft = (showProfile && profile.Provider != SyncProvider.OfficialCloud ? profile : new S3SyncSettings()) with
        {
            Provider = provider, CustomProviderId = customId,
            ProviderChosenByUser = (showProfile || savedOfficial) && profile.ProviderChosenByUser,
            Enabled = (showProfile || savedOfficial) && profile.Enabled && match is not null,
            AutomaticSyncEnabled = !(showProfile || savedOfficial) || profile.AutomaticSyncEnabled,
            DownloadBookFilesOnSync = (showProfile || savedOfficial) && profile.DownloadBookFilesOnSync
        };
        return Data(("settings", SyncFormData(draft)),
            ("hasKey", (showProfile || officialCandidate) && !string.IsNullOrWhiteSpace(profile.EncryptionKey)),
            ("officialCandidate", officialCandidate),
            ("enabled", profile.Enabled), ("suspended", stored.Suspended), ("summary", summary), ("providers", available),
            ("sessionGeneration", account.SessionGeneration),
            ("access", access is { } deadline ? Data(("syncUntil", deadline.ToUnixTimeMilliseconds())) : null));
    }

    // Explicit UI allowlist: never serialize the encryption key, account
    // binding, or hidden provider secret bags through the settings bridge.
    private static object SyncFormData(S3SyncSettings value) => Data(
        ("provider", (int)value.Provider), ("providerId", value.EffectiveProviderId), ("providerChosenByUser", value.ProviderChosenByUser),
        ("enabled", value.Enabled), ("automaticSyncEnabled", value.AutomaticSyncEnabled),
        ("downloadBookFilesOnSync", value.DownloadBookFilesOnSync), ("endpoint", value.Endpoint),
        ("accessKey", value.AccessKey), ("secretKey", value.SecretKey), ("webDavEndpoint", value.WebDavEndpoint),
        ("webDavUsername", value.WebDavUsername), ("webDavPassword", value.WebDavPassword),
        ("bucket", value.Bucket), ("region", value.Region), ("pathStyle", value.PathStyle),
        ("skipTlsVerify", value.SkipTlsVerify), ("prefix", value.Prefix));

    private static async Task<string> SyncSummaryAsync(S3SyncService service, S3SyncStoredSettings stored, CancellationToken token)
    {
        if (stored.Suspended) return UiText.Get("同步已暂停，原配置已保留。请手动恢复同步。");
        if (!stored.Settings.ProviderChosenByUser) return UiText.Get("尚未启用同步");
        if (stored.Settings.Provider == SyncProvider.ICloud && !stored.Settings.Enabled) return "";
        if (!stored.Settings.IsConfigured) return UiText.Get("选择同步方式并保存后可与其他设备同步");
        var status = await service.TryGetStatusAsync(stored.DeviceId, stored.Settings, token);
        if (status is null) return "";
        return status.LastSyncAt is { } last
            ? UiText.Get("上次同步 {0:yyyy/MM/dd HH:mm} · {1} 本", last.LocalDateTime, status.SnapshotBookCount)
                + (status.PendingFileDownloadCount > 0 ? UiText.Get(" · {0} 个文件待下载", status.PendingFileDownloadCount) : "")
            : UiText.Get("尚未同步");
    }

    private S3SyncSettings ReadSyncSettings(JsonElement args, S3SyncSettings current)
    {
        var raw = args.GetProperty("settings");
        var draft = Read(raw, current, IOSNativeJsonContext.Default.S3SyncSettings);
        if (draft.Provider == SyncProvider.AccountServer)
            throw new InvalidOperationException(MemberEntitlements.AccountCloudRequirement);
        // The catalog uses stable IDs and may grow; new providers stay
        // preview-only until they have a dedicated safe editor.
        if (draft.Provider is not (SyncProvider.S3 or SyncProvider.WebDav or SyncProvider.ICloud or SyncProvider.OfficialCloud)
            || !_shell.Modules.Sync.Service.AvailableProviders.Any(provider =>
                provider.Provider == draft.Provider && string.Equals(provider.Id, draft.EffectiveProviderId, StringComparison.Ordinal)))
            throw new InvalidOperationException(UiText.Get("当前平台不支持此同步方式。"));
        if (draft.Provider == SyncProvider.OfficialCloud)
            return IOSNativeRequestPolicy.OfficialCloudDraft(current, draft);
        var common = current with
        {
            Provider = draft.Provider, Enabled = draft.Enabled, AutomaticSyncEnabled = draft.AutomaticSyncEnabled,
            DownloadBookFilesOnSync = draft.DownloadBookFilesOnSync, Prefix = draft.Provider == SyncProvider.ICloud ? "libzora" : draft.Prefix,
            SkipTlsVerify = draft.Provider == SyncProvider.ICloud ? current.SkipTlsVerify : draft.SkipTlsVerify
        };
        // Ignore forged, irrelevant credential fields as well as hiding them
        // in Swift; each provider only edits its own persisted fields.
        return S3SyncSettings.Normalize(draft.Provider switch
        {
            SyncProvider.S3 => common with
            {
                Endpoint = draft.Endpoint, AccessKey = draft.AccessKey, SecretKey = draft.SecretKey,
                Bucket = draft.Bucket, Region = draft.Region, PathStyle = draft.PathStyle
            },
            SyncProvider.WebDav => common with
            {
                WebDavEndpoint = draft.WebDavEndpoint, WebDavUsername = draft.WebDavUsername, WebDavPassword = draft.WebDavPassword
            },
            _ => common
        });
    }
}
#endif
