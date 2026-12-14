#if LIBZORA_SWIFT_UI
using Libzora.Core;
using Libzora.Infrastructure;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    // This command only starts a run. No client-supplied config, provider ID, account
    // or encryption key can change the selected connection or enable sync.
    private async Task<object> SyncFromShelfAsync(CancellationToken token)
    {
        using var operation = BeginOperation();
        var modules = _shell.Modules;
        if (modules.Sync.Service is not S3SyncService service) return Data();

        var account = await modules.Accounts.Service.GetStatusAsync(validateSession: false, cancellationToken: token);
        if (account.User is not { } user || account.RequiresDataRestart || account.Region != modules.DataRegion)
            return Data();
        var current = await service.LoadLocalConnectionProfileAsync(token);
        if (!IOSNativeRequestPolicy.MayPullSavedSync(current.Settings, account))
            return Data();

        // The refresh is a new explicit manual run, independent of auto-sync.
        // Bind to the account observed when the refresh started, even if access or
        // the chosen profile changes while waiting for a queued transfer.
        using var scope = await modules.Accounts.Membership.TrackSyncAsync(current.Settings.Provider, token);
        scope.RequireScope(new AccountChangeScope(user.Id, account.Region, account.ServerUrl, account.SessionGeneration));
        token = scope.Token;
        var active = await service.LoadSettingsAsync(token);
        if (active.Settings.EffectiveProviderId != current.Settings.EffectiveProviderId ||
            !IOSNativeRequestPolicy.MayPullSavedSync(active.Settings, account))
            return Data();
        scope.RequireOwner(active.Settings);

        await modules.Library.Books.InitializeAsync(token);
        await _shell.EnsureReaderDataAsync();
        var result = await _shell.Sync.RunAsync(active,
            new Progress<string>(message => Publish(Data(("type", "status"), ("channel", "sync"), ("message", UiText.Localize(message))))),
            (exception, _) => ConfirmAsync(UiText.Get("确认同步删除"),
                UiText.Get("{0}\n\n继续后，这些删除会同步到其他设备。", UiText.Localize(exception.Message)), UiText.Get("同步这些删除")),
            token, operation);
        return Data(("message", result is null ? UiText.Get("已取消，未同步删除。") : result.IsPartial
            ? UiText.Get("同步未完成：新增 {0} 本书，下载 {1} 个文件；请重试。", result.BooksAdded, result.FilesDownloaded)
            : result.Changed ? UiText.Get("同步完成：新增 {0} 本，下载 {1} 个文件，应用 {2} 条批注。", result.BooksAdded, result.FilesDownloaded, result.AnnotationsApplied)
            : UiText.Get("同步完成，当前已是最新。")),
            ("warning", result?.Warning is { } warning ? UiText.Localize(warning) : null),
            ("success", result is { IsPartial: false }));
    }
}
#endif
