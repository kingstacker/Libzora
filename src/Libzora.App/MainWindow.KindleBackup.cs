using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

public partial class MainWindow
{
    private TaskCompletionSource<KindleAnnotationBackupEntry?>? _kindleBackupPickerCompletion;
    private IReadOnlyList<KindleAnnotationBackupEntry> _kindleBackupPickerEntries = [];

    private Task<KindleAnnotationBackupEntry?> PickKindleBackupAsync(IReadOnlyList<KindleAnnotationBackupEntry> backups)
    {
        if (_kindleBackupPickerCompletion is not null || KindleBackupPickerOverlay is null)
            return Task.FromResult<KindleAnnotationBackupEntry?>(null);

        _kindleBackupPickerEntries = backups;
        KindleBackupPickerTitleText.Text = T("选择要回退的 Kindle 备份");
        KindleBackupPickerSubtitleText.Text = T(
            "最多保留最近 {0} 份自动备份。回退前会先自动备份 Kindle 当前数据库，请保持 Kindle 解锁且不要操作设备。",
            KindleAnnotationBackupStore.MaxRetainedBackups);
        KindleBackupPickerConfirmButton.Content = T("确认回退");
        KindleBackupPickerList.ItemsSource = backups.Select((item, index) =>
        {
            var reason = item.Reason == "pre-restore" ? T("回退前自动备份") : T("同步写入前自动备份");
            var hash = string.IsNullOrWhiteSpace(item.Sha256)
                ? T("旧版备份")
                : item.Sha256[..Math.Min(12, item.Sha256.Length)];
            var sizeLabel = ByteSizeFormat.Format(item.FileSizeBytes, fractionFormat: "0.#");
            var tag = index == 0 ? T(" [最新]") : string.Empty;
            return $"{item.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}{tag} · {reason}\n{sizeLabel} · SHA-256: {hash}";
        }).ToArray();
        KindleBackupPickerList.SelectedIndex = backups.Count > 0 ? 0 : -1;
        KindleBackupPickerOverlay.IsVisible = true;

        _kindleBackupPickerCompletion = new TaskCompletionSource<KindleAnnotationBackupEntry?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        return _kindleBackupPickerCompletion.Task;
    }

    private void KindleBackupPickerCancelButton_Click(object? sender, RoutedEventArgs e)
    {
        if (KindleBackupPickerOverlay is not null) KindleBackupPickerOverlay.IsVisible = false;
        var completion = _kindleBackupPickerCompletion;
        _kindleBackupPickerCompletion = null;
        _kindleBackupPickerEntries = [];
        completion?.TrySetResult(null);
    }

    private void KindleBackupPickerConfirmButton_Click(object? sender, RoutedEventArgs e)
    {
        var index = KindleBackupPickerList?.SelectedIndex ?? -1;
        var selected = index >= 0 && index < _kindleBackupPickerEntries.Count
            ? _kindleBackupPickerEntries[index]
            : null;
        if (KindleBackupPickerOverlay is not null) KindleBackupPickerOverlay.IsVisible = false;
        var completion = _kindleBackupPickerCompletion;
        _kindleBackupPickerCompletion = null;
        _kindleBackupPickerEntries = [];
        completion?.TrySetResult(selected);
    }

    private async void RestoreKindleBackupButton_Click(object? sender, RoutedEventArgs e)
    {
        if (CurrentDevice is not { Profile.Family: ReaderDeviceFamily.Kindle } device || _kindle is null) return;
        await RunKindleBackupRestoreAsync(device);
    }

    private async Task RunKindleBackupRestoreAsync(KindleDevice device)
    {
        if (_kindle is null
            || _kindleFullSyncBusy
            || _kindleAnnotationSyncPromptBusy
            || _isTransferring
            || !IsCurrentDevice(device))
            return;

        var backups = KindleAnnotationBackupStore.ListBackups(_paths, device);
        if (backups.Count == 0)
        {
            Func<string> emptyMessageFactory = () => T("当前 Kindle 还没有可用的自动备份。每次同步写入 Kindle 前都会自动创建本机和设备双备份。");
            var emptyMessage = emptyMessageFactory();
            SetLocalizedStatusText(DevicePageStatusText, emptyMessageFactory);
            await ShowMessageAsync(T("回退 Kindle 批注备份"), emptyMessage);
            return;
        }

        var target = await PickKindleBackupAsync(backups);
        if (target is null || !IsCurrentDevice(device)) return;

        _kindleFullSyncBusy = true;
        UpdateKindleFullSyncButtonState();
        UpdateKindleAnnotationSyncButtonVisibility();
        try
        {
            ShowKindleSyncBlockingOverlay(
                () => T("正在回退 Kindle 批注备份"),
                () => T("正在校验备份并备份当前 Kindle 数据库…"),
                hintFactory: () => T("回退期间已锁定操作，请保持 Kindle 解锁且不要操作设备或断开数据线。"));
            KindleAnnotationRestoreResult? result = null;
            await TrackDeviceOperationAsync(async () =>
                result = await RunKindleAnnotationTaskAsync(
                    T("回退 Kindle 批注备份"),
                    cancellable: false,
                    (progress, _) => Task.Run(() => _kindle.RestoreAnnotationDatabaseAsync(
                        device, target, _lifetimeCancellation.Token, progress),
                        _lifetimeCancellation.Token),
                    _lifetimeCancellation.Token, isFullSyncTask: true,
                        localizedTitleFactory: () => T("回退 Kindle 批注备份")), allowDuringKindleFullSync: true);
            HideKindleSyncBlockingOverlay();
            if (result is not { } restoredResult || _lifetimeCancellation.IsCancellationRequested) return;

            await RefreshAfterKindleAnnotationSyncAsync(device);
            string BuildSuccessMessage()
            {
                var text = T("已成功回退 Kindle 批注与书签数据库（SHA-256：{0}）。", restoredResult.RestoredSha256[..12]);
                if (!string.IsNullOrWhiteSpace(restoredResult.PreRestoreLocalBackupPath))
                    text += Environment.NewLine + T("回退前备份：{0}", restoredResult.PreRestoreLocalBackupPath);
                if (device.Transport != KindleTransport.MassStorage)
                    text += Environment.NewLine + T("如果 Kindle 上暂未立即生效，请断开连接后重启 Kindle 再查看。");
                return text;
            }
            var message = BuildSuccessMessage();
            SetLocalizedStatusText(DevicePageStatusText,
                () => BuildSuccessMessage().ReplaceLineEndings(" · "));
            await ShowMessageAsync(T("回退完成"), message);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            HideKindleSyncBlockingOverlay();
            var errorMessage = exception.Message;
            Func<string> messageFactory = () => T("回退 Kindle 批注备份失败：{0}", UiText.Localize(errorMessage));
            var message = messageFactory();
            SetLocalizedStatusText(DevicePageStatusText, messageFactory);
            await ShowMessageAsync(T("回退失败"), message);
        }
        finally
        {
            HideKindleSyncBlockingOverlay();
            _kindleFullSyncTaskId = null;
            _kindleFullSyncBusy = false;
            UpdateKindleFullSyncButtonState();
            UpdateKindleAnnotationSyncButtonVisibility();
        }
    }
}
