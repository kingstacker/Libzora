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
/// Page painting and bitmap rendering.
/// </summary>
public sealed partial class NativeReaderHost : Control, IReaderHost, IReaderPageSnapshotProvider, IReaderAppearanceHost, IReaderConfiguredHost, IReaderLocationHost, IReaderLayoutNavigationHost, IReaderPaginationHost, IReaderAnnotationHost, IReaderSpeechHost, IReaderSelectionHost, IReaderAnnotationBoundsHost, IReaderFootnoteVisualHost, IReaderPageCountHost, IReaderVisualTransitionHost
{
    private void PaintPageIntoBitmap(int pixelWidth, int pixelHeight, double scaling)
    {
        if (_bitmap is null)
        {
            return;
        }

        using var frame = _bitmap.Lock();
        var info = new SKImageInfo(pixelWidth, pixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info, frame.Address, frame.RowBytes);
        if (surface is null)
        {
            return;
        }

        PaintPageContents(surface.Canvas, _pageIndex, scaling);
    }

    private void PaintPageContents(SKCanvas canvas, int pageIndex, double scaling)
    {
        canvas.Clear(SKColors.Transparent);
        canvas.Save();
        canvas.Scale((float)scaling);
        if (_settings.MangaMode) ApplyMangaViewport(canvas, pageIndex);

        switch (_presentation)
        {
            case ReaderPresentation.Spread:
            {
                if (SingleMangaTransform(pageIndex) is { } single)
                {
                    canvas.Translate(single.X, single.Y);
                    canvas.Scale(single.Scale);
                    PaintPage(canvas, pageIndex, 0, 0);
                    break;
                }
                // Two half-width composed pages fill the viewport side by side.
                // Right-to-left manga places the earlier page on the right half.
                var half = (float)(Math.Max(1, Bounds.Width) / 2);
                var firstOffset = MangaPrimaryOnRight ? half : 0f;
                var secondOffset = MangaPrimaryOnRight ? 0f : half;
                PaintPage(canvas, pageIndex, firstOffset, 0f);
                if (HasSecondPage(pageIndex))
                {
                    PaintPage(canvas, pageIndex + 1, secondOffset, 0f);
                }
                else if (IsShowingCompanionSpread && _spreadCompanionLayout is { Pages.Count: > 0 } companion)
                {
                    PaintLayoutPage(canvas, companion.Pages[0], secondOffset, 0f, includeTextOverlays: false);
                }
                break;
            }
            case ReaderPresentation.Scroll:
            {
                PaintScrollContent(canvas, _scrollOffset, ScrollPageHeight);
                break;
            }
            default:
                PaintPage(canvas, pageIndex, 0f, 0f);
                break;
        }

        canvas.Restore();
        canvas.Flush();
    }

