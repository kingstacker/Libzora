using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

/// <summary>
/// TOC navigation, reading locations, annotations and in-page search.
/// </summary>
public partial class MainWindow
{
    private Task<bool> NavigateToReaderItemAsync(
        EpubReaderNavigationItem item,
        CancellationToken cancellationToken,
        ReaderNavigationIntent intent = ReaderNavigationIntent.None,
        int? transitionDirection = null) =>
        NavigateToReaderItemCoreAsync(item, cancellationToken, intent, transitionDirection, null);

    private async Task<bool> NavigateToReaderItemCoreAsync(
        EpubReaderNavigationItem item,
        CancellationToken cancellationToken,
        ReaderNavigationIntent intent,
        int? transitionDirection,
        double? mangaFraction)
    {
        if (_readerIsPdf)
        {
            if (!Uri.TryCreate(item.Target, UriKind.Absolute, out var pdfTarget) || !pdfTarget.IsFile) return false;
            var pdfNavigationCancellation = BeginReaderPdfTocNavigation(
                cancellationToken,
                out var requestVersion);
            var pdfNavigationToken = pdfNavigationCancellation.Token;
            var resumeTtsAfterNavigation = CaptureReaderTtsForUserNavigation();
            try
            {
                var targetPage = item.ChapterIndex + 1;
                if (!await NavigatePdfPageCoreAsync(
                    targetPage,
                    pdfNavigationToken,
                    saveProgress: false,
                    syncTocSelection: false,
                    destination: pdfTarget))
                {
                    return false;
                }
                if (!IsCurrentReaderPdfTocNavigation(requestVersion, pdfNavigationToken))
                    return false;
                if (CurrentReaderHost is not IPdfReadingHost pdf
                    || pdf.PageNumber != targetPage)
                {
                    return false;
                }

                // The host resolves and renders the complete destination while
                // the outgoing snapshot is still covering the page. Commit the
                // TOC only after that transition has reached its final position.
                pdfNavigationToken.ThrowIfCancellationRequested();
                if (!IsCurrentReaderPdfTocNavigation(requestVersion, pdfNavigationToken))
                    return false;

                _readerPdfPage = pdf.PageNumber;
                _readerChapterIndex = _readerPdfPage - 1;
                _readerPinnedTocTarget = item.Target;
                _readerPinnedTocNavigationTop = pdf.NavigationTop;
                SetReaderTocSelection(item);
                ReaderChapterText.Text = GetReaderChapterPositionLabel();
                UpdateReaderToolbar();
                await UpdateReaderBookmarkIndicatorAsync();
                await SaveReaderProgressAsync(pdfNavigationToken);
                return true;
            }
            catch (OperationCanceledException) when (pdfNavigationToken.IsCancellationRequested)
            {
                return false;
            }
            finally
            {
                if (ReferenceEquals(_readerPdfNavigationCancellation, pdfNavigationCancellation))
                {
                    _readerPdfTocNavigationVersion = 0;
                    _readerPdfNavigationCancellation = null;
                    pdfNavigationCancellation.Dispose();
                }
                if (resumeTtsAfterNavigation)
                    ScheduleReaderTtsResumeAfterUserNavigation();
            }
        }
        var isReaderTtsNavigation = !_readerTtsAutoNavigation
            && intent is ReaderNavigationIntent.Toc or ReaderNavigationIntent.Progress;
        var shouldResumeReaderTts = isReaderTtsNavigation
            && !_readerTts.IsSelectionPlayback
            && (_readerTtsResumeAfterNavigation
                || _readerTtsResumePendingAfterUserNavigation
                || IsReaderTtsRunningState(_readerTts.State));
        var navigationRequestVersion = BeginReaderTtsNavigationRequest(
            shouldResumeReaderTts);
        if (!isReaderTtsNavigation && !_readerTtsAutoNavigation)
            _readerTtsResumeAfterNavigation = false;
        if (!_readerTtsAutoNavigation)
            await _readerTts.StopAsync();
        if (!IsCurrentReaderTtsNavigationRequest(navigationRequestVersion))
            return false;
        if (_readerDocument is null || CurrentReaderHost is null)
        {
            CompleteReaderTtsNavigationRequest(navigationRequestVersion);
            return false;
        }
        if (item.ChapterIndex < 0 || item.ChapterIndex >= _readerDocument.Chapters.Count)
        {
            CompleteReaderTtsNavigationRequest(navigationRequestVersion);
            return false;
        }
        if (!Uri.TryCreate(item.Target, UriKind.Absolute, out var target) || !target.IsFile)
        {
            CompleteReaderTtsNavigationRequest(navigationRequestVersion);
            return false;
        }
        if (!IsPathInside(_readerDocument.RootPath, target.LocalPath))
        {
            CompleteReaderTtsNavigationRequest(navigationRequestVersion);
            return false;
        }
        if (CurrentReaderHost is not { } currentHost
            || !ReaderHostHasLoadedDocument(currentHost, target))
        {
            // Commit an open annotation against the outgoing chapter before
            // the active host changes. If the save fails, keep the editor open
            // and cancel navigation so the draft cannot be attached to the
            // next chapter by a later Save click.
            if (ReaderAnnotationInputPopup.IsOpen)
            {
                await SaveReaderAnnotationAsync(ReaderAnnotationInputBox.Text ?? string.Empty);
                if (ReaderAnnotationInputPopup.IsOpen)
                    return false;
            }
            HideReaderAnnotationInputPopup();
            HideReaderAnnotationHoverPopup();
        }
        CancelReaderChapterPreload(target);
        PruneReaderPendingLocations(intent);
        HideReaderSelectionPopup();
        if (!ReaderNavigationLocationPolicy.UsesRestorePosition(intent))
            _readerRestoredProgress = null;
        if (intent != ReaderNavigationIntent.None)
            ClearActiveReaderSyncedMarker();
        ResetReaderContinuousEdgeTracking();
        var linuxFallbackStartsAtTarget = UseLinuxPlainTextRecoveryFallback
            && OperatingSystem.IsLinux()
            && !_readerIsPdf
            && intent is ReaderNavigationIntent.Toc or ReaderNavigationIntent.Progress;
        var linuxFallbackMovesToTargetEnd = linuxFallbackStartsAtTarget
            && _readerLinuxTextFallbackMoveToChapterEnd;
        _readerLinuxTextFallbackTargetTitle = linuxFallbackStartsAtTarget ? item.Title : null;
        if (linuxFallbackStartsAtTarget && !_readerLinuxTextFallbackMoveToChapterEnd)
            _readerLinuxTextFallbackEndFragment = null;

        // Keep a scrubber destination local to this navigation request. Apply it
        // before the transition ends and before progress is saved, even when
        // the chapter is already loaded or missing from the table of contents.
        Task PositionTargetAsync(IReaderHost destination, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (mangaFraction is { } ratio && destination is NativeReaderHost manga && IsReaderMangaMode)
            {
                manga.SeekToRatio(ratio);
                return Task.CompletedTask;
            }
            return ApplyReaderLocationAsync(destination, target, token, intent, _readerRestoredProgress is not null);
        }

        void SelectTarget()
        {
            if (mangaFraction.HasValue) SetReaderTocSelectionForChapter(item.ChapterIndex);
            else SetReaderTocSelection(item);
        }

        var current = CurrentReaderHost;
        if (ReaderHostHasLoadedDocument(current, target))
        {
            var sameDocumentSessionToken = _readerSession.GetTokenOr(cancellationToken);
            _readerNavigationCancellation?.Cancel();
            var sameDocumentNavigationCancellation = CancellationTokenSource.CreateLinkedTokenSource(sameDocumentSessionToken);
            _readerNavigationCancellation = sameDocumentNavigationCancellation;
            var sameDocumentNavigationToken = sameDocumentNavigationCancellation.Token;
            try
            {
                var direction = transitionDirection
                    ?? (item.ChapterIndex < _readerChapterIndex ? -1 : 1);
                await RunReaderContentTransitionAsync(
                    current,
                    current,
                    direction,
                    async () =>
                    {
                        await PositionTargetAsync(current, sameDocumentNavigationToken);
                        _readerChapterIndex = item.ChapterIndex;
                        _readerCurrentFragment = GetReaderTargetFragment(target);
                        await UpdateReaderScrollStateAsync(current);
                        if (linuxFallbackStartsAtTarget)
                        {
                            _readerScrollPosition = linuxFallbackMovesToTargetEnd ? -1 : 0;
                            _readerScrollRatio = 0;
                            _readerLinuxTextFallbackPageIndex = linuxFallbackMovesToTargetEnd ? -1 : 0;
                        }
                        await UpdateLinuxReaderTextFallbackAsync(sameDocumentNavigationToken);
                        PositionLinuxReaderTextFallbackAtChapterEnd(
                            linuxFallbackMovesToTargetEnd);
                        return true;
                    },
                    sameDocumentNavigationToken,
                    animate: intent != ReaderNavigationIntent.None);
                PrimeReaderContinuousEdgeTracking();
                SelectTarget();
                ReaderChapterText.Text = GetReaderChapterPositionLabel();
                UpdateReaderToolbar();
                if (CanResumeReaderTtsNavigation(
                        navigationRequestVersion,
                        shouldResumeReaderTts))
                {
                    await ResumeReaderTtsAfterNavigationAsync(true);
                }
                await UpdateReaderBookmarkIndicatorAsync();
                await SaveReaderProgressAsync(sameDocumentSessionToken);
                return true;
            }
            catch (OperationCanceledException) when (sameDocumentNavigationToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception exception)
            {
                ReaderStatusText.Text = T("定位失败：{0}", UiText.Localize(exception.Message));
                return false;
            }
            finally
            {
                CompleteReaderTtsNavigationRequest(navigationRequestVersion);
                if (ReferenceEquals(_readerNavigationCancellation, sameDocumentNavigationCancellation))
                    _readerNavigationCancellation = null;
                sameDocumentNavigationCancellation.Dispose();
            }
        }

        await ResetReaderInPageSearchForNavigationAsync();
        var sessionToken = _readerSession.GetTokenOr(cancellationToken);
        _readerNavigationCancellation?.Cancel();
        var navigationCancellation = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        _readerNavigationCancellation = navigationCancellation;
        var navigationToken = navigationCancellation.Token;
        var hiddenHost = HiddenReaderHost;
        var host = IsReaderHostReady(hiddenHost) ? hiddenHost! : CurrentReaderHost;
        var previousChapterIndex = _readerChapterIndex;
        var previousFragment = _readerCurrentFragment;
        try
        {
            ReaderStatusText.Text = string.Empty;
            if (linuxFallbackStartsAtTarget)
            {
                _readerChapterIndex = item.ChapterIndex;
                _readerCurrentFragment = GetReaderTargetFragment(target);
                if (linuxFallbackStartsAtTarget)
                {
                    _readerScrollPosition = linuxFallbackMovesToTargetEnd ? -1 : 0;
                    _readerScrollRatio = 0;
                    _readerLinuxTextFallbackPageIndex = linuxFallbackMovesToTargetEnd ? -1 : 0;
                }
            }
            var direction = transitionDirection
                ?? (item.ChapterIndex < previousChapterIndex ? -1 : 1);
            await RunReaderContentTransitionAsync(
                current,
                host,
                direction,
                async () =>
                {
                    var loaded = await NavigateReaderHostAndWaitAsync(host, target, navigationToken);
                    if (!loaded) throw new InvalidOperationException(T("章节加载失败。"));

                    await ApplySavedAnnotationsAsync(host, navigationToken);
                    _readerChapterIndex = item.ChapterIndex;
                    _readerScrollPosition = 0;
                    _readerScrollRatio = 0;
                    // host was picked as the hidden host, so the layer must flip
                    // unconditionally; deriving it from CurrentReaderHost would read
                    // the stale pre-swap flag and freeze the visible chapter after the
                    // first jump (TOC / next-chapter worked only once).
                    _readerShowingPreload = ReferenceEquals(host, _readerPreloadHost);
                    SetReaderHostLayer();
                    await PositionTargetAsync(host, navigationToken);
                    _readerCurrentFragment = GetReaderTargetFragment(target);
                    await UpdateReaderScrollStateAsync(host);
                    if (linuxFallbackStartsAtTarget)
                    {
                        _readerScrollPosition = linuxFallbackMovesToTargetEnd ? -1 : 0;
                        _readerScrollRatio = 0;
                        _readerLinuxTextFallbackPageIndex = linuxFallbackMovesToTargetEnd ? -1 : 0;
                    }
                    await UpdateLinuxReaderTextFallbackAsync(navigationToken);
                    PositionLinuxReaderTextFallbackAtChapterEnd(
                        linuxFallbackMovesToTargetEnd);
                    return true;
                },
                navigationToken,
                animate: intent != ReaderNavigationIntent.None,
                holdOutgoingPage: true);
            FocusCurrentReaderHost();
            PrimeReaderContinuousEdgeTracking();
            SelectTarget();
            ReaderChapterText.Text = GetReaderChapterPositionLabel();
            UpdateReaderToolbar();
            ReaderStatusText.Text = string.Empty;
            if (CanResumeReaderTtsNavigation(
                    navigationRequestVersion,
                    shouldResumeReaderTts))
            {
                await ResumeReaderTtsAfterNavigationAsync(true);
            }
            await UpdateReaderBookmarkIndicatorAsync();
            await SaveReaderProgressAsync(sessionToken);
            _ = PreloadNextReaderChapterAsync(sessionToken);
            return true;
        }
        catch (OperationCanceledException) when (navigationToken.IsCancellationRequested)
        {
            if (ReferenceEquals(_readerNavigationCancellation, navigationCancellation))
            {
                _readerChapterIndex = previousChapterIndex;
                _readerCurrentFragment = previousFragment;
            }
            return false;
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(_readerNavigationCancellation, navigationCancellation))
            {
                _readerChapterIndex = previousChapterIndex;
                _readerCurrentFragment = previousFragment;
            }
            ReaderStatusText.Text = T("打开章节失败：{0}", UiText.Localize(exception.Message));
            return false;
        }
        finally
        {
            CompleteReaderTtsNavigationRequest(navigationRequestVersion);
            if (ReferenceEquals(_readerNavigationCancellation, navigationCancellation))
                _readerNavigationCancellation = null;
            navigationCancellation.Dispose();
        }
    }

    private async Task ResetReaderInPageSearchForNavigationAsync()
    {
        if (_readerIsPdf
            || (!ReaderInPageSearchBar.IsVisible && _readerSearchCount <= 0
                && string.IsNullOrWhiteSpace(ReaderInPageSearchBox.Text)))
            return;

        await ClearReaderSearchAsync();
        ReaderInPageSearchBar.IsVisible = false;
        ReaderInPageSearchBox.Text = string.Empty;
    }

    // Intent-aware positioning (Libzora.Core.ReaderNavigationLocationPolicy):
    // TOC entries without an explicit anchor and progress-slider jumps start
    // at the chapter's first line (normalizing the chapter start); anchors are
    // scrolled for TOC/bookmark/annotation targets; search and AI-source
    // targets keep the DOM untouched because their own offset-based scrolling
    // (and annotation offset math) depends on it; plain switches normalize
    // unless a breakpoint restore is pending.
    private void PruneReaderPendingLocations(ReaderNavigationIntent intent)
    {
        if (!ReaderNavigationLocationPolicy.KeepsChunkOffset(intent))
            _readerPendingChunkOffset = null;
        if (intent != ReaderNavigationIntent.Search)
        {
            _readerPendingSearchQuery = null;
            _readerPendingSearchContext = null;
        }
        if (!ReaderNavigationLocationPolicy.KeepsBookmarkQuote(intent))
        {
            ClearReaderBookmarkPendingLocation();
        }
        if (intent != ReaderNavigationIntent.Annotation)
            _readerPendingAnnotation = null;
    }
}
