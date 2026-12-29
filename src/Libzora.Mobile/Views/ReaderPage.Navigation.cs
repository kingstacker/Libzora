using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Libzora.ApplicationServices;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile.Views.Sheets;

namespace Libzora.Mobile.Views;

/// <summary>
/// Opening EPUB/PDF and chapter navigation.
/// </summary>
public partial class ReaderPage
{
    private async Task OpenEpubAsync(
        string sourcePath,
        string format,
        Task<IReadOnlyList<ReaderBookmark>> bookmarksTask,
        Task fontsTask,
        CancellationToken cancellationToken)
    {
        _isPdf = false;
        LoadingDetailText.Text = UiText.Get("正在整理章节与图片…");
        var annotationsRevision = _annotationRefreshRevision;
        var annotationsTask = _modules.Reader.Data.GetAnnotationsAsync(_bookFile!.Id, cancellationToken);
        var savedProgressTask = _jump is null
            ? _modules.Reader.Data.GetProgressAsync(_bookFile!.Id, cancellationToken)
            : Task.FromResult<ReaderProgressRow?>(_jump);

        _epubPath = sourcePath;
        if (format is "azw3" or "mobi" or "txt")
        {
            var sourceHash = string.IsNullOrWhiteSpace(_bookFile!.Sha256)
                ? await Hashing.Sha256Async(sourcePath, cancellationToken)
                : _bookFile.Sha256;
            var converted = await _modules.Reader.FormatCache.PrepareEpubAsync(
                sourcePath, sourceHash, format, cancellationToken);
            _epubPath = converted.EpubPath;
        }

        var savedProgress = await savedProgressTask;
        if (_jump is null) _lastSavedProgress = savedProgress;
        var contentHash = string.IsNullOrWhiteSpace(_bookFile!.Sha256)
            ? await Hashing.Sha256Async(_epubPath, cancellationToken)
            : _bookFile.Sha256;
        var preferredChapter = Math.Max(0, savedProgress?.ChapterIndex ?? 0);
        var session = await _modules.Reader.Preparation.PrepareProgressiveAsync(
            _epubPath, contentHash, preferredChapter, cancellationToken, _lifetime.Token);
        _epubPreparationSession = session;
        _epubDocument = session.InitialDocument;
        RefreshAuxiliaryChapters(_epubDocument);
        if (!session.IsComplete)
            _ = ObserveEpubCompletionAsync(session);
        if (_epubDocument.Chapters.Count == 0)
            throw new InvalidDataException("EPUB 中没有可阅读章节。");

        var bookFileId = _bookFile!.Id;
        if (!_shell.Preferences.Current.TryGetMangaSettings(bookFileId, out var resolvedManga))
        {
            var detected = await Task.Run(() => EpubMangaDetector.Detect(session.InitialDocument), cancellationToken);
            resolvedManga = new MobileMangaBookSettings
            {
                Enabled = detected.IsManga,
                Direction = detected.IsLeftToRight
                    ? (int)MobileMangaDirection.LeftToRight
                    : (int)MobileMangaDirection.RightToLeft,
                AutoCrop = false,
                BlackBackground = false
            };
        }
        // Chapter preparation and manga detection do not depend on the font index.
        await fontsTask;
        cancellationToken.ThrowIfCancellationRequested();
        ApplyInitialMangaSettings(bookFileId, resolvedManga);
        _layout = BuildLayoutForViewport(_shell.Preferences.Current, ResolveViewportLandscape());

        var restore = ResolvePosition(savedProgress);
        if (_jump is null && restore is not null)
        {
            var syncedMarker = await _modules.Reader.Data.GetSyncedPositionMarkerAsync(_bookFile.Id, cancellationToken);
            if (syncedMarker is not null)
            {
                if (syncedMarker.PreviousLocalProgress is { } aheadLocal
                    && ResolvePosition(aheadLocal) is { } resolvedAhead)
                {
                    // Local reading position was further ahead than the synced
                    // remote position: open at the local position and prompt the
                    // user to pick which position to keep.
                    restore = resolvedAhead;
                    _pendingSyncedPositionConflict = (resolvedAhead, syncedMarker);
                    _handledSyncedMarkerAt = syncedMarker.SyncedAt;
                }
                else
                {
                    var markerProgress = ResolvePosition(new ReaderProgressRow(
                        syncedMarker.BookId,
                        syncedMarker.BookFileId,
                        syncedMarker.ChapterPath,
                        syncedMarker.Fragment,
                        syncedMarker.ChapterIndex,
                        syncedMarker.ScrollPosition,
                        syncedMarker.ProgressPercent,
                        syncedMarker.FlowMode,
                        syncedMarker.SyncedAt)
                    {
                        ContentPosition = syncedMarker.ContentPosition
                    });
                    if (markerProgress is not null && markerProgress.ChapterIndex == restore.ChapterIndex)
                    {
                        _activeSyncedMarker = syncedMarker with
                        {
                            ChapterIndex = markerProgress.ChapterIndex,
                            ScrollPosition = markerProgress.ScrollPosition,
                            Fragment = markerProgress.Fragment,
                            ContentPosition = markerProgress.ContentPosition
                        };
                        _handledSyncedMarkerAt = syncedMarker.SyncedAt;
                    }
                }
            }
        }
        _chapterIndex = Math.Clamp(restore?.ChapterIndex ?? 0, 0, _epubDocument.Chapters.Count - 1);
        // An older record may point at a notes container that is not reading
        // content; resume on the closest real chapter instead of a blank page.
        if (IsAuxiliaryChapter(_chapterIndex))
        {
            var previousReading = ResolveReadingChapter(_chapterIndex, -1);
            _chapterIndex = previousReading >= 0
                ? previousReading
                : Math.Clamp(ResolveReadingChapter(_chapterIndex, 1), 0, _epubDocument.Chapters.Count - 1);
            if (IsAuxiliaryChapter(_chapterIndex))
            {
                _chapterIndex = 0;
                while (_chapterIndex < _epubDocument.Chapters.Count - 1 && IsAuxiliaryChapter(_chapterIndex))
                    _chapterIndex++;
            }
        }
        _epubPosition = restore?.ScrollPosition ?? 0;

        // Keep the current text visible after reflow, without inserting a hard
        // page break at the old page's first word and leaving the preceding page empty.
        var host = new NativeReaderHost
        {
            Focusable = false, ReaderObjectsEnabled = _usesNativeFrontend,
            UseCachedScrollRendering = _usesNativeFrontend,
            PaginatedChapterPreloadEnabled = _usesNativeFrontend
        };
        host.PaginatedMangaPreloadEnabled = _usesNativeFrontend;
        _readerHost = host;
        AttachNativePresentationFrameHost();
        RefreshReaderAppearance();
        host.WebMessageReceived += OnReaderWebMessage;
        host.LayoutCompleted += OnReaderLayoutCompleted;
        host.MangaZoomChanged += OnMangaZoomChanged;
        host.MangaAutoScrollChanged += OnMangaAutoScrollChanged;
        ReaderHostSlot.Content = host.View;
        var slotBounds = ReaderHostSlot.Bounds;
        if (slotBounds.Width < 2 || slotBounds.Height < 2)
        {
            slotBounds = ReaderPaper.Bounds;
        }
        if ((slotBounds.Width < 2 || slotBounds.Height < 2) && _nativeViewportHint is { Width: >= 2, Height: >= 2 } hint)
        {
            slotBounds = new Rect(hint);
        }
        var slotPadding = ReaderHostSlot.Padding;
        host.SetInitialViewportSize(
            slotBounds.Width - slotPadding.Left - slotPadding.Right,
            slotBounds.Height - slotPadding.Top - slotPadding.Bottom);
        BuildEpubToc();

        var chapterPath = _epubDocument.Chapters[_chapterIndex];
        var target = new Uri(chapterPath);
        if (restore is { ScrollPosition: <= 0 } && !string.IsNullOrWhiteSpace(restore.Fragment))
            target = new Uri(target.AbsoluteUri + "#" + Uri.EscapeDataString(restore.Fragment));

        // A saved text offset lets the first pass stop after the page the
        // reader will actually see. Legacy pixel/page positions have no text
        // offset and still require the whole chapter before restoring exactly.
        var composeOffset = restore?.ContentPosition is { TextOffset: >= 0 } saved
            ? saved.TextOffset
            : (int?)null;
        // A legacy zero position with no fragment is just the chapter start.
        // Image anchors and nonzero legacy coordinates still need the full layout.
        var allowPartialCompose = restore is null || composeOffset is not null
            || (restore is { ScrollPosition: 0, ContentPosition: null } && string.IsNullOrWhiteSpace(restore.Fragment));
        SyncScrollNextChapterPath(host, _chapterIndex);
        if (!await NavigateEpubAsync(
                host, target, cancellationToken, composeOffset,
                allowPartialCompose: allowPartialCompose,
                startLayoutCompletion: false))
            throw new InvalidOperationException("阅读器无法加载 EPUB 章节。");

        if (restore is not null)
        {
            await host.Configure(
                _layout,
                restore.ScrollPosition,
                restore.Fragment,
                restoreFromProgress: true,
                showVerticalDebugBoxes: false,
                contentPosition: restore.ContentPosition);
        }

        _bookmarks.AddRange(await bookmarksTask);
        await LoadInitialAnnotationsAsync(annotationsTask, annotationsRevision, cancellationToken);
        ApplyHostAnnotations(host);
        host.SetResumeMarker(ToResumeMarker(_activeSyncedMarker));
        _syncedMarkerScrollOrigin = _epubPosition;
        UpdateEpubLabels();
        LoadingPanel.IsVisible = false;
        _ready = true;
        // Rotation while opening can arrive after the initial layout but before size events are enabled.
        if (IsMangaMode && _layout.TwoPageMode != BuildLayoutForViewport(_shell.Preferences.Current, ResolveViewportLandscape()).TwoPageMode)
            await ApplyReaderSettingsAsync();
        if (_isReaderForeground && !_listeningClock.IsPlaying) _activityClock.Resume(DateTimeOffset.UtcNow);
        RequestNativePresentationFrame();
        NotifyNativeState();
        if (_usesNativeFrontend && !IsMangaMode) _ = LoadPageTabsAsync();
        host.CompleteLayoutInBackground();
        if (_pendingSyncedPositionConflict is not null)
            _ = ResolvePendingSyncedPositionConflictAsync();
    }

