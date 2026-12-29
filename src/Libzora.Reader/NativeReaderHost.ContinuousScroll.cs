using Avalonia.Threading;
using Libzora.Core;
using Libzora.Layout;

namespace Libzora;

/// <summary>Bounded, two-sided chapter runway for finger-locked scrolling.</summary>
public sealed partial class NativeReaderHost
{
    private sealed record ContinuousChapterPreview(
        string Path, ChapterContent Content, ChapterLayout Layout, ReaderLayoutSettings Settings)
    {
        public bool Matches(string path, ReaderLayoutSettings settings, double width, double height) =>
            string.Equals(Path, path, StringComparison.Ordinal)
            && Settings == settings
            && Math.Abs(Layout.Options.ViewportWidth - width) < 0.01
            && Math.Abs(Layout.Options.ViewportHeight - height) < 0.01;
    }

    private ContinuousChapterPreview? _scrollNextChapterPreview;
    private ContinuousChapterPreview? _scrollPreviousChapterPreview;
    private List<ContinuousChapterPreview> _scrollTrailingChapterPreviews = [];
    private List<ContinuousChapterPreview> _scrollLeadingChapterPreviews = [];
    private ReaderLayoutSettings? _installedLayoutSettings;
    private string[] _scrollNextChapterPaths = [];
    private string[] _scrollPreviousChapterPaths = [];
    private string? _scrollPreviousChapterPath;
    private CancellationTokenSource? _previousChapterPreviewCts;
    private long _continuousRunwayVersion;
    private double _activeHandoffScrollDelta;
    private double _activeHandoffScrollOrigin;
    private double _partialScrollOverflow;
    private Uri? _loadedChapterSource;

    private bool HasNextContinuousPreview => UsesContinuousChapterScroll
        && _layout?.IsComplete == true && _scrollNextChapterLayout is { Pages.Count: > 0 };

    private bool HasPreviousContinuousPreview => UsesContinuousChapterScroll
        && _scrollPreviousChapterPreview is { Layout.IsComplete: true, Layout.Pages.Count: > 0 };

    private double ContinuousPreviousChapterStartY => HasPreviousContinuousPreview
        ? -(ComputeContinuousContentHeight(_scrollPreviousChapterPreview!.Layout) + ContinuousChapterGap)
        : 0;

    private double ContinuousPreviousRunwayStartY
    {
        get
        {
            if (!HasPreviousContinuousPreview) return 0;
            var startY = ContinuousPreviousChapterStartY;
            foreach (var leading in _scrollLeadingChapterPreviews)
                startY -= ComputeContinuousContentHeight(leading.Layout) + ContinuousChapterGap;
            return startY;
        }
    }

    public bool IsContinuousScrollHandoffPending => _activeHandoffDirection != 0;
    public bool IsNavigationPending => _composePending;
    public bool IsReadingPositionInLoadedChapter => !UsesContinuousChapterScroll
        || (_scrollOffset + _partialScrollOverflow >= 0
            && (!HasNextContinuousPreview || _scrollOffset + _partialScrollOverflow < ContinuousNextChapterStartY));
    public string? LoadedChapterPath => _content?.ChapterPath;

    public void SetScrollPreviousChapterPath(string? chapterPath)
        => SetScrollPreviousChapterPaths(string.IsNullOrWhiteSpace(chapterPath) ? [] : [chapterPath]);

