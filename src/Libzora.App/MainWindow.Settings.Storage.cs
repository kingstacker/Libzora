using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

public partial class MainWindow
{
    private StorageUsageSnapshot? _storageUsage;
    private bool _storageUsageBusy;

    private async void StorageUsageRefreshButton_Click(object? sender, RoutedEventArgs e) =>
        await RefreshStorageUsageAsync();

    private async Task RefreshStorageUsageAsync()
    {
        if (_storageUsageBusy) return;
        _storageUsageBusy = true;
        StorageUsageRefreshButton.IsEnabled = false;
        StorageUsageClearButton.IsEnabled = false;
        StorageUsageStatusText.Text = T("正在统计存储占用…");
        try
        {
            _storageUsage = await Task.Run(() => new StorageUsageService(_paths, _ttsCacheManager.CacheRoot).Measure(_lifetimeCancellation.Token), _lifetimeCancellation.Token);
            RenderStorageUsage();
            StorageUsageStatusText.Text = _storageUsage.IsIncomplete ? T("部分文件无法读取，统计可能不完整。") : string.Empty;
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            StorageUsageStatusText.Text = T("存储统计失败：{0}", UiText.Localize(exception.Message));
        }
        finally
        {
            _storageUsageBusy = false;
            StorageUsageRefreshButton.IsEnabled = true;
            StorageUsageClearButton.IsEnabled = _storageUsage?.ClearableCacheBytes > 0;
        }
    }

    private void RenderStorageUsage()
    {
        if (_storageUsage is not { } snapshot) return;
        var total = snapshot.TotalBytes;
        StorageUsageTotalText.Text = ByteSizeFormat.Format(total);
        StorageUsageClearableText.Text = ByteSizeFormat.Format(snapshot.ClearableCacheBytes);
        StorageUsageRows.Children.Clear();
        StorageUsageBar.Children.Clear();
        StorageUsageBar.ColumnDefinitions.Clear();

        var dark = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        StorageUsageBreakdownTitle.IsVisible = StorageUsageRows.IsVisible = total > 0;
        foreach (var category in snapshot.Categories.Where(item => item.Bytes > 0))
        {
            var (label, lightColor, darkColor) = category.Key switch
            {
                "books" => ("书籍", "#257DE0", "#338CED"),
                "dictionaries" => ("词典", "#F47230", "#E76624"),
                "fonts" => ("字体", "#00B894", "#00A888"),
                "cache" => ("阅读缓存与日志", "#F2A600", "#D28E05"),
                "covers" => ("封面", "#EE7FAC", "#E24D8B"),
                "conversions" => ("格式转换", "#008A17", "#0AAC23"),
                "audio" => ("听书缓存", "#6A4CE2", "#9887EF"),
                "backupsTrash" => ("备份与回收站", "#EC4647", "#EB6263"),
                _ => ("数据库与其他", "#9CA3AF", "#858594")
            };
            var brush = new SolidColorBrush(Color.Parse(dark ? darkColor : lightColor));
            var column = StorageUsageBar.ColumnDefinitions.Count;
            StorageUsageBar.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(category.Bytes, GridUnitType.Star)));
            var segment = new Border { Background = brush, Margin = new Thickness(0, 0, 2, 0) };
            Grid.SetColumn(segment, column);
            StorageUsageBar.Children.Add(segment);
            var percent = 100d * category.Bytes / total;
            var percentText = percent < 0.1 ? "<" + 0.1.ToString("0.0", UiText.CurrentCulture) + "%"
                : percent.ToString("0.0", UiText.CurrentCulture) + "%";
            var details = T("{0} 个文件", category.FileCount) + " · " + percentText;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("16,*,Auto"), ColumnSpacing = 8 };
            var marker = new Border { Background = brush, Width = 9, Height = 9, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            var title = new TextBlock { Text = T(label) + "  ·  " + details, TextWrapping = TextWrapping.Wrap };
            var size = new TextBlock { Text = ByteSizeFormat.Format(category.Bytes), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            Grid.SetColumn(title, 1);
            Grid.SetColumn(size, 2);
            row.Children.Add(marker);
            row.Children.Add(title);
            row.Children.Add(size);
            StorageUsageRows.Children.Add(row);
        }
    }

    private bool StorageCleanupIsBusy() =>
        _readerDocument is not null || _readerIsPdf || _bookOpenInProgress > 0 || _readerCloseInProgress != 0
        || _backupBusy || _readingDataResetBusy || _s3SyncBusy
        || BackgroundTasks.GetSnapshot().Any(task => task.Status is BackgroundTaskStatus.Running or BackgroundTaskStatus.Queued);

    private async void StorageUsageClearButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_storageUsageBusy || _storageUsage?.ClearableCacheBytes is not > 0) return;
        if (StorageCleanupIsBusy())
        {
            await ShowMessageAsync(T("请稍候"), T("请先关闭阅读器并等待后台任务完成，再清理缓存。"));
            return;
        }
        if (!await ConfirmAsync(T("清理缓存"), T("确定清理阅读缓存、格式转换缓存和日志吗？离线听书、书籍、批注、词典、封面和导入暂存文件都会保留。"),
                T("清理缓存"), allowDiagnosticAutoConfirm: false)) return;
        if (_storageUsageBusy || StorageCleanupIsBusy())
        {
            await ShowMessageAsync(T("请稍候"), T("请先关闭阅读器并等待后台任务完成，再清理缓存。"));
            return;
        }

        _storageUsageBusy = true;
        StorageUsageClearButton.IsEnabled = false;
        StorageUsageRefreshButton.IsEnabled = false;
        StorageUsageStatusText.Text = T("正在清理缓存…");
        var wasEnabled = IsEnabled;
        IsEnabled = false;
        try
        {
            await StopDesktopReaderPruneAsync();
            NativeReaderHost.TrimSharedReaderCaches(clearAll: true);
            var result = await Task.Run(() =>
            {
                var service = new StorageUsageService(_paths, _ttsCacheManager.CacheRoot);
                var success = service.ClearCache(_lifetimeCancellation.Token);
                return (success, snapshot: service.Measure(_lifetimeCancellation.Token));
            }, _lifetimeCancellation.Token);
            _storageUsage = result.snapshot;
            RenderStorageUsage();
            StorageUsageStatusText.Text = result.success && !result.snapshot.IsIncomplete
                ? T("已清理缓存") : T("部分缓存无法清理或统计，请稍后重试。");
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            StorageUsageStatusText.Text = T("清理缓存失败：{0}", UiText.Localize(exception.Message));
        }
        finally
        {
            IsEnabled = wasEnabled;
            _storageUsageBusy = false;
            StorageUsageRefreshButton.IsEnabled = true;
            StorageUsageClearButton.IsEnabled = _storageUsage?.ClearableCacheBytes > 0;
        }
    }
}
