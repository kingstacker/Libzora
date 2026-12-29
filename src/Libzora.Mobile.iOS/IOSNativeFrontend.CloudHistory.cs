#if LIBZORA_SWIFT_UI
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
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
            return Data(("cursor", list.Cursor), ("epoch", list.Epoch), ("exclusiveBytes", list.ExclusiveBytes),
                ("needsLocalRestore", list.NeedsLocalRestore), ("items", list.Items.Select(item =>
                    Data(("id", item.Id.ToString("N")), ("timestamp", item.CreatedAt.ToUnixTimeMilliseconds()),
                        ("kind", item.Kind), ("bytes", item.Bytes))).ToArray()));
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
        var id = Guid.Parse(Text(args, "id"));
        if (command == "settings.sync.history.preview")
        {
            var preview = await service.PreviewCloudVersionAsync(target, id, token);
            return Data(("id", id.ToString("N")), ("cursor", preview.Cursor), ("epoch", preview.Epoch),
                ("added", preview.Added), ("removed", preview.Removed), ("changed", preview.Changed),
                ("annotations", preview.Annotations), ("bookmarks", preview.Bookmarks),
                ("books", preview.Books.Select(book => Data(("id", book.Id.ToString("N")),
                    ("title", book.Title), ("missing", book.Missing))).ToArray()));
        }
        var cursor = args.GetProperty("cursor").GetInt64();
        if (command == "settings.sync.history.delete")
        {
            if (await ConfirmAsync(UiText.Get("删除快照"), UiText.Get("删除后无法从此快照恢复。当前书库不受影响。"), UiText.Get("删除快照")))
                await service.DeleteCloudVersionAsync(target, id, cursor, token);
            return Data();
        }
        if (command != "settings.sync.history.restore" || !Enum.TryParse<CloudRestoreMode>(Text(args,"mode"), true, out var mode)
            || !Enum.IsDefined(mode)) throw new InvalidOperationException();
        var caption = mode == CloudRestoreMode.AdoptLatest ? UiText.Get("应用云端版本") : UiText.Get("确认恢复");
        var warning = mode switch
        {
            CloudRestoreMode.Replace => UiText.Get("将替换本机和云端书库。系统会保留恢复前快照，其他设备需应用云端版本。恢复后将重启应用。"),
            CloudRestoreMode.AdoptLatest => UiText.Get("云端已恢复。应用后将替换本机书库，未同步内容将保存在本机加密备份中。"),
            _ => UiText.Get("仅补回缺失内容，保留当前修改。系统会保留恢复前快照，其他设备需应用云端版本。恢复后将重启应用。")
        };
        if (!await ConfirmAsync(UiText.Get("历史快照"), warning, caption)) return Data(("restored",false));
        var directory = Directory.CreateTempSubdirectory("libzora-cloud-restore-");
        await PauseReaderCacheMaintenanceAsync();
        try
        {
            Publish(Data(("type","dataBusy"),("busy",true),("message",UiText.Get("正在恢复备份…")),("indeterminate",true)));
            var archive = Path.Combine(directory.FullName, "library.libzora");
            var selected = OptionalText(args,"bookId");
            await service.PrepareCloudRestoreAsync(target, id, cursor, args.GetProperty("epoch").GetInt64(), mode,
                selected is null ? null : Guid.Parse(selected), archive, token);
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
