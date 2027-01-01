using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

public partial class MainWindow
{
    private const int MaxS3SyncHistoryEntries = 40;

    private sealed record DesktopSyncHistoryEntry(DateTimeOffset Timestamp, string Message, bool IsError);

    private readonly List<DesktopSyncHistoryEntry> _s3SyncHistory = [];
    private readonly DesktopSyncTransferSpeedSampler _s3SyncSpeedSampler = new();
    private TaskCompletionSource<bool>? _syncDetailsCompletion;
    private S3SyncStatusSummary? _lastS3SyncStatusSummary;
    private string _s3SyncLiveMessage = string.Empty;
    private int _s3SyncCompletedFiles;
    private int? _s3SyncTotalFiles;
    private double _s3SyncCurrentFileProgress;
    private long? _s3SyncTransferBytesPerSecond;
    private string? _s3SyncLastLoggedUploadFile;
    private string? _s3SyncLastLoggedDownloadFile;

    private async Task ShowSyncDetailsAsync()
    {
        try
        {
            var summary = _s3SyncService is S3SyncService concrete
                ? await concrete.TryGetStatusAsync(
                    _s3SyncStoredSettings.DeviceId,
                    _s3SyncStoredSettings.Settings,
                    _lifetimeCancellation.Token)
                : await _s3SyncService.GetStatusAsync(
                    _s3SyncStoredSettings.DeviceId,
                    _s3SyncStoredSettings.Settings,
                    _lifetimeCancellation.Token);
            if (summary is not null) _lastS3SyncStatusSummary = summary;
            else if (!_s3SyncBusy)
            {
                summary = await _s3SyncService.GetStatusAsync(
                    _s3SyncStoredSettings.DeviceId,
                    _s3SyncStoredSettings.Settings,
                    _lifetimeCancellation.Token);
                _lastS3SyncStatusSummary = summary;
            }
            SyncDetailsTitleText.Text = T("同步详情");
            SyncDetailsLiveHeaderText.Text = T("正在同步");
            SyncDetailsLogHeaderText.Text = T("同步日志");
            CloudHistoryButton.Content = T("历史快照");
            CloudHistoryButton.IsVisible = _s3SyncStoredSettings.Settings is { Enabled: true, Provider: SyncProvider.OfficialCloud };
            CloudHistoryButton.IsEnabled = !_s3SyncBusy && !_backupBusy && _appSettings.NetworkEnabled;
            SyncDetailsOkButton.Content = T("知道了");
            RenderSyncDetailsSummary(_lastS3SyncStatusSummary);
            RenderSyncDetailsLiveState();
            RenderSyncDetailsHistory(scrollToEnd: true);
            ShowOverlay(SyncDetailsOverlay);
            SyncDetailsOverlay.Focus();
            _syncDetailsCompletion?.TrySetResult(true);
            _syncDetailsCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await _syncDetailsCompletion.Task;
        }
        catch (Exception exception)
        {
            await ShowMessageAsync(T("无法读取同步详情"), UiText.Localize(exception.Message));
        }
    }

    private void SyncDetailsOkButton_Click(object? sender, RoutedEventArgs e) => CloseSyncDetailsOverlay();