    public void SetScrollPreviousChapterPaths(IReadOnlyList<string> chapterPaths)
    {
        var nextPaths = new List<string>(3);
        foreach (var candidate in chapterPaths)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            nextPaths.Add(candidate);
            if (nextPaths.Count == 3) break;
        }
        if (_scrollPreviousChapterPaths.SequenceEqual(nextPaths, StringComparer.Ordinal)) return;
        _previousChapterPreviewCts?.Cancel();
        _scrollPreviousChapterPaths = nextPaths.ToArray();
        _scrollPreviousChapterPath = _scrollPreviousChapterPaths.Length > 0 ? _scrollPreviousChapterPaths[0] : null;
        if (!IsContinuousScrollHandoffPending && !_composePending)
        {
            _scrollPreviousChapterPreview = null;
            _scrollLeadingChapterPreviews = [];
            ++_continuousRunwayVersion;
            PreloadPreviousContinuousChapter();
        }
    }

    private ContinuousChapterPreview[] SnapshotContinuousPreviews(ContinuousChapterPreview? extra = null)
    {
        var list = new List<ContinuousChapterPreview>(8);
        if (extra is not null) list.Add(extra);
        if (_scrollNextChapterPreview is not null) list.Add(_scrollNextChapterPreview);
        list.AddRange(_scrollTrailingChapterPreviews);
        if (_scrollPreviousChapterPreview is not null) list.Add(_scrollPreviousChapterPreview);
        list.AddRange(_scrollLeadingChapterPreviews);
        return list.ToArray();
    }

    private static ContinuousChapterPreview? FindMatchingContinuousPreview(
        IReadOnlyList<ContinuousChapterPreview>? pool,
        string path,
        ReaderLayoutSettings settings,
        double width,
        double height,
        bool requireComplete)
    {
        if (pool is null) return null;
        foreach (var candidate in pool)
        {
            if (candidate.Matches(path, settings, width, height)
                && (!requireComplete || candidate.Layout.IsComplete))
                return candidate;
        }
        return null;
    }

    private ContinuousChapterPreview? CaptureContinuousChapter() =>
        UsesContinuousChapterScroll && !HasLoadedFootnoteFragment && _content is not null && _layout is { IsComplete: true }
            && _installedLayoutSettings is not null
            ? new(_content.ChapterPath, _content, _layout, _installedLayoutSettings) : null;

    private ContinuousChapterPreview? ResolveContinuousPreview(
        string path, ReaderLayoutSettings settings, double width, double height, bool fromPrevious)
    {
        var preview = fromPrevious ? _scrollPreviousChapterPreview : _scrollNextChapterPreview;
        return preview?.Matches(path, settings, width, height) == true
            && (!fromPrevious || preview.Layout.IsComplete) ? preview : null;
    }

    private void InstallContinuousScrollOffset(double requested)
    {
        _scrollOffset = ClampLiveScrollOffset(requested);
        var remaining = requested - _scrollOffset;
        _partialScrollOverflow = UsesContinuousChapterScroll
            && ((remaining > 0 && (_layout?.IsComplete == false || _scrollNextChapterPath is not null))
                || (remaining < 0 && _scrollPreviousChapterPath is not null)) ? remaining : 0;
    }

    /// <summary>A reversed drag can finish back in the original chapter.</summary>
    private bool CancelReversedContinuousHandoff(double? down, double? up)
    {
        var canceled = down is < 0 || up is <= 0;
        if (!canceled || !UsesContinuousChapterScroll || _content is null) return false;
        var originalOffset = _activeHandoffScrollOrigin + _activeHandoffScrollDelta;
        _activeHandoffDirection = 0;
        _activeHandoffScrollDelta = 0;
        _activeHandoffScrollOrigin = 0;
        _composePending = false;
        Source = _loadedChapterSource ?? new Uri(_content.ChapterPath);
        SetNavigationFragments(_layout!.Options.NavigationFragments is { } fragments ? fragments : Array.Empty<string>());
        InstallContinuousScrollOffset(originalOffset);
        _bitmapDirty = true;
        InvalidateVisual();
        return true;
    }

    /// <summary>Undo an abandoned desktop handoff before accepting another navigation.</summary>
    internal bool RestoreUncommittedWebtoonSource(Uri original)
    {
        if (_disposed || _loadedChapterSource != original || _layout is null
            || (_composePending && _navigationCts?.IsCancellationRequested != true)) return false;
        var reversed = Source == original && !IsContinuousScrollHandoffPending;
        Source = original;
        // The abandoned request completed false, but the previously installed
        // chapter is still valid for CaptureContentPosition and progress saves.
        _navigationTask = Task.FromResult(true);
        _handoffScrollDown = false;
        _handoffScrollOffset = _handoffFromNextChapterDelta = null;
        _activeHandoffDirection = 0;
        _activeHandoffScrollDelta = _activeHandoffScrollOrigin = 0;
        SetNavigationFragments(_layout.Options.NavigationFragments is { } fragments ? fragments : Array.Empty<string>());
        if (!reversed)
        {
            _partialScrollOverflow = 0;
            SetScrollOffset(Math.Min(_scrollOffset, Math.Max(0, MaxScrollOffset - 0.01)));
        }
        return true;
    }

    /// <summary>Replay residual motion after the navigation lock releases.</summary>
    public void ContinueContinuousScrollAfterNavigation()
    {
        if (_disposed || !UsesContinuousChapterScroll || _composePending || IsContinuousScrollHandoffPending) return;
        var requested = _scrollOffset + _partialScrollOverflow;
        if (requested < 0 && _scrollPreviousChapterPath is not null)
        {
            Emit(new { type = "continuousEdge", direction = -1, carryOffset = 0d, carryUpDelta = -requested });
        }
        else if (HasNextContinuousPreview && requested >= ContinuousNextChapterStartY)
        {
            Emit(new { type = "continuousEdge", direction = 1,
                carryOffset = requested - ContinuousNextChapterStartY, carryUpDelta = 0d });
        }
        else if (_partialScrollOverflow != 0 && _layout?.IsComplete == true)
        {
            var remaining = _partialScrollOverflow;
            _partialScrollOverflow = 0;
            ScrollByPixel(remaining);
        }
    }

    /// <summary>Warm the preceding runway without delaying the visible chapter.</summary>
    private void PreloadPreviousContinuousChapter()
    {
        _previousChapterPreviewCts?.Cancel();
        if (SuspendCacheWarmup || !UsesContinuousChapterScroll || _content is null || _options is null) return;
        var paths = _scrollPreviousChapterPaths.Length > 0
            ? _scrollPreviousChapterPaths
            : string.IsNullOrWhiteSpace(_scrollPreviousChapterPath) ? Array.Empty<string>() : [_scrollPreviousChapterPath];
        if (paths.Length == 0) return;
        var settings = _settings;
        var options = _options;
        if (_scrollPreviousChapterPreview?.Matches(paths[0], settings, options.ViewportWidth, options.ViewportHeight) == true)
        {
            var coveredHeight = ComputeContinuousContentHeight(_scrollPreviousChapterPreview.Layout);
            var target = options.ViewportHeight * 1.6;
            var allMatched = true;
            for (var i = 1; i < paths.Length && coveredHeight < target; i++)
            {
                if (i - 1 < _scrollLeadingChapterPreviews.Count
                    && _scrollLeadingChapterPreviews[i - 1].Matches(paths[i], settings, options.ViewportWidth, options.ViewportHeight))
                {
                    coveredHeight += ContinuousChapterGap + ComputeContinuousContentHeight(_scrollLeadingChapterPreviews[i - 1].Layout);
                }
                else
                {
                    allMatched = false;
                    break;
                }
            }
            if (allMatched) return;
        }
        var currentContent = _content;
        var reusable = SnapshotContinuousPreviews();
        var request = new CancellationTokenSource();
        _previousChapterPreviewCts = request;
        var token = request.Token;
        _ = LoadPreviousAsync();

        async Task LoadPreviousAsync()
        {
            IDisposable? fontUse = null;
            try
            {
                var result = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    var fonts = FontLibrary;
                    fontUse = fonts.BeginComposition();
                    using var engine = new TypesetEngine(fonts, ownsFonts: false);
                    SelectReaderMainFont(engine, settings.FontFamily);
                    SelectReaderLatinFont(engine, settings.LatinFontFamily);

                    ContinuousChapterPreview? ComposePrev(string path)
                    {
                        if (FindMatchingContinuousPreview(reusable, path, settings,
                                options.ViewportWidth, options.ViewportHeight, requireComplete: true) is { } hit)
                            return hit;
                        var content = NativeReaderChapterContentCache.Shared.Load(path, settings.ParagraphIndent, null, token);
                        return new ContinuousChapterPreview(path, content, engine.Compose(content, options, token), settings);
                    }

                    var first = ComposePrev(paths[0]);
                    if (first is null) return ((ContinuousChapterPreview?)null, new List<ContinuousChapterPreview>());
                    var leading = new List<ContinuousChapterPreview>();
                    var cumulativeHeight = MeasureContinuousContentHeight(first.Layout, options.ViewportHeight);
                    var targetHeight = options.ViewportHeight * 1.6;
                    for (var i = 1; i < paths.Length && cumulativeHeight < targetHeight; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var lead = ComposePrev(paths[i]);
                        if (lead is null) break;
                        leading.Add(lead);
                        cumulativeHeight += (options.MangaMode ? options.MangaImageGap : 52.0)
                            + MeasureContinuousContentHeight(lead.Layout, options.ViewportHeight);
                    }
                    return (first, leading);
                }, token);
                if (result.Item1 is null) return;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_disposed || token.IsCancellationRequested || !ReferenceEquals(_content, currentContent)
                        || _settings != settings || !ReferenceEquals(_options, options)) return;
                    var currentPaths = _scrollPreviousChapterPaths.Length > 0
                        ? _scrollPreviousChapterPaths
                        : string.IsNullOrWhiteSpace(_scrollPreviousChapterPath) ? Array.Empty<string>() : [_scrollPreviousChapterPath];
                    if (!currentPaths.SequenceEqual(paths, StringComparer.Ordinal)) return;
                    _scrollPreviousChapterPreview = result.Item1;
                    _scrollLeadingChapterPreviews = result.Item2;
                    ++_continuousRunwayVersion;
                    RetainInstalledLayoutFonts();
                    _bitmapDirty = true;
                    if (IsWebtoonScroll) PrefetchVisibleImages();
                    InvalidateVisual();
                    ContinueContinuousScrollAfterNavigation();
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch { /* Missing/unavailable neighbors must not break the current page. */ }
            finally
            {
                fontUse?.Dispose();
                if (ReferenceEquals(_previousChapterPreviewCts, request)) _previousChapterPreviewCts = null;
                request.Dispose();
            }
        }
    }
}
