using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using SkiaSharp;

namespace Libzora;

public sealed partial class NativeReaderHost
{
    public event Action<double>? MangaZoomChanged;
    public event Action<bool>? AutoScrollChanged;
    public event Action<bool>? MangaAutoScrollChanged;
    public bool IsAutoScrolling => _autoScrollActive;
    public bool IsMangaAutoScrolling => _autoScrollActive && _settings.MangaMode;
    public bool CanContinueAutoScrollPastEnd { get; set; }
    private bool _autoScrollActive;
    private long _autoScrollGeneration;
    private DispatcherTimer? _autoScrollTimer;
    private long _autoScrollTick;
    private long _autoScrollLastFrameTick;
    private long _autoScrollEdgeSince;

    // Fit is a display transform, independent of manual zoom. It never changes
    // page count or turns an especially tall image into multiple logical pages.
    private readonly record struct MangaFrame(double Scale, double Left, double Top, double ExtraX, double ExtraY)
    {
        public static readonly MangaFrame Identity = new(1, 0, 0, 0, 0);
    }

    private MangaFrame MangaFit(int index)
    {
        if (!_settings.MangaMode || IsScroll || _settings.MangaFitMode is not (1 or 2)
            || _layout is null || (uint)index >= (uint)_layout.Pages.Count
            || _layout.Pages[index].Images is not { Count: 1 } images) return MangaFrame.Identity;
        var rect = MangaSpreadBounds(index) ?? images[0].Rect;
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 1 || h < 1 || rect.Width <= 0 || rect.Height <= 0) return MangaFrame.Identity;
        double width = rect.Width, height = rect.Height;
        var scale = _settings.MangaFitMode == 1 ? w / width : h / height;
        if (!double.IsFinite(scale) || scale <= 1.0001) return MangaFrame.Identity;
        var extraX = Math.Max(0, width * scale - w);
        var extraY = Math.Max(0, height * scale - h);
        return new(scale, rect.Left * scale, rect.Top * scale, extraX, extraY);
    }

    public bool CanPanManga => _settings.MangaMode && (_mangaZoom > 1.01 || MangaFit(_pageIndex).Scale > 1);

    private void ApplyMangaViewport(SKCanvas canvas, int index)
    {
        var fit = MangaFit(index);
        if (fit.Scale == 1 && _mangaZoom <= 1.01) return;
        var pan = index == _pageIndex ? ClampMangaPan(_mangaPan.X, _mangaPan.Y, _mangaZoom) : default;
        canvas.Translate(-(float)pan.X, -(float)pan.Y);
        canvas.Scale((float)_mangaZoom);
        canvas.Translate(-(float)fit.Left, -(float)fit.Top);
        canvas.Scale((float)fit.Scale);
    }

    private Point MangaContentPoint(Point point)
    {
        var fit = MangaFit(_pageIndex);
        var pan = ClampMangaPan(_mangaPan.X, _mangaPan.Y, _mangaZoom);
        return new(((point.X + pan.X) / _mangaZoom + fit.Left) / fit.Scale,
            ((point.Y + pan.Y) / _mangaZoom + fit.Top) / fit.Scale);
    }

    private Point ClampMangaPan(double x, double y, double zoom)
    {
        var fit = MangaFit(_pageIndex);
        var maxX = Math.Max(0, (Bounds.Width + fit.ExtraX) * zoom - Bounds.Width);
        var maxY = Math.Max(0, (Bounds.Height + fit.ExtraY) * zoom - Bounds.Height);
        return new(Math.Clamp(x, 0, maxX), Math.Clamp(y, 0, maxY));
    }

    private void RestoreMangaZoom()
    {
        _mangaZoom = _settings.MangaMode && double.IsFinite(_settings.MangaZoom)
            ? Math.Clamp(_settings.MangaZoom, 1, 4) : 1;
        if (_mangaZoom <= 1.01) _mangaZoom = 1;
        ResetMangaPan();
        if (!IsScroll || (_settings.MangaMode && _mangaZoom > 1)) SetAutoScroll(false);
    }

    private void ResetMangaPan()
    {
        _mangaPan = new(Math.Max(0, Bounds.Width * (_mangaZoom - 1) / 2), 0);
    }

    // Capture the source-row coordinate while the old viewport is still known.
    // Retain it when a whole-page view temporarily makes panning unnecessary.
    private void RememberMangaPan()
    {
        if (IsScroll || _layout is null || (uint)_pageIndex >= (uint)_layout.Pages.Count
            || _layout.Pages[_pageIndex].Images is not { Count: 1 } images
            || images[0].SourceImageIndex is not { } source) return;
        var image = images[0];
        var top = MangaContentPoint(default).Y;
        if (SingleMangaTransform(_pageIndex) is { } single) top = (top - single.Y) / single.Scale;
        var within = Math.Clamp((top - image.Rect.Top) / Math.Max(0.001, image.Rect.Height), 0, 1);
        var fraction = (image.SourceCrop?.Top ?? 0) + within * (image.SourceCrop?.Height ?? 1);
        _viewportReadingAnchor = new(-1, _pageIndex, 0, 0, source, Math.Clamp(fraction, 0, 1));
        RememberViewportReadingPosition();
    }

    private void RestoreMangaPan(Libzora.Layout.PlacedImage image, double fraction)
    {
        var fit = MangaFit(_pageIndex);
        var y = ImageAnchorY(image, fraction);
        if (SingleMangaTransform(_pageIndex) is { } single) y = y * single.Scale + single.Y;
        _mangaPan = ClampMangaPan(_mangaPan.X, (y * fit.Scale - fit.Top) * _mangaZoom, _mangaZoom);
    }

    private void PublishMangaZoom()
    {
        SetAutoScroll(false);
        _settings = _settings with { MangaZoom = _mangaZoom };
        RememberMangaPan();
        Emit(new { type = "mangaZoom", zoom = _mangaZoom });
        MangaZoomChanged?.Invoke(_mangaZoom);
    }

    private void ApplyMangaImageEffects(SKPaint paint)
    {
        if (!_settings.MangaMode) return;
        var contrast = Math.Clamp(_settings.MangaContrast, 50, 150) / 100f;
        if (contrast != 1)
        {
            var shift = (1 - contrast) * 0.5f;
            using var filter = SKColorFilter.CreateColorMatrix(new float[] {
                contrast, 0, 0, 0, shift, 0, contrast, 0, 0, shift,
                0, 0, contrast, 0, shift, 0, 0, 0, 1, 0 });
            using var dim = paint.ColorFilter;
            using var combined = dim is null ? null : SKColorFilter.CreateCompose(dim, filter);
            paint.ColorFilter = combined ?? filter;
        }
        var s = Math.Clamp(_settings.MangaSharpness, 0, 100) / 400f;
        if (s <= 0) return;
        using var sharpen = SKImageFilter.CreateMatrixConvolution(new SKSizeI(3, 3),
            new float[] { 0, -s, 0, -s, 1 + 4 * s, -s, 0, -s, 0 }, 1, 0,
            new SKPointI(1, 1), SKShaderTileMode.Clamp, false);
        paint.ImageFilter = sharpen;
    }

    // A timer belongs to a live reading session, never to saved book settings.
    public void SetMangaAutoScroll(bool enabled) => SetAutoScroll(enabled && _settings.MangaMode);

    public void SetAutoScroll(bool enabled)
    {
        enabled &= !_disposed && IsScroll && (!_settings.MangaMode || _mangaZoom <= 1.01);
        if (enabled == _autoScrollActive) return;
        var generation = ++_autoScrollGeneration;
        _autoScrollActive = enabled;
        if (enabled)
        {
            var now = Stopwatch.GetTimestamp();
            _autoScrollTick = now;
            _autoScrollEdgeSince = 0;
            var topLevel = TopLevel.GetTopLevel(this);
            _autoScrollLastFrameTick = topLevel is not null ? now : 0;
            void OnFrame(TimeSpan _)
            {
                if (generation != _autoScrollGeneration || _disposed || !_autoScrollActive) return;
                _autoScrollLastFrameTick = Stopwatch.GetTimestamp();
                AdvanceAutoScroll();
                if (generation == _autoScrollGeneration && _autoScrollActive)
                    topLevel?.RequestAnimationFrame(OnFrame);
            }
            _autoScrollTimer ??= new DispatcherTimer(DispatcherPriority.Render);
            _autoScrollTimer.Stop();
            _autoScrollTimer.Interval = TimeSpan.FromMilliseconds(topLevel is not null ? 32 : 16);
            _autoScrollTimer.Tick -= OnAutoScrollTimer;
            _autoScrollTimer.Tick += OnAutoScrollTimer;
            _autoScrollTimer.Start();
            topLevel?.RequestAnimationFrame(OnFrame);
        }
        else if (_autoScrollTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= OnAutoScrollTimer;
            _autoScrollTimer = null;
            _autoScrollLastFrameTick = 0;
        }
        AutoScrollChanged?.Invoke(enabled);
        MangaAutoScrollChanged?.Invoke(enabled && _settings.MangaMode);
    }

    private void OnAutoScrollTimer(object? sender, EventArgs args)
    {
        if (!_autoScrollActive) return;
        if (_autoScrollLastFrameTick > 0
            && Stopwatch.GetElapsedTime(_autoScrollLastFrameTick, Stopwatch.GetTimestamp()).TotalSeconds < 0.050)
            return;
        AdvanceAutoScroll();
    }

    private void AdvanceAutoScroll()
    {
        if (!_autoScrollActive) return;
        if (_disposed || !IsEffectivelyVisible || !IsScroll || _pointerDown
            || (_settings.MangaMode && _mangaZoom > 1.01))
        {
            SetAutoScroll(false);
            return;
        }
        var now = Stopwatch.GetTimestamp();
        var seconds = Math.Min(0.1, Stopwatch.GetElapsedTime(_autoScrollTick, now).TotalSeconds);
        _autoScrollTick = now;
        if (_composePending || IsContinuousScrollHandoffPending || _layout is null) return;
        var atEnd = _layout.IsComplete && !HasNextContinuousPreview && _scrollOffset >= MaxScrollOffset - 0.01;
        if (!atEnd) _autoScrollEdgeSince = 0;
        else if ((string.IsNullOrEmpty(_scrollNextChapterPath) && !CanContinueAutoScrollPastEnd)
            || (_autoScrollEdgeSince != 0 && Stopwatch.GetElapsedTime(_autoScrollEdgeSince, now).TotalSeconds > 2))
        {
            SetAutoScroll(false);
            return;
        }
        else if (_autoScrollEdgeSince != 0) return;
        else _autoScrollEdgeSince = now;
        var configuredSpeed = _settings.MangaMode ? _settings.MangaAutoScrollSpeed : _settings.AutoScrollSpeed;
        ScrollByPixelCore(seconds * Math.Clamp(configuredSpeed, 10, 200), userInitiated: true);
    }
}
