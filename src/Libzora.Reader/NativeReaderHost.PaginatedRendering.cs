using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Threading;
using Libzora.Layout;
using SkiaSharp;

namespace Libzora;

public sealed partial class NativeReaderHost
{
    private bool _useCachedPaginatedRendering;
    private NativeReaderPagePixelCache? _pagePixels;
    private DispatcherTimer? _pagePixelPrewarmTimer;
    private PagePixelScene? _pagePixelScene;
    private int _pagePixelPrewarmOrigin;
    private int _pagePixelPrewarmDirection = 1;

    /// <summary>
    /// Desktop opt-in: a byte-bounded current/adjacent prose page raster window.
    /// Mobile heads keep their existing rendering until explicitly opted in.
    /// </summary>
    public bool UseCachedPaginatedRendering
    {
        get => _useCachedPaginatedRendering;
        set
        {
            if (_useCachedPaginatedRendering == value) return;
            _useCachedPaginatedRendering = value;
            ClearPaginatedPixels();
            _bitmapDirty = true;
            InvalidateVisual();
        }
    }

    private sealed record PagePixelScene(ChapterLayout Layout, Size Size, double Scale, long Revision);

    private PagePixelScene? GetPagePixelScene(double scale) =>
        UseCachedPaginatedRendering && AllowRasterCache && !_disposed && !IsScroll && !_settings.MangaMode
        && !_composePending && _layout is { Pages.Count: > 0 } && _options is not null
        && _mangaZoom <= 1.01 && Bounds.Width >= 1 && Bounds.Height >= 1
            ? new(_layout, Bounds.Size, scale, _scrollPaintRevision)
            : null;

    private void ClearPaginatedPixels()
    {
        _pagePixels?.Clear();
        _pagePixelScene = null;
        _pagePixelPrewarmTimer?.Stop();
    }

    private void PaintCurrentPageBitmap(int pixelWidth, int pixelHeight, double scaling)
    {
        if (!TryPaintCachedPaginatedPage(pixelWidth, pixelHeight, scaling))
            PaintPageIntoBitmap(pixelWidth, pixelHeight, scaling);
    }

    private bool TryPaintCachedPaginatedPage(int pixelWidth, int pixelHeight, double scale)
    {
        var scene = GetPagePixelScene(scale);
        var bytes = (long)pixelWidth * pixelHeight * 4;
        if (scene is null || _bitmap is null || bytes > int.MaxValue) return false;
        _pagePixels ??= new NativeReaderPagePixelCache(ReadingCacheMode == Core.ReaderCacheMode.Compact ? 16 * MiB : 32 * MiB);
        if (!_pagePixels.CanStore(bytes))
        {
            ClearPaginatedPixels();
            return false;
        }
        try
        {
            _pagePixels.BeginDraw(scene, _pageIndex, PageStep);
            _pagePixelScene = scene;
            var pixels = _pagePixels.Get(_pageIndex)
                ?? CreatePaginatedPixels(_pageIndex, scene, pixelWidth, pixelHeight);
            if (pixels is null) return false;
            // Keep the proven single live bitmap for Avalonia and snapshots.
            // A warm turn copies pixels, but does not paint text or borrow fonts.
            using var frame = _bitmap.Lock();
            var rowBytes = pixelWidth * 4;
            if (frame.RowBytes == rowBytes)
                Marshal.Copy(pixels, 0, frame.Address, pixels.Length);
            else
                for (var row = 0; row < pixelHeight; ++row)
                    Marshal.Copy(pixels, row * rowBytes, IntPtr.Add(frame.Address, row * frame.RowBytes), rowBytes);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Speculative pixels are cosmetic; retain the original painter on
            // unsupported raster backends rather than breaking navigation.
            ClearPaginatedPixels();
            return false;
        }
    }

    private byte[]? CreatePaginatedPixels(int page, PagePixelScene scene, int pixelWidth, int pixelHeight)
    {
        var bytes = (long)pixelWidth * pixelHeight * 4;
        if (_pagePixels is null || !_pagePixels.CanStore(bytes) || bytes > int.MaxValue) return null;
        var pixels = new byte[(int)bytes];
        var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            using var surface = SKSurface.Create(new SKImageInfo(pixelWidth, pixelHeight,
                SKColorType.Bgra8888, SKAlphaType.Premul), pin.AddrOfPinnedObject(), pixelWidth * 4);
            if (surface is null) return null;
            PaintPageContents(surface.Canvas, page, scene.Scale);
        }
        finally
        {
            pin.Free();
        }
        return _pagePixels.Store(page, pixels) ? pixels : null;
    }

    private int? PaginatedPixelPrewarmTarget()
    {
        if (PowerSavingMode || SuspendCacheWarmup || ReadingCacheMode == Core.ReaderCacheMode.Compact
            || _pagePixelScene is not { } scene || _pagePixels is not { } cache
            || cache.Snapshot.Count == 3 || !cache.Contains(_pageIndex)
            || !Equals(scene, GetPagePixelScene(CurrentScaling))) return null;

        var direction = _pagePixelPrewarmDirection;
        var preferred = _pageIndex + direction * PageStep;
        if (CanTurn(direction) && !cache.Contains(preferred)) return preferred;

        var opposite = _pageIndex - direction * PageStep;
        if (!CanTurn(-direction) || cache.Contains(opposite)) return null;
        if (cache.Contains(preferred))
        {
            // After a seek or visual reset both neighbours may be cold. Only fill
            // the third slot if it cannot evict the preferred page.
            var frameBytes = (long)_bitmapPixelWidth * _bitmapPixelHeight * 4;
            if (!cache.CanAddWithoutEviction(frameBytes)) return null;
            // Avoid a synchronous image decode for this extra idle paint.
            var pages = scene.Layout.Pages;
            if (pages[opposite].Images.Count != 0
                || (IsSpread && opposite + 1 < pages.Count && pages[opposite + 1].Images.Count != 0)) return null;
        }
        return opposite;
    }

    private void QueuePaginatedPixelPrewarm()
    {
        // An unrelated redraw must not keep postponing or restarting prewarm.
        if (_pagePixelPrewarmTimer?.IsEnabled == true)
        {
            if (_pagePixelPrewarmOrigin == _pageIndex) return;
            _pagePixelPrewarmTimer.Stop();
        }
        if (PaginatedPixelPrewarmTarget() is null) return;
        _pagePixelPrewarmOrigin = _pageIndex;
        _pagePixelPrewarmTimer ??= CreatePaginatedPixelPrewarmTimer();
        _pagePixelPrewarmTimer.Start();
    }

    private DispatcherTimer CreatePaginatedPixelPrewarmTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle)
        {
            // Do not compete with the <=460 ms page-turn animation or fast input.
            Interval = TimeSpan.FromMilliseconds(600)
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_pageIndex != _pagePixelPrewarmOrigin || _pagePixelScene is not { } scene
                || PaginatedPixelPrewarmTarget() is not { } target) return;
            try
            {
                // One paint per idle interval. A turn cancels the second pass
                // without ever changing the live page or reading position.
                if (CreatePaginatedPixels(target, scene, _bitmapPixelWidth, _bitmapPixelHeight) is not null)
                    QueuePaginatedPixelPrewarm();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // A failed speculative page will be painted on demand.
            }
        };
        return timer;
    }
}
