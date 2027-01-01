using Avalonia.Controls;
using Avalonia.Threading;
using Libzora.Core;
using System.Diagnostics;

namespace Libzora;

/// <summary>
/// Chapter movement, labels, layers and host events.
/// </summary>
public partial class MainWindow
{
    private Task MoveReaderChapterAsync(int offset, bool startAtChapterTitle = false, bool positionAtStart = false) =>
        MoveReaderChapterCoreAsync(offset, startAtChapterTitle, positionAtStart, readingTurn: false);

    private async Task MoveReaderChapterCoreAsync(
        int offset, bool startAtChapterTitle, bool positionAtStart, bool readingTurn)
    {
        var words = _readerWords;
        var delta = readingTurn && offset == 1 && !_readerTtsAutoNavigation ? words?.CaptureTurn() ?? default : default;
        if (!_readerTtsAutoNavigation)
        {
            LogTtsDebug("chapter.stop",
                $"state={_readerTts.State} pendingResume={_readerTtsResumePendingAfterUserNavigation}");
            await _readerTts.StopAsync();
        }
        var chapterTiming = Stopwatch.StartNew();
        await ResetReaderInPageSearchForNavigationAsync();
        ClearReaderBookmarkPendingLocation();
        _readerPendingAnnotation = null;
        if (_readerIsPdf)
        {
            await MoveReaderPdfPositionAsync(offset);
            return;
        }
        if (_readerDocument is null || CurrentReaderHost is null) return;
        if (startAtChapterTitle
            && FindAdjacentReaderSubchapter(offset) is { } subchapter)
        {
            await NavigateToReaderItemAsync(
                subchapter,
                ReaderToken,
                ReaderNavigationIntent.Toc,
                transitionDirection: Math.Sign(offset));
            return;
        }

        var moveLinuxFallbackToEnd = UseLinuxPlainTextRecoveryFallback
            && OperatingSystem.IsLinux()
            && !_readerIsPdf
            && offset < 0
            && !positionAtStart;
        _readerLinuxTextFallbackTargetTitle = null;
        if (UseLinuxPlainTextRecoveryFallback
            && OperatingSystem.IsLinux()
            && !_readerIsPdf)
        {
            _readerScrollPosition = offset < 0 ? -1 : 0;
            _readerLinuxTextFallbackMoveToChapterEnd = moveLinuxFallbackToEnd;
            _readerLinuxTextFallbackEndFragment = null;
        }
        _readerCurrentFragment = null;
        // Note containers are not reading content: skip them so a page turn
        // stops at the last real chapter instead of opening a blank page.
        var destination = CurrentReaderHost is NativeReaderHost native && offset is 1 or -1
            ? native.AdjacentReadingChapter(_readerChapterIndex, offset) : _readerChapterIndex + offset;
        var targetIndex = ResolveReadingReaderChapter(destination, offset);
        if (targetIndex < 0 || targetIndex >= _readerDocument.Chapters.Count)
        {
            _readerLinuxTextFallbackMoveToChapterEnd = false;
            ReaderStatusText.Text = offset < 0 ? T("已经是第一章。") : T("已经是最后一章。");
            return;
        }
        ResetReaderContinuousEdgeTracking();

        var sessionToken = _readerSession.GetTokenOr(_lifetimeCancellation.Token);
        _readerNavigationCancellation?.Cancel();
        var navigationCancellation = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        _readerNavigationCancellation = navigationCancellation;
        var token = navigationCancellation.Token;
        var target = new Uri(_readerDocument.Chapters[targetIndex]);
        var hiddenHost = HiddenReaderHost;
        var host = IsReaderHostReady(hiddenHost) ? hiddenHost! : CurrentReaderHost;
        try
        {
            ReaderStatusText.Text = string.Empty;
            var outgoingHost = CurrentReaderHost;
            await RunReaderContentTransitionAsync(
                outgoingHost,
                host,
                offset,
                async () =>
                {
                    ClearActiveReaderSyncedMarker();
                    var loaded = await NavigateReaderHostAndWaitAsync(host, target, token);
                    LogReaderChapterTiming("move.navigated", chapterTiming);
                    if (!loaded) throw new InvalidOperationException(T("章节加载失败。"));

                    if (host is not IReaderConfiguredHost)
                        await ApplySavedAnnotationsAsync(host, token);
                    _readerChapterIndex = targetIndex;
                    await PositionReaderChapterBoundaryAsync(
                        host,
                        moveToEnd: offset < 0 && !positionAtStart,
                        token);
                    LogReaderChapterTiming("move.boundary", chapterTiming);
                    // host was picked as the hidden host, so the layer must flip
                    // unconditionally; deriving it from CurrentReaderHost would read
                    // the stale pre-swap flag and freeze the visible chapter after the
                    // first jump (TOC / next-chapter worked only once).
                    _readerShowingPreload = ReferenceEquals(host, _readerPreloadHost);
                    SetReaderHostLayer();
                    if (!token.IsCancellationRequested && ReferenceEquals(words, _readerWords)) words?.Commit(delta);
                    if (host is not IReaderLocationHost)
                        await UpdateReaderScrollStateAsync(host);
                    await UpdateLinuxReaderTextFallbackAsync(token);
                    PositionLinuxReaderTextFallbackAtChapterEnd(
                        moveLinuxFallbackToEnd);
                    return true;
                },
                token,
                // Two native prose hosts swap only after the hidden page is
                // positioned. With animation off, the visible host itself holds
                // the old page. Animated turns still take the normal snapshot.
                holdOutgoingPage: ReferenceEquals(host, outgoingHost) || host is not NativeReaderHost
                    || outgoingHost is not NativeReaderHost { IsPaginated: true }
                    || IsReaderMangaMode || IsLinuxReaderTextFallbackActive());
            LogReaderChapterTiming("move.transition", chapterTiming);
            FocusCurrentReaderHost();
            PrimeReaderContinuousEdgeTracking();
            ReaderChapterText.Text = GetReaderChapterPositionLabel();
            UpdateReaderToolbar();
            ReaderStatusText.Text = string.Empty;
            SetReaderTocSelectionForLocation(targetIndex, _readerCurrentFragment);
            await UpdateReaderBookmarkIndicatorAsync();
            if (IsReaderMangaMode)
            {
                var saveSequence = ++_readerProgressSaveSequence;
                _ = SaveReaderProgressAfterScrollAsync(saveSequence);
            }
            else
            {
                await SaveReaderProgressAsync(sessionToken);
            }
            _ = PreloadNextReaderChapterAsync(sessionToken);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ReaderStatusText.Text = T("章节加载失败：{0}", UiText.Localize(exception.Message));
        }
        finally
        {
            if (ReferenceEquals(_readerNavigationCancellation, navigationCancellation))
                _readerNavigationCancellation = null;
            navigationCancellation.Dispose();
        }
    }

