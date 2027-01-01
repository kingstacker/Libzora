using System.Runtime.ExceptionServices;
using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

/// <summary>
/// Unified USB bidirectional sync between the computer library and a connected
/// Kindle device: books, resume positions, bookmarks, highlights and notes.
/// Reading time and word counts travel only from Kindle to the computer.
/// </summary>
public partial class MainWindow
{
    private bool _kindleFullSyncBusy;
    private CancellationTokenSource? _kindleFullSyncCancellation;
    private BackgroundTaskContext? _kindleFullSyncTaskContext;
    private Guid? _kindleFullSyncTaskId;
    private bool _kindleFullSyncMinimized;
    private bool _kindleFullSyncCancelAllowed;
    private bool _kindleFullSyncWriteLocked;
    private Func<string>? _kindleSyncOverlayTitleFactory;
    private Func<string>? _kindleSyncOverlayStageFactory;
    private Func<string>? _kindleSyncOverlayHintFactory;
    private double? _kindleSyncOverlayPercent;

    private void ShowKindleSyncBlockingOverlay(
        Func<string> titleFactory,
        Func<string> stageFactory,
        double? percent = null,
        Func<string>? hintFactory = null,
        bool allowMinimize = false,
        bool allowCancel = false)
    {
        if (KindleSyncProgressOverlay is null) return;
        _kindleSyncOverlayTitleFactory = titleFactory;
        _kindleSyncOverlayStageFactory = stageFactory;
        _kindleSyncOverlayHintFactory = hintFactory
            ?? (() => T("同步期间已锁定操作，请保持 Kindle 解锁且不要操作设备或断开数据线。"));
        _kindleSyncOverlayPercent = percent;
        _kindleFullSyncMinimized = false;
        _kindleFullSyncCancelAllowed = allowCancel;
        _kindleFullSyncWriteLocked = false;

        ApplyKindleSyncOverlayContent(allowMinimize, allowCancel);
        KindleSyncProgressOverlay.IsVisible = true;
        SetTransferNavigationEnabled(false);
    }

    private void ShowKindleSyncBlockingOverlay(
        string title,
        string stage,
        double? percent = null,
        string? hint = null,
        bool allowMinimize = false,
        bool allowCancel = false) =>
        ShowKindleSyncBlockingOverlay(
            () => title,
            () => stage,
            percent,
            hint is null ? null : () => hint,
            allowMinimize,
            allowCancel);

    private void ApplyKindleSyncOverlayContent(bool allowMinimize, bool allowCancel)
    {
        if (KindleSyncProgressOverlay is null) return;
        SetLocalizedStatusText(KindleSyncProgressTitleText, _kindleSyncOverlayTitleFactory);
        SetLocalizedStatusText(KindleSyncProgressStageText, _kindleSyncOverlayStageFactory);
        SetLocalizedStatusText(KindleSyncProgressHintText, _kindleSyncOverlayHintFactory);
        ApplyKindleSyncProgressMeter(_kindleSyncOverlayPercent);
        if (KindleSyncProgressActionsRow is not null)
            KindleSyncProgressActionsRow.IsVisible = allowMinimize || allowCancel;
        if (KindleSyncProgressMinimizeButton is not null)
            KindleSyncProgressMinimizeButton.IsVisible = allowMinimize;
        if (KindleSyncProgressCancelButton is not null)
        {
            KindleSyncProgressCancelButton.IsVisible = allowCancel;
            KindleSyncProgressCancelButton.IsEnabled = allowCancel
                && !_kindleFullSyncWriteLocked
                && !(_kindleFullSyncCancellation?.IsCancellationRequested ?? false);
        }
    }

    private void ApplyKindleSyncProgressMeter(double? percent)
    {
        if (KindleSyncProgressOverlay is null) return;
        if (percent is { } value)
        {
            var clamped = Math.Clamp(value, 0d, 100d);
            KindleSyncProgressBar.IsIndeterminate = false;
            KindleSyncProgressBar.Value = clamped;
            KindleSyncProgressPercentText.Text = $"{Math.Round(clamped):0}%";
        }
        else
        {
            KindleSyncProgressBar.IsIndeterminate = true;
            KindleSyncProgressBar.Value = 0;
            KindleSyncProgressPercentText.Text = string.Empty;
        }
    }

