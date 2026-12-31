using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Libzora.Core;
using Libzora.ApplicationServices.Tts;
using Libzora.Infrastructure;

namespace Libzora.Mobile.Views;

// File playback starts asynchronously after the service reports Playing. Live
// speech and the silence between segments have no seekable audio timeline.
public interface INativeSpeechMediaClock
{
    event Action? AudioStarted;
    (double Elapsed, double Duration)? ReadSegmentTime();
}

public sealed record NativeReaderState(
    bool Ready, bool ChromeVisible, bool IsPdf, string Title, string Chapter,
    string Position, double Progress, bool Bookmark, string? Error,
    TtsPlaybackState SpeechState, string SpeechStatus, string? SelectedText,
    bool FootnoteReturnVisible = false)
{
    public int PdfPage { get; init; }
    public int PdfPageCount { get; init; }
    public bool PdfBack { get; init; }
    public bool PdfForward { get; init; }
    public bool VerticalWriting { get; init; }
    public bool PlacingPageNote { get; init; }
    public NativeReaderSelectionBounds? SelectionBounds { get; init; }
    /// <summary>Changes only for ordinary navigation, never for a search-result jump or reflow.</summary>
    public long NavigationRevision { get; init; }
    public bool IsManga { get; init; }
    public bool IsMangaVerticalScroll { get; init; }
    public bool IsMangaAutoScrolling { get; init; }
    public bool IsAutoScrolling { get; init; }
    public bool PresentationFrameReady { get; init; }
    public long PresentationFrameRevision { get; init; }
    public int SpeechSegmentIndex { get; init; }
    public int SpeechSegmentCount { get; init; }
    public double SpeechSpeed { get; init; } = 1.0;
    public int SpeechSleepMinutesRemaining { get; init; }
    public bool SpeechSleepAfterChapter { get; init; }
    public bool IsDownloading { get; init; }
    public string? LoadingMessage { get; init; }
    public double? DownloadProgress { get; init; }
    public long? DownloadCompletedBytes { get; init; }
    public long? DownloadTotalBytes { get; init; }
}

public sealed record NativeReaderSelectionBounds(double X, double Y, double Bottom,
    double ViewportWidth, double ViewportHeight,
    ReaderSelectionHandle? Start = null, ReaderSelectionHandle? End = null,
    int? InkRGB = null, bool BlocksMarkup = false);

/// <summary>One in-page note card. Anchors use the reader surface's coordinates.</summary>
public sealed record NativeReaderFootnote(long Id, bool Visible, string Title, string Href, string? Text,
    bool Loading, bool CanJump, NativeReaderFootnoteAnchor Anchor, string? Error,
    string? MediaKind = null, string? MediaPath = null);

public sealed record NativeReaderFootnoteAnchor(double X, double Y, double Width, double Height,
    double ViewportWidth, double ViewportHeight)
{
    public static readonly NativeReaderFootnoteAnchor Empty = new(0, 0, 0, 0, 0, 0);
}

public sealed record NativeReaderTocItem(int Id, string Title, int Level, bool Selected);
public sealed record NativeReaderSearchItem(
    int Id,
    string Title,
    string Excerpt,
    int ChapterIndex = 0,
    int Offset = 0);

/// <summary>
/// One progressive search update. Items are incremental deltas and keep stable
/// ids so results already on screen remain tappable while later chapters load.
/// </summary>
public sealed record NativeReaderSearchBatch(
    int Generation,
    string SearchId,
    string Query,
    NativeReaderSearchItem[] Items,
    int ScannedChapters,
    int TotalChapters,
    bool IsFinal,
    string? Error,
    bool HasMore = false,
    bool IsIncremental = false,
    int TotalHits = 0);

public sealed record NativeReaderDialog(
    string Kind, string Title, string Text,
    Guid? AnnotationId = null, string? Note = null,
    string? UnderlineStyle = null, string? Color = null);

/// <summary>A figure or table the native frontend should show full screen.</summary>
public sealed record NativeReaderMedia(Guid Id, string Kind, string Title, string Path);

public sealed record NativeReaderAiContextSnapshot(
    bool IsPdf,
    int PdfPage,
    int ChapterIndex,
    string ChapterTitle,
    string PageText,
    int PageOffset);

