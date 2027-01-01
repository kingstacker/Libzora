using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Libzora.Core;
using Libzora.Layout;
using SkiaSharp;

namespace Libzora;

/// <summary>
/// Image cache, decoding and visible-image prefetch.
/// </summary>
public sealed partial class NativeReaderHost : Control, IReaderHost, IReaderPageSnapshotProvider, IReaderAppearanceHost, IReaderConfiguredHost, IReaderLocationHost, IReaderLayoutNavigationHost, IReaderPaginationHost, IReaderAnnotationHost, IReaderSpeechHost, IReaderSelectionHost, IReaderAnnotationBoundsHost, IReaderFootnoteVisualHost, IReaderPageCountHost, IReaderVisualTransitionHost
{
    // A native decode already in progress cannot be interrupted. Serialize speculative
    // decodes so repeated seeks cannot accumulate a queue of full-size pixel buffers.
    private readonly SemaphoreSlim _imagePrefetchGate = new(1, 1);
    private string? _lastImageChapter;
    private double _lastImageOffset;
    private int _imageScrollDirection = 1;
    private int _prosePrefetchSlice = int.MinValue;
    private long _prosePrefetchRevision;

    private void PrefetchVisibleImages()
    {
        if (_disposed) return;
        var manga = _settings.MangaMode;
        if (!manga || _layout is not { Pages.Count: > 0 })
        {
            CancelImagePrefetch();
            ClearMangaImages();
            if (IsScroll && !manga && !UseScrollPaintOptimizations) return;
        }
        if (_backgrounded || (!manga && SuspendCacheWarmup)) return;
        if (_layout is not { Pages.Count: > 0 } layout) return;

        var panels = manga ? new List<PlacedImage>() : null;
        var paths = new List<string>();
        var dimensions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var scale = CurrentScaling * _mangaZoom;
        var budget = DecodedImageBudget;
        var epoch = ImageCacheEpoch;
        var limit = manga ? int.MaxValue : ImageCacheCapacity / 2;
        void Add(PlacedImage image)
        {
            var path = image.Path;
            if (string.IsNullOrWhiteSpace(path)) return;
            if (panels is not null)
            {
                if (paths.Count >= limit) return;
                panels.Add(image);
                paths.Add(path);
                return;
            }
            if (!dimensions.ContainsKey(path))
            {
                if (paths.Count >= limit) return;
                paths.Add(path);
            }
            dimensions[path] = Math.Max(dimensions.GetValueOrDefault(path), ImageDimension(image, scale));
        }
        void AddPage(int index)
        {
            if (index < 0 || index >= layout.Pages.Count) return;
            foreach (var image in layout.Pages[index].Images)
            {
                Add(image);
                if (paths.Count >= limit) break;
            }
        }

        var pageHeight = Math.Max(1, ScrollPageHeight);
        var top = manga && IsScroll ? MangaWindowTop : _scrollOffset;
        var bottom = top + pageHeight + (manga && IsScroll && !PowerSavingMode ? MangaWindowStep : 0);
        if (IsScroll)
        {
            // Chapter handoff resets the local Y coordinate without reversing the gesture.
            if (_lastImageChapter != _content?.ChapterPath) _imageScrollDirection = _tileScrollDirection;
            else if (top != _lastImageOffset) _imageScrollDirection = top > _lastImageOffset ? 1 : -1;
            _lastImageChapter = _content?.ChapterPath;
            _lastImageOffset = top;
            _prosePrefetchSlice = (int)Math.Floor(top * 2 / pageHeight);
            _prosePrefetchRevision = _continuousRunwayVersion;
            AddBand(top, bottom, false);
        }
        else
        {
            AddPage(_pageIndex);
            if (HasSecondPage(_pageIndex)) AddPage(_pageIndex + 1);
            if (IsShowingCompanionSpread && _spreadCompanionLayout is { Pages.Count: > 0 } companion)
                foreach (var image in companion.Pages[0].Images) Add(image);
        }
        var visiblePathCount = paths.Count;
        var rapid = manga && UpdateMangaMotion(pageHeight);
        limit = Math.Min(limit, visiblePathCount + (IsWebtoonScroll ? (rapid ? 10 : 6) : (rapid ? 6 : 4)));
        if (!PowerSavingMode && !SuspendCacheWarmup)
        {
            if (IsScroll)
            {
                var ahead = (IsWebtoonScroll ? (rapid ? 3.5 : 2.2) : (rapid ? 2.5 : 1.2)) * pageHeight;
                if (_imageScrollDirection > 0) AddBand(bottom, bottom + ahead, false);
                else AddBand(top - ahead, top, true);
            }
            else if (IsSpread && manga)
            {
                AddSpread(TurnTarget(_pagePixelPrewarmDirection));
                AddSpread(TurnTarget(-_pagePixelPrewarmDirection));
                void AddSpread(int first)
                {
                    if (first < 0) return;
                    AddPage(first);
                    if (HasSecondPage(first)) AddPage(first + 1);
                }
            }
            else
            {
                foreach (var index in ImageLookaheadPages(_pageIndex, PageStep, _pagePixelPrewarmDirection, manga, rapid))
                    AddPage(index);
            }
        }
        if (panels is not null)
        {
            QueueMangaImages(panels, visiblePathCount, rapid);
            return;
        }
        if (paths.Count == 0) return;
        // The composer already resolved auto-crop when it built SourceCrop. Do not
        // run a second, potentially full-size crop decode on the prefetch worker.
        lock (ImageCacheLock)
            if (paths.TrueForAll(path => HasImageLocked(path, dimensions[path], budget))) return;
        _imagePrefetchCancellation = new CancellationTokenSource();
        var token = _imagePrefetchCancellation.Token;
        _ = Task.Run(async () =>
        {
            await _imagePrefetchGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                for (var index = 0; index < paths.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var path = paths[index];
                    if (epoch != ImageCacheEpoch) return;
                    using var pin = PinImages([path]);
                    ResolveDecodedImage(path, dimensions[path], budget, warmEpoch: epoch,
                        neighbour: index >= visiblePathCount, token: token);
                }
            }
            finally { _imagePrefetchGate.Release(); }
        }, token);