    private void UpdateKindleSyncBlockingOverlay(Func<string> stageFactory, double? percent = null)
    {
        _kindleSyncOverlayStageFactory = stageFactory;
        _kindleSyncOverlayPercent = percent;
        if (_kindleFullSyncTaskContext is { } taskContext)
        {
            var current = percent is { } value ? (int?)Math.Clamp((int)Math.Round(value), 0, 100) : null;
            taskContext.ReportLocalizedProgress(stageFactory, current, current.HasValue ? 100 : null);
        }
        if (KindleSyncProgressOverlay is null || !KindleSyncProgressOverlay.IsVisible) return;
        SetLocalizedStatusText(KindleSyncProgressStageText, stageFactory);
        ApplyKindleSyncProgressMeter(percent);
    }

    private void UpdateKindleSyncBlockingOverlay(string stage, double? percent = null) =>
        UpdateKindleSyncBlockingOverlay(() => stage, percent);

    private void HideKindleSyncBlockingOverlay()
    {
        _kindleFullSyncMinimized = false;
        _kindleFullSyncCancelAllowed = false;
        _kindleFullSyncWriteLocked = false;
        if (KindleSyncProgressOverlay is not null)
        {
            SetLocalizedStatusText(KindleSyncProgressTitleText, null);
            SetLocalizedStatusText(KindleSyncProgressStageText, null);
            SetLocalizedStatusText(KindleSyncProgressHintText, null);
            KindleSyncProgressOverlay.IsVisible = false;
            KindleSyncProgressBar.IsIndeterminate = false;
            KindleSyncProgressBar.Value = 0;
            KindleSyncProgressPercentText.Text = string.Empty;
            if (KindleSyncProgressActionsRow is not null)
                KindleSyncProgressActionsRow.IsVisible = false;
        }
        _kindleSyncOverlayTitleFactory = null;
        _kindleSyncOverlayStageFactory = null;
        _kindleSyncOverlayHintFactory = null;
        if (!_isTransferring)
            SetTransferNavigationEnabled(true);
    }

    private void SetKindleSyncCancelEnabled(bool enabled)
    {
        _kindleFullSyncCancelAllowed = enabled;
        _kindleFullSyncWriteLocked = !enabled;
        if (KindleSyncProgressCancelButton is not null)
            KindleSyncProgressCancelButton.IsEnabled = enabled
                && !(_kindleFullSyncCancellation?.IsCancellationRequested ?? false);
        RefreshBackgroundTaskRows();
    }

    private void KindleSyncProgressMinimizeButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!_kindleFullSyncBusy) return;
        _kindleFullSyncMinimized = true;
        if (KindleSyncProgressOverlay is not null)
            KindleSyncProgressOverlay.IsVisible = false;
        if (!_isTransferring)
            SetTransferNavigationEnabled(true);
        ShowBackgroundTaskFlyout(autoOpened: true);
    }

    private void RestoreMinimizedKindleSyncOverlay()
    {
        if (!_kindleFullSyncBusy || KindleSyncProgressOverlay is null) return;
        _kindleFullSyncMinimized = false;
        ApplyKindleSyncOverlayContent(allowMinimize: true, allowCancel: _kindleFullSyncCancelAllowed || _kindleFullSyncWriteLocked);
        KindleSyncProgressOverlay.IsVisible = true;
        SetTransferNavigationEnabled(false);
    }

    private void CancelKindleFullSync()
    {
        if (_kindleFullSyncWriteLocked || _kindleFullSyncCancellation is not { } cts) return;
        if (KindleSyncProgressCancelButton is not null)
            KindleSyncProgressCancelButton.IsEnabled = false;
        UpdateKindleSyncBlockingOverlay(() => T("正在取消双向同步…"), _kindleSyncOverlayPercent);
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        RefreshBackgroundTaskRows();
    }

    private void KindleSyncProgressCancelButton_Click(object? sender, RoutedEventArgs e) =>
        CancelKindleFullSync();

    private void UpdateKindleFullSyncButtonState()
    {
        if (SyncKindleFullButton is null) return;
        var isKindle = CurrentDevice is { Profile.Family: ReaderDeviceFamily.Kindle } && _kindle is not null;
        var canOperate = isKindle
            && !_kindleFullSyncBusy
            && !_kindleAnnotationSyncPromptBusy
            && !_isTransferring
            && _deviceBooksLoaded
            && !_deviceBooksShowingCache
            && !_deviceBookScanFailed
            && !HasActiveDeviceOperations;
        SyncKindleFullButton.IsVisible = isKindle;
        SyncKindleFullButton.IsEnabled = canOperate;
        if (RestoreKindleBackupButton is not null)
        {
            RestoreKindleBackupButton.IsVisible = isKindle;
            RestoreKindleBackupButton.IsEnabled = canOperate;
        }
    }

    private async void SyncKindleFullButton_Click(object? sender, RoutedEventArgs e)
    {
        if (CurrentDevice is not { Profile.Family: ReaderDeviceFamily.Kindle } device || _kindle is null) return;
        await RunKindleFullSyncAsync(device);
    }

    private async Task RunKindleFullSyncAsync(KindleDevice device)
    {
        if (_kindle is null
            || _kindleFullSyncBusy
            || _kindleAnnotationSyncPromptBusy
            || _isTransferring
            || !IsCurrentDevice(device))
            return;
        if (!_deviceBooksLoaded || _deviceBooksShowingCache || _deviceBookScanFailed || HasActiveDeviceOperations)
        {
            SetLocalizedStatusText(DevicePageStatusText,
                () => T("请先完成 Kindle 书籍扫描，并等待其他设备任务结束后再执行双向同步。"));
            return;
        }

        _kindleFullSyncBusy = true;
        UpdateKindleFullSyncButtonState();
        UpdateKindleAnnotationSyncButtonVisibility();
        using var syncCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
        _kindleFullSyncCancellation = syncCancellation;
        var syncToken = syncCancellation.Token;
        var booksSent = 0;
        var booksImported = 0;
        var bookChangesAttempted = false;
        var annotationChangesAttempted = false;
        KindleAnnotationSyncResult? annotationResult = null;
        KindleReadingPlan? readingResult = null;
        try
        {
            SetLocalizedStatusText(DevicePageStatusText,
                () => T("正在检查 Kindle 书籍、阅读进度、时长与批注…"));
            ShowKindleSyncBlockingOverlay(
                () => T("正在检查 Kindle 双向同步差异"),
                () => T("正在检查 Kindle 书籍、阅读进度、时长与批注…"),
                hintFactory: () => T("正在读取设备数据，请稍候，期间请保持 Kindle 解锁。"),
                allowMinimize: true,
                allowCancel: true);
            var deviceBooks = DeviceBooks.Select(card => card.Book).ToArray();
            KindleBookSyncPlan? bookPlan = null;
            var reading = new KindleReadingPlan([]);
            KindleAnnotationSyncPreview? annotationPreview = null;
            var annotationSyncSupported = true;
            try
            {
                await TrackDeviceOperationAsync(async () =>
                    annotationPreview = await RunKindleAnnotationTaskAsync<KindleAnnotationSyncPreview?>(
                        T("正在检查 Kindle 双向同步差异"), cancellable: true, async (progress, token) =>
                        {
                            var localBooks = await _library.SearchAsync(cancellationToken: token);
                            bookPlan = KindleBookSyncPlanner.Plan(localBooks, deviceBooks, device.Profile);
                            reading = await Task.Run(() => _kindleAnnotationSync.AnalyzeReadingAsync(
                                device, deviceBooks, _kindle, token), token);
                            KindleAnnotationSyncPreview? preview = null;
                            try
                            {
                                preview = await Task.Run(() => _kindleAnnotationSync.AnalyzeAsync(
                                    device, deviceBooks, _kindle, token, progress), token);
                            }
                            catch (NotSupportedException)
                            {
                                annotationSyncSupported = false;
                            }
                            await WaitForKindleSyncLibraryAsync(token);
                            return preview;
                        }, syncToken, isFullSyncTask: true,
                        localizedTitleFactory: () => T("正在检查 Kindle 双向同步差异")), allowDuringKindleFullSync: true);
            }
            catch (OperationCanceledException) when (!_lifetimeCancellation.IsCancellationRequested)
            {
                var wasPhase1Minimized = _kindleFullSyncMinimized;
                HideKindleSyncBlockingOverlay();
                if (wasPhase1Minimized) HideBackgroundTaskFlyoutIfAutoOpened();
                SetLocalizedStatusText(DevicePageStatusText, () => T("已取消双向同步检查。"));
                return;
            }
            finally
            {
                _kindleFullSyncTaskId = null;
            }
            HideKindleSyncBlockingOverlay();

            if (bookPlan is null || !IsCurrentDevice(device)) return;

            var hasAnnotationChanges = annotationPreview?.HasChanges ?? false;
            var skippedFormats = bookPlan.SkippedLocalBookCount + bookPlan.SkippedDeviceBookCount;
            if (!bookPlan.HasBookChanges && !hasAnnotationChanges && !reading.HasChanges)
            {
                var unsupportedCount = annotationPreview?.UnsupportedCount ?? 0;
                var skippedBookCount = annotationPreview?.SkippedBookCount ?? 0;
                var skippedBooks = annotationPreview?.SkippedBooks;
                string BuildUpToDateMessage()
                {
                    if (skippedFormats > 0 || unsupportedCount > 0 || skippedBookCount > 0 || reading.Skipped > 0 || reading.Books.Any(b => b.LocalOnly))
                    {
                        var lines = new List<string>();
                        if (reading.Books.Count > 0) lines.Add(DescribeKindleReading(reading));
                        if (skippedFormats > 0)
                            lines.Add(T("有 {0} 本书的格式暂不支持同步，两端内容保持原样。", skippedFormats));
                        if (unsupportedCount > 0)
                            lines.Add(T("其中 {0} 项暂不处理（位置无法确认、两端时间冲突，或电脑上已清空的笔记），将保持原样。", unsupportedCount));
                        if (skippedBookCount > 0)
                            lines.Add(DescribeSkippedKindleAnnotationBooks(skippedBookCount, skippedBooks));
                        return T("没有发现可安全同步的差异。") + Environment.NewLine + string.Join(Environment.NewLine, lines);
                    }
                    return annotationSyncSupported
                        ? T("未发现可同步的书籍、阅读进度、时长、书签或批注差异。")
                        : T("书籍已同步，未发现需要传输的差异。（当前 Kindle 未检测到批注数据库，跳过书签与批注同步。）");
                }
                var upToDate = BuildUpToDateMessage();
                SetLocalizedStatusText(DevicePageStatusText,
                    () => BuildUpToDateMessage().ReplaceLineEndings(" · "));
                await ShowMessageAsync(T("Kindle 双向同步"), upToDate);
                return;
            }

            var reviewed = await ConfirmKindleFullSyncAsync(bookPlan, annotationPreview, annotationSyncSupported, reading, syncToken);
            if (!IsCurrentDevice(device)) return;
            if (reviewed is null)
            {
                SetLocalizedStatusText(DevicePageStatusText, () => T("已取消双向同步。"));
                return;
            }
            reading = reviewed;
            if (!bookPlan.HasBookChanges && !hasAnnotationChanges && !reading.HasChanges)
            {
                SetLocalizedStatusText(DevicePageStatusText, () => DescribeKindleReading(reading));
                return;
            }

            var bookFailures = new List<string>();
            var totalBookSteps = bookPlan.BooksToDevice.Count + bookPlan.BooksToComputer.Count;
            var completedBookSteps = 0;
            var mayHaveAnnotationWork = annotationSyncSupported && (hasAnnotationChanges || totalBookSteps > 0);
            var hasReadingWork = reading.HasChanges || bookPlan.BooksToComputer.Any(KindleAnnotationSyncService.SupportsReadingState);
            var bookPhaseWeight = mayHaveAnnotationWork || hasReadingWork ? 85d : 100d;
            ShowKindleSyncBlockingOverlay(
                () => T("正在双向同步 Kindle"),
                () => T("正在准备同步任务…"),
                percent: totalBookSteps > 0 ? 0 : null,
                allowMinimize: true,
                allowCancel: true);

            IProgress<KindleAnnotationSyncProgress> CreateFullSyncAnnotationProgress(double startPercent, double spanPercent)
            {
                long processedBooks = 0;
                long totalBooks = 0;
                return new Progress<KindleAnnotationSyncProgress>(value =>
                {
                    if (value.Stage == KindleAnnotationSyncStage.ProcessingBooks && value.Total > 0)
                    {
                        processedBooks = Math.Min(value.Completed, value.Total);
                        totalBooks = value.Total;
                    }
                    var progressValue = value;
                    Func<string> stageFactory = () =>
                    {
                        var stage = DescribeKindleAnnotationStage(progressValue.Stage);
                        if (!string.IsNullOrWhiteSpace(progressValue.BookTitle))
                            stage += " · 《" + progressValue.BookTitle + "》";
                        if (progressValue.Stage == KindleAnnotationSyncStage.ReadingBook && totalBooks > 0)
                        {
                            var bookIndex = Math.Min(processedBooks + 1, totalBooks);
                            stage += $"（{bookIndex}/{totalBooks}）";
                        }
                        return stage;
                    };
                    double? pct;
                    if (value.Stage == KindleAnnotationSyncStage.ReadingBook && totalBooks > 0)
                    {
                        var bookFraction = Math.Clamp((value.Percentage ?? 0d) / 100d, 0d, 1d);
                        pct = startPercent + spanPercent * Math.Clamp((processedBooks + bookFraction) / totalBooks, 0d, 1d);
                    }
                    else
                    {
                        pct = value.Total <= 0
                            ? startPercent
                            : startPercent + spanPercent * Math.Clamp((double)Math.Min(value.Completed, value.Total) / value.Total, 0, 1);
                    }
                    UpdateKindleSyncBlockingOverlay(stageFactory, pct);
                });
            }

            await TrackDeviceOperationAsync(() => RunKindleFullSyncTrackedTaskAsync(syncToken, async taskToken =>
            {
                // 1. Computer -> Kindle books
                for (var index = 0; index < bookPlan.BooksToDevice.Count; index++)
                {
                    taskToken.ThrowIfCancellationRequested();
                    var book = bookPlan.BooksToDevice[index];
                    var bookTitle = book.Title;
                    var bookIndex = index + 1;
                    var bookCount = bookPlan.BooksToDevice.Count;
                    Func<string> stageFactory = () => T("正在发送书籍到 Kindle：《{0}》（{1}/{2}）…", bookTitle, bookIndex, bookCount);
                    SetLocalizedStatusText(DevicePageStatusText, stageFactory);
                    UpdateKindleSyncBlockingOverlay(stageFactory, totalBookSteps > 0 ? 100d * completedBookSteps / totalBookSteps * (bookPhaseWeight / 100d) : null);
                    PreparedKindleTransfer? prepared = null;
                    using var bookProgress = new CoalescingUiProgress<TransferProgress>(value =>
                    {
                        var fraction = Math.Clamp(value.Percentage, 0d, 100d) / 100d;
                        var overall = totalBookSteps > 0 ? (completedBookSteps + fraction) / totalBookSteps * bookPhaseWeight : 0;
                        UpdateKindleSyncBlockingOverlay(stageFactory, overall);
                    });
                    try
                    {
                        prepared = await PrepareKindleTransferAsync(device, book, progress: null, taskToken);
                        await EnsureCurrentDeviceCancellableAsync(device, taskToken);
                        bookChangesAttempted = true;
                        _deviceBooksDirty = true;
                        await _kindle.SendBookAsync(
                            device,
                            prepared.File,
                            prepared.SourcePath,
                            progress: bookProgress,
                            cancellationToken: taskToken,
                            coverOverridePath: prepared.CoverOverridePath);
                        booksSent++;
                    }
                    catch (OperationCanceledException) when (taskToken.IsCancellationRequested || _lifetimeCancellation.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        bookFailures.Add(T("发送到 Kindle 失败《{0}》：{1}", book.Title, UiText.Localize(exception.Message)));
                    }
                    finally
                    {
                        prepared?.Dispose();
                        completedBookSteps++;
                    }
                }

                // 2. Kindle -> Computer books
                if (bookPlan.BooksToComputer.Count > 0)
                {
                    var tempDirectory = Path.Combine(Path.GetTempPath(), "Libzora", "kindle-full-sync", Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(tempDirectory);
                    var importPaths = new List<string>();
                    try
                    {
                        for (var index = 0; index < bookPlan.BooksToComputer.Count; index++)
                        {
                            taskToken.ThrowIfCancellationRequested();
                            var kindleBook = bookPlan.BooksToComputer[index];
                            var bookTitle = kindleBook.Title;
                            var bookIndex = index + 1;
                            var bookCount = bookPlan.BooksToComputer.Count;
                            Func<string> stageFactory = () => T("正在从 Kindle 导出书籍：《{0}》（{1}/{2}）…", bookTitle, bookIndex, bookCount);
                            SetLocalizedStatusText(DevicePageStatusText, stageFactory);
                            UpdateKindleSyncBlockingOverlay(stageFactory, totalBookSteps > 0 ? 100d * completedBookSteps / totalBookSteps * (bookPhaseWeight / 100d) : null);
                            var bookDir = Path.Combine(tempDirectory, Guid.NewGuid().ToString("N"));
                            Directory.CreateDirectory(bookDir);
                            using var bookProgress = new CoalescingUiProgress<TransferProgress>(value =>
                            {
                                var fraction = Math.Clamp(value.Percentage, 0d, 100d) / 100d;
                                var overall = totalBookSteps > 0 ? (completedBookSteps + fraction) / totalBookSteps * bookPhaseWeight : 0;
                                UpdateKindleSyncBlockingOverlay(stageFactory, overall);
                            });
                            try
                            {
                                await EnsureCurrentDeviceCancellableAsync(device, taskToken);
                                var localSource = await _kindle.ExportBookAsync(
                                    device, kindleBook, bookDir, progress: bookProgress, taskToken);
                                var importPath = localSource;
                                if (BookFormatConversionPolicy.Normalize(kindleBook.Format) == "kfx")
                                {
                                    importPath = Path.Combine(bookDir, Path.GetFileNameWithoutExtension(localSource) + ".epub");
                                    await _formatConverter.ConvertAsync(
                                        localSource,
                                        importPath,
                                        progress: null,
                                        taskToken,
                                        new FormatConversionMetadata(kindleBook.Title, kindleBook.Authors));
                                }
                                importPaths.Add(importPath);
                            }
                            catch (OperationCanceledException) when (taskToken.IsCancellationRequested || _lifetimeCancellation.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception exception)
                            {
                                bookFailures.Add(T("从 Kindle 导入失败《{0}》：{1}", kindleBook.Title, UiText.Localize(exception.Message)));
                            }
                            finally
                            {
                                completedBookSteps++;
                            }
                        }

                        if (importPaths.Count > 0)
                        {
                            Func<string> importStageFactory = () => T("正在将导出的书籍导入电脑书库…");
                            SetLocalizedStatusText(DevicePageStatusText, importStageFactory);
                            UpdateKindleSyncBlockingOverlay(importStageFactory, Math.Max(bookPhaseWeight, 82));
                            bookChangesAttempted = true;
                            var importResult = await _library.ImportAsync(importPaths, cancellationToken: taskToken);
                            booksImported = importResult.AddedCount;
                            bookFailures.AddRange(importResult.Items.Where(item => !item.Succeeded).Select(item =>
                                T("从 Kindle 导入失败《{0}》：{1}", Path.GetFileNameWithoutExtension(item.SourcePath), UiText.Localize(item.Message ?? string.Empty))));
                            await ViewModel.RefreshAsync(taskToken);
                            var generated = await AutoGenerateReaderFormatsForImportsAsync(importResult, taskToken);
                            bookFailures.AddRange(generated.Failures);
                        }
                    }
                    finally
                    {
                        try { if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, recursive: true); }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                }

                // New shared books did not participate in the pre-transfer annotation preview.
                // Re-analyze after successful transfers so one full sync also merges their bookmarks.
                if (annotationSyncSupported && (booksSent > 0 || booksImported > 0))
                {
                    taskToken.ThrowIfCancellationRequested();
                    if (booksSent > 0)
                    {
                        await RefreshDeviceBooksAfterTransferAsync(device, taskToken);
                        if (_deviceBookScanFailed || _deviceBooksShowingCache || !_deviceBooksLoaded)
                            throw new IOException(UiText.Localize(DevicePageStatusText.Text ?? string.Empty));
                        deviceBooks = DeviceBooks.Select(card => card.Book).ToArray();
                    }
                    await EnsureCurrentDeviceCancellableAsync(device, taskToken);
                    var analyzeProgress = CreateFullSyncAnnotationProgress(bookPhaseWeight, 7);
                    annotationPreview = await Task.Run(() => _kindleAnnotationSync.AnalyzeAsync(
                        device, deviceBooks, _kindle, taskToken, analyzeProgress), taskToken);
                    hasAnnotationChanges = annotationPreview.HasChanges;
                }

                if (hasReadingWork)
                {
                    taskToken.ThrowIfCancellationRequested();
                    // The reader saves its live position on close. Don't import behind it or let a
                    // fresh session load an old checkpoint while the reviewed positions are applied.
                    if (reading.Imported > 0 || booksImported > 0)
                    {
                        if (_kindleFullSyncMinimized)
                        {
                            await WaitForKindleSyncLibraryAsync(taskToken);
                            HideBackgroundTaskFlyoutIfAutoOpened();
                            RestoreMinimizedKindleSyncOverlay();
                        }
                        KindleSyncProgressMinimizeButton.IsVisible = false;
                    }
                    await EnsureCurrentDeviceCancellableAsync(device, taskToken);
                    SetKindleSyncCancelEnabled(false);
                    UpdateKindleSyncBlockingOverlay(() => T("正在同步阅读进度并导入 Kindle 阅读时长…"), totalBookSteps > 0 ? 92d : null);
                    readingResult = await Task.Run(() => _kindleAnnotationSync.SynchronizeReadingAsync(
                        device, deviceBooks, _kindle, reading, booksImported > 0 ? bookPlan.BooksToComputer : [],
                        _lifetimeCancellation.Token), _lifetimeCancellation.Token);
                    KindleSyncProgressMinimizeButton.IsVisible = true;
                    if (readingResult.Imported > 0 || readingResult.Milliseconds > 0)
                        _localSyncChanges.MarkChanged();
                }

                // Highlights, Notes, and Bookmarks bidirectional sync
                if (annotationSyncSupported && hasAnnotationChanges)
                {
                    taskToken.ThrowIfCancellationRequested();
                    SetKindleSyncCancelEnabled(false);
                    var writeStart = totalBookSteps > 0 ? 92d : 0d;
                    UpdateKindleSyncBlockingOverlay(() => T("正在自动备份并同步书签、划线与批注…"), writeStart);
                    var syncProgress = CreateFullSyncAnnotationProgress(writeStart, 100d - writeStart);
                    annotationChangesAttempted = true;
                    annotationResult = await Task.Run(() => _kindleAnnotationSync.SynchronizeAsync(
                        device, deviceBooks, _kindle, _lifetimeCancellation.Token, syncProgress),
                        _lifetimeCancellation.Token);
                }
                if (bookFailures.Count > 0)
                    throw new IOException(T("部分书籍失败（{0} 本）：{1}", bookFailures.Count, string.Join("；", bookFailures.Take(3))));
            }), allowDuringKindleFullSync: true);
            var wasMinimized = _kindleFullSyncMinimized;
            HideKindleSyncBlockingOverlay();
            if (wasMinimized) HideBackgroundTaskFlyoutIfAutoOpened();

            if (_lifetimeCancellation.IsCancellationRequested) return;

            await RefreshKindleFullSyncChangesAsync(device, bookChangesAttempted, annotationChangesAttempted);

            string BuildCompletionMessage()
            {
                var doneLines = new List<string>();
                if (booksSent > 0 || booksImported > 0)
                    doneLines.Add(T("书籍：发送到 Kindle {0} 本，导入电脑 {1} 本。", booksSent, booksImported));
                var completedReading = readingResult ?? reading;
                if (completedReading.Books.Count > 0 || completedReading.IndexWriteFailed)
                    doneLines.Add(DescribeKindleReading(completedReading, completed: true));
                if (!annotationSyncSupported) doneLines.Add(T("未检测到设备批注数据库，跳过书签、划线与批注。"));
                if (annotationResult is not null)
                {
                    var annIn = annotationResult.ChangesToComputer - annotationResult.BookmarksToComputer;
                    var annOut = annotationResult.ChangesToDevice - annotationResult.BookmarksToDevice;
                    if (annIn > 0 || annOut > 0)
                        doneLines.Add(T("划线与批注：导入电脑 {0} 项，写入 Kindle {1} 项。", annIn, annOut));
                    if (annotationResult.BookmarksToComputer > 0 || annotationResult.BookmarksToDevice > 0)
                        doneLines.Add(T("书签：导入电脑 {0} 个，写入 Kindle {1} 个。", annotationResult.BookmarksToComputer, annotationResult.BookmarksToDevice));
                    if (!string.IsNullOrWhiteSpace(annotationResult.LocalBackupPath))
                        doneLines.Add(T("本机备份：{0}", annotationResult.LocalBackupPath));
                    if (annotationResult.ChangesToDevice > 0 && device.Transport != KindleTransport.MassStorage)
                        doneLines.Add(T("如果 Kindle 上暂未显示新书签或批注，请断开连接后重启 Kindle 再查看。"));
                }
                if (skippedFormats > 0)
                    doneLines.Add(T("有 {0} 本书的格式暂不支持同步，两端内容保持原样。", skippedFormats));
                var unsupportedAnnotations = annotationResult?.UnsupportedCount ?? annotationPreview?.UnsupportedCount ?? 0;
                var skippedAnnotationBooks = annotationResult?.SkippedBookCount ?? annotationPreview?.SkippedBookCount ?? 0;
                if (unsupportedAnnotations > 0)
                    doneLines.Add(T("{0} 项未同步（位置无法确认、两端时间冲突，或电脑上已清空的笔记）。", unsupportedAnnotations));
                if (skippedAnnotationBooks > 0)
                    doneLines.Add(DescribeSkippedKindleAnnotationBooks(skippedAnnotationBooks,
                        annotationResult?.SkippedBooks ?? annotationPreview?.SkippedBooks));
                if (doneLines.Count == 0)
                    doneLines.Add(T("双向同步已完成。"));
                return string.Join(Environment.NewLine, doneLines);
            }

            var completion = BuildCompletionMessage();
            SetLocalizedStatusText(DevicePageStatusText,
                () => BuildCompletionMessage().ReplaceLineEndings(" · "));
            await ShowMessageAsync(T("Kindle 双向同步完成"), completion);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException)
        {
            HideKindleSyncBlockingOverlay();
            HideBackgroundTaskFlyoutIfAutoOpened();
            await RefreshKindleFullSyncChangesAsync(device, bookChangesAttempted, annotationChangesAttempted);
            SetLocalizedStatusText(DevicePageStatusText, () => T("已取消双向同步。"));
        }
        catch (Exception exception)
        {
            HideKindleSyncBlockingOverlay();
            HideBackgroundTaskFlyoutIfAutoOpened();
            await RefreshKindleFullSyncChangesAsync(device, bookChangesAttempted, annotationChangesAttempted);
            var errorMessage = exception.Message;
            Func<string> messageFactory = () => T("Kindle 双向同步失败：{0}", UiText.Localize(errorMessage));
            var message = messageFactory();
            SetLocalizedStatusText(DevicePageStatusText, messageFactory);
            await ShowMessageAsync(T("Kindle 双向同步失败"), message);
        }
        finally
        {
            HideKindleSyncBlockingOverlay();
            _kindleFullSyncTaskId = null;
            _kindleFullSyncTaskContext = null;
            if (ReferenceEquals(_kindleFullSyncCancellation, syncCancellation))
                _kindleFullSyncCancellation = null;
            _kindleFullSyncBusy = false;
            UpdateKindleFullSyncButtonState();
            UpdateKindleAnnotationSyncButtonVisibility();
        }
    }

    private async Task WaitForKindleSyncLibraryAsync(CancellationToken token)
    {
        // Both Kindle overlays are children of LibraryRoot, which is hidden while reading.
        if (_readerOpenTransition is { } transition) await transition.Completion.Task.WaitAsync(token);
        if (!ReaderRoot.IsVisible) return;
        UpdateKindleSyncBlockingOverlay(() => T("返回书库后继续 Kindle 同步。"));
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnVisibilityChanged(object? sender, Avalonia.AvaloniaPropertyChangedEventArgs e)
        {
            if (LibraryRoot.IsVisible) returned.TrySetResult();
        }
        LibraryRoot.PropertyChanged += OnVisibilityChanged;
        try { await returned.Task.WaitAsync(token); }
        finally { LibraryRoot.PropertyChanged -= OnVisibilityChanged; }
    }

    private async Task RefreshKindleFullSyncChangesAsync(KindleDevice device, bool booksAttempted, bool annotationsAttempted)
    {
        try
        {
            if (booksAttempted)
            {
                await ViewModel.RefreshAsync(_lifetimeCancellation.Token);
                await RefreshCollectionsAsync();
                await RefreshDeviceBooksAsync(_lifetimeCancellation.Token);
                await RefreshBookSyncStatusesAsync(_lifetimeCancellation.Token);
                UpdateLibraryUi();
            }
            if (annotationsAttempted) await RefreshAfterKindleAnnotationSyncAsync(device);
        }
        catch (Exception exception)
        {
            // Refresh failures must not hide the original partial sync outcome.
            MarkReadingMaterialsDirty();
            LogSendDiagnostic(nameof(RefreshKindleFullSyncChangesAsync), exception);
        }
    }

    private async Task RunKindleFullSyncTrackedTaskAsync(
        CancellationToken syncToken,
        Func<CancellationToken, Task> operation)
    {
        ExceptionDispatchInfo? failure = null;
        var handle = BackgroundTasks.Start(T("双向同步 Kindle"), BackgroundTaskKind.Other, async (context, taskToken) =>
        {
            _kindleFullSyncTaskContext = context;
            if (_kindleSyncOverlayStageFactory is { } stageFactory)
            {
                var current = _kindleSyncOverlayPercent is { } v ? (int?)Math.Clamp((int)Math.Round(v), 0, 100) : null;
                context.ReportLocalizedProgress(stageFactory, current, current.HasValue ? 100 : null);
            }
            using var combined = CancellationTokenSource.CreateLinkedTokenSource(syncToken, taskToken);
            try { await operation(combined.Token); }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
                throw;
            }
            finally
            {
                _kindleFullSyncTaskContext = null;
            }
        }, syncToken, allowRetry: false,
            localizedTitleFactory: () => T("双向同步 Kindle"));
        _kindleFullSyncTaskId = handle.Id;
        await handle.Completion;
        failure?.Throw();
    }
}