    private void ApplyInitialMangaSettings(Guid bookFileId, MobileMangaBookSettings resolvedManga)
    {
        // Recheck after the awaits: even an explicit opt-out wins over detection.
        // A negative sample may be incomplete. Project it onto the active reader
        // without saving a permanent opt-out for this book.
        var currentPrefs = _shell.Preferences.Current;
        var hasStoredManga = currentPrefs.TryGetMangaSettings(bookFileId, out var storedManga);
        if (hasStoredManga) resolvedManga = storedManga;
        var rememberManga = !hasStoredManga && resolvedManga.Enabled;
        if (rememberManga || currentPrefs.GetMangaSettings() != resolvedManga)
        {
            _shell.Preferences.Update(value => value.WithMangaSettings(rememberManga ? bookFileId : null, resolvedManga));
        }
        _mangaSettingsInitialized = true;
    }

    /// <summary>
    /// Progress travels between devices, so a chapter is stored relative to the
    /// book. Older mobile builds stored a device path; those fall back to the
    /// chapter index, which stays valid everywhere.
    /// </summary>
    private ReaderProgressRow? ResolvePosition(ReaderProgressRow? saved)
    {
        if (_epubDocument is not { } document || saved is null) return null;
        if (ReaderResourcePolicy.RestoreProgress(document, saved) is { } restored) return restored;
        if (document.OriginalChapters is { } original
            && saved.ChapterIndex >= 0 && saved.ChapterIndex < original.Count)
        {
            return ReaderResourcePolicy.RestoreProgress(document, saved with
            {
                ChapterPath = Path.GetRelativePath(document.RootPath, original[saved.ChapterIndex])
                    .Replace('\\', '/')
            });
        }
        if (saved.ChapterIndex < 0 || saved.ChapterIndex >= document.Chapters.Count) return null;
        return saved with
        {
            ChapterPath = ChapterPathAt(saved.ChapterIndex),
            Fragment = null,
            ContentPosition = ReaderContentPosition.Validate(saved.ContentPosition)
        };
    }