/// <summary>
/// Data/actions for a native frontend around the existing rendering surface.
/// This mode has no Avalonia buttons, popups, sliders, or selection toolbar in
/// the displayed tree. The renderer still owns text hit testing and pagination.
/// </summary>
public partial class ReaderPage
{
    private INativeSpeechMediaClock? _speechMediaClock;
    private bool _usesNativeFrontend;
    private bool _nativeTablet;
    private Size? _nativeViewportHint;
    private double _nativeViewportLeft;
    private bool? _nativeAppAppearanceDark;
    private int _nativeAppAppearanceRevision = -1;
    private bool _nativeChromeVisible = false;
    private long _nativeNavigationRevision;
    private string? _nativeError;
    private Func<string>? _nativeErrorText;
    private bool _nativeIsDownloading;
    private string? _nativeLoadingMessage;
    private double? _nativeDownloadProgress;
    private long? _nativeDownloadCompletedBytes;
    private long? _nativeDownloadTotalBytes;
    private long _lastNativeDownloadNotifyTickMs;
    private double _lastNativeDownloadNotifyRatio = -1;
    private readonly object _nativeSearchLock = new();
    private readonly HashSet<string> _nativeSearchSeen = new(StringComparer.Ordinal);
    private readonly List<NativeSearchEntry> _nativeSearchEntries = [];
    private readonly Dictionary<int, NativeSearchEntry> _nativeSearchEntriesById = [];
    private CancellationTokenSource? _nativeSearchCancellation;
    private CancellationTokenSource? _nativeSearchJumpCancellation;
    private int _nativeSearchGeneration;
    private int _nativeSearchNextId;
    private string _nativeSearchQuery = string.Empty;
    private string _nativeSearchId = string.Empty;
    private NativeSearchSession? _nativeSearchSession;
    private const int NativeSearchWindowChapters = 10;

    /// <summary>
    /// Captures the renderer's visible pixels directly, including GPU-backed
    /// pages that UIKit hierarchy snapshots can omit. Coordinates are relative
    /// to the full native reader surface, not to the window's safe area.
    /// </summary>
    public async Task<(byte[] Image, Rect Frame)?> NativeCapturePageAsync(
        CancellationToken cancellationToken,
        bool preferFastJpeg = false)
    {
        if (_readerHost is not Control control)
            return null;
        byte[]? image;
        if (preferFastJpeg && _readerHost is NativeReaderHost epubHost)
            image = await epubHost.CaptureTransitionSnapshotAsync(cancellationToken);
        else if (_readerHost is IReaderPageSnapshotProvider provider)
            image = await provider.CaptureVisiblePageAsync(cancellationToken);
        else
            return null;
        if (image is null || control.Bounds.Width <= 0 || control.Bounds.Height <= 0)
            return null;
        var origin = control.TranslatePoint(default, this);
        return origin is { } point ? (image, new Rect(point, control.Bounds.Size)) : null;
    }

    public event Action<NativeReaderState>? NativeStateChanged;
    public event Action<NativeReaderDialog>? NativeDialogRequested;
    public event Action<NativeReaderMedia>? NativeReaderMediaRequested;
    public event Action<NativeReaderSearchBatch>? NativeSearchBatchChanged;

    /// <summary>
    /// Figures open immediately; tables are re-composed on a wide canvas in
    /// the background because the phone page may have flattened them to text.
    /// </summary>
    private void OpenReaderObject(JsonElement root)
    {
        var kind = root.TryGetProperty("kind", out var kindElement) ? kindElement.GetString() : null;
        if (kind == "image")
        {
            var path = root.TryGetProperty("path", out var pathElement) ? pathElement.GetString() : null;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                RaiseReaderMedia("image", path);
            }
            else
            {
                _shell.ShowToast(UiText.Get("图片文件已丢失"));
            }

            return;
        }