    private void PaintScrollContent(SKCanvas canvas, double contentTop, double visibleHeight)
    {
        if (!double.IsFinite(contentTop) || !double.IsFinite(visibleHeight) || visibleHeight <= 0) return;
        var pageHeight = (float)ScrollPageHeight;
        if (!(pageHeight > 0) || !float.IsFinite(pageHeight) || _layout is null) return;
        var first = (int)Math.Floor(contentTop / pageHeight);
        var last = (int)Math.Floor((contentTop + visibleHeight) / pageHeight);
        // Include the preceding page: content can straddle a composed slice.
        var from = Math.Max(0, first - 1);
        // Preserve ink overhang at a slice boundary without visiting a full
        // additional page for every 128-DIP tile inside a tall slice.
        var nearBoundary = (first + 1) * pageHeight - (contentTop + visibleHeight) < 64;
        var to = Math.Min(_layout.Pages.Count - 1, UseCachedScrollRendering && !nearBoundary
            ? last : Math.Max(first + 1, last));
        if (to - from > 64) to = from + 64;
        for (var p = from; p <= to; p++)
            PaintPage(canvas, p, 0f, (float)(p * pageHeight - contentTop));
        if (HasPreviousContinuousPreview && _scrollPreviousChapterPreview is { } previousChapter)
        {
            var topCursor = ContinuousPreviousChapterStartY;
            PaintScrollPreviewPages(canvas, previousChapter.Content, previousChapter.Layout, topCursor - contentTop, visibleHeight, pageHeight);
            foreach (var leading in _scrollLeadingChapterPreviews)
            {
                topCursor -= ComputeContinuousContentHeight(leading.Layout) + ContinuousChapterGap;
                var origin = topCursor - contentTop;
                if (origin + leading.Layout.Pages.Count * pageHeight <= 0) break;
                PaintScrollPreviewPages(canvas, leading.Content, leading.Layout, origin, visibleHeight, pageHeight);
            }
        }
        if (HasNextContinuousPreview && _scrollNextChapterLayout is { } nextChapter)
        {
            var bottomCursor = ContinuousNextChapterStartY;
            PaintScrollPreviewPages(canvas, _scrollNextChapterPreview?.Content, nextChapter, bottomCursor - contentTop, visibleHeight, pageHeight);
            bottomCursor += ComputeContinuousContentHeight(nextChapter) + ContinuousChapterGap;
            foreach (var trailing in _scrollTrailingChapterPreviews)
            {
                var origin = bottomCursor - contentTop;
                if (origin >= visibleHeight) break;
                PaintScrollPreviewPages(canvas, trailing.Content, trailing.Layout, origin, visibleHeight, pageHeight);
                bottomCursor += ComputeContinuousContentHeight(trailing.Layout) + ContinuousChapterGap;
            }
        }
    }

    private void PaintScrollPreviewPages(
        SKCanvas canvas,
        ChapterContent? content,
        ChapterLayout layout,
        double origin,
        double visibleHeight,
        float pageHeight)
    {
        var bottom = origin + layout.Pages.Count * pageHeight;
        if (!double.IsFinite(origin) || bottom <= 0 || origin >= visibleHeight) return;
        var firstPage = Math.Max(0, (int)Math.Floor(-origin / pageHeight) - 1);
        var lastPage = Math.Min(layout.Pages.Count - 1, firstPage + 64);
        for (var p = firstPage; p <= lastPage; p++)
        {
            var y = origin + p * pageHeight;
            if (y >= visibleHeight) break;
            var previewPage = layout.Pages[p];
            PaintLayoutPage(
                canvas,
                previewPage,
                0f,
                (float)y,
                includeTextOverlays: false,
                previewAnnotationOverlays: PreviewAnnotationOverlaysFor(previewPage, content, layout));
        }
    }

    public void SetMangaZoom(double zoom, Point? anchorInView = null)
    {
        var clamped = double.IsFinite(zoom) ? Math.Clamp(zoom, 1.0, 4.0) : 1.0;
        if (clamped <= 1.01)
        {
            ResetMangaZoom();
            return;
        }

        var w = Math.Max(1, Bounds.Width);
        var h = Math.Max(1, Bounds.Height);
        var anchor = anchorInView ?? new Point(w / 2.0, h / 2.0);
        var prevZoom = Math.Max(1.0, _mangaZoom);
        var contentX = (anchor.X + _mangaPan.X) / prevZoom;
        var contentY = (anchor.Y + _mangaPan.Y) / prevZoom;
        _mangaZoom = clamped;
        _mangaPan = ClampMangaPan(
            contentX * clamped - anchor.X,
            contentY * clamped - anchor.Y,
            clamped);
        MarkReaderPixelsDirty();
        InvalidateVisual();
        PublishMangaZoom();
    }

    public void PanMangaBy(Vector delta)
    {
        if (!CanPanManga) return;
        var next = ClampMangaPan(_mangaPan.X + delta.X, _mangaPan.Y + delta.Y, _mangaZoom);
        if (Math.Abs(next.X - _mangaPan.X) < 0.1 && Math.Abs(next.Y - _mangaPan.Y) < 0.1) return;
        _mangaPan = next;
        RememberMangaPan();
        MarkReaderPixelsDirty();
        InvalidateVisual();
    }

