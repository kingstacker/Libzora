using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Fact]
    public void SyncDetailsSpeedSamplerTracksUploadDownloadAndRetainsAcrossStages()
    {
        var sampler = new MainWindow.DesktopSyncTransferSpeedSampler();
        var uploadStart = new S3SyncFileProgress(
            S3SyncFileStage.Uploading, 0, 2, "book-1.epub", 4_000_000, CompletedBytes: 100_000, TotalBytes: 4_000_000);
        Assert.Null(sampler.Sample(uploadStart, nowMs: 1_000));

        var uploadTick = uploadStart with { CompletedBytes = 1_100_000 };
        var firstSpeed = sampler.Sample(uploadTick, nowMs: 2_000);
        Assert.NotNull(firstSpeed);
        Assert.InRange(firstSpeed!.Value, 950_000, 1_050_000);

        // No new bytes for >3s keeps the smoothed speed rather than flashing 0 B/s.
        var stalledSpeed = sampler.Sample(uploadTick, nowMs: 6_500);
        Assert.Equal(firstSpeed, stalledSpeed);

        // Switching to a non-transfer stage resets only the window, not the smoothed estimate.
        Assert.Null(sampler.Sample(uploadStart with { Stage = S3SyncFileStage.Encrypting, CompletedBytes = 0 }, nowMs: 7_000));

        // Downloading also produces a valid transfer speed.
        var downloadStart = new S3SyncFileProgress(
            S3SyncFileStage.Downloading, 1, 2, "book-2.epub", 6_000_000, CompletedBytes: 200_000, TotalBytes: 6_000_000);
        Assert.Null(sampler.Sample(downloadStart, nowMs: 8_000));
        var downloadSpeed = sampler.Sample(downloadStart with { CompletedBytes = 2_200_000 }, nowMs: 9_000);
        Assert.NotNull(downloadSpeed);
        Assert.True(downloadSpeed!.Value > firstSpeed.Value);

        Assert.Equal("1.5 MB/s", MainWindow.FormatSyncTransferSpeed(1_500_000));
        Assert.Equal("512 KB/s", MainWindow.FormatSyncTransferSpeed(512_000));
        Assert.Null(MainWindow.FormatSyncTransferSpeed(null));
    }

    [Fact]
    public Task SyncDetailsOverlayShowsLiveContentNonFlickeringSpeedAndScrollableLog() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        scope.Set("_s3SyncBusy", true);
        scope.Window.BeginS3SyncLiveTracking("官方云同步");
        scope.Set("_s3SyncTransferBytesPerSecond", 1_500_000L);

        var showTask = scope.Call<Task>("ShowSyncDetailsAsync");
        await Until(() => scope.Get<Control>("SyncDetailsOverlay").IsVisible);

        Assert.True(scope.Get<Control>("SyncDetailsLivePanel").IsVisible);
        Assert.True(scope.Get<TextBlock>("SyncDetailsLiveSpeedText").IsVisible);
        Assert.Equal("1.5 MB/s", scope.Get<TextBlock>("SyncDetailsLiveSpeedText").Text);

        // Update file progress with an uploading item and verify live message, count, and log entry.
        scope.Window.UpdateS3SyncLiveFileProgress(new S3SyncFileProgress(
            S3SyncFileStage.Uploading, 1, 3, "三体.epub", 5_000_000, CompletedBytes: 2_000_000, TotalBytes: 5_000_000));
        await Render();

        Assert.Equal("已处理 1 / 3 个文件", scope.Get<TextBlock>("SyncDetailsLiveCountText").Text);
        Assert.Contains("三体.epub", scope.Get<TextBlock>("SyncDetailsLiveMessageText").Text);
        Assert.True(scope.Get<TextBlock>("SyncDetailsLiveSpeedText").IsVisible);
        Assert.Equal("1.5 MB/s", scope.Get<TextBlock>("SyncDetailsLiveSpeedText").Text);

        // A non-transfer stage or string message must keep the previous speed visible (no flicker).
        scope.Window.UpdateS3SyncLiveFileProgress(new S3SyncFileProgress(
            S3SyncFileStage.Verifying, 1, 3, "三体.epub", 5_000_000));
        scope.Window.UpdateS3SyncLiveMessage("正在上传快照…");
        await Render();

        Assert.Equal("正在上传快照…", scope.Get<TextBlock>("SyncDetailsLiveMessageText").Text);
        Assert.True(scope.Get<TextBlock>("SyncDetailsLiveSpeedText").IsVisible);
        Assert.Equal("1.5 MB/s", scope.Get<TextBlock>("SyncDetailsLiveSpeedText").Text);

        // Finishing the sync hides the live panel and clears speed while appending the final log entry.
        scope.Set("_s3SyncBusy", false);
        scope.Window.EndS3SyncLiveTracking("同步已完成");
        await Render();

        Assert.False(scope.Get<Control>("SyncDetailsLivePanel").IsVisible);
        Assert.False(scope.Get<TextBlock>("SyncDetailsLiveSpeedText").IsVisible);
        Assert.Null(scope.Field<long?>("_s3SyncTransferBytesPerSecond"));

        var logPanel = scope.Get<StackPanel>("SyncDetailsLogPanel");
        Assert.True(logPanel.Children.Count >= 4);
        var lastRow = Assert.IsType<Grid>(logPanel.Children[^1]);
        var lastMessage = Assert.IsType<TextBlock>(lastRow.Children[1]);
        Assert.Equal("同步已完成", lastMessage.Text);

        scope.Call("SyncDetailsOkButton_Click", null, new RoutedEventArgs());
        await showTask;
        Assert.False(scope.Get<Control>("SyncDetailsOverlay").IsVisible);
    });

    [Fact]
    public Task SyncDetailsLogDeduplicatesConsecutiveEntriesAndCapsAtForty() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        scope.Window.AppendS3SyncHistory("重复消息");
        scope.Window.AppendS3SyncHistory("重复消息");
        for (var i = 1; i <= 45; i++)
            scope.Window.AppendS3SyncHistory($"同步步骤 {i}");

        var showTask = scope.Call<Task>("ShowSyncDetailsAsync");
        await Until(() => scope.Get<Control>("SyncDetailsOverlay").IsVisible);

        var logPanel = scope.Get<StackPanel>("SyncDetailsLogPanel");
        Assert.Equal(40, logPanel.Children.Count);
        var firstRow = Assert.IsType<Grid>(logPanel.Children[0]);
        var lastRow = Assert.IsType<Grid>(logPanel.Children[^1]);
        Assert.Equal("同步步骤 6", Assert.IsType<TextBlock>(firstRow.Children[1]).Text);
        Assert.Equal("同步步骤 45", Assert.IsType<TextBlock>(lastRow.Children[1]).Text);

        var scrollViewer = scope.Get<ScrollViewer>("SyncDetailsLogScrollViewer");
        Assert.Equal(Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, scrollViewer.VerticalScrollBarVisibility);

        scope.Call("SyncDetailsOkButton_Click", null, new RoutedEventArgs());
        await showTask;
    });

    [Fact]
    public Task ReaderOpenDownloadProgressShowsLinearBarAndClearsCleanly() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        scope.Window.UpdateReaderOpenDownloadProgress("正在加载书籍…", 0.42, 2_100_000, 5_000_000);
        await Render();

        Assert.Equal("正在加载书籍…", scope.Get<TextBlock>("ReaderOpenTransitionLoadingText").Text);
        var bar = scope.Get<ProgressBar>("ReaderOpenTransitionProgressBar");
        Assert.True(bar.IsVisible);
        Assert.False(bar.IsIndeterminate);
        Assert.InRange(bar.Value, 0.41, 0.43);
        var detail = scope.Get<TextBlock>("ReaderOpenTransitionDetailText");
        Assert.True(detail.IsVisible);
        Assert.Contains("42%", detail.Text);

        scope.Window.ClearReaderOpenDownloadProgress();
        await Render();

        Assert.False(bar.IsVisible);
        Assert.False(detail.IsVisible);
    });
}