        if (kind == "table"
            && root.TryGetProperty("blockIndex", out var indexElement)
            && indexElement.TryGetInt32(out var blockIndex))
        {
            _ = OpenTablePreviewAsync(blockIndex);
        }
    }

    private void RaiseReaderMedia(string kind, string path) =>
        NativeReaderMediaRequested?.Invoke(
            new NativeReaderMedia(Guid.NewGuid(), kind, _book.Title, path));

    private async Task OpenTablePreviewAsync(int blockIndex)
    {
        if (_readerHost is not NativeReaderHost host || _epubDocument is not { } document) return;
        var generation = _readerNavigationGeneration;
        var chapter = _chapterIndex;
        try
        {
            var width = Math.Max(720, ReaderHostSlot.Bounds.Width * 2.4);
            var path = await host.RenderTablePreviewAsync(blockIndex, width, _lifetime.Token);
            if (!IsReaderNavigationCurrent(generation, host, document, chapter)) return;
            if (string.IsNullOrWhiteSpace(path))
            {
                _shell.ShowToast(UiText.Get("这个表格暂时无法单独显示"));
                return;
            }

            RaiseReaderMedia("table", path);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (IsReaderNavigationCurrent(generation, host, document, chapter))
                _shell.ShowToast(UiText.Get("无法打开表格"));
            Console.WriteLine($"[Libzora] table preview failed: {exception.Message}");
        }
    }

    public void UseNativeFrontend(bool isTablet = false)
    {
        _usesNativeFrontend = true;
        _nativeTablet = isTablet;
        // The native shell opens its own viewer for figures and tables; the
        // Avalonia shells keep the existing tap-to-turn behavior.
        if (_readerHost is NativeReaderHost native)
        {
            native.ReaderObjectsEnabled = true;
            native.PaginatedMangaPreloadEnabled = true;
            native.PaginatedChapterPreloadEnabled = true;
            SyncScrollNextChapterPath(native, _chapterIndex);
        }
        TopChrome.IsVisible = false;
        BottomChrome.IsVisible = false;
        ReaderFooter.IsVisible = false;
        LoadingPanel.IsVisible = false;
        ErrorPanel.IsVisible = false;
        SelectionLayer.IsVisible = false;
        SpeechBar.IsVisible = false;
        SpeechDock.IsVisible = false;
        ProgressSliderGroup.SetHostVisible(false);
        NotifyNativeState();
    }

    public void NativeSetViewportHint(double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 2 || height < 2)
            return;
        _nativeViewportHint = new Size(width, height);
    }

    public void NativeSetSurfaceInsets(Thickness insets, double? viewportWidth = null, double? viewportHeight = null,
        double? viewportLeft = null)
    {
        if (viewportLeft is { } left && double.IsFinite(left) && left >= 0)
        {
            _nativeViewportLeft = left;
        }
        var viewportChanged = false;
        if (viewportWidth is { } width && viewportHeight is { } height
            && double.IsFinite(width) && double.IsFinite(height) && width >= 2 && height >= 2)
        {
            var nextHint = new Size(width, height);
            if (_nativeViewportHint is not { } prev
                || Math.Abs(prev.Width - nextHint.Width) >= 0.25
                || Math.Abs(prev.Height - nextHint.Height) >= 0.25)
            {
                _nativeViewportHint = nextHint;
                viewportChanged = true;
            }
        }

        var clamped = new Thickness(
            double.IsFinite(insets.Left) ? Math.Max(0, insets.Left) : 0,
            double.IsFinite(insets.Top) ? Math.Max(0, insets.Top) : 0,
            double.IsFinite(insets.Right) ? Math.Max(0, insets.Right) : 0,
            double.IsFinite(insets.Bottom) ? Math.Max(0, insets.Bottom) : 0);
        var current = ReaderHostSlot.Padding;
        var paddingChanged = Math.Abs(current.Left - clamped.Left) >= 0.25
            || Math.Abs(current.Top - clamped.Top) >= 0.25
            || Math.Abs(current.Right - clamped.Right) >= 0.25
            || Math.Abs(current.Bottom - clamped.Bottom) >= 0.25;
        if (!paddingChanged && !viewportChanged)
        {
            return;
        }

        // A pending preview must not publish an anchor from the previous page geometry.
        if (_activeFootnote is not null || _footnotePreviewCancellation is not null) NativeDismissFootnote();
        if (_selection is not null) ClearSelection();
        if (paddingChanged)
        {
            ReaderHostSlot.Padding = clamped;
            RequestNativePresentationFrame();
        }

        if (_disposed || !_started || !_ready) return;
        if (_isPdf)
        {
            if (viewportChanged && _readerHost is NativePdfReaderHost pdf && pdf.DisplayMode != DesiredPdfDisplayMode)
            {
                _ = ApplyReaderSettingsAsync();
            }
            return;
        }

        _ = ReconcileViewportLayoutAsync();
    }

    public NativeReaderState GetNativeState()
    {
        // Explicit state requests and critical chrome/selection/frame events
        // must include the latest labels, not the last throttled scroll report.
        RefreshNativeScrollPosition(notifyNative: false);
        var hostVisual = _readerHost?.View as Avalonia.Visual;
        var hostWidth = hostVisual is { Bounds.Width: > 0 } ? hostVisual.Bounds.Width : ReaderPaper.Bounds.Width;
        var hostHeight = hostVisual is { Bounds.Height: > 0 } ? hostVisual.Bounds.Height : ReaderPaper.Bounds.Height;
        var hideSpeechControls = _speechSelectionOnly || _tts?.IsSelectionPlayback == true;
        var reportedSpeechState = hideSpeechControls
            ? TtsPlaybackState.Stopped
            : _speechRestarting && (_tts?.State ?? TtsPlaybackState.Stopped) == TtsPlaybackState.Stopped
                ? TtsPlaybackState.Generating
                : (_tts?.State ?? TtsPlaybackState.Stopped);
        return new(
            _ready, _nativeChromeVisible, _isPdf, _book.Title,
            FooterChapter.Text ?? string.Empty, FooterPosition.Text ?? string.Empty,
            _overallProgress * 100, FindCurrentBookmark() is not null, _nativeError,
            reportedSpeechState,
            hideSpeechControls ? string.Empty : (SpeechStatusText.Text ?? string.Empty),
            _selection?.Text, _footnoteReturn.Count > 0)
        {
            PdfPage = _pdfPage, PdfPageCount = _pdfPageCount,
            PdfBack = _readerHost is NativePdfReaderHost { CanNavigateBack: true },
            PdfForward = _readerHost is NativePdfReaderHost { CanNavigateForward: true },
            VerticalWriting = !_isPdf && _layout.VerticalWriting,
            PlacingPageNote = _placingPageNote,
            NavigationRevision = _nativeNavigationRevision,
            PresentationFrameReady = _nativePresentationFrameReady,
            PresentationFrameRevision = _nativePresentationFrameRevision,
            IsManga = IsMangaMode,
            IsMangaVerticalScroll = IsMangaVerticalScroll,
            IsMangaAutoScrolling = IsMangaVerticalScroll && _readerHost is NativeReaderHost { IsMangaAutoScrolling: true },
            IsAutoScrolling = IsContinuousVerticalScroll && _readerHost is NativeReaderHost { IsAutoScrolling: true },
            SpeechSegmentIndex = hideSpeechControls ? 0 : (_tts?.SegmentIndex ?? 0),
            SpeechSegmentCount = hideSpeechControls ? 0 : (_tts?.SegmentCount ?? 0),
            SpeechSpeed = _speechSpeed,
            SpeechSleepMinutesRemaining = CurrentSpeechSleepRemainingMinutes(),
            SpeechSleepAfterChapter = _speechSleepAfterChapter,
            IsDownloading = !_ready && _nativeIsDownloading,
            LoadingMessage = !_ready ? _nativeLoadingMessage : null,
            DownloadProgress = !_ready ? _nativeDownloadProgress : null,
            DownloadCompletedBytes = !_ready ? _nativeDownloadCompletedBytes : null,
            DownloadTotalBytes = !_ready ? _nativeDownloadTotalBytes : null,
            SelectionBounds = _selection is { X: { } x, Y: { } y } selected
                ? new(x, y, selected.Bottom ?? y, hostWidth, hostHeight, _handles?.Start, _handles?.End,
                    (_readerHost as IReaderTouchSelectionHost)?.SelectionInkRGB,
                    _readerHost is IReaderTouchSelectionHost { BlocksMarkup: true })
                : null
        };
    }

    /// <summary>
    /// Refreshes UI labels after a language change without navigating, reflowing
    /// the document, clearing selection, or interrupting speech and AI sessions.
    /// Call on the UI thread.
    /// </summary>
    public void NativeRefreshUiText()
    {
        if (_disposed) return;
        TypographyLabel.Text = _isPdf ? UiText.Get("显示") : UiText.Get("排版");
        if (_ready) RefreshPositionUiText();
        RefreshSpeechUiText(_tts?.State ?? TtsPlaybackState.Stopped,
            _tts?.SegmentIndex ?? 0, _tts?.SegmentCount ?? 0);
        if (_nativeErrorText is { } errorText)
        {
            _nativeError = errorText();
            ErrorText.Text = _nativeError;
        }
        RefreshFootnoteUiText();
        NotifyNativeState();
    }

    private void NotifyNativeState()
    {
        if (_usesNativeFrontend && !_disposed) NativeStateChanged?.Invoke(GetNativeState());
    }

    public IReadOnlyList<NativeReaderTocItem> GetNativeToc()
    {
        // Match the legacy sheet: exactly one entry is current, so the native
        // list can scroll to it even when the page has no entry of its own.
        var selected = CurrentTocIndex();
        return _tocEntries.Select((item, index) =>
            new NativeReaderTocItem(index, item.DisplayTitle, item.Level, index == selected)).ToArray();
    }

    private void CancelNativeSearchJump()
    {
        var pending = Interlocked.Exchange(ref _nativeSearchJumpCancellation, null);
        try { pending?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void NativeClearSearchHighlight()
    {
        if (_readerHost is NativeReaderHost epub) epub.SetSearchHighlights(null, null);
        else if (_readerHost is NativePdfReaderHost pdf) pdf.ClearSearch();
    }

    private void MarkNativeNavigation()
    {
        StopScrollInertia();
        BeginReaderNavigation();
        if (!_usesNativeFrontend || _disposed) return;
        CancelNativeSearchJump();
        NativeClearSearchHighlight();
        _nativeNavigationRevision++;
        NotifyNativeState();
    }

    public Task NativeJumpToTocAsync(int index)
    {
        if (index < 0 || index >= _tocEntries.Count) return Task.CompletedTask;
        MarkNativeNavigation();
        ClearFootnoteNavigation();
        return JumpToAsync(_tocEntries[index]);
    }

    public async Task<byte[]?> NativeMangaThumbnailAsync(double percent, CancellationToken token)
    {
        if (_disposed || !_ready || !IsMangaMode || _epubDocument is not { } document) return null;
        var webtoon = IsMangaVerticalScroll;
        var (chapter, ratio) = ResolveSeekTarget(percent);
        if ((uint)chapter >= (uint)document.Chapters.Count) return null;
        var path = document.Chapters[chapter];
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        if (_epubPreparationSession is { IsComplete: false } preparation)
            await Task.Run(() => preparation.EnsureChapterReadyAsync(chapter, request.Token), request.Token)
                .ConfigureAwait(false);
        request.Token.ThrowIfCancellationRequested();
        return await Libzora.Reader.MangaThumbnail.LoadAsync(path, ratio, request.Token, webtoon).ConfigureAwait(false);
    }

    public void NativeSetMangaAutoScroll(bool enabled)
    {
        if (_disposed || !_ready || _readerHost is not NativeReaderHost host) return;
        if (enabled && (!_isReaderForeground || !IsMangaVerticalScroll)) return;
        StopScrollInertia();
        if (enabled && host.MangaZoom > 1.01) host.ResetMangaZoom();
        host.SetMangaAutoScroll(enabled);
    }

    public async Task NativeSetAutoScrollAsync(bool enabled)
    {
        if (_disposed || !_ready || _isPdf || _readerHost is not NativeReaderHost host) return;
        if (!enabled)
        {
            StopScrollInertia();
            host.SetAutoScroll(false);
            return;
        }
        if (!_isReaderForeground) return;
        if (IsMangaMode)
        {
            if (!IsMangaVerticalScroll) return;
            StopScrollInertia();
            if (host.MangaZoom > 1.01) host.ResetMangaZoom();
            host.SetAutoScroll(true);
            return;
        }
        if (_layout.VerticalWriting) return;
        if (!IsEpubScrollMode)
        {
            _shell.Preferences.Update(value => value with { ReaderFlowMode = 0 });
            await ApplyReaderSettingsAsync();
            if (_disposed || !_ready || !_isReaderForeground || _isPdf || IsMangaMode || !IsEpubScrollMode) return;
            if (_readerHost is not NativeReaderHost updatedHost) return;
            host = updatedHost;
        }
        StopScrollInertia();
        host.SetAutoScroll(true);
    }

    private void OnAutoScrollChanged(bool enabled) => NotifyNativeState();

    public Task NativeSeekAsync(double percent)
    {
        MarkNativeNavigation();
        ClearFootnoteNavigation();
        return SeekAsync(Math.Clamp(percent, 0, 100));
    }

    public Task NativeMoveChapterAsync(int direction)
    {
        MarkNativeNavigation();
        ClearFootnoteNavigation();
        return MoveChapterAsync(Math.Sign(direction));
    }
    public Task NativeApplySettingsAsync(bool allowConcurrentTypography = false) =>
        ApplyReaderSettingsAsync(allowConcurrentTypography);

    public void NativeSetAppAppearance(bool dark, int revision)
    {
        if (revision <= _nativeAppAppearanceRevision) return;
        _nativeAppAppearanceRevision = revision;
        if (_nativeAppAppearanceDark == dark) return;
        _nativeAppAppearanceDark = dark;
        if (_started && !_disposed) RefreshReaderAppearance();
    }

    public Task NativeToggleSpeechAsync(CancellationToken cancellationToken = default) => ToggleListeningAsync(cancellationToken);

    public string NativeGetSpeechLanguage()
    {
        var sample = string.Empty;
        if (BuildSpeechDocument() is { } doc && !string.IsNullOrWhiteSpace(doc.Text))
        {
            var start = Math.Clamp(doc.StartOffset, 0, doc.Text.Length);
            sample = start < doc.Text.Length ? doc.Text[start..] : doc.Text;
        }
        if (string.IsNullOrWhiteSpace(sample))
        {
            sample = (_readerHost as NativeReaderHost)?.BodyText;
        }
        if (string.IsNullOrWhiteSpace(sample))
        {
            sample = _book.Title;
        }
        return TtsSelectionVoicePolicy.DetectDominantLanguage(sample);
    }
    public async Task NativeSpeakSelectionAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        cancellationToken.ThrowIfCancellationRequested();
        var text = _selection?.Text.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;
        var request = BeginSpeechPreparation(cancellationToken);
        var token = request.Token;
        var started = false;
        try
        {
            await EnsureLayoutCompleteAsync(token);
            token.ThrowIfCancellationRequested();
            if (_disposed) return;
            if (_shell.Services is not { CreateTtsEngine: { } createEngine, CreateTtsPlayer: { } createPlayer })
                throw new InvalidOperationException(UiText.Get("这台设备不支持朗读"));
            var settings = await MobileSpeechConfiguration.LoadSettingsAsync(_shell.Services, _modules.Reader.TtsSettings, token);
            token.ThrowIfCancellationRequested();
            if (_disposed) return;
            var document = BuildSpeechDocument()
                ?? throw new InvalidOperationException(UiText.Get("当前页面没有可朗读的文字。"));
            _tts ??= CreateSpeech(await MobileSpeechConfiguration.CreateEngineAsync(_shell.Services, token), createPlayer());
            settings.AudioFormat = "wav";
            if (_tts.EngineId != FishAudioTtsEngine.ProviderId && _tts.EngineId != LocalSystemTtsEngine.ProviderId)
                settings.Voice = TtsSelectionVoicePolicy.SelectVoice(text, settings.Voice);
            var selection = new ReaderTtsDocument(document.Key, text, 0,
                (_, _) => Task.CompletedTask, () => { },
                BookKey: document.BookKey, ChapterKey: document.ChapterKey);
            HideSelectionBar();
            SetChromeVisible(false);
            _speechSelectionOnly = true;
            _speechExpanded = false;
            await _tts.StartSelectionAsync(selection, settings, token);
            started = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!token.IsCancellationRequested)
                _shell.ShowToast(UiText.Get("朗读失败：{0}", UiText.Localize(exception.Message)));
        }
        finally
        {
            if (!started) _speechSelectionOnly = false;
            CompleteSpeechPreparation(request, started);
        }
    }

    public void NativePauseSpeech() => NativePauseOrResumeSpeech();
    public void NativePauseOrResumeSpeech()
    {
        if (_speechRestarting && _tts is not { State: TtsPlaybackState.Playing or TtsPlaybackState.Paused })
        {
            _ = NativeStopSpeechAsync();
            return;
        }
        _tts?.PauseOrResume();
    }

    public (double Elapsed, double Duration)? NativeSpeechSegmentTime()
    {
        if (_disposed || _speechSelectionOnly || _tts is not { IsSelectionPlayback: false,
                State: TtsPlaybackState.Playing or TtsPlaybackState.Paused }
            || _speechMediaClock?.ReadSegmentTime() is not { } time
            || !double.IsFinite(time.Duration) || time.Duration <= 0 || !double.IsFinite(time.Elapsed)) return null;
        return (Math.Clamp(time.Elapsed, 0, time.Duration), time.Duration);
    }

    public TtsMediaInfo? NativeSpeechMediaInfo(string chapter) => _disposed || _speechSelectionOnly
        ? null : _tts?.GetMediaInfo(BookTitle, BookAuthors, chapter, BookCoverPath);

    public void NativeHandleMediaCommand(int generation, TtsMediaCommand command)
    {
        if (!_disposed && !_speechSelectionOnly) _tts?.TryHandleMediaCommand(generation, command);
    }

    public void NativeSkipSpeechSegment(int direction) => _ = _tts?.SkipSegmentAsync(direction);
    public async Task NativeStopSpeechAsync()
    {
        var wasRestarting = _speechRestarting;
        _speechSelectionOnly = false;
        CancelSpeechPreparation();
        if (_tts is { } speech) await speech.StopAsync();
        if (wasRestarting || _tts is not { State: not (TtsPlaybackState.Stopped or TtsPlaybackState.Error) })
        {
            _speechDockVersion++;
            _speechExpanded = false;
            SpeechBar.IsVisible = false;
            SpeechDock.IsVisible = false;
            ClearSpeechSleepTimer();
            RefreshSpeechUiText(TtsPlaybackState.Stopped, 0, 0);
        }
        NotifyNativeState();
    }
    public string NativePageText() => CurrentPageText();

    public NativeReaderAiContextSnapshot NativeGetAiContextSnapshot() =>
        new(_isPdf, _pdfPage, _chapterIndex, FooterChapter.Text ?? string.Empty, CurrentPageText(),
            (_readerHost as NativeReaderHost)?.GetVisiblePageTextRange()?.Start ?? 0);

    public async Task<bool> NativeJumpToAiSourceAsync(
        bool isPdf,
        int chapterIndex,
        int offset,
        int pdfPage,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ClearActiveSyncedMarker();
        _tts?.NotifyManualNavigation();
        if (isPdf)
        {
            if (!_isPdf || _pdfPageCount <= 0) return false;
            var targetPage = Math.Clamp(pdfPage, 1, _pdfPageCount);
            await GoToPdfPageAsync(targetPage);
            return !token.IsCancellationRequested;
        }
        if (_readerHost is not NativeReaderHost host || _epubDocument is not { Chapters.Count: > 0 } document)
            return false;
        var chapter = Math.Clamp(chapterIndex, 0, document.Chapters.Count - 1);
        if (chapter != _chapterIndex
            && !await NavigateToChapterAsync(host, chapter, new Uri(document.Chapters[chapter])))
            return false;
        await EnsureLayoutCompleteAsync(token);
        token.ThrowIfCancellationRequested();
        host.ScrollToOffset(Math.Max(0, offset));
        UpdateEpubLabels();
        _ = SaveProgressSoonAsync(force: true);
        return true;
    }

    public void NativeClearSelection() => ClearSelection();

    public async Task NativeRotatePdfAsync()
    {
        if (_readerHost is not NativePdfReaderHost pdf) return;
        await pdf.RotateClockwiseAsync();
        NotifyNativeState();
    }

    public async Task NativeJumpPdfPageAsync(int page)
    {
        if (!_isPdf || _pdfPageCount <= 0) return;
        await NavigatePdfManuallyAsync(() => GoToPdfPageAsync(Math.Clamp(page, 1, _pdfPageCount)));
    }
}