    private string CurrentChapterPath =>
        _isPdf ? $"{PdfPageChapterPrefix}{_pdfPage}" : ChapterPathAt(_chapterIndex);

    private string ChapterPathAt(int index) =>
        _epubDocument is { } document && index >= 0 && index < document.Chapters.Count
            ? Path.GetRelativePath(document.RootPath, document.Chapters[index]).Replace('\\', '/')
            : string.Empty;

    private async Task OpenPdfAsync(
        string path,
        Task<IReadOnlyList<ReaderBookmark>> bookmarksTask,
        CancellationToken cancellationToken)
    {
        _isPdf = true;
        TypographyLabel.Text = UiText.Get("显示");
        LoadingDetailText.Text = UiText.Get("正在渲染 PDF 页面…");
        var annotationsRevision = _annotationRefreshRevision;
        var annotationsTask = _modules.Reader.Data.GetAnnotationsAsync(_bookFile!.Id, cancellationToken);

        var savedProgress = _jump ?? await _modules.Reader.Data.GetProgressAsync(_bookFile!.Id, cancellationToken);
        if (_jump is null) _lastSavedProgress = savedProgress;
        var initialPage = Math.Max(1, (savedProgress?.ChapterIndex ?? 0) + 1);

        var host = new NativePdfReaderHost { Focusable = false };
        _readerHost = host;
        AttachNativePresentationFrameHost();
        _mangaSettingsInitialized = false;
        RefreshReaderAppearance();
        host.WebMessageReceived += OnReaderWebMessage;
        ReaderHostSlot.Content = host.View;

        _pdfPageCount = await host.PrepareDocumentAsync(path, cancellationToken);
        if (_pdfPageCount <= 0) throw new InvalidOperationException("这个 PDF 没有可显示的页面。");
        _bookmarks.AddRange(await bookmarksTask);
        await LoadInitialAnnotationsAsync(annotationsTask, annotationsRevision, cancellationToken);
        ApplyHostAnnotations(host);
        // Sync global PdfZoom chip with this book's remembered zoom before applying.
        var bookZoom = _shell.Preferences.Current.GetEffectivePdfZoom(_bookFile!.Id);
        if (Math.Abs(_shell.Preferences.Current.PdfZoom - bookZoom) > 0.01)
        {
            _shell.Preferences.Update(value => value with { PdfZoom = bookZoom });
        }

        await host.SetDisplayModeAsync(DesiredPdfDisplayMode);
        await host.SetFitModeAsync(DesiredPdfFitMode);
        if (_shell.Preferences.Current.PdfAutoCrop)
        {
            await host.SetAutoCropMarginsAsync(true);
        }
        initialPage = Math.Clamp(initialPage, 1, _pdfPageCount);
        if (_jump is null && savedProgress is not null)
        {
            var syncedMarker = await _modules.Reader.Data.GetSyncedPositionMarkerAsync(_bookFile!.Id, cancellationToken);
            if (syncedMarker is not null)
            {
                if (syncedMarker.PreviousLocalProgress is { } aheadLocal)
                {
                    initialPage = Math.Clamp(aheadLocal.ChapterIndex + 1, 1, _pdfPageCount);
                    _pendingSyncedPositionConflict = (aheadLocal, syncedMarker);
                    _handledSyncedMarkerAt = syncedMarker.SyncedAt;
                }
                else if (Math.Clamp(syncedMarker.ChapterIndex + 1, 1, _pdfPageCount) == initialPage)
                {
                    _activeSyncedMarker = syncedMarker with { ChapterIndex = initialPage - 1 };
                    _handledSyncedMarkerAt = syncedMarker.SyncedAt;
                }
            }
        }
        var target = new Uri(new Uri(path).AbsoluteUri + $"#page={initialPage}");
        if (!await host.NavigateAsync(target, cancellationToken))
            throw new InvalidOperationException(host.LastError ?? "阅读器无法加载 PDF。");

        await ApplyPdfZoomAsync(host);
        host.SetResumeMarker(ToResumeMarker(_activeSyncedMarker));
        _pdfPage = host.PageNumber;
        BuildPdfToc(host.CachedDocumentInfo);
        UpdatePdfLabels();
        LoadingPanel.IsVisible = false;
        _ready = true;
        if (_isReaderForeground && !_listeningClock.IsPlaying) _activityClock.Resume(DateTimeOffset.UtcNow);
        RequestNativePresentationFrame();
        NotifyNativeState();
        if (_pendingSyncedPositionConflict is not null)
            _ = ResolvePendingSyncedPositionConflictAsync();
    }