    public void ResetMangaZoom()
    {
        if (_mangaZoom <= 1.01 && Math.Abs(_mangaPan.X) < 0.01 && Math.Abs(_mangaPan.Y) < 0.01) return;
        _mangaZoom = 1.0;
        _mangaPan = default;
        MarkReaderPixelsDirty();
        InvalidateVisual();
        PublishMangaZoom();
    }

    private void PaintPage(SKCanvas canvas, int pageIndex, float offsetX, float offsetY)
    {
        if (_layout is null
            || _options is null
            || pageIndex < 0
            || pageIndex >= _layout.Pages.Count)
        {
            return;
        }

        PaintLayoutPage(canvas, _layout.Pages[pageIndex], offsetX, offsetY, includeTextOverlays: true);
    }

    private void PaintLayoutPage(
        SKCanvas canvas,
        LayoutPage page,
        float offsetX,
        float offsetY,
        bool includeTextOverlays,
        IReadOnlyList<TypesetAnnotationOverlay>? previewAnnotationOverlays = null)
    {
        canvas.Save();
        canvas.Translate(offsetX, offsetY);
        var manga = _settings.MangaMode;
        var cullImages = manga || UseCachedScrollRendering;
        using var imagePins = manga || page.Images.Count == 0 ? null : PinImages(page.Images
            .Where(image => !cullImages || !canvas.QuickReject(image.Rect))
            .Select(image => image.Path));
        var selectionBands = includeTextOverlays ? SelectionBandsFor(page) : null;
        var annotationOverlays = includeTextOverlays ? AnnotationOverlaysFor(page) : previewAnnotationOverlays;
        var searchBands = includeTextOverlays ? SearchBandsFor(page) : null;
        var focusedSearchBands = includeTextOverlays ? FocusedSearchBandsFor(page) : null;
        var highlightBands = includeTextOverlays ? SpeechBandsFor(page) : null;
        var resumeMarker = includeTextOverlays ? ResumeMarkerFor(page) : null;
        lock (_engineGate)
        {
            var painter = manga
                ? new TypesetPainter(Engine.Fonts, _paintTheme, imagePainter: DrawMangaImage)
                : new TypesetPainter(Engine.Fonts, _paintTheme, _paintingSpeculativeTile ? ResolveWarmTileImage : ResolveImage);
            painter.Paint(
                canvas,
                page,
                selectionBands,
                highlightBands: highlightBands,
                searchBands: searchBands,
                annotationOverlays: annotationOverlays,
                showVerticalDebugBoxes: _showVerticalDebugBoxes,
                focusedSearchBands: focusedSearchBands,
                paintBackground: false,
                resumeMarker: resumeMarker,
                cullOffscreenImages: cullImages);
        }

        canvas.Restore();
    }

    private bool DrawMangaImage(SKCanvas canvas, PlacedImage image, SKPaint paint)
    {
        // Never wait for a prefetch worker, open a file, or decode on the UI
        // thread. Completion invalidates both the page and cached scroll tiles.
        ApplyMangaImageEffects(paint);
        var crop = image.SourceCrop ?? new SKRect(0, 0, 1, 1);
        var drawn = false;
        foreach (var (band, rect) in MangaBands(image, visible: true))
        {
            if (canvas.QuickReject(rect)) continue;
            if (_mangaImages.Draw(canvas, band, rect, crop, paint)) drawn = true;
            else if (CanUseCachedScroll) _missingSpeculativeImage = true;
        }
        return drawn;
    }

    private SKImage? ResolveWarmTileImage(string path)
    {
        // The visible paths are pinned for the duration of PaintLayoutPage.
        lock (ImageCacheLock)
            if (ImageCache.TryGetValue(path, out var entry)) return entry.Image;
        _missingSpeculativeImage = true;
        return null;
    }

    private TypesetFontLibrary FontsForPainting => Engine.Fonts;

    // All callers pin their paths until they have finished painting or warming.
    // Share a decode when a fast turn overtakes prefetch without holding the
    // cache lock during file IO or making unrelated images wait.
    private static readonly Dictionary<string, Lazy<SKImage?>> PendingImageDecodes = new(StringComparer.OrdinalIgnoreCase);