    private async Task AdvanceDesktopWebtoonAsync(NativeReaderHost host, int step, double carry)
    {
        if (_readerScrollPollRunning || _readerNavigationCancellation is not null || host.IsNavigationPending
            || _readerDocument is not { } document || host.Source is not { IsFile: true } original
            || _readerChapterIndex < 0 || _readerChapterIndex >= document.Chapters.Count) return;
        var index = ResolveReadingReaderChapter(_readerChapterIndex + step, step);
        if (index < 0 || index >= document.Chapters.Count)
        {
            if (step > 0) TryShowReaderNextVolumePrompt();
            return;
        }

        var target = new Uri(document.Chapters[index]);
        using var navigation = CancellationTokenSource.CreateLinkedTokenSource(ReaderToken);
        var token = navigation.Token;
        _readerNavigationCancellation = navigation;
        _readerScrollPollRunning = true;
        var resumeTts = CaptureReaderTtsForUserNavigation();
        var loaded = false;
        var replay = false;
        try
        {
            // Start accumulating signed wheel/drag deltas before the first await.
            // Keep the visible host (and its decoded panels) throughout. A host
            // swap, page animation or SeekToBoundary would discard the carry.
            if (step > 0) host.PrepareContinuousScrollHandoff(carryDownOffset: carry);
            else host.PrepareContinuousScrollHandoff(carryUpDelta: carry);
            if (resumeTts && !_readerTtsAutoNavigation) await _readerTts.StopAsync();
            await ResetReaderInPageSearchForNavigationAsync();
            token.ThrowIfCancellationRequested();
            ClearReaderBookmarkPendingLocation();
            _readerPendingAnnotation = null;
            if (step < 0) HideReaderNextVolumePrompt();
            loaded = await NavigateReaderHostAndWaitAsync(host, target, token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(host, CurrentReaderHost)) return;
            if (!loaded)
            {
                // Reversal restores the original source inside NavigateCore. It
                // is not an error and can carry on across the opposite edge.
                replay = ReaderNavigationLocationPolicy.TargetsSameDocument(host.Source, original);
                if (replay) ResetReaderStatusText();
                return;
            }

            // Progressive EPUB preparation may have replaced the spine meanwhile.
            if (!ReferenceEquals(document, _readerDocument))
                index = _readerDocument is { } completed ? FindDesktopEpubChapterIndex(completed, target.LocalPath) : -1;
            if (index < 0) return;
            _readerChapterIndex = index;
            ClearActiveReaderSyncedMarker();
            await UpdateReaderScrollStateAsync(host);
            SetReaderTocSelectionForLocation(index, _readerCurrentFragment);
            ReaderChapterText.Text = GetReaderChapterPositionLabel();
            UpdateReaderToolbar();
            UpdateReaderBookmarkIndicatorFromTrackedLocation();
            _ = SaveReaderProgressAfterScrollAsync(++_readerProgressSaveSequence);
            replay = true;
        }
        finally
        {
            var ownsNavigation = ReferenceEquals(_readerNavigationCancellation, navigation);
            if (ownsNavigation) _readerNavigationCancellation = null;
            var restored = !loaded && host.RestoreUncommittedWebtoonSource(original);
            _readerScrollPollRunning = false;
            if (ownsNavigation && !token.IsCancellationRequested && ReferenceEquals(host, CurrentReaderHost))
            {
                if (restored)
                {
                    ConfigureDesktopWebtoon(host, original);
                    _readerLoadedHostSources[host] = original;
                    await UpdateReaderScrollStateAsync(host);
                }
                if (resumeTts) ScheduleReaderTtsResumeAfterUserNavigation();
                if (replay && host.SeamlessWebtoonChapters) host.ContinueContinuousScrollAfterNavigation();
            }
        }
    }