    private long _readerNavigationGeneration;

    private long BeginReaderNavigation() => ++_readerNavigationGeneration;

    private bool IsReaderNavigationCurrent(long generation, NativeReaderHost host, EpubReaderDocument document, int chapter) =>
        !_disposed && generation == _readerNavigationGeneration
        && ReferenceEquals(_readerHost, host) && ReferenceEquals(_epubDocument, document)
        && _chapterIndex == chapter;

    private static int FindEpubChapter(EpubReaderDocument document, string path)
    {
        var compatible = -1;
        var ambiguous = false;
        for (var index = 0; index < document.Chapters.Count; index++)
        {
            var candidate = Path.GetFullPath(document.Chapters[index]);
            if (string.Equals(candidate, path, StringComparison.Ordinal)) return index;
            if (!string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase)) continue;
            if (compatible >= 0) ambiguous = true;
            compatible = index;
        }
        return ambiguous ? -1 : compatible;
    }

    private void SyncScrollNextChapterPath(NativeReaderHost host, int chapter)
    {
        host.SeamlessWebtoonChapters = _usesNativeFrontend;
        var nextPaths = new List<string>(4);
        var previousPaths = new List<string>(2);
        if (_epubDocument is not null)
        {
            var nextCursor = chapter;
            for (var i = 0; i < 4; i++)
            {
                var nextReading = ResolveReadingChapter(nextCursor + 1, 1);
                if (nextReading <= nextCursor || nextReading >= _epubDocument.Chapters.Count) break;
                nextPaths.Add(_epubDocument.Chapters[nextReading]);
                nextCursor = nextReading;
            }
            var previousCursor = chapter;
            for (var i = 0; i < 2; i++)
            {
                var previousReading = ResolveReadingChapter(previousCursor - 1, -1);
                if (previousReading < 0 || previousReading >= previousCursor) break;
                previousPaths.Add(_epubDocument.Chapters[previousReading]);
                previousCursor = previousReading;
            }
        }
        host.SetMangaSpreadDocument(_epubDocument, NavigationFragmentsFor);
        host.SetScrollNextChapterPaths(nextPaths);
        host.SetScrollPreviousChapterPaths(previousPaths);
        var previousPath = previousPaths.Count > 0 ? previousPaths[0] : null;
        var nextPath = nextPaths.Count > 0 ? nextPaths[0] : null;
        if (_usesNativeFrontend)
        {
            var prepared = _epubPreparationSession is not { IsComplete: false } && _epubDocument is not null;
            host.SetPaginatedChapterNeighbors(prepared ? _epubDocument!.Chapters[chapter] : null,
                previousPath, previousPath is null ? [] : NavigationFragmentsFor(new Uri(previousPath)),
                nextPath, nextPath is null ? [] : NavigationFragmentsFor(new Uri(nextPath)));
        }
    }

    /// <summary>
    /// Publish the destination index before its position messages arrive. Only
    /// the current request may roll it back when loading fails.
    /// </summary>
    private async Task<bool> NavigateToChapterAsync(
        NativeReaderHost host,
        int chapter,
        Uri target,
        int? composeTextOffset = null,
        bool allowPartialCompose = true)
    {
        var generation = BeginReaderNavigation();
        var previous = _chapterIndex;
        if (chapter != previous) ClearFootnoteTablePreviewCache();
        _chapterIndex = chapter;
        SyncScrollNextChapterPath(host, chapter);
        ApplyHostAnnotations(host);
        var navigated = false;
        try
        {
            navigated = await NavigateEpubAsync(
                host,
                target,
                _lifetime.Token,
                composeTextOffset: composeTextOffset,
                allowPartialCompose: allowPartialCompose);
            return navigated && generation == _readerNavigationGeneration;
        }
        finally
        {
            if (!navigated && generation == _readerNavigationGeneration)
            {
                _chapterIndex = previous;
                SyncScrollNextChapterPath(host, previous);
                ApplyHostAnnotations(host);
                SetNavigationFragmentsFor(host, new Uri(_epubDocument!.Chapters[previous]));
                var restored = host.GetScrollState();
                ApplyScrollUpdate(_layout.FlowMode == 0 ? restored.Position : 0,
                    _layout.FlowMode == 0 ? 0 : restored.Position);
            }
        }
    }

    private async Task<bool> NavigateEpubAsync(
        NativeReaderHost host,
        Uri target,
        CancellationToken cancellationToken,
        int? composeTextOffset = null,
        bool allowPartialCompose = true,
        bool startLayoutCompletion = true)
    {
        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<ReaderNavigationCompletedEventArgs>? handler = null;
        handler = (_, args) =>
        {
            if (!UriEquals(args.Request, target)) return;
            completion.TrySetResult(args.IsSuccess);
        };
        host.NavigationCompleted += handler;
        try
        {
            if (_epubPreparationSession is { IsComplete: false } prepSession
                && _epubDocument is { } doc
                && target.IsFile)
            {
                var targetChapter = FindEpubChapter(doc, Path.GetFullPath(target.LocalPath));
                if (targetChapter >= 0)
                {
                    await prepSession.EnsureChapterReadyAsync(targetChapter, cancellationToken);
                    if (_layout is { MangaMode: true, TwoPageMode: true, FlowMode: 1 })
                        await NativeReaderHost.PrepareSpreadNeighborsAsync(doc, targetChapter, prepSession, cancellationToken);
                    if (UsesContinuousChapterScroll)
                    {
                        var count = IsMangaVerticalScroll ? 3 : 1;
                        var cursor = targetChapter;
                        for (var i = 0; i < count; i++)
                        {
                            var nextReading = ResolveReadingChapter(cursor + 1, 1);
                            if (nextReading <= cursor || nextReading >= doc.Chapters.Count) break;
                            await prepSession.EnsureChapterReadyAsync(nextReading, cancellationToken);
                            cursor = nextReading;
                        }
                    }
                }
            }
            SetNavigationFragmentsFor(host, target);
            host.Navigate(
                target,
                _layout,
                showVerticalDebugBoxes: false,
                composeTextOffset,
                allowPartialCompose);
            var navigated = await completion.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            if (navigated && startLayoutCompletion) host.CompleteLayoutInBackground();
            return navigated;
        }
        finally
        {
            host.NavigationCompleted -= handler;
        }
    }

    /// <summary>
    /// Only anchors that live in the document being loaded can describe the
    /// visible position; another chapter's anchors never match this layout.
    /// Without them the table of contents and footer can only tell chapters
    /// apart by spine file, which merges every section of a single-file book.
    /// </summary>
    private void SetNavigationFragmentsFor(NativeReaderHost host, Uri target) =>
        host.SetNavigationFragments(NavigationFragmentsFor(target));

    private Dictionary<string, string[]>? _navigationFragmentsByDocument;

    private string[] NavigationFragmentsFor(Uri target)
    {
        // Current + previous + next used to reparse the entire TOC for each
        // handoff. Index once per TOC, matching TargetsSameDocument exactly.
        static string Key(Uri uri) => uri.GetComponents(
            UriComponents.SchemeAndServer | UriComponents.Path | UriComponents.Query, UriFormat.SafeUnescaped);
        if (_navigationFragmentsByDocument is null)
        {
            var groups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in _tocEntries)
            {
                if (!Uri.TryCreate(entry.Target, UriKind.Absolute, out var uri) || uri.Fragment.Length <= 1) continue;
                var key = Key(uri);
                if (!groups.TryGetValue(key, out var fragments)) groups[key] = fragments = [];
                fragments.Add(uri.Fragment);
            }
            _navigationFragmentsByDocument = groups.ToDictionary(
                group => group.Key, group => group.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
        }
        return _navigationFragmentsByDocument.GetValueOrDefault(Key(target)) ?? [];
    }

    private async Task ObserveEpubCompletionAsync(EpubProgressiveSession session)
    {
        try
        {
            var completed = await session.CompletionTask.ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || !ReferenceEquals(_epubPreparationSession, session))
                    return;
                var currentPath = _epubDocument is { } prior
                    && _chapterIndex >= 0
                    && _chapterIndex < prior.Chapters.Count
                    ? Path.GetFullPath(prior.Chapters[_chapterIndex])
                    : null;
                _epubDocument = completed;
                RefreshAuxiliaryChapters(completed);
                if (currentPath is not null)
                {
                    var remapped = FindEpubChapter(completed, currentPath);
                    if (remapped >= 0)
                        _chapterIndex = remapped;
                }
                // The completed index knows which spine documents are note
                // containers and may disagree with the opening estimate.
                InvalidateBookPageCounts();
                BuildEpubToc();
                if (_readerHost is NativeReaderHost host)
                {
                    SyncScrollNextChapterPath(host, _chapterIndex);
                    if (_layout is { MangaMode: true, TwoPageMode: true })
                        _ = host.RefreshMangaSpreadAsync(completed);
                    ApplyHostAnnotations(host);
                    if (host.Source is { } source)
                        SetNavigationFragmentsFor(host, source);
                }
                UpdateEpubLabels();
                NotifyNativeState();
            }, DispatcherPriority.Background);
        }
        catch
        {
            // Cancellation or teardown is expected when closing a book before background prep ends.
        }
    }

    private static bool UriEquals(Uri? left, Uri right) =>
        left is not null
        && string.Equals(left.AbsoluteUri, right.AbsoluteUri, StringComparison.Ordinal);

    private void OnReaderWebMessage(object? sender, ReaderWebMessageReceivedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Body)) return;
        try
        {
            using var json = JsonDocument.Parse(e.Body);
            var root = json.RootElement;
            if (!root.TryGetProperty("type", out var type)) return;
            if (type.GetString() == "scroll")
            {
                var top = root.TryGetProperty("top", out var topElement) ? topElement.GetDouble() : 0;
                var left = root.TryGetProperty("left", out var leftElement) ? leftElement.GetDouble() : 0;
                if (_suppressScrollUpdatesDuringDrag)
                {
                    _pendingDragScroll = (top, left);
                    return;
                }
                // Reflow can change coordinates without moving the reader away
                // from a note. Rebase before processing the new position.
                if (_footnoteReturnHasBaseline && _chapterIndex == _footnoteReturnSettledChapter
                    && root.TryGetProperty("layoutAdjusted", out var adjusted) && adjusted.ValueKind == JsonValueKind.True)
                {
                    _footnoteReturnSettledTop = top;
                    _footnoteReturnSettledLeft = left;
                }
                ApplyScrollUpdate(top, left);
            }
            else if (type.GetString() == "link")
            {
                _tapConsumed = true;
                var linkHref = root.TryGetProperty("href", out var href) ? href.GetString() : null;
                var isFootnote = root.TryGetProperty("footnote", out var footnote)
                    && footnote.ValueKind == JsonValueKind.True;
                if (_usesNativeFrontend
                    && isFootnote
                    && !IsExactFootnoteBacklink(linkHref))
                    _ = ShowFootnoteAsync(root);
                else if (_usesNativeFrontend
                    && !isFootnote
                    && !IsExactFootnoteBacklink(linkHref)
                    && TryMatchInChapterMediaLink(linkHref, out var mediaTarget))
                    _ = ShowMediaFootnoteAsync(root, mediaTarget);
                else
                    _ = HandleLinkAsync(
                        linkHref,
                        isFootnote
                            && root.TryGetProperty("footnoteText", out var note)
                            && note.ValueKind == JsonValueKind.String
                            ? note.GetString()
                            : null);
            }
            // The PDF surface reports a first tap on a highlight as a selection.
            else if (type.GetString() is "annotationClick" or "annotationSelect")
            {
                _tapConsumed = true;
                CancelPendingDelayedTap();
                if (root.TryGetProperty("id", out var id) && id.TryGetGuid(out var annotationId))
                    ShowAnnotation(annotationId);
            }
            else if (type.GetString() == "readerObject" && _usesNativeFrontend)
            {
                var kind = root.TryGetProperty("kind", out var kindElement) ? kindElement.GetString() : null;
                if (IsMangaMode && kind is "imageTap" or "image")
                {
                    // No viewer consumed this tap. Let the surface finish its
                    // own page turn or in-place zoom, including over an image.
                    return;
                }
                _tapConsumed = true;
                if (kind == "imageTap")
                {
                    var ratio = root.TryGetProperty("ratio", out var ratioElement) && ratioElement.ValueKind == JsonValueKind.Number
                        ? ratioElement.GetDouble()
                        : 0.5;
                    ScheduleDelayedTap(ratio);
                }
                else
                {
                    CancelPendingDelayedTap();
                    OpenReaderObject(root);
                }
            }
            else if (type.GetString() == "continuousEdge")
            {
                var direction = root.TryGetProperty("direction", out var dirElement) ? dirElement.GetInt32() : 0;
                var carryOffset = ReadDouble(root, "carryOffset") ?? 0;
                var carryUpDelta = ReadDouble(root, "carryUpDelta") ?? 0;
                if (direction != 0 && !_turning && !_disposed && IsContinuousVerticalScroll
                    && _readerHost is NativeReaderHost host)
                {
                    if (!UsesContinuousChapterScroll)
                    {
                        StopScrollInertia();
                    }
                    _ = AdvanceContinuousChapterAsync(host, Math.Sign(direction), carryOffset, carryUpDelta);
                }
            }
            else if (type.GetString() == "selection" && _expectSelection && !IsChromeVisible)
            {
                _expectSelection = false;
                if (root.TryGetProperty("text", out var text) && text.GetString() is { Length: > 0 } selected)
                {
                    ShowSelection(new ReaderSelection(
                        selected,
                        root.GetProperty("startOffset").GetInt32(),
                        root.GetProperty("endOffset").GetInt32(),
                        root.GetProperty("prefix").GetString() ?? string.Empty,
                        root.GetProperty("suffix").GetString() ?? string.Empty,
                        ReadDouble(root, "x"),
                        ReadDouble(root, "y"),
                        ReadDouble(root, "bottom")));
                }
            }
            else if (type.GetString() == "pdfPage")
            {
                var nextPdfPage = root.TryGetProperty("page", out var pageElement)
                    ? pageElement.GetInt32()
                    : _pdfPage;
                if (nextPdfPage != _pdfPage)
                {
                    ClearActiveSyncedMarker();
                }
                _pdfPage = nextPdfPage;
                UpdatePdfLabels();
                _ = SaveProgressSoonAsync(force: false);
            }
            else if (type.GetString() == "pdfLink")
            {
                _tapConsumed = true;
                CancelPendingDelayedTap();
                var targetPage = root.TryGetProperty("page", out var pageProp) && pageProp.ValueKind == JsonValueKind.Number
                    ? pageProp.GetInt32()
                    : 0;
                var targetTop = root.TryGetProperty("top", out var topProp) && topProp.ValueKind == JsonValueKind.Number
                    ? topProp.GetDouble()
                    : (double?)null;
                var uriText = root.TryGetProperty("uri", out var uriProp) && uriProp.ValueKind == JsonValueKind.String
                    ? uriProp.GetString()
                    : null;
                if (targetPage >= 1 && targetPage <= _pdfPageCount)
                {
                    _ = GoToPdfPageAsync(targetPage, targetTop);
                }
                else if (!string.IsNullOrWhiteSpace(uriText))
                {
                    _ = HandleLinkAsync(uriText, null);
                }
            }
        }
        catch (JsonException)
        {
            // Reader bridge messages are advisory; malformed state must not
            // interrupt page rendering.
        }
    }

    private static double? ReadDouble(JsonElement root, string name) =>
        root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Number
            ? element.GetDouble()
            : null;

    /// <summary>
    /// The label readers actually recognize is the table-of-contents entry at
    /// the visible anchor. A spine file can hold dozens of entries, so its own
    /// title (often just the first section) would be wrong for most of it.
    /// </summary>
    private string CurrentChapterDisplayTitle()
    {
        var selected = CurrentTocIndex();
        if (selected >= 0 && selected < _tocEntries.Count
            && _tocEntries[selected].ChapterIndex == _chapterIndex)
            return _tocEntries[selected].DisplayTitle;
        return _epubDocument?.ChapterTitles.ElementAtOrDefault(_chapterIndex)
            ?? Path.GetFileNameWithoutExtension(_epubDocument?.Chapters[_chapterIndex] ?? string.Empty);
    }

    private void UpdateEpubLabels(bool deferNativePresentation = false)
    {
        if (_epubDocument is null || _readerHost is not NativeReaderHost host) return;
        var title = CurrentChapterDisplayTitle();
        if (!host.IsLayoutComplete)
        {
            // Only the opening prefix is composed. A page-index ratio would
            // show the end of that prefix as the end of the chapter, so use
            // the visible text position until the full layout arrives.
            var ratio = Math.Clamp(
                host.CurrentTextOffset / (double)Math.Max(1, host.BodyTextLength), 0, 1);
            _overallProgress = CalculateEpubProgressFraction(ratio);
            PresentPosition(title, UiText.Get("排版中"), deferNativePresentation);
            return;
        }

        var pages = Math.Max(1, host.PageCount);
        var page = Math.Clamp(host.CurrentPage, 0, pages - 1);
        var pagePosition = BookPagePosition(page, pages);
        _overallProgress = UsesContinuousChapterScroll
            ? CalculateEpubProgressFraction(host.GetScrollState().Ratio)
            : CalculateEpubProgressFraction(page, pages);
        PresentPosition(title, pagePosition, deferNativePresentation);
    }

    private async Task AdvanceContinuousChapterAsync(NativeReaderHost host, int direction, double carryOffset = 0, double carryUpDelta = 0)
    {
        if (_turning || _disposed || _epubDocument is null) return;
        var nextChapter = ResolveReadingChapter(_chapterIndex + direction, direction < 0 ? -1 : 1);
        if (nextChapter < 0 || nextChapter >= _epubDocument.Chapters.Count)
        {
            StopScrollInertia();
            ShowEdgeNotice(direction);
            return;
        }

        _turning = true;
        try
        {
            _tts?.NotifyManualNavigation();
            PauseSpeechForManualNavigation();
            await GoToChapterAsync(
                host,
                nextChapter,
                fromEnd: direction < 0,
                direction,
                carryOffset: direction > 0 ? carryOffset : 0,
                carryUpDelta: direction < 0 ? carryUpDelta : 0);
            ScheduleSpeechRestartAfterNavigation();
        }
        finally
        {
            _turning = false;
            if (!_disposed && ReferenceEquals(host, _readerHost)) host.ContinueContinuousScrollAfterNavigation();
            ResumePendingSpeechRestartIfIdle();
        }
    }
}