    private static SKImage? ResolveImage(string path)
    {
        Lazy<SKImage?> decode;
        lock (ImageCacheLock)
        {
            if (ImageCache.TryGetValue(path, out var cached))
            {
                ImageCache[path] = (cached.Image, ++_imageCacheTick);
                return cached.Image;
            }
            if (!PendingImageDecodes.TryGetValue(path, out decode!))
                PendingImageDecodes[path] = decode = new(() => DecodeAndCacheImage(path));
        }
        try { return decode.Value; }
        finally
        {
            lock (ImageCacheLock)
                if (PendingImageDecodes.GetValueOrDefault(path) == decode)
                    PendingImageDecodes.Remove(path);
        }
    }

    private static SKImage? DecodeAndCacheImage(string path)
    {
        SKImage? image;
        try
        {
            image = DecodeImageScaled(path);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Console.WriteLine($"[Libzora] image decode failed {path}: {exception.Message}");
            return null;
        }
        if (image is null) return null;

        lock (ImageCacheLock)
        {
            ImageCache[path] = (image, ++_imageCacheTick);
            _decodedImageBytes += (long)image.Width * image.Height * 4;
            TrimImageCacheLocked();
        }
        return image;
    }

    internal static IDisposable PinImages(IEnumerable<string> paths)
    {
        var pinned = paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (pinned.Length == 0) return EmptyImagePin.Instance;

        lock (ImageCacheLock)
        {
            foreach (var path in pinned)
            {
                ImagePins.TryGetValue(path, out var count);
                ImagePins[path] = count + 1;
            }
        }
        return new ImagePin(pinned);
    }