    private async Task PositionReaderChapterBoundaryAsync(
        IReaderHost host,
        bool moveToEnd,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (host is IReaderLocationHost nativeReader)
        {
            nativeReader.SeekToBoundary(moveToEnd);
            await UpdateReaderScrollStateAsync(host);
        }
    }

    private string GetReaderChapterLabel() => _readerIsPdf
        ? T("{0} / {1} · 第 {0} 页", _readerPdfPage, Math.Max(1, _readerPdfPages.Count))
        : _readerDocument is null
            ? string.Empty
            : GetCurrentReaderTocIndex() is var tocIndex && tocIndex >= 0
                ? $"{tocIndex + 1} / {_readerTocItems.Count} · {_readerTocItems[tocIndex].Title}"
                : $"{_readerChapterIndex + 1} / {_readerDocument.Chapters.Count} · {GetReaderChapterDisplayName(_readerChapterIndex)}";

    private string GetReaderChapterPositionLabel()
    {
        if (_appSettings.ReaderProgressDisplay != ReaderProgressDisplayMode.BookTimeRemaining)
            _readerWords?.StopBookScan();
        if (_readerIsPdf)
        {
            return _appSettings.ReaderProgressDisplay == ReaderProgressDisplayMode.BookTimeRemaining
                ? GetReaderRemainingTimeLabel()
                : GetPdfPagePositionLabel();
        }
        if (_readerDocument is null) return string.Empty;
        return _appSettings.ReaderProgressDisplay switch
        {
            ReaderProgressDisplayMode.Off => string.Empty,
            ReaderProgressDisplayMode.Pages => FormatReaderPagePositionLabel(),
            ReaderProgressDisplayMode.BookTimeRemaining => GetReaderRemainingTimeLabel(),
            _ => GetCurrentReaderTocIndex() is var tocIndex && tocIndex >= 0
                ? $"{tocIndex + 1} / {_readerTocItems.Count}"
                : $"{_readerChapterIndex + 1} / {_readerDocument.Chapters.Count}"
        };
    }

    private string FormatReaderPagePositionLabel()
    {
        var position = GetReaderPagePosition();
        return $"{position.CurrentPage} / {position.TotalPages}";
    }

    private string GetReaderRemainingTimeLabel()
    {
        if (!_readerIsPdf && (IsReaderMangaMode || IsAuxiliaryReaderChapter(_readerChapterIndex)))
            return FormatReaderPagePositionLabel();
        if (_readerWords is not { HasPace: true } words) return T("阅读速度估计中");
        var seconds = words.RemainingSeconds(CurrentReaderHost, _readerIsPdf ? null : _readerDocument,
            _readerChapterIndex, _readerBookPageCounts);
        return seconds is not null ? T("剩余约 {0}", ReaderReadingTimeEstimate.FormatDuration(seconds))
            : _readerIsPdf ? GetPdfPagePositionLabel() : FormatReaderPagePositionLabel();
    }

    private async Task MoveReaderFooterTocAsync(int direction)
    {
        direction = Math.Sign(direction);
        if (direction == 0) return;
        var currentIndex = GetReaderFooterTocIndex();
        var targetIndex = currentIndex + direction;
        if (currentIndex < 0 || targetIndex < 0 || targetIndex >= _readerTocItems.Count)
        {
            ReaderStatusText.Text = direction < 0 ? T("已经是目录第一项。") : T("已经是目录最后一项。");
            return;
        }

        await NavigateToReaderItemAsync(
            _readerTocItems[targetIndex],
            ReaderToken,
            ReaderNavigationIntent.Toc,
            transitionDirection: direction);
    }