    private void SyncDetailsOverlay_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Escape or Key.Enter)) return;
        e.Handled = true;
        CloseSyncDetailsOverlay();
    }

    private void CloseSyncDetailsOverlay()
    {
        SyncDetailsOverlay.IsVisible = false;
        var completion = _syncDetailsCompletion;
        _syncDetailsCompletion = null;
        completion?.TrySetResult(true);
    }

    internal void BeginS3SyncLiveTracking(string providerName)
    {
        _s3SyncSpeedSampler.Reset();
        _s3SyncLiveMessage = T("正在同步到 {0}…", providerName);
        _s3SyncCompletedFiles = 0;
        _s3SyncTotalFiles = null;
        _s3SyncCurrentFileProgress = 0;
        _s3SyncTransferBytesPerSecond = null;
        _s3SyncLastLoggedUploadFile = null;
        _s3SyncLastLoggedDownloadFile = null;
        AppendS3SyncHistory(T("开始同步"));
        RefreshSyncDetailsOverlayIfOpen(scrollLogToEnd: true);
    }

    internal void UpdateS3SyncLiveMessage(string message)
    {
        _s3SyncSpeedSampler.ResetWindow();
        var localized = UiText.Localize(message);
        if (!string.IsNullOrWhiteSpace(localized))
        {
            _s3SyncLiveMessage = localized;
            AppendS3SyncHistory(localized);
        }
        RefreshSyncDetailsOverlayIfOpen(scrollLogToEnd: true);
    }

    internal void UpdateS3SyncLiveFileProgress(S3SyncFileProgress progress)
    {
        _s3SyncCompletedFiles = progress.Completed;
        _s3SyncTotalFiles = progress.Total > 0 ? progress.Total : _s3SyncTotalFiles;
        if (progress.Stage is S3SyncFileStage.Checked or S3SyncFileStage.Downloaded)
            _s3SyncCurrentFileProgress = 0;
        else if (progress.TotalBytes > 0)
            _s3SyncCurrentFileProgress = Math.Clamp((double)progress.CompletedBytes / progress.TotalBytes, 0d, 1d);

        // Retain the last known speed across ticks/files until sync finishes so the speed display never flickers.
        var sampledSpeed = _s3SyncSpeedSampler.Sample(progress);
        if (sampledSpeed is >= 0) _s3SyncTransferBytesPerSecond = sampledSpeed;

        string? historyEntry = null;
        if (!string.IsNullOrWhiteSpace(progress.FileName))
        {
            if (progress.Stage == S3SyncFileStage.Uploading
                && !string.Equals(_s3SyncLastLoggedUploadFile, progress.FileName, StringComparison.Ordinal))
            {
                _s3SyncLastLoggedUploadFile = progress.FileName;
                var totalMb = (progress.TotalBytes > 0 ? progress.TotalBytes : progress.Bytes) / 1_000_000d;
                historyEntry = T("开始上传 {0}（{1:F1} MB）", progress.FileName, totalMb);
            }
            else if (progress.Stage == S3SyncFileStage.Checked && progress.Bytes > 0)
            {
                if (string.Equals(_s3SyncLastLoggedUploadFile, progress.FileName, StringComparison.Ordinal))
                    _s3SyncLastLoggedUploadFile = null;
                historyEntry = T("已上传 {0}（{1:F1} MB）", progress.FileName, progress.Bytes / 1_000_000d);
            }
            else if (progress.Stage == S3SyncFileStage.Downloading
                && !string.Equals(_s3SyncLastLoggedDownloadFile, progress.FileName, StringComparison.Ordinal))
            {
                _s3SyncLastLoggedDownloadFile = progress.FileName;
                historyEntry = T("正在下载《{0}》…", progress.FileName);
            }
            else if (progress.Stage == S3SyncFileStage.Downloaded)
            {
                if (string.Equals(_s3SyncLastLoggedDownloadFile, progress.FileName, StringComparison.Ordinal))
                    _s3SyncLastLoggedDownloadFile = null;
                historyEntry = T("已下载《{0}》", progress.FileName);
            }
        }

        var liveMessage = progress.Stage switch
        {
            S3SyncFileStage.CheckingCloud when !string.IsNullOrWhiteSpace(progress.FileName) =>
                T("正在检查云端是否已有 {0}…", progress.FileName),
            S3SyncFileStage.Verifying when !string.IsNullOrWhiteSpace(progress.FileName) =>
                T("正在校验 {0}…", progress.FileName),
            S3SyncFileStage.Encrypting when !string.IsNullOrWhiteSpace(progress.FileName) =>
                T("正在加密 {0}…", progress.FileName),
            S3SyncFileStage.Uploading when !string.IsNullOrWhiteSpace(progress.FileName)
                && progress.TotalBytes > 0 && progress.CompletedBytes > 0 =>
                T("正在上传 {0}（{1:F1} / {2:F1} MB）…", progress.FileName,
                    Math.Min(progress.CompletedBytes, progress.TotalBytes) / 1_000_000d,
                    progress.TotalBytes / 1_000_000d),
            S3SyncFileStage.Uploading when !string.IsNullOrWhiteSpace(progress.FileName) =>
                T("正在上传 {0}（{1:F1} MB）…", progress.FileName, progress.Bytes / 1_000_000d),
            S3SyncFileStage.Downloading when !string.IsNullOrWhiteSpace(progress.FileName)
                && progress.TotalBytes > 0 && progress.CompletedBytes > 0 =>
                T("正在下载《{0}》（{1:F1} / {2:F1} MB）…", progress.FileName,
                    Math.Min(progress.CompletedBytes, progress.TotalBytes) / 1_000_000d,
                    progress.TotalBytes / 1_000_000d),
            S3SyncFileStage.Downloading when !string.IsNullOrWhiteSpace(progress.FileName) =>
                T("正在下载《{0}》…", progress.FileName),
            _ => string.Empty
        };
        if (!string.IsNullOrWhiteSpace(liveMessage)) _s3SyncLiveMessage = liveMessage;
        if (!string.IsNullOrWhiteSpace(historyEntry)) AppendS3SyncHistory(historyEntry);
        RefreshSyncDetailsOverlayIfOpen(scrollLogToEnd: historyEntry is not null);
    }

    internal void EndS3SyncLiveTracking(string? finalMessage = null, bool isError = false)
    {
        _s3SyncSpeedSampler.Reset();
        _s3SyncTransferBytesPerSecond = null;
        _s3SyncLiveMessage = string.Empty;
        _s3SyncCompletedFiles = 0;
        _s3SyncTotalFiles = null;
        _s3SyncCurrentFileProgress = 0;
        _s3SyncLastLoggedUploadFile = null;
        _s3SyncLastLoggedDownloadFile = null;
        if (!string.IsNullOrWhiteSpace(finalMessage))
            AppendS3SyncHistory(finalMessage, isError);
        RefreshSyncDetailsOverlayIfOpen(scrollLogToEnd: true);
        if (SyncDetailsOverlay is { IsVisible: true })
            _ = RefreshSyncDetailsSummaryAsync();
    }

    internal void AppendS3SyncHistory(string message, bool isError = false)
    {
        var trimmed = message.Trim();
        if (trimmed.Length == 0) return;
        if (_s3SyncHistory.Count > 0)
        {
            var last = _s3SyncHistory[^1];
            if (string.Equals(last.Message, trimmed, StringComparison.Ordinal) && last.IsError == isError)
                return;
        }
        _s3SyncHistory.Add(new DesktopSyncHistoryEntry(DateTimeOffset.Now, trimmed, isError));
        if (_s3SyncHistory.Count > MaxS3SyncHistoryEntries)
            _s3SyncHistory.RemoveRange(0, _s3SyncHistory.Count - MaxS3SyncHistoryEntries);
    }

    private void ClearS3SyncHistory()
    {
        _s3SyncHistory.Clear();
        _lastS3SyncStatusSummary = null;
        RefreshSyncDetailsOverlayIfOpen(scrollLogToEnd: false);
    }

    private async Task RefreshSyncDetailsSummaryAsync()
    {
        try
        {
            if (_s3SyncService is S3SyncService concrete)
            {
                var summary = await concrete.TryGetStatusAsync(
                    _s3SyncStoredSettings.DeviceId,
                    _s3SyncStoredSettings.Settings,
                    _lifetimeCancellation.Token);
                if (summary is not null) _lastS3SyncStatusSummary = summary;
            }
            if (SyncDetailsOverlay is { IsVisible: true })
                RenderSyncDetailsSummary(_lastS3SyncStatusSummary);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch { }
    }

    private void RefreshSyncDetailsOverlayIfOpen(bool scrollLogToEnd)
    {
        if (SyncDetailsOverlay is null || !SyncDetailsOverlay.IsVisible) return;
        RenderSyncDetailsLiveState();
        RenderSyncDetailsHistory(scrollLogToEnd);
    }

    private void RenderSyncDetailsLiveState()
    {
        if (SyncDetailsLivePanel is null) return;
        var running = _s3SyncBusy;
        SyncDetailsLivePanel.IsVisible = running;
        if (!running)
        {
            SyncDetailsLiveSpeedText.IsVisible = false;
            SyncDetailsLiveSpeedText.Text = string.Empty;
            return;
        }
        var speedText = FormatSyncTransferSpeed(_s3SyncTransferBytesPerSecond);
        SyncDetailsLiveSpeedText.IsVisible = speedText is not null;
        SyncDetailsLiveSpeedText.Text = speedText ?? string.Empty;

        if (_s3SyncTotalFiles is > 0 and int total)
        {
            SyncDetailsProgressBar.IsIndeterminate = false;
            SyncDetailsProgressBar.Maximum = total;
            SyncDetailsProgressBar.Value = Math.Min(total, _s3SyncCompletedFiles + _s3SyncCurrentFileProgress);
            SyncDetailsLiveCountText.IsVisible = true;
            SyncDetailsLiveCountText.Text = T("已处理 {0} / {1} 个文件", _s3SyncCompletedFiles, total);
        }
        else
        {
            SyncDetailsProgressBar.IsIndeterminate = true;
            SyncDetailsLiveCountText.IsVisible = false;
            SyncDetailsLiveCountText.Text = string.Empty;
        }

        SyncDetailsLiveMessageText.Text = string.IsNullOrWhiteSpace(_s3SyncLiveMessage)
            ? T("正在准备同步任务…")
            : _s3SyncLiveMessage;
    }

    private void RenderSyncDetailsSummary(S3SyncStatusSummary? summary)
    {
        if (SyncDetailsSummaryText is null) return;
        var lines = new List<string>();
        if (summary is not null)
        {
            lines.Add(T("上次同步：{0}", summary.LastSyncAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? T("尚未同步")));
            lines.Add(T("云端快照：{0} 本书 · {1} 个文件 · {2} 条批注",
                summary.SnapshotBookCount, summary.SnapshotFileCount, summary.SnapshotAnnotationCount));
            lines.Add(T("已登记远端书籍：{0} 本", summary.RemoteBookCount));
            lines.Add(T("待按需下载文件：{0} 个", summary.PendingFileDownloadCount));
            lines.Add(T("删除墓碑：{0} 条", summary.TombstoneCount));
            if (summary.SnapshotCreatedAt is { } created)
                lines.Add(T("快照时间：{0}", created.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
        }
        else if (_s3SyncBusy)
        {
            lines.Add(T("正在同步，完成后将刷新快照统计。"));
        }

        if (_lastS3SyncResult is { } result)
        {
            if (lines.Count > 0) lines.Add(string.Empty);
            lines.Add(T("本次同步：新增 {0} 本，下载 {1} 个文件，应用 {2} 条批注，设置 {3} 项",
                result.BooksAdded, result.FilesDownloaded, result.AnnotationsApplied, result.SettingsApplied));
            if (result.IsPartial) lines.Add(T("本次同步部分完成，稍后会自动重试。"));
            if (!string.IsNullOrWhiteSpace(result.Warning)) lines.Add(UiText.Localize(result.Warning));
        }

        SyncDetailsSummaryText.Text = string.Join("\n", lines);
        SyncDetailsSummaryText.IsVisible = lines.Count > 0;
    }

    private void RenderSyncDetailsHistory(bool scrollToEnd)
    {
        if (SyncDetailsLogPanel is null) return;
        SyncDetailsLogPanel.Children.Clear();
        if (_s3SyncHistory.Count == 0)
        {
            SyncDetailsLogEmptyText.Text = T("暂无同步记录");
            SyncDetailsLogPanel.Children.Add(SyncDetailsLogEmptyText);
            return;
        }

        var mutedBrush = AppAppearanceResources.GetBrush("MutedInkBrush");
        var inkBrush = AppAppearanceResources.GetBrush("InkBrush");
        var errorBrush = AppAppearanceResources.GetBrush("DangerBrush");

        foreach (var entry in _s3SyncHistory)
        {
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                ColumnSpacing = 8
            };
            var timeText = new TextBlock
            {
                Text = entry.Timestamp.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                FontSize = 11,
                Foreground = mutedBrush,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Avalonia.Thickness(0, 1, 0, 0)
            };
            var msgText = new TextBlock
            {
                Text = entry.Message,
                FontSize = 12,
                LineHeight = 18,
                TextWrapping = TextWrapping.Wrap,
                Foreground = entry.IsError ? errorBrush : inkBrush
            };
            Grid.SetColumn(msgText, 1);
            row.Children.Add(timeText);
            row.Children.Add(msgText);
            SyncDetailsLogPanel.Children.Add(row);
        }

        if (scrollToEnd && SyncDetailsLogScrollViewer is not null)
        {
            Dispatcher.UIThread.Post(() => SyncDetailsLogScrollViewer.ScrollToEnd(), DispatcherPriority.Background);
        }
    }

    internal static string? FormatSyncTransferSpeed(long? bytesPerSecond)
    {
        if (bytesPerSecond is not { } value || value < 0) return null;
        if (value >= 1_000_000_000) return $"{value / 1_000_000_000d:F2} GB/s";
        if (value >= 1_000_000) return $"{value / 1_000_000d:F1} MB/s";
        if (value >= 1_000) return $"{value / 1_000d:F0} KB/s";
        return $"{value} B/s";
    }

    internal sealed class DesktopSyncTransferSpeedSampler
    {
        private readonly Queue<(long TickMs, long Bytes)> _window = new();
        private string? _file;
        private long _total;
        private long _lastCompleted;
        private double _smoothed;

        public long? Sample(S3SyncFileProgress progress, long? nowMs = null)
        {
            var isTransfer = progress.Stage is S3SyncFileStage.Uploading or S3SyncFileStage.Downloading;
            if (!isTransfer || progress.TotalBytes <= 0 || progress.CompletedBytes <= 0)
            {
                ResetWindow();
                return null;
            }
            var now = nowMs ?? Environment.TickCount64;
            var completed = Math.Min(progress.CompletedBytes, progress.TotalBytes);
            if (!string.Equals(_file, progress.FileName, StringComparison.Ordinal)
                || _total != progress.TotalBytes
                || completed < _lastCompleted)
            {
                ResetWindow();
                _file = progress.FileName;
                _total = progress.TotalBytes;
                _lastCompleted = completed;
                _window.Enqueue((now, completed));
                return null;
            }
            var delta = completed - _lastCompleted;
            if (delta > 4_000_000)
            {
                _window.Clear();
                _lastCompleted = completed;
                _window.Enqueue((now, completed));
                return null;
            }
            if (delta > 0)
            {
                _lastCompleted = completed;
                _window.Enqueue((now, completed));
            }
            while (_window.Count > 1 && now - _window.Peek().TickMs > 5_000)
                _window.Dequeue();
            if (_window.Count < 2)
                return _smoothed >= 1 ? (long)Math.Round(_smoothed) : null;
            var oldest = _window.Peek();
            var elapsedMs = now - oldest.TickMs;
            if (elapsedMs < 400)
                return _smoothed >= 1 ? (long)Math.Round(_smoothed) : null;
            var windowBytes = completed - oldest.Bytes;
            if (windowBytes <= 0)
                return _smoothed >= 1 ? (long)Math.Round(_smoothed) : null;
            var instant = windowBytes * 1000d / elapsedMs;
            _smoothed = _smoothed <= 0 ? instant : _smoothed * 0.6 + instant * 0.4;
            return (long)Math.Round(_smoothed);
        }

        public void ResetWindow()
        {
            _window.Clear();
            _file = null;
            _total = 0;
            _lastCompleted = 0;
        }

        public void Reset()
        {
            ResetWindow();
            _smoothed = 0;
        }
    }
}
