using Avalonia;
using Avalonia.Threading;
using Libzora.Layout;
using SkiaSharp;

namespace Libzora;

public sealed partial class NativeReaderHost
{
    // A webtoon layout already divides strips at viewport boundaries. Width and
    // horizontal crop deliberately aren't part of the key: a sharper decode of
    // the same source rows can replace a preview without losing the old pixels
    // while it is in flight. Different files and vertical slices never alias.
    internal readonly record struct MangaBand(string Path, float Top, float Bottom);
    internal readonly record struct MangaRequest(MangaBand Band, int Width, int MaxPixels, bool Visible);
    private readonly record struct MangaWindow(ChapterLayout? Layout, ChapterLayout? Companion, long Runway,
        int Page, double Scale, double Zoom, double PanY, int Fit, bool PowerSaving, double ScrollOffset);

    private readonly MangaImageCache _mangaImages = new();
    private MangaWindow? _mangaWindow;
    private MangaRequest[] _mangaRequests = [];
    private long _lastMangaMotion;
    private double _lastMangaPosition;
    private bool _rapidMangaMotion;
    private int _mangaRedrawPosted;
    private Task _mangaVisibleReady = Task.CompletedTask;
    private Task _mangaWindowReady = Task.CompletedTask;

    // The first webtoon frame can immediately be followed by a full-screen
    // flick. Give nearby slices one short head start without holding the UI
    // thread, waiting for an entire album or delaying an active handoff.
    private async Task PrepareMangaFrameAsync(CancellationToken token)
    {
        if (!_settings.MangaMode || _activeHandoffDirection != 0) return;
        var cold = !_mangaVisibleReady.IsCompleted;
        if (cold || IsScroll && !_mangaWindowReady.IsCompleted)
        {
            var ready = IsScroll ? _mangaWindowReady : _mangaVisibleReady;
            await Task.WhenAny(ready, Task.Delay(cold ? 100 : 32, token));
            token.ThrowIfCancellationRequested();
        }
    }

    internal bool IsMangaImageWarm(string path) => _mangaImages.Contains(path);

    // Track a small enclosing band rather than rebuilding lists and probing GC
    // memory on every fractional scroll tick. Low power keeps exact bounds.
    private const double MangaWindowStep = 32;
    private double MangaWindowTop => PowerSavingMode ? _scrollOffset
        : Math.Floor(_scrollOffset / MangaWindowStep) * MangaWindowStep;

    private MangaWindow CurrentMangaWindow() => new(_layout, _spreadCompanionLayout, _continuousRunwayVersion,
        _pageIndex, CurrentScaling, _mangaZoom, _mangaPan.Y, _settings.MangaFitMode, PowerSavingMode,
        IsScroll ? MangaWindowTop : 0);

    private void ClearMangaImages()
    {
        if (_mangaWindow is null) return;
        _mangaWindow = null;
        _mangaRequests = [];
        _lastMangaMotion = 0;
        _rapidMangaMotion = false;
        _mangaImages.Clear();
    }

    private bool UpdateMangaMotion(double pageHeight)
    {
        var position = IsScroll ? _scrollOffset / pageHeight : _pageIndex / (double)PageStep;
        var now = Environment.TickCount64;
        var elapsed = now - _lastMangaMotion;
        if (_lastMangaMotion == 0 || position != _lastMangaPosition || _mangaWindow?.Layout != _layout)
        {
            var distance = _mangaWindow?.Layout == _layout ? Math.Abs(position - _lastMangaPosition) : 1;
            _rapidMangaMotion = _lastMangaMotion != 0 && elapsed < 400 && distance * 1000 >= 3 * elapsed;
            _lastMangaPosition = position;
            _lastMangaMotion = now;
        }
        return _rapidMangaMotion && now - _lastMangaMotion < 400;
    }

    internal static long MangaImageBudget(bool mobile, bool powerSaving, long available, bool pressure = false)
    {
        const long mib = 1024 * 1024;
        var cap = (mobile ? 48 : 96) * mib;
        if (available > 0) cap = Math.Min(cap, Math.Max(16 * mib, available / 24));
        return powerSaving || pressure ? Math.Max(12 * mib, cap / 2) : cap;
    }

    internal static int MangaPixelWidth(PlacedImage image, double scale)
    {
        var width = image.Rect.Width * scale / Math.Max(0.0001, image.SourceCrop?.Width ?? 1);
        // Bucket upward to avoid decoding for every fractional pinch change.
        return (int)Math.Clamp(Math.Ceiling(width / 64) * 64, 1, 8192);
    }

