using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    private static void ClickKindleButton(TestWindow scope, string name) =>
        scope.Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task<ReaderProgressRow> SeedKindleProgressAsync(TestWindow scope, KindleDevice device,
        KindleBook book, ReaderService service, bool same = false)
    {
        var sync = scope.Field<KindleAnnotationSyncService>("_kindleAnnotationSync");
        var preview = await sync.AnalyzeReadingAsync(device, [book], service);
        var incoming = Assert.IsType<ReaderProgressRow>(Assert.Single(preview.Books).Import);
        var local = same ? incoming : incoming with
        {
            ProgressPercent = 72.5,
            ContentPosition = new ReaderContentPosition { TextOffset = incoming.ContentPosition!.TextOffset + 1 },
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        await scope.Field<ReaderDataService>("_readerData").SaveProgressAsync(local);
        return local;
    }

    [Fact]
    public Task KindleProgressConflictsCancelSkipAndRetryWithoutAnnotationDatabase() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var (device, book, service, _) = await PrepareKindleReadingAsync(scope);
        var local = await SeedKindleProgressAsync(scope, device, book, service);
        var reader = scope.Field<ReaderDataService>("_readerData");
        var host = scope.Get<StackPanel>("KindleSyncDiffDetailsBooksHost");
        var message = scope.Get<TextBlock>("MessageBodyText");
        var summary = scope.Get<TextBlock>("ConfirmationMessageText");
        var details = scope.Get<Grid>("KindleSyncDiffDetailsOverlay");
        RadioButton Option(string label) => host.GetVisualDescendants().OfType<RadioButton>()
            .Single(radio => Equals(radio.Content, label));
        async Task OpenConflicts()
        {
            await Until(() => details.IsVisible || scope.Get<Grid>("ConfirmationOverlay").IsVisible
                || scope.Get<Grid>("MessageOverlay").IsVisible);
            Assert.True(details.IsVisible, message.Text ?? summary.Text);
            await Render();
            Assert.True(Option("暂不同步").IsChecked);
            Assert.True(Option("使用电脑进度").IsEnabled);
            Assert.True(Option("使用 Kindle 进度").IsEnabled);
        }

        var cancel = scope.Call<Task>("RunKindleFullSyncAsync", device);
        await OpenConflicts();
        var text = string.Join('\n', host.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text));
        Assert.Contains("电脑进度：72.5% · 第", text);
        Assert.Contains("Kindle 进度：", text);
        Assert.Contains("暂无同步基准", text);
        Assert.Contains("未检测到设备批注数据库", text);
        Option("使用电脑进度").IsChecked = true;
        ClickKindleButton(scope, "KindleSyncCancelAllButton");
        await cancel;
        Assert.Equal(0, service.ReadingWrites);
        Assert.Equal(0, (await reader.GetReadingDashboardAsync()).TotalSeconds);

        var skip = scope.Call<Task>("RunKindleFullSyncAsync", device);
        await OpenConflicts();
        ClickKindleButton(scope, "KindleSyncReviewButton");
        Assert.Contains("按你的选择，跳过 1 本书", summary.Text);
        Assert.Contains("00:01:00", summary.Text);
        Assert.DoesNotContain("无法确认", summary.Text);
        ClickKindleButton(scope, "ConfirmationOkButton");
        await Until(() => scope.Get<Grid>("MessageOverlay").IsVisible);
        Assert.Contains("按你的选择，跳过 1 本书", message.Text);
        Assert.Contains("00:01:00", message.Text);
        ClickKindleButton(scope, "MessageOkButton");
        await skip;
        Assert.Equal(60, (await reader.GetReadingDashboardAsync()).TotalSeconds);
        Assert.Equal(local.ContentPosition, (await reader.GetProgressAsync(local.BookFileId))!.ContentPosition);

        var onlyConflict = scope.Call<Task>("RunKindleFullSyncAsync", device);
        await OpenConflicts();
        ClickKindleButton(scope, "KindleSyncReviewButton");
        Assert.Equal("完成", scope.Get<Button>("ConfirmationOkButton").Content);
        ClickKindleButton(scope, "ConfirmationOkButton");
        await onlyConflict;
        Assert.Equal(0, service.ReadingWrites);

        var stale = scope.Call<Task>("RunKindleFullSyncAsync", device);
        await OpenConflicts();
        Option("使用电脑进度").IsChecked = true;
        ClickKindleButton(scope, "KindleSyncReviewButton");
        Assert.Contains("写入 Kindle 1 本", summary.Text);
        ClickKindleButton(scope, "ConfirmationDetailButton");
        await Render();
        Assert.True(Option("使用电脑进度").IsChecked);
        Option("使用 Kindle 进度").IsChecked = true;
        ClickKindleButton(scope, "KindleSyncReviewButton");
        Assert.Contains("阅读进度：导入电脑 1 本，写入 Kindle 0 本", summary.Text);
        Assert.DoesNotContain("较新的位置", summary.Text);
        await reader.SaveProgressAsync(local with { UpdatedAt = DateTimeOffset.UtcNow });
        ClickKindleButton(scope, "ConfirmationOkButton");
        await Until(() => scope.Get<Grid>("MessageOverlay").IsVisible);
        Assert.Contains("请重新检查差异", message.Text);
        Assert.DoesNotContain("按你的选择", message.Text);
        ClickKindleButton(scope, "MessageOkButton");
        await stale;
        Assert.Equal(local.ContentPosition, (await reader.GetProgressAsync(local.BookFileId))!.ContentPosition);

        var retry = scope.Call<Task>("RunKindleFullSyncAsync", device);
        await OpenConflicts();
        Option("使用 Kindle 进度").IsChecked = true;
        ClickKindleButton(scope, "KindleSyncReviewButton");
        ClickKindleButton(scope, "ConfirmationOkButton");
        await Until(() => scope.Get<Grid>("MessageOverlay").IsVisible);
        Assert.Contains("阅读进度：导入电脑 1 本", message.Text);
        ClickKindleButton(scope, "MessageOkButton");
        await retry;
        Assert.NotEqual(local.ContentPosition, (await reader.GetProgressAsync(local.BookFileId))!.ContentPosition);
        Assert.Null((await reader.GetSyncedPositionMarkerAsync(local.BookFileId))!.PreviousLocalProgress);
        Assert.Equal(60, (await reader.GetReadingDashboardAsync()).TotalSeconds);
        Assert.Equal(0, service.ReadingWrites);
        Assert.Equal(0, service.AnnotationWriteRequests);
    });

    [Fact]
    public Task KindleProgressWritesComputerPositionOnlyAfterReviewAndShowsTheNextBaseline() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var (device, book, service, _) = await PrepareKindleReadingAsync(scope, includeTime: false);
        var local = await SeedKindleProgressAsync(scope, device, book, service);
        var original = service.ReadingState!.ToArray();
        var host = scope.Get<StackPanel>("KindleSyncDiffDetailsBooksHost");
        var run = scope.Call<Task>("RunKindleFullSyncAsync", device);
        await Until(() => scope.Get<Grid>("KindleSyncDiffDetailsOverlay").IsVisible);
        await Render();
        host.GetVisualDescendants().OfType<RadioButton>().Single(r => Equals(r.Content, "使用电脑进度")).IsChecked = true;
        ClickKindleButton(scope, "KindleSyncReviewButton");
        Assert.Equal(0, service.ReadingWrites);
        ClickKindleButton(scope, "ConfirmationOkButton");
        await Until(() => scope.Get<Grid>("MessageOverlay").IsVisible);
        Assert.Contains("写入 Kindle 1 本", scope.Get<TextBlock>("MessageBodyText").Text);
        ClickKindleButton(scope, "MessageOkButton");
        await run;
        Assert.Equal(1, service.ReadingWrites);
        Assert.NotEqual(original, service.ReadingState);

        // Returning the device to the old point and moving on the computer now changes both sides.
        service.ReadingState = original;
        var reader = scope.Field<ReaderDataService>("_readerData");
        await reader.SaveProgressAsync(local with
        {
            ProgressPercent = 80, UpdatedAt = DateTimeOffset.UtcNow,
            ContentPosition = new ReaderContentPosition { TextOffset = local.ContentPosition!.TextOffset + 1 }
        });
        var again = scope.Call<Task>("RunKindleFullSyncAsync", device);
        await Until(() => scope.Get<Grid>("KindleSyncDiffDetailsOverlay").IsVisible);
        await Render();
        Assert.Contains(host.GetVisualDescendants().OfType<TextBlock>(), b => b.Text?.Contains("上次同步：72.5%") == true);
        ClickKindleButton(scope, "KindleSyncCancelAllButton");
        await again;
        Assert.Equal(1, service.ReadingWrites);
    });

    [Fact]
    public Task KindleProgressWaitsForReaderAndReleasesOnCancellation() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var reader = scope.Get<Grid>("ReaderRoot");
        var library = scope.Get<Grid>("LibraryRoot");
        reader.IsVisible = true;
        library.IsVisible = false;
        using var cancellation = new CancellationTokenSource();
        var waiting = scope.Call<Task>("WaitForKindleSyncLibraryAsync", cancellation.Token);
        Assert.False(waiting.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        var next = scope.Call<Task>("WaitForKindleSyncLibraryAsync", CancellationToken.None);
        Assert.False(next.IsCompleted);
        reader.IsVisible = false;
        library.IsVisible = true;
        await next;
    });

    [Fact]
    public Task KindleProgressBatchHonorsUnavailableDirectionsAndIndividualOverrides() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var (device, book, service, _) = await PrepareKindleReadingAsync(scope, includeTime: false);
        var local = await SeedKindleProgressAsync(scope, device, book, service);
        var sync = scope.Field<KindleAnnotationSyncService>("_kindleAnnotationSync");
        var first = Assert.Single((await sync.AnalyzeReadingAsync(device, [book], service)).Books);
        await scope.Field<ReaderDataService>("_readerData").SaveProgressAsync(local with
        {
            ContentPosition = null, UpdatedAt = DateTimeOffset.UtcNow
        });
        var second = Assert.Single((await sync.AnalyzeReadingAsync(device, [book], service)).Books)
            with { BookId = Guid.NewGuid(), Title = "Second" };
        Assert.False(second.CanUseComputer);
        var confirmation = scope.Call<Task<KindleReadingPlan?>>("ConfirmKindleFullSyncAsync",
            new KindleBookSyncPlan([], [], 0, 0, 0), null, false, new KindleReadingPlan([first, second]), CancellationToken.None);
        await Render();
        var host = scope.Get<StackPanel>("KindleSyncDiffDetailsBooksHost");
        var options = host.GetVisualDescendants().OfType<RadioButton>().ToArray();
        Assert.Equal(6, options.Length);
        Assert.False(options[4].IsEnabled);
        void Batch(string name) => host.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, name))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Batch("全部使用 Kindle 进度");
        Assert.True(options[0].IsChecked);
        Assert.True(options[3].IsChecked);
        Batch("全部暂不同步");
        Assert.True(options[2].IsChecked);
        Assert.True(options[5].IsChecked);
        Batch("全部使用电脑进度");
        Assert.True(options[1].IsChecked);
        Assert.True(options[5].IsChecked);
        options[3].IsChecked = true;
        ClickKindleButton(scope, "KindleSyncReviewButton");
        Assert.Contains("导入电脑 1 本，写入 Kindle 1 本", scope.Get<TextBlock>("ConfirmationMessageText").Text);
        ClickKindleButton(scope, "ConfirmationOkButton");
        var plan = Assert.IsType<KindleReadingPlan>(await confirmation);
        Assert.Equal(0, plan.Conflicts);
        Assert.NotNull(plan.Books[0].ExportPosition);
        Assert.NotNull(plan.Books[1].Import);
    });

    [Fact]
    public Task KindleProgressBaselineRequiresConfirmationAndReportsIndexFailure() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var (device, book, service, _) = await PrepareKindleReadingAsync(scope, includeTime: false);
        book.ReadingDeviceId = Guid.NewGuid(); // The fake device declines portable index writes.
        var local = await SeedKindleProgressAsync(scope, device, book, service, same: true);
        foreach (var confirm in new[] { false, true })
        {
            var run = scope.Call<Task>("RunKindleFullSyncAsync", device);
            await Until(() => scope.Get<Grid>("ConfirmationOverlay").IsVisible);
            Assert.Contains("1 本书仅记录同步基准", scope.Get<TextBlock>("ConfirmationMessageText").Text);
            ClickKindleButton(scope, confirm ? "ConfirmationOkButton" : "ConfirmationCancelButton");
            if (confirm)
            {
                await Until(() => scope.Get<Grid>("MessageOverlay").IsVisible);
                var result = scope.Get<TextBlock>("MessageBodyText").Text;
                Assert.Contains("已为 1 本书记录同步基准", result);
                Assert.Contains("未能写入 Kindle", result);
                ClickKindleButton(scope, "MessageOkButton");
            }
            await run;
        }
        var reader = scope.Field<ReaderDataService>("_readerData");
        Assert.Equal(local.ContentPosition, (await reader.GetProgressAsync(local.BookFileId))!.ContentPosition);
        Assert.Equal(0, service.ReadingWrites);
    });

    [Fact]
    public Task KindleProgressAnalysisCanBeRestoredAndCancelledBeforeAnnotationCheck() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var (device, _, service, _) = await PrepareKindleReadingAsync(scope);
        service.ReadingGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = scope.Call<Task>("RunKindleFullSyncAsync", device);
        try
        {
            await Until(() => scope.Field<Guid?>("_kindleFullSyncTaskId") is not null);
            var id = scope.Field<Guid?>("_kindleFullSyncTaskId");
            ClickKindleButton(scope, "KindleSyncProgressMinimizeButton");
            Assert.True(scope.Field<bool>("_kindleFullSyncMinimized"));
            var center = scope.Field<BackgroundTaskCenterService>("_backgroundTasks");
            Assert.Contains(center.GetSnapshot(), task => task.Id == id && task.Status == BackgroundTaskStatus.Running);
            scope.Call("RestoreMinimizedKindleSyncOverlay");
            Assert.True(scope.Get<Grid>("KindleSyncProgressOverlay").IsVisible);
            ClickKindleButton(scope, "KindleSyncProgressCancelButton");
            await run;
            Assert.False(scope.Get<Grid>("ConfirmationOverlay").IsVisible);
            Assert.Equal(0, service.ReadingWrites);
        }
        finally { service.ReadingGate.TrySetResult(); }
    });
}
