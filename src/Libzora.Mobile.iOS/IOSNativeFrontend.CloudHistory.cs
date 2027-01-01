#if LIBZORA_SWIFT_UI
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    private long _promptedCloudRestoreEpoch;

    private void PromptCloudRestoreRequired(long cloudEpoch, bool automatic)
    {
        if (automatic)
        {
            if (Interlocked.Exchange(ref _promptedCloudRestoreEpoch, cloudEpoch) == cloudEpoch)
                return;
        }
        else
        {
            Interlocked.Exchange(ref _promptedCloudRestoreEpoch, cloudEpoch);
        }

        var ok = UiText.Get("好");
        Publish(Data(("type", "confirm"), ("prompt", Data(
            ("id", Interlocked.Increment(ref _promptId)),
            ("title", UiText.Get("云端书库已恢复")),
            ("message", UiText.Get("其他设备已将云端书库回退到历史快照。为避免覆盖已恢复的数据，当前设备的同步已暂停。请前往设置 → 云端同步 → 历史快照应用云端版本。")),
            ("confirm", ok),
            ("choices", new[] { Data(("id", "confirm"), ("title", ok), ("cancel", false)) })))));
    }

    private Task<bool> ConfirmCloudRestoreAsync(JsonElement args, CloudRestoreMode mode, CancellationToken token) =>
        mode == CloudRestoreMode.AdoptLatest
            ? ConfirmAsync(UiText.Get("应用云端版本"),
                UiText.Get("云端已恢复。应用后将替换本机书库，未同步内容将保存在本机加密备份中。"),
                UiText.Get("应用云端版本"), token)
            : ConfirmAsync(UiText.Get("回退到 {0} 的快照？", Text(args, "date")),
                UiText.Get("本机和云端书库将回退到此时的状态，系统会保留回退前的快照，回退完成后请完全关闭并重新打开本应用。其他设备在下次同步时会收到提示，需在历史快照中应用云端版本。"),
                UiText.Get("回退"), token);

    private async Task<object> DispatchCloudHistoryAsync(string command, JsonElement args, S3SyncService service,
        CancellationToken token, MobileDataCoordinator.OperationLease operation)
    {
        var expected = ExpectedAccountScope(args);
        var account = await _shell.Modules.Accounts.Service.GetStatusAsync(cancellationToken: token);
        if (!HasOfficialCloudProvider(service) || account.User?.Id != expected.AccountId
            || account.Region != expected.Region || account.ServerUrl != expected.ServerUrl
            || account.SessionGeneration != expected.SessionGeneration)
            throw new InvalidOperationException(UiText.Get("请登录原国际区账号后重试。"));
        var target = await service.LoadLocalConnectionProfileAsync(token);
        if (command == "settings.sync.history.list")
        {
            var list = await service.CloudVersionsAsync(target, token);
            return Data(("cursor", list.Cursor), ("epoch", list.Epoch), ("needsLocalRestore", list.NeedsLocalRestore),
                ("items", list.Items.Select(item => Data(("id", item.Id.ToString("N")),
                    ("timestamp", item.CreatedAt.ToUnixTimeMilliseconds()), ("kind", item.Kind))).ToArray()));
        }
        if (_reader is not null) throw new InvalidOperationException(UiText.Get("请先返回书库"));
        if (command == "settings.sync.history.pin")
        {
            await service.PinCloudVersionAsync(target, token, result =>
            {
                OnNativeSyncApplied(result);
                return Task.CompletedTask;
            });
            return Data();
        }
        if (command == "settings.sync.history.preview")
            return await service.PreviewCloudRestoreAsync(target, Guid.Parse(Text(args, "id")),
                args.GetProperty("cursor").GetInt64(), args.GetProperty("epoch").GetInt64(), token);
        if (command != "settings.sync.history.restore" || args.TryGetProperty("bookId", out _))
            throw new InvalidOperationException();
        var mode = Text(args, "mode") switch
        {
            "Replace" => CloudRestoreMode.Replace,
            "AdoptLatest" => CloudRestoreMode.AdoptLatest,
            _ => throw new InvalidOperationException()
        };
        var id = mode == CloudRestoreMode.AdoptLatest ? Guid.Empty : Guid.Parse(Text(args, "id"));
        var cursor = args.GetProperty("cursor").GetInt64();
        var epoch = args.GetProperty("epoch").GetInt64();
        if (!await ConfirmCloudRestoreAsync(args, mode, token)) return Data(("restored", false));
        var directory = Directory.CreateTempSubdirectory("libzora-cloud-restore-");
        await PauseReaderCacheMaintenanceAsync();
        try
        {
            Publish(Data(("type","dataBusy"),("busy",true),("message",UiText.Get("正在恢复备份…")),("indeterminate",true)));
            var archive = Path.Combine(directory.FullName, "library.libzora");
            await service.PrepareCloudRestoreAsync(target, id, cursor, epoch, mode, null, archive, token);
            // Release this request's lease before asking for the exclusive
            // restore barrier; it otherwise waits for itself to complete.
            operation.Dispose();
            await _shell.RestorePreparedCloudBackupAsync(service, archive, token);
            PublishSuccessToast(UiText.Get("恢复已完成，请完全关闭并重新打开应用。"));
            return Data(("restored",true));
        }
        finally
        {
            Publish(Data(("type","dataBusy"),("busy",false)));
            await ResumeReaderCacheMaintenanceAsync();
            directory.Delete(recursive:true);
        }
    }
}
#endif