    // Width-fit can make a single logical page many screens tall. Split it
    // without changing the page count or introducing a new progress coordinate.
    private IEnumerable<(MangaBand Band, SKRect Rect)> MangaBands(PlacedImage image, bool visible)
    {
        var crop = image.SourceCrop ?? new SKRect(0, 0, 1, 1);
        var rect = image.Rect;
        var count = 1;
        var first = 0;
        var last = 0;
        if (visible && !IsScroll && _settings.MangaFitMode == 1 && rect.Height > 0)
        {
            var single = IsSpread ? SingleMangaTransform(_pageIndex) : null;
            var scale = single?.Scale ?? 1;
            var height = rect.Height * scale * MangaFit(_pageIndex).Scale;
            if (height > 1.5 * Math.Max(1, Bounds.Height))
            {
                count = (int)Math.Clamp(Math.Ceiling(height / Math.Max(1, Bounds.Height)), 2, 65536);
                var top = MangaContentPoint(default).Y;
                var bottom = MangaContentPoint(new Point(0, Bounds.Height)).Y;
                var origin = (single?.Y ?? 0) + rect.Top * scale;
                var step = rect.Height * scale / count;
                first = Math.Clamp((int)Math.Floor((top - origin - 1) / step), 0, count - 1);
                last = Math.Clamp((int)Math.Floor((bottom - origin + 1) / step), first, count - 1);
            }
        }
        for (var i = first; i <= last; i++)
        {
            var a = i / (float)count;
            var b = (i + 1) / (float)count;
            var band = new MangaBand(image.Path, Math.Clamp(crop.Top + a * crop.Height, 0, 1),
                Math.Clamp(crop.Top + b * crop.Height, 0, 1));
            if (band.Bottom > band.Top)
                yield return (band, new SKRect(rect.Left, rect.Top + a * rect.Height, rect.Right, rect.Top + b * rect.Height));
        }
    }

    private void QueueMangaImages(List<PlacedImage> panels, int visibleCount, bool rapid)
    {
        var window = CurrentMangaWindow();
        var memory = GC.GetGCMemoryInfo();
        var pressure = memory.HighMemoryLoadThresholdBytes > 0
            && memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes * 0.9;
        var budget = Math.Min(ImageBudget(ReadingCacheMode, true, OperatingSystem.IsIOS()),
            MangaImageBudget(OperatingSystem.IsIOS(), PowerSavingMode, memory.TotalAvailableMemoryBytes, pressure));
        var single = IsSpread ? SingleMangaTransform(_pageIndex) : null;
        var scale = window.Scale * window.Zoom * MangaFit(_pageIndex).Scale * (single?.Scale ?? 1);
        var requests = new List<MangaRequest>();
        var seen = new HashSet<MangaBand>();
        var visibleBands = 0;
        for (var i = 0; i < panels.Count; ++i)
        {
            var panel = panels[i];
            var visible = i < visibleCount;
            var width = MangaPixelWidth(panel, visible ? scale : window.Scale);
            if (!visible && rapid) width = Math.Min(width, 640);
            foreach (var (band, _) in MangaBands(panel, visible))
            {
                if (!seen.Add(band)) continue;
                requests.Add(new(band, width, 0, visible));
                if (visible) visibleBands++;
            }
        }
        for (var i = 0; i < requests.Count; i++)
        {
            var pixels = budget / 4 / (requests[i].Visible ? Math.Max(1, visibleBands) : 4);
            requests[i] = requests[i] with { MaxPixels = (int)Math.Min(pixels, NativeReaderImageDecoder.MaximumPixels) };
        }
        _mangaWindow = window;
        if (_mangaRequests.SequenceEqual(requests) && _imagePrefetchCancellation is not null) return;
        CancelImagePrefetch();
        _mangaRequests = requests.ToArray();
        _mangaImages.SetWindow(requests.Where(r => r.Visible).Select(r => r.Band), budget);
        _mangaVisibleReady = _mangaWindowReady = Task.CompletedTask;
        if (requests.Count == 0) return;
        _imagePrefetchCancellation = new CancellationTokenSource();
        var token = _imagePrefetchCancellation.Token;
        var preview = rapid && !PowerSavingMode;
        var visibleReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (requests.Take(visibleBands).All(_mangaImages.Ready)) visibleReady.TrySetResult();
        _mangaVisibleReady = visibleReady.Task;
        _mangaWindowReady = Task.Run(async () =>
        {
            var acquired = false;
            try
            {
                await _imagePrefetchGate.WaitAsync(token).ConfigureAwait(false);
                acquired = true;
                // Give a fast turn a cheap JPEG first. PNG inflation is not
                // cheaper at low resolution, so never inflate a cold PNG twice.
                if (preview)
                    foreach (var request in requests.Take(visibleBands))
                    {
                        var ext = Path.GetExtension(request.Band.Path);
                        if (request.Width > 768 && (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)))
                            DecodeMangaImage(request with { Width = 512 }, token);
                    }
                foreach (var request in requests.Take(visibleBands)) DecodeMangaImage(request, token);
                visibleReady.TrySetResult();
                foreach (var request in requests.Skip(visibleBands)) DecodeMangaImage(request, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                visibleReady.TrySetResult();
                if (acquired) _imagePrefetchGate.Release();
            }
        });
    }