    // Some codecs (e.g. PNG) ignore the requested subsampling dimensions.
    // Do not decode an oversized scan just to prepare an optional neighbour.
    private static bool CanWarmComicImage(string path)
    {
        using var codec = SKCodec.Create(path);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0
            || (long)codec.Info.Width * codec.Info.Height > 16_000_000) return false;
        var target = ScaledImageInfo(codec, codec.Info, ImageDecodeMaxDimension);
        return (long)target.Width * target.Height * 4 <= MobileImageBudget / 4;
    }

    private static long _decodedImageBytes;
    private const long MobileImageBudget = 64L * 1024 * 1024;

    private static void TrimImageCacheLocked()
    {
        while (ImageCache.Count > ImageCacheCapacity || OperatingSystem.IsIOS() && _decodedImageBytes > MobileImageBudget)
        {
            string? oldestKey = null;
            var oldestUse = long.MaxValue;
            foreach (var entry in ImageCache)
            {
                if (ImagePins.ContainsKey(entry.Key) || entry.Value.UsedAt >= oldestUse) continue;
                oldestUse = entry.Value.UsedAt;
                oldestKey = entry.Key;
            }
            if (oldestKey is null || !ImageCache.Remove(oldestKey, out var stale)) break;
            _decodedImageBytes -= (long)stale.Image.Width * stale.Image.Height * 4;
            stale.Image.Dispose();
        }
    }

    private sealed class ImagePin(string[] paths) : IDisposable
    {
        private string[]? _paths = paths;

        public void Dispose()
        {
            var released = Interlocked.Exchange(ref _paths, null);
            if (released is null) return;
            lock (ImageCacheLock)
            {
                foreach (var path in released)
                {
                    if (!ImagePins.TryGetValue(path, out var count)) continue;
                    if (count <= 1) ImagePins.Remove(path);
                    else ImagePins[path] = count - 1;
                }
                TrimImageCacheLocked();
            }
        }
    }

    private sealed class EmptyImagePin : IDisposable
    {
        public static readonly EmptyImagePin Instance = new();

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Decodes an illustration into an Avalonia <see cref="WriteableBitmap"/>
    /// for the desktop lightbox viewer, bounded to <paramref name="maxDimension"/>.
    /// </summary>
    public static WriteableBitmap? DecodePreviewBitmap(string path, int maxDimension = 4096)
    {
        using var bitmap = DecodeSkBitmap(path, maxDimension);
        return CreateWriteableBitmap(bitmap);
    }

    private static WriteableBitmap? CreateWriteableBitmap(SKBitmap? bitmap)
    {
        if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0) return null;

        var info = new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var output = new WriteableBitmap(
            new PixelSize(bitmap.Width, bitmap.Height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);
        using var frame = output.Lock();
        using var pixmap = bitmap.PeekPixels();
        if (pixmap is null || !pixmap.ReadPixels(info, frame.Address, frame.RowBytes, 0, 0))
        {
            output.Dispose();
            return null;
        }
        return output;
    }

    /// <summary>
    /// Decode at the size the page can actually show. A 4000px scan used to be
    /// decoded in full on the UI thread and then scaled down per frame.
    /// </summary>
    private static SKImage? DecodeImageScaled(string path)
    {
        using var bitmap = DecodeSkBitmap(path, ImageDecodeMaxDimension);
        if (bitmap is null) return null;
        // An immutable bitmap lets Skia share its pixel storage with the cached
        // image. The image keeps that storage alive after disposal of the bitmap.
        bitmap.SetImmutable();
        return SKImage.FromBitmap(bitmap);
    }

    private static SKBitmap? DecodeSkBitmap(string path, int maxDimension)
    {
        SKCodecResult scaledResult = default;
        try
        {
            using var stream = File.OpenRead(path);
            using var codec = SKCodec.Create(stream);
            if (codec is null) return null;
            var source = codec.Info;
            if (source.Width <= 0 || source.Height <= 0) return null;

            var target = ScaledImageInfo(codec, source, maxDimension);
            var bitmap = new SKBitmap(target);
            scaledResult = codec.GetPixels(target, bitmap.GetPixels());
            if (scaledResult is SKCodecResult.Success or SKCodecResult.IncompleteInput)
                return bitmap;
            bitmap.Dispose();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Console.WriteLine($"[Libzora] scaled image decode failed {path}: {exception.Message}");
            return null;
        }

        // Progressive JPEGs (and several other codecs) only support a limited
        // set of subsampled sizes. Decode at full size as a fallback, then scale
        // once in Skia rather than leaving a blank frame.
        try
        {
            using var stream = File.OpenRead(path);
            using var codec = SKCodec.Create(stream);
            if (codec is null) return null;
            var source = codec.Info;
            if (source.Width <= 0 || source.Height <= 0) return null;
            if ((long)source.Width * source.Height > 80_000_000)
            {
                Console.WriteLine($"[Libzora] image too large to decode {path}: {source.Width}x{source.Height} ({scaledResult})");
                return null;
            }

            var sourceInfo = new SKImageInfo(
                source.Width,
                source.Height,
                SKColorType.Bgra8888,
                SKAlphaType.Premul);
            using var bitmap = new SKBitmap(sourceInfo);
            var result = codec.GetPixels(sourceInfo, bitmap.GetPixels());
            if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            {
                Console.WriteLine($"[Libzora] image decode failed {path}: {result} (scaled: {scaledResult})");
                return null;
            }

            var target = FitImageInfo(source, maxDimension);
            return bitmap.Resize(
                target,
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Console.WriteLine($"[Libzora] image decode failed {path}: {exception.Message}");
            return null;
        }
    }

    private static SKImageInfo ScaledImageInfo(SKCodec codec, SKImageInfo source, int maxDimension)
    {
        var requested = FitImageInfo(source, maxDimension);
        var supported = codec.GetScaledDimensions(
            Math.Min(requested.Width / (float)source.Width, requested.Height / (float)source.Height));
        return new SKImageInfo(
            Math.Max(1, supported.Width),
            Math.Max(1, supported.Height),
            SKColorType.Bgra8888,
            SKAlphaType.Premul);
    }

    private static SKImageInfo FitImageInfo(SKImageInfo source, int maxDimension)
    {
        var scale = Math.Min(1d, maxDimension / (double)Math.Max(source.Width, source.Height));
        return new SKImageInfo(
            Math.Max(1, (int)Math.Round(source.Width * scale)),
            Math.Max(1, (int)Math.Round(source.Height * scale)),
            SKColorType.Bgra8888,
            SKAlphaType.Premul);
    }
}