    private string GetReaderChapterDisplayName(int chapterIndex)
    {
        var currentFragment = chapterIndex == _readerChapterIndex
            ? DecodeReaderFragment(_readerCurrentFragment)
            : null;
        var item = string.IsNullOrWhiteSpace(currentFragment)
            ? null
            : _readerTocItems.FirstOrDefault(candidate =>
                candidate.ChapterIndex == chapterIndex
                && Uri.TryCreate(candidate.Target, UriKind.Absolute, out var target)
                && string.Equals(
                    GetReaderTargetFragment(target),
                    currentFragment,
                    StringComparison.Ordinal));
        item ??= _readerTocItems.FirstOrDefault(candidate => candidate.ChapterIndex == chapterIndex)
            ?? _readerTocItems
                .Where(candidate => candidate.ChapterIndex <= chapterIndex)
                .OrderByDescending(candidate => candidate.ChapterIndex)
                .FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(item?.Title)) return item.Title.Trim();
        if (_readerDocument is not null
            && chapterIndex >= 0
            && chapterIndex < _readerDocument.ChapterTitles.Count
            && !string.IsNullOrWhiteSpace(_readerDocument.ChapterTitles[chapterIndex]))
        {
            return _readerDocument.ChapterTitles[chapterIndex].Trim();
        }
        if (_readerDocument is not null
            && chapterIndex >= 0
            && chapterIndex < _readerDocument.Chapters.Count)
        {
            var fileName = Path.GetFileNameWithoutExtension(_readerDocument.Chapters[chapterIndex]);
            if (!string.IsNullOrWhiteSpace(fileName)) return fileName;
        }
        return T("第 {0} 章", chapterIndex + 1);
    }

    private void SetReaderHostLayer(bool revealActiveHost = true)
    {
        // On Linux the plain-text reading surface replaces the native webview
        // instead of layering above it: an embedded native webview paints over
        // Avalonia visuals whatever their ZIndex. Revealing the host while that
        // overlay is the live surface covers the chapter with a blank page, so
        // the guard lives here rather than at each call site — the first open
        // used to reveal the host after the overlay had already been built.
        if (revealActiveHost && IsLinuxReaderTextFallbackActive())
            revealActiveHost = false;

        var activeSlot = _readerShowingPreload ? ReaderPreloadHostSlot : ReaderActiveHostSlot;
        var hiddenSlot = _readerShowingPreload ? ReaderActiveHostSlot : ReaderPreloadHostSlot;
        (hiddenSlot.Content as NativeReaderHost)?.SetHiddenPeer(true);
        (activeSlot.Content as NativeReaderHost)?.SetHiddenPeer(false);
        // Native webviews are HWND-backed. Opacity and ZIndex alone only affect
        // the Avalonia wrapper; the hidden child window can still cover the
        // visible chapter and consume input. Toggle actual visibility as well,
        // while keeping the pure-Avalonia preload NativeReaderHost measured at
        // real viewport bounds so preloaded pages never compose at 0x0.
        var keepHiddenSlotMeasured = !_readerIsPdf
            && !IsLinuxReaderTextFallbackActive()
            && hiddenSlot.Content is NativeReaderHost;
        activeSlot.IsVisible = revealActiveHost;
        hiddenSlot.IsVisible = keepHiddenSlotMeasured;
        activeSlot.Opacity = revealActiveHost ? 1 : 0;
        activeSlot.IsHitTestVisible = revealActiveHost;
        hiddenSlot.Opacity = 0;
        hiddenSlot.IsHitTestVisible = false;
        activeSlot.ZIndex = 1;
        hiddenSlot.ZIndex = 0;
        ObserveReaderWords();
    }

    private void FocusCurrentReaderHost()
    {
        if (IsLinuxReaderTextFallbackActive())
        {
            Dispatcher.UIThread.Post(
                () =>
                {
                    if (ReaderRoot.IsVisible && IsLinuxReaderTextFallbackActive())
                        ReaderLinuxTextFallbackOverlay.Focus();
                },
                DispatcherPriority.Input);
            return;
        }

        if (CurrentReaderHost?.View is not Control readerControl) return;
        Dispatcher.UIThread.Post(
            () =>
            {
                if (ReaderRoot.IsVisible && ReferenceEquals(CurrentReaderHost?.View, readerControl))
                    readerControl.Focus();
            },
            DispatcherPriority.Input);
    }
}