    private bool DecodeMangaImage(MangaRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_mangaImages.Ready(request)) return true;
        var band = request.Band;
        using var bitmap = NativeReaderImageDecoder.DecodeBand(band.Path, band.Top, band.Bottom,
            request.Width, request.MaxPixels, token, out var range);
        token.ThrowIfCancellationRequested();
        if (bitmap is null) return false;
        bitmap.SetImmutable();
        var image = SKImage.FromBitmap(bitmap);
        if (image is null) return false;
        if (!_mangaImages.Publish(request, range, image, token)) return false;
        if (request.Visible && Interlocked.Exchange(ref _mangaRedrawPosted, 1) == 0)
            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _mangaRedrawPosted, 0);
                if (_disposed || !_settings.MangaMode || _mangaWindow is null) return;
                MarkReaderPixelsDirty();
                InvalidateVisual();
            }, DispatcherPriority.Render);
        return true;
    }

    private bool WarmMangaChapter(PlacedImage image, double scale, CancellationToken token)
    {
        var crop = image.SourceCrop ?? new SKRect(0, 0, 1, 1);
        var band = new MangaBand(image.Path, Math.Clamp(crop.Top, 0, 1), Math.Clamp(crop.Bottom, 0, 1));
        var request = new MangaRequest(band, MangaPixelWidth(image, scale), 3_000_000, false);
        return DecodeMangaImage(request, token);
    }

    // Cache mutations and drawing are synchronized, never decoding or disk IO.
    // The host owns this cache; no primitive here changes the prose image LRU.
    internal sealed class MangaImageCache
    {
        private sealed class Entry(SKImage image, SKRect range, MangaRequest request, long tick)
        {
            public readonly SKImage Image = image;
            public readonly SKRect Range = range;
            public readonly long Bytes = (long)image.Width * image.Height * 4;
            public readonly MangaRequest Request = request;
            public long LastUsed = tick;
        }

        private readonly Dictionary<MangaBand, Entry> _entries = [];
        private HashSet<MangaBand> _visible = [];
        private long _bytes, _tick;
        private long _budget = 12 * 1024 * 1024;

        public bool Contains(string path)
        {
            lock (_entries) return _entries.Keys.Any(band => band.Path == path);
        }

        public void Clear()
        {
            lock (_entries)
            {
                foreach (var entry in _entries.Values) entry.Image.Dispose();
                _entries.Clear();
                _visible.Clear();
                _bytes = 0;
            }
        }

        public void SetWindow(IEnumerable<MangaBand> visible, long budget)
        {
            lock (_entries)
            {
                _visible = visible.ToHashSet();
                _budget = budget;
                Trim();
            }
        }

        public bool Ready(MangaRequest request)
        {
            lock (_entries)
                return _entries.TryGetValue(request.Band, out var cached)
                    && (!request.Visible || cached.Bytes <= 4L * request.MaxPixels)
                    && (cached.Image.Width >= request.Width || cached.Request.Width >= request.Width
                        && cached.Request.MaxPixels >= request.MaxPixels);
        }

        public bool Publish(MangaRequest request, SKRect range, SKImage image, CancellationToken token)
        {
            lock (_entries)
            {
                var band = request.Band;
                if (token.IsCancellationRequested || _entries.TryGetValue(band, out var old)
                    && old.Image.Width >= image.Width && (!request.Visible || old.Bytes <= 4L * request.MaxPixels))
                {
                    image.Dispose();
                    return !token.IsCancellationRequested;
                }
                Remove(band);
                var entry = new Entry(image, range, request, ++_tick);
                _entries.Add(band, entry);
                _bytes += entry.Bytes;
                Trim();
                return _entries.ContainsKey(band);
            }
        }

        private void Trim()
        {
            while (_bytes > _budget || _entries.Count > 48)
            {
                MangaBand? oldest = null;
                var tick = long.MaxValue;
                foreach (var (band, entry) in _entries)
                    if (!_visible.Contains(band) && entry.LastUsed < tick)
                    {
                        oldest = band;
                        tick = entry.LastUsed;
                    }
                if (oldest is null) break;
                Remove(oldest.Value);
            }
        }

        private void Remove(MangaBand key)
        {
            if (!_entries.Remove(key, out var entry)) return;
            _bytes -= entry.Bytes;
            entry.Image.Dispose();
        }

        public bool Draw(SKCanvas canvas, MangaBand band, SKRect target, SKRect crop, SKPaint paint)
        {
            lock (_entries)
            {
                if (!_entries.TryGetValue(band, out var entry)) return false;
                entry.LastUsed = ++_tick;
                var image = entry.Image;
                var src = new SKRect(crop.Left * image.Width, (band.Top - entry.Range.Top) / entry.Range.Height * image.Height,
                    crop.Right * image.Width, (band.Bottom - entry.Range.Top) / entry.Range.Height * image.Height);
                canvas.DrawImage(image, src, target, new SKSamplingOptions(SKFilterMode.Linear), paint);
                return true;
            }
        }
    }
}
