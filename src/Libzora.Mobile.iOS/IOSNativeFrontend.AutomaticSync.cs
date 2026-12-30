#if LIBZORA_SWIFT_UI
using Libzora.ApplicationServices;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    private async Task<(bool Started, S3SyncResult? Result)> RunNativeAutomaticSyncAsync(S3SyncStoredSettings stored,
        MobileSync.AutomaticRequest request, CancellationToken token, MobileDataCoordinator.OperationLease operation)
    {
        var account = await _shell.Modules.Accounts.Service.GetStatusAsync(validateSession: false, cancellationToken: token);
        if (!IOSNativeRequestPolicy.MayPullSavedSync(stored.Settings, account)) return (false, null);
        var runId = Guid.NewGuid().ToString();
        var progress = new NativeAutomaticSyncProgress(runId, () =>
            Publish(Data(("type", "syncRun"), ("sessionId", runId), ("providerId", stored.Settings.EffectiveProviderId),
                ("account", account), ("busy", true), ("message", UiText.Get("正在准备同步任务…")))),
            OnNativeRemoteSyncApplied);
        using var background = new IOSBackgroundWork.SyncLease(token);
        try
        {
            var result = await _shell.Sync.RunAutomaticAsync(stored, request, background.Token, operation, progress);
            if (result.Started)
                await Finish(result.Result is { IsPartial: false } ? "success" : "error",
                    result.Result is null ? UiText.Get("同步发现待确认的删除，请到同步页处理。") : NativeSyncResultMessage(result.Result),
                    result.Result?.MissingBookIds.ToArray());
            return result;
        }
        catch (OperationCanceledException) when (background.Expired && !token.IsCancellationRequested)
        {
            if (progress.Started) await Finish("paused", UiText.Get("后台同步已暂停。点按“继续同步”可接着处理。"));
            throw;
        }
        catch (OperationCanceledException)
        {
            if (progress.Started) await Finish("skipped", "");
            throw;
        }
        catch (CloudRestoreRequiredException exception)
        {
            if (!progress.Started) progress.Report(UiText.Get("云端书库已恢复"));
            await Finish("error", UiText.Localize(exception.Message));
            PromptCloudRestoreRequired(exception.CloudEpoch, automatic: true);
            throw;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!progress.Started) progress.Report(UiText.Get("同步失败"));
            await Finish("error", UiText.Get("同步失败") + " · " + UiText.Localize(error.Message));
            throw;
        }

        async Task Finish(string status, string message, Guid[]? missingBookIds = null)
        {
            var current = await _shell.Modules.Accounts.Service.GetStatusAsync(validateSession: false);
            if (current.User?.Id != account.User?.Id || current.Region != account.Region
                || current.ServerUrl != account.ServerUrl || current.SessionGeneration != account.SessionGeneration) return;
            if (_shell.Modules.Sync.Service is S3SyncService service)
            {
                var saved = await service.LoadLocalConnectionProfileAsync(default);
                if (!saved.Settings.Enabled || !SyncScheduleTarget.Same(stored, saved))
                { status = "skipped"; message = ""; }
            }
            Publish(Data(("type", "syncRun"), ("sessionId", runId), ("providerId", stored.Settings.EffectiveProviderId),
                ("account", account), ("busy", false), ("status", status), ("message", message),
                ("missingBookIds", status == "error" ? missingBookIds : null)));
        }
    }

    private static string NativeSyncResultMessage(S3SyncResult result) =>
        (result.IsPartial ? UiText.Get("同步未完成：新增 {0} 本书，下载 {1} 个文件；请重试。", result.BooksAdded, result.FilesDownloaded)
            : result.Changed ? UiText.Get("同步完成：新增 {0} 本，下载 {1} 个文件，应用 {2} 条批注。", result.BooksAdded, result.FilesDownloaded, result.AnnotationsApplied)
            : UiText.Get("同步完成，当前已是最新。"))
        + (result.Warning is { } warning ? " " + UiText.Localize(warning) : "");

    private sealed class NativeAutomaticSyncProgress(
        string runId,
        Action begin,
        Action<S3SyncRemoteApplied>? onRemoteApplied = null)
        : IProgress<string>, IProgress<S3SyncFileProgress>, IProgress<S3SyncRemoteApplied>
    {
        private readonly NativeSyncProgress _progress = new(runId);
        private int _started;
        public bool Started => Volatile.Read(ref _started) != 0;
        private void Begin() { if (Interlocked.Exchange(ref _started, 1) == 0) begin(); }
        public void Report(string message) { Begin(); _progress.Report(message); }
        public void Report(S3SyncFileProgress progress) { Begin(); _progress.Report(progress); }
        public void Report(S3SyncRemoteApplied applied) { Begin(); onRemoteApplied?.Invoke(applied); }
    }
}
#endif