        // Use actual panel bounds, including slices that cross a page boundary.
        // Manga keeps each source crop; prose deduplicates whole images by path.
        void AddBand(double start, double end, bool reverse)
        {
            AddChapter(layout, 0);
            if (HasNextContinuousPreview && end > ContinuousNextChapterStartY && _scrollNextChapterLayout is { } next)
            {
                var origin = ContinuousNextChapterStartY;
                AddChapter(next, origin);
                origin += ComputeContinuousContentHeight(next) + ContinuousChapterGap;
                foreach (var trailing in _scrollTrailingChapterPreviews)
                {
                    if (origin >= end || paths.Count >= limit) break;
                    AddChapter(trailing.Layout, origin);
                    origin += ComputeContinuousContentHeight(trailing.Layout) + ContinuousChapterGap;
                }
            }
            if (start < 0 && HasPreviousContinuousPreview && _scrollPreviousChapterPreview is { } previous)
            {
                var origin = ContinuousPreviousChapterStartY;
                AddChapter(previous.Layout, origin);
                foreach (var leading in _scrollLeadingChapterPreviews)
                {
                    if (origin <= start || paths.Count >= limit) break;
                    origin -= ComputeContinuousContentHeight(leading.Layout) + ContinuousChapterGap;
                    AddChapter(leading.Layout, origin);
                }
            }

            void AddChapter(ChapterLayout chapter, double origin)
            {
                var first = Math.Max(0, (int)Math.Floor((start - origin) / pageHeight) - 1);
                var last = Math.Min(chapter.Pages.Count - 1, (int)Math.Floor((end - origin) / pageHeight));
                for (var n = first; n <= last && paths.Count < limit; n++)
                {
                    var page = reverse ? last - (n - first) : n;
                    var y = origin + page * pageHeight;
                    var images = chapter.Pages[page].Images;
                    for (var i = 0; i < images.Count && paths.Count < limit; i++)
                    {
                        var image = images[reverse ? images.Count - 1 - i : i];
                        if (y + image.Rect.Top < end && y + image.Rect.Bottom > start) Add(image);
                    }
                }
            }
        }
    }

    private void CancelImagePrefetch()
    {
        _imagePrefetchCancellation?.Cancel();
        _imagePrefetchCancellation?.Dispose();
        _imagePrefetchCancellation = null;
    }

    internal static IEnumerable<int> ImageLookaheadPages(int page, int step, int direction, bool manga, bool rapid = false)
    {
        var adjacent = page + direction * step;
        yield return adjacent;
        if (step == 2) yield return adjacent + 1;
        else if (manga)
        {
            yield return adjacent + direction;
            if (rapid) yield return adjacent + 2 * direction;
        }
        if (manga) yield return page - direction * step;
    }

    private IReadOnlyList<SKRect>? SelectionBandsFor(LayoutPage page)
    {
        if (_selectionStart < 0 || _selectionEnd <= _selectionStart || _layout is null)
        {
            return null;
        }

        return _layout.GetOverlayRects(page.Index, _selectionStart, _selectionEnd - _selectionStart);
    }

    private IReadOnlyList<TypesetAnnotationOverlay>? AnnotationOverlaysFor(LayoutPage page)
    {
        if (_annotations.Count == 0 || _layout is null)
        {
            return null;
        }

        var overlays = new List<TypesetAnnotationOverlay>();
        foreach (var annotation in _annotations)
        {
            if (!TryGetAnnotationRange(annotation, out var start, out var end)
                || end <= start)
            {
                continue;
            }

            var bands = _layout.GetOverlayRects(
                page.Index,
                start,
                end - start);
            if (bands.Count == 0)
            {
                continue;
            }

            overlays.Add(new TypesetAnnotationOverlay
            {
                Bands = bands,
                NoteIcon = NoteIconBounds(page, bands, annotation, end, _content!.BodyText),
                Style = annotation.UnderlineStyle,
                Color = ParseAnnotationColor(annotation.Color, annotation.UnderlineStyle == "marker"),
            });
        }

        return overlays.Count > 0 ? overlays : null;
    }

    private IReadOnlyList<TypesetAnnotationOverlay>? PreviewAnnotationOverlaysFor(
        LayoutPage page,
        ChapterContent? content,
        ChapterLayout layout)
    {
        if (_previewAnnotations.Count == 0
            || content is null
            || string.IsNullOrEmpty(content.BodyText)
            || string.IsNullOrWhiteSpace(content.ChapterPath))
        {
            return null;
        }

        var overlays = new List<TypesetAnnotationOverlay>();
        foreach (var annotation in _previewAnnotations)
        {
            if (annotation is null
                || string.IsNullOrWhiteSpace(annotation.ChapterPath)
                || string.IsNullOrWhiteSpace(annotation.SelectedText)
                || !AnnotationMatchesChapter(content.ChapterPath, annotation.ChapterPath)
                || !TryResolveAnnotationRange(content.BodyText, annotation, out var start, out var end)
                || end <= start)
            {
                continue;
            }

            var bands = layout.GetOverlayRects(page.Index, start, end - start);
            if (bands.Count == 0)
            {
                continue;
            }

            overlays.Add(new TypesetAnnotationOverlay
            {
                Bands = bands,
                NoteIcon = NoteIconBounds(page, bands, annotation, end, content.BodyText),
                Style = annotation.UnderlineStyle,
                Color = ParseAnnotationColor(annotation.Color, annotation.UnderlineStyle == "marker"),
            });
        }

        return overlays.Count > 0 ? overlays : null;
    }

    private static SKRect? NoteIconBounds(LayoutPage page, IReadOnlyList<SKRect> bands,
        ReaderAnnotation annotation, int end, string body)
    {
        if (bands.Count == 0 || string.IsNullOrWhiteSpace(annotation.Note)) return null;
        while (end > 0 && char.IsWhiteSpace(body[end - 1])) end--;
        if (end <= page.TextStartOffset || end > page.TextEndOffset) return null;
        var tail = bands[^1];
        var vertical = page.WritingMode == TypesetWritingMode.VerticalRl;
        var size = Math.Clamp((vertical ? tail.Width : tail.Height) * 0.5f, 9f, 13f);
        // Stay in the inter-line gap at the end of the selection. Never move glyphs or offsets.
        var x = vertical ? tail.Right - 1 : tail.Right + 1;
        var y = vertical ? tail.Bottom + 1 : tail.Bottom - size * 0.15f;
        return SKRect.Create(Math.Clamp(x, 0, Math.Max(0, page.Width - size)),
            Math.Clamp(y, 0, Math.Max(0, page.Height - size)), size, size);
    }

    private SKColor ParseAnnotationColor(string? value, bool isMarker)
    {
        if (value is { Length: 7 }
            && value[0] == '#'
            && uint.TryParse(
                value.AsSpan(1),
                NumberStyles.HexNumber,
                CultureInfo.InvariantCulture,
                out var rgb))
        {
            var color = new SKColor(
                (byte)(rgb >> 16),
                (byte)(rgb >> 8),
                (byte)rgb);
            // Marker colors are translucent fills. Preserve black as the
            // legacy inversion sentinel, even when the theme uses light ink.
            if (isMarker) return color;
            // Existing annotations use black ink. Keep that semantic ink
            // readable on every paper, including previously saved notes.
            if (color.Red <= 0x33 && color.Green <= 0x33 && color.Blue <= 0x33)
                return _paintTheme.Text;
            return color;
        }

        return isMarker ? SKColors.Black : _paintTheme.Text;
    }

    private IReadOnlyList<SKRect>? SearchBandsFor(LayoutPage page)
    {
        if (_searchHits is not { Count: > 0 } || _layout is null)
        {
            return null;
        }

        var bands = new List<SKRect>();
        for (var index = 0; index < _searchHits.Count; index++)
        {
            // With a focused hit (Ctrl+F) the current match paints as the
            // black-white inversion and the rest stay on the muted band.
            if (_focusSearchHit is { } focus && index == focus)
            {
                continue;
            }

            bands.AddRange(_layout.GetOverlayRects(page.Index, _searchHits[index].Start, _searchHits[index].Length));
        }

        return bands.Count > 0 ? bands : null;
    }

    private IReadOnlyList<SKRect>? SpeechBandsFor(LayoutPage page)
    {
        if (_speechHighlight is not { } highlight || _layout is null)
        {
            return null;
        }

        var bands = _layout.GetOverlayRects(page.Index, highlight.Start, highlight.Length);
        return bands.Count > 0 ? bands : null;
    }

    /// <summary>
    /// Bands rendered as the black-white inversion: the focused Ctrl+F hit,
    /// or — when no focus exists, as after a whole-book search jump — every
    /// hit on the page.
    /// </summary>
    private IReadOnlyList<SKRect>? FocusedSearchBandsFor(LayoutPage page)
    {
        if (_searchHits is not { Count: > 0 } || _layout is null)
        {
            return null;
        }

        var bands = new List<SKRect>();
        if (_focusSearchHit is { } focus
            && focus >= 0
            && focus < _searchHits.Count)
        {
            bands.AddRange(_layout.GetOverlayRects(
                page.Index,
                _searchHits[focus].Start,
                _searchHits[focus].Length));
            return bands.Count > 0 ? bands : null;
        }

        foreach (var (start, length) in _searchHits)
        {
            bands.AddRange(_layout.GetOverlayRects(page.Index, start, length));
        }

        return bands.Count > 0 ? bands : null;
    }

    public void SetResumeMarker(ReaderResumeMarker? marker)
    {
        if (Equals(_resumeMarker, marker)) return;
        _resumeMarker = marker;
        MarkReaderPixelsDirty();
        InvalidateVisual();
    }

    private TypesetResumeMarker? ResumeMarkerFor(LayoutPage page)
    {
        if (_resumeMarker is not { } marker || _layout is null || _content is null)
        {
            return null;
        }

        if (marker.ContentPosition is { } pos)
        {
            if (pos.ImageIndex is >= 0)
            {
                var (index, image) = ResolveViewportReadingAnchor(ToViewportReadingAnchor(pos));
                return index == page.Index && image is not null
                    ? new TypesetResumeMarker(image.Rect, IsImage: true, Label: marker.Label)
                    : null;
            }

            if (pos.TextOffset >= 0)
            {
                if (_layout.GetPageIndexOfOffset(pos.TextOffset) != page.Index)
                {
                    return null;
                }

                return BuildTextResumeMarker(page, pos.TextOffset, marker.Label);
            }
        }

        var fallbackPage = ResolveFallbackResumeMarkerPage(marker);
        if (fallbackPage != page.Index)
        {
            return null;
        }

        var firstRun = page.Runs.FirstOrDefault(run => run.TextStart >= 0 && run.TextLength > 0);
        if (firstRun is not null)
        {
            return BuildTextResumeMarker(page, firstRun.TextStart, marker.Label);
        }

        return page.Images.Count > 0
            ? new TypesetResumeMarker(page.Images[0].Rect, IsImage: true, Label: marker.Label)
            : null;
    }

    private int ResolveFallbackResumeMarkerPage(ReaderResumeMarker marker)
    {
        if (_layout is null || _layout.Pages.Count == 0) return -1;
        if (!string.IsNullOrWhiteSpace(marker.Fragment))
        {
            var fragmentPage = _layout.GetPageIndexOfFragment(NormalizeFragment(marker.Fragment));
            if (fragmentPage >= 0) return fragmentPage;
        }
        if (IsScroll)
        {
            var height = Math.Max(1, _layout.Pages[0].Height);
            return Math.Clamp((int)(marker.ScrollPosition / height), 0, _layout.Pages.Count - 1);
        }
        return _pageIndex;
    }

    private TypesetResumeMarker? BuildTextResumeMarker(LayoutPage page, int textOffset, string? label = null)
    {
        if (_layout is null || _content is null) return null;
        var body = _content.BodyText;
        if (body.Length == 0)
        {
            return page.Images.Count > 0
                ? new TypesetResumeMarker(page.Images[0].Rect, IsImage: true, Label: label)
                : null;
        }

        var pageEnd = page.TextEndOffset > textOffset ? Math.Min(page.TextEndOffset, body.Length) : body.Length;
        var scanLimit = Math.Min(pageEnd, textOffset + 48);
        var anchorOffset = -1;
        SKRect? anchorRect = null;
        for (var offset = Math.Clamp(textOffset, 0, body.Length - 1); offset < scanLimit; offset++)
        {
            if (_layout.GetCharRect(page.Index, offset) is { } rect)
            {
                anchorOffset = offset;
                anchorRect = rect;
                break;
            }
        }

        if (anchorRect is null)
        {
            var run = page.Runs.FirstOrDefault(r => r.TextStart >= 0 && r.TextLength > 0);
            if (run is not null && _layout.GetCharRect(page.Index, run.TextStart) is { } fallbackRect)
            {
                anchorOffset = run.TextStart;
                anchorRect = fallbackRect;
            }
        }

        if (anchorRect is null || anchorOffset < 0)
        {
            return page.Images.Count > 0
                ? new TypesetResumeMarker(page.Images[0].Rect, IsImage: true, Label: label)
                : null;
        }

        var highlightEnd = Math.Min(pageEnd, anchorOffset + 12);
        var length = 0;
        while (anchorOffset + length < highlightEnd && body[anchorOffset + length] is not ('\n' or '\r'))
        {
            length++;
        }

        var bands = length > 0
            ? _layout.GetOverlayRects(page.Index, anchorOffset, length)
            : [];
        if (bands.Count > 1)
        {
            bands = [bands[0]];
        }

        return new TypesetResumeMarker(anchorRect.Value, bands, Label: label);
    }

    // ---- input and bridge protocol ----------------------------------------
}
