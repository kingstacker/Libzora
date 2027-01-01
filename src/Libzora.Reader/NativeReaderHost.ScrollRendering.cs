using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Libzora.Core;
using Libzora.Layout;
using SkiaSharp;

namespace Libzora;

public sealed partial class NativeReaderHost
{
    /// <summary>Opt-in for native iOS scrolling and desktop webtoons.</summary>
    public bool UseCachedScrollRendering
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (!value) RetireScrollTiles();
        }
    }
    internal bool UseCachedProseScrollRendering { get; init; }
    private bool UseScrollPaintOptimizations => UseCachedScrollRendering
        || UseCachedProseScrollRendering && IsContinuousProseScroll;
    private bool CanUseCachedScroll => UseScrollPaintOptimizations && UsesContinuousChapterScroll && _mangaZoom <= 1.01;
    private NativeReaderScrollTileCache? _scrollTiles;
    private long _scrollPaintRevision;
    private ScrollScene? _scrollRenderScene;
    private DispatcherTimer? _scrollTilePrewarmTimer;
    private int _scrollPrewarmTileIndex = int.MinValue;
    private ScrollScene? _scrollPrewarmScene;
    private bool _scrollPrewarmReady;
    private bool _paintingSpeculativeTile;
    private bool _missingSpeculativeImage;
    private double _lastTileScrollOffset;
    private readonly List<(int Index, WriteableBitmap Bitmap)> _visibleScrollTiles = new(16);
    private int _tileScrollDirection = 1;
    private const int ScrollTileHeightDip = 128;

    private sealed record ScrollScene(ChapterLayout Layout, ChapterLayout? Previous, ChapterLayout? Next,
        double PreviousOrigin, double NextOrigin, double Width, double PageHeight, double Scale,
        TypesetPaintTheme Theme, long Revision, long RunwayVersion);

    private void MarkReaderPixelsDirty()
    {
        _bitmapDirty = true;
        ++_scrollPaintRevision;
        ClearPaginatedPixels();
        ClearScrollPixels();
    }

    private void ClearScrollPixels()
    {
        _scrollTilePrewarmTimer?.Stop();
        _scrollTiles?.Clear();
        _scrollRenderScene = null;
        _scrollPrewarmTileIndex = int.MinValue;
        _scrollPrewarmScene = null;
        _scrollPrewarmReady = false;
    }

    private void RetireScrollTiles()
    {
        if (_scrollTiles is not { } retired) return;
        ClearScrollPixels();
        _scrollTiles = null;
        // On fallback or stop there may never be a next BeginDraw to free
        // retired bitmaps. Let queued draw operations consume them first.
        Dispatcher.UIThread.Post(retired.Dispose, DispatcherPriority.ApplicationIdle);
    }

    private bool TryRenderCachedScroll(DrawingContext context)
    {
        try
        {
            if (TryRenderCachedScrollCore(context)) return true;
            if (_scrollTiles is not null) RetireScrollTiles();
            return false;
        }
        catch
        {
            // Any platform-specific raster failure must degrade to the proven full-page painter.
            RetireScrollTiles();
            return false;
        }
        finally { _visibleScrollTiles.Clear(); }
    }

    private bool TryRenderCachedScrollCore(DrawingContext context)
    {
        if (!AllowRasterCache || !CanUseCachedScroll || _layout is null || _options is null
            || _disposed || Bounds.Width < 1 || Bounds.Height < 1) return false;
        if (!_settings.MangaMode && (_prosePrefetchRevision != _continuousRunwayVersion
            || _prosePrefetchSlice != (int)Math.Floor(_scrollOffset * 2 / Math.Max(1, ScrollPageHeight))))
            PrefetchVisibleImages();
        var scale = CurrentScaling;
        var pixelWidth = Math.Max(1, (int)Math.Ceiling(Bounds.Width * scale));
        var tilePixels = Math.Max(1, (int)Math.Floor(ScrollTileHeightDip * scale));
        // Desktop mouse selection invalidates the ink on every drag event.
        // Keep the single live bitmap until the selection is cleared.
        if (UseCachedProseScrollRendering && (_composePending || _selecting || _selectionStart >= 0
            || !NativeReaderScrollTileCache.FitsDesktopViewport(pixelWidth, Bounds.Height * scale, tilePixels)))
            return false;
        var tileHeight = tilePixels / scale;
        var first = (int)Math.Floor(_scrollOffset / tileHeight);
        var last = UseCachedProseScrollRendering
            ? (int)Math.Ceiling((_scrollOffset + Bounds.Height) / tileHeight) - 1
            : (int)Math.Floor((_scrollOffset + Bounds.Height - 1 / scale) / tileHeight);
        var bytes = (long)pixelWidth * (tilePixels + 2) * 4;
        if (!double.IsFinite(_scrollOffset) || last - first >= NativeReaderScrollTileCache.MaxVisibleTiles
            || bytes * (last - first + 1) > NativeReaderScrollTileCache.DefaultBudget) return false;
        var scene = new ScrollScene(_layout,
            HasPreviousContinuousPreview ? _scrollPreviousChapterPreview?.Layout : null,
            HasNextContinuousPreview ? _scrollNextChapterLayout : null,
            ContinuousPreviousChapterStartY, ContinuousNextChapterStartY,
            Bounds.Width, ScrollPageHeight, scale, _paintTheme, _scrollPaintRevision, _continuousRunwayVersion);
        // Keep the viewport plus a small reversal window, not a trail of every
        // tile visited since opening. Reserve one extra row for partial edges.
        var rows = (int)Math.Ceiling(Bounds.Height / tileHeight) + 1;
        var budget = ReadingCacheMode switch
        {
            ReaderCacheMode.Compact => Math.Min(rows * bytes, 16L * MiB),
            ReaderCacheMode.Performance => NativeReaderScrollTileCache.DefaultBudget,
            _ => Math.Min((rows + (IsWebtoonScroll ? 4 : 2)) * bytes, (UseCachedScrollRendering ? 32L : 32L) * MiB)
        };
        if (rows * bytes > budget) return false;
        _scrollTiles ??= new NativeReaderScrollTileCache();
        _scrollTiles.BeginDraw(scene, first, last, budget);
        var sameChapter = ReferenceEquals(_scrollRenderScene?.Layout, _layout);
        _scrollRenderScene = scene;
        for (var index = first; index <= last; index++)
        {
            var tile = _scrollTiles.Get(index) ?? CreateScrollTile(index, scene, pixelWidth, tilePixels);
            if (tile is null) return false;
            _visibleScrollTiles.Add((index, tile));
        }
        // The legacy whole-screen bitmap is retained until the compositor has
        // consumed any draw operation that still references it.
        if (_bitmap is { } retiredBitmap)
        {
            _bitmap = null;
            Dispatcher.UIThread.Post(retiredBitmap.Dispose, DispatcherPriority.ApplicationIdle);
        }
        using (context.PushClip(new Rect(Bounds.Size)))
        {
            foreach (var (index, tile) in _visibleScrollTiles)
            {
                var top = index * tileHeight - _scrollOffset;
                // Each texture includes one physical pixel of bleed; clip its
                // valid band so fractional scrolling never exposes a seam.
                using (context.PushClip(new Rect(0, top, Bounds.Width, tileHeight)))
                    context.DrawImage(tile, new Rect(0, top - 1 / scale, Bounds.Width, tileHeight + 2 / scale));
            }
        }
        var moved = _scrollOffset != _lastTileScrollOffset;
        if (moved && sameChapter) _tileScrollDirection = _scrollOffset > _lastTileScrollOffset ? 1 : -1;
        _lastTileScrollOffset = _scrollOffset;
        var prewarmIndex = _tileScrollDirection > 0 ? last + 1 : first - 1;
        // One speculative neighbour is painted inside a render pass (never a
        // timer callback), and only after the scroll has been quiet for a
        // while. A failed speculative tile simply remains unpainted.
        var ready = !moved && _scrollPrewarmReady && _scrollPrewarmTileIndex == prewarmIndex
            && Equals(_scrollPrewarmScene, scene);
        _scrollPrewarmTileIndex = int.MinValue;
        _scrollPrewarmScene = null;
        _scrollPrewarmReady = false;
        _scrollTilePrewarmTimer?.Stop();
        // With only enough space for visible tiles, never schedule an idle
        // redraw loop. A failed speculative draw waits for another real frame.
        if (!PowerSavingMode && !SuspendCacheWarmup && ReadingCacheMode != ReaderCacheMode.Compact
            && !_scrollTiles.Contains(prewarmIndex) && _scrollTiles.CanStore(bytes)
            && (_tileScrollDirection > 0
                ? prewarmIndex * tileHeight < MaxContinuousScrollOffset + Bounds.Height
                : (prewarmIndex + 1) * tileHeight > ContinuousPreviousRunwayStartY))
        {
            if (ready)
            {
                _paintingSpeculativeTile = true;
                try { CreateScrollTile(prewarmIndex, scene, pixelWidth, tilePixels); }
                finally { _paintingSpeculativeTile = false; }
            }
            else QueueScrollTilePrewarm(prewarmIndex, scene);
        }
        _bitmapDirty = false;
        NotifyPresentationFrameDrawn();
        return true;
    }

    private WriteableBitmap? CreateScrollTile(int index, ScrollScene scene, int pixelWidth, int tilePixels)
    {
        var bytes = (long)pixelWidth * (tilePixels + 2) * 4;
        if (_scrollTiles is null || !_scrollTiles.CanStore(bytes)) return null;
        var bitmap = new WriteableBitmap(new PixelSize(pixelWidth, tilePixels + 2),
            new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Premul);
        try
        {
            using (var frame = bitmap.Lock())
            using (var surface = SKSurface.Create(new SKImageInfo(pixelWidth, tilePixels + 2,
                       SKColorType.Bgra8888, SKAlphaType.Premul), frame.Address, frame.RowBytes))
            {
                if (surface is null) { bitmap.Dispose(); return null; }
                surface.Canvas.Clear(SKColors.Transparent);
                surface.Canvas.Scale((float)scene.Scale);
                var height = tilePixels / scene.Scale;
                _missingSpeculativeImage = false;
                PaintScrollContent(surface.Canvas, index * height - 1 / scene.Scale, height + 2 / scene.Scale);
                surface.Canvas.Flush();
            }
            if (!_missingSpeculativeImage && _scrollTiles.Store(index, bitmap, bytes)) return bitmap;
            // An asynchronous image can be cold even during a real paint. Keep
            // the rest of this frame visible but don't cache a partial tile.
            if (_missingSpeculativeImage && !_paintingSpeculativeTile)
            {
                _scrollTiles.RetireAfterDraw(bitmap);
                return bitmap;
            }
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
        bitmap.Dispose();
        return null;
    }

    /// <summary>
    /// Prewarming during a fast flick competes with the frames the finger is
    /// waiting for, so it starts only after a short quiet period.
    /// </summary>
    private void QueueScrollTilePrewarm(int index, ScrollScene scene)
    {
        if (_scrollTilePrewarmTimer is null)
        {
            _scrollTilePrewarmTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(IsWebtoonScroll ? 140 : 260)
            };
            _scrollTilePrewarmTimer.Tick += (_, _) =>
            {
                _scrollTilePrewarmTimer?.Stop();
                if (_disposed || PowerSavingMode || !CanUseCachedScroll
                    || _scrollTiles is null || _scrollPrewarmTileIndex == int.MinValue
                    || _scrollTiles.Contains(_scrollPrewarmTileIndex)) return;
                // Never allocate or paint from the timer: mark the neighbour
                // ready so the next render pass includes it, only after the
                // scroll has been quiet long enough to fire this timer.
                _scrollPrewarmReady = true;
                InvalidateVisual();
            };
        }
        _scrollPrewarmTileIndex = index;
        _scrollPrewarmScene = scene;
        _scrollTilePrewarmTimer.Start();
    }

    private byte[]? CaptureCachedScrollPage(CancellationToken token, bool preferFastJpeg = false)
    {
        token.ThrowIfCancellationRequested();
        var scale = CurrentScaling;
        var info = new SKImageInfo(Math.Max(1, (int)Math.Ceiling(Bounds.Width * scale)),
            Math.Max(1, (int)Math.Ceiling(Bounds.Height * scale)), SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var surface = SKSurface.Create(info);
        if (surface is null) return null;
        surface.Canvas.Clear(ReaderPalette.ToSkia(_palette.Page));
        surface.Canvas.Scale((float)scale);
        ReaderPaperTexture.Paint(surface.Canvas, new SKRect(0, 0, (float)Bounds.Width, (float)Bounds.Height), _palette.Page, _appearance);
        // Captures are rare (entry/close), unlike scrolling. Compose the exact
        // current coordinates once without depending on a stale viewport bitmap.
        PaintScrollContent(surface.Canvas, _scrollOffset, Bounds.Height);
        using var image = surface.Snapshot();
        using var data = preferFastJpeg
            ? image.Encode(SKEncodedImageFormat.Jpeg, 92)
            : image.Encode(SKEncodedImageFormat.Png, 90);
        token.ThrowIfCancellationRequested();
        return data?.ToArray();
    }
}
