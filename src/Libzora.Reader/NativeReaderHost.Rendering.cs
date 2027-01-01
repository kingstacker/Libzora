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
                    PaintLayoutPage(canvas, companion.Pages[0], secondOffset, 0f, includeTextOverlays: false,
                        previewPath: _spread?.CompanionPath);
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
        var to = Math.Min(_layout.Pages.Count - 1, UseScrollPaintOptimizations && !nearBoundary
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
                previewAnnotationOverlays: PreviewAnnotationOverlaysFor(previewPage, content, layout),
                previewPath: content?.ChapterPath);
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
        IReadOnlyList<TypesetAnnotationOverlay>? previewAnnotationOverlays = null,
        string? previewPath = null)
    {
        canvas.Save();
        canvas.Translate(offsetX, offsetY);
        var manga = _settings.MangaMode;
        var cullImages = manga || UseScrollPaintOptimizations;
        Dictionary<string, int>? requests = null;
        if (!manga && page.Images.Count > 0)
        {
            var scale = canvas.TotalMatrix.ScaleX; // includes device scale and manga zoom
            requests = new(StringComparer.OrdinalIgnoreCase);
            foreach (var image in page.Images)
            {
                if (cullImages && canvas.QuickReject(image.Rect)) continue;
                requests[image.Path] = Math.Max(requests.GetValueOrDefault(image.Path), ImageDimension(image, scale));
            }
        }
        using var imagePins = requests is null ? null : PinImages(requests.Keys);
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
                : new TypesetPainter(Engine.Fonts, _paintTheme, requests is null ? null : ResolvePlacedImage);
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

        if (manga && (includeTextOverlays || previewPath is not null))
            PaintMangaNotes(canvas, page, previewPath);
        canvas.Restore();

        SKImage? ResolvePlacedImage(string path)
        {
            if (!requests!.TryGetValue(path, out var dimension)) return null;
            var image = ResolveDecodedImage(path, dimension, DecodedImageBudget, cachedOnly: _paintingSpeculativeTile);
            if (image is null && _paintingSpeculativeTile) _missingSpeculativeImage = true;
            return image;
        }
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

    private TypesetFontLibrary FontsForPainting => Engine.Fonts;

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

    // Lightboxes and popovers decode independently of a thumbnail already
    // cached for the page. Always honour their explicit maximum dimension.
    private static SKBitmap? DecodeSkBitmap(string path, int maxDimension) =>
        DecodeBitmap(path, maxDimension, (OperatingSystem.IsIOS() ? 32L : 64L) * MiB, false, out _);

    internal static SKImageInfo FitImageInfo(SKSizeI source, int maxDimension, long maxBytes)
    {
        var pixels = Math.Max(1L, maxBytes / 4);
        var edge = Math.Clamp(maxDimension, 1L, pixels);
        var scale = Math.Min(1d, Math.Min(edge / (double)Math.Max(source.Width, source.Height),
            Math.Sqrt(pixels / ((double)source.Width * source.Height))));
        return new SKImageInfo(Math.Max(1, (int)Math.Floor(source.Width * scale)),
            Math.Max(1, (int)Math.Floor(source.Height * scale)), SKColorType.Bgra8888, SKAlphaType.Premul);
    }

    private static SKBitmap? DecodeBitmap(string path, int dimension, long maxBytes, bool neighbour, out SKSizeI source)
    {
        source = default;
        try
        {
            using var stream = File.OpenRead(path);
            using var codec = SKCodec.Create(stream);
            if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0) return null;
            source = new SKSizeI(codec.Info.Width, codec.Info.Height);
            var target = FitImageInfo(source, dimension, maxBytes);
            if (neighbour && (long)target.Width * target.Height * 4 > maxBytes / 2) return null;

            var scale = Math.Max(target.Width, target.Height) / (float)Math.Max(source.Width, source.Height);
            // JPEG subsampling is discrete. Ask for the next step up, not the
            // nearest smaller raster, so a zoomed page is never upscaled twice.
            if (codec.EncodedFormat == SKEncodedImageFormat.Jpeg) scale = MathF.Ceiling(scale * 8) / 8;
            var supported = codec.GetScaledDimensions(scale);
            if (supported.Width <= 0 || supported.Height <= 0) return null;
            var native = new SKImageInfo(supported.Width, supported.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            var full = new SKImageInfo(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            // Guard both allocations, including the first decode: PNG and some
            // other codecs report the full source even for thumbnail requests.
            var scratchBytes = neighbour ? Math.Min(maxBytes, 16L * MiB) : (OperatingSystem.IsIOS() ? 64L : 128L) * MiB;
            if ((long)native.Width * native.Height > scratchBytes / 4)
                return neighbour ? null : DecodeScanlineBands(codec, native, target);
            var bitmap = DecodeRaster(codec, native);
            if (bitmap is null && supported != source)
            {
                if ((long)full.Width * full.Height > scratchBytes / 4)
                    return neighbour ? null : DecodeScanlineBands(codec, full, target);
                bitmap = DecodeRaster(codec, full);
            }
            if (bitmap is null || bitmap.Width == target.Width && bitmap.Height == target.Height) return bitmap;
            using (bitmap)
                return bitmap.Resize(target, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    // A codec that cannot subsample may still offer sequential access. Never
    // fall back to an unbounded full raster if neither operation is supported.
    internal static SKBitmap? DecodeScanlineBands(SKCodec codec, SKImageInfo native, SKImageInfo target)
    {
        if (native.Width > 262144 || (long)native.Width * native.Height > 128L * MiB
            || codec.StartScanlineDecode(native) != SKCodecResult.Success) return null;
        var rows = Math.Min(native.Height, 4 * MiB / native.RowBytes);
        using var buffer = new SKBitmap(native.WithSize(native.Width, rows));
        using var input = buffer.PeekPixels();
        SKBitmap? bitmap = new(target);
        try
        {
            using var output = bitmap.PeekPixels();
            var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
            for (var y = 0; y < native.Height; y += rows)
            {
                var count = Math.Min(rows, native.Height - y);
                if (codec.GetScanlines(buffer.GetPixels(), count, buffer.RowBytes) != count) return null;
                var top = codec.ScanlineOrder == SKCodecScanlineOrder.BottomUp ? native.Height - y - count : y;
                var start = (int)((long)top * target.Height / native.Height);
                var end = (int)((long)(top + count) * target.Height / native.Height);
                if (end <= start) continue;
                using var from = input.ExtractSubset(new SKRectI(0, 0, native.Width, count));
                using var to = output.ExtractSubset(new SKRectI(0, start, target.Width, end));
                if (from is null || to is null || !from.ScalePixels(to, sampling)) return null;
            }
            var decoded = bitmap;
            bitmap = null;
            return decoded;
        }
        finally { bitmap?.Dispose(); }
    }

    private static SKBitmap? DecodeRaster(SKCodec codec, SKImageInfo info)
    {
        SKBitmap? bitmap = new(info);
        try
        {
            var result = codec.GetPixels(info, bitmap.GetPixels());
            if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) return null;
            var decoded = bitmap;
            bitmap = null;
            return decoded;
        }
        finally { bitmap?.Dispose(); }
    }
}
