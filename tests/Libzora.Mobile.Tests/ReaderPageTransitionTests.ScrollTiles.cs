using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Libzora.Core;
using SkiaSharp;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed partial class ReaderPageTransitionTests
{
    [Fact]
    public Task MemoryTrimAndBackgroundResumePreserveVisibleTextAndInk() => session.Session.Dispatch<bool>(async () =>
    {
        await using var fixture = await ScrollFixture.Create([120, 40, 28]);
        var host = fixture.Host;
        host.SeekToPixelScroll(450);
        host.SetSearchHighlights([(680, 5)], null);
        var position = host.CaptureContentPosition();
        var original = CaptureHost(host);
        Assert.NotNull(GetField<object?>(host, "_scrollTiles"));
        fixture.Reader.TrimReaderCaches(backgrounded: true);
        Assert.Null(GetField<object?>(host, "_scrollTiles"));
        Assert.Null(GetField<object?>(host, "_bitmap"));
        fixture.Reader.Resume();
        Assert.Equal(original, CaptureHost(host));
        fixture.Reader.TrimReaderCaches(backgrounded: false);
        Assert.Null(GetField<object?>(host, "_scrollTiles"));
        Assert.Equal(original, CaptureHost(host));
        Assert.Equal(int.MinValue, GetField<int>(host, "_scrollPrewarmTileIndex"));
        Assert.Equal(position, host.CaptureContentPosition());
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task WarmScrollMovesCachedPixelsWithoutRepaintingText() => session.Session.Dispatch(async () =>
    {
        await using var fixture = await ScrollFixture.Create([300, 300, 28]);
        fixture.Host.SeekToPixelScroll(20);
        await Render();
        DrawHost(fixture.Host);
        await WaitForNeighbourAsync(fixture.Host);
        var tiles = GetField<object>(fixture.Host, "_scrollTiles");
        var before = TileCounter(tiles, "PaintCount");
        // Best of several trials keeps wall-clock noise from a loaded test host
        // from deciding a micro-benchmark whose margins are small.
        var cachedMilliseconds = double.MaxValue;
        for (var trial = 0; trial < 3; trial++)
        {
            fixture.Host.SeekToPixelScroll(20);
            DrawHost(fixture.Host);
            var clock = Stopwatch.StartNew();
            for (var step = 0; step < 60; step++)
            {
                fixture.Host.ScrollByPixel(1);
                DrawHost(fixture.Host);
            }
            cachedMilliseconds = Math.Min(cachedMilliseconds, clock.Elapsed.TotalMilliseconds);
        }
        Assert.Equal(before, TileCounter(tiles, "PaintCount"));
        Assert.True(TileCounter(tiles, "HitCount") >= 60);
        Assert.Null(GetField<object?>(fixture.Host, "_bitmap"));
        fixture.Host.UseCachedScrollRendering = false;
        var legacyMilliseconds = double.MaxValue;
        for (var trial = 0; trial < 3; trial++)
        {
            fixture.Host.SeekToPixelScroll(20);
            DrawHost(fixture.Host);
            var clock = Stopwatch.StartNew();
            for (var step = 0; step < 60; step++)
            {
                fixture.Host.ScrollByPixel(1);
                DrawHost(fixture.Host);
            }
            legacyMilliseconds = Math.Min(legacyMilliseconds, clock.Elapsed.TotalMilliseconds);
        }
        output.WriteLine($"60-frame warm scroll (best of 3): tile renderer {cachedMilliseconds:F2} ms, legacy raster renderer {legacyMilliseconds:F2} ms; 0 tile repaints.");
        Assert.True(cachedMilliseconds < legacyMilliseconds,
            $"Cached scrolling must beat repainting text on every frame ({cachedMilliseconds:F2} ms vs {legacyMilliseconds:F2} ms).");
    }, CancellationToken.None);

    [Fact]
    public Task CachedTilesMatchTheLegacyPainterAcrossTileSeams() => session.Session.Dispatch(async () =>
    {
        await using var fixture = await ScrollFixture.Create([28, 40, 28]);
        foreach (var offset in new[] { 0d, 70d, 255d, 256d, 257d })
        {
            fixture.Host.SeekToPixelScroll(offset);
            fixture.Host.UseCachedScrollRendering = false;
            var legacy = CaptureHost(fixture.Host);
            fixture.Host.UseCachedScrollRendering = true;
            var cached = CaptureHost(fixture.Host);
            Assert.Equal(legacy, cached);
        }
    }, CancellationToken.None);

    [Fact]
    public Task ThemeAndHighlightChangesInvalidateWarmTilesAndSnapshotUsesCurrentPixels() => session.Session.Dispatch(async () =>
    {
        await using var fixture = await ScrollFixture.Create([28, 40, 28]);
        DrawHost(fixture.Host);
        var tiles = GetField<object>(fixture.Host, "_scrollTiles");
        var before = TileCounter(tiles, "PaintCount");
        fixture.Host.SetSpeechHighlight(10, 20);
        DrawHost(fixture.Host);
        Assert.True(TileCounter(tiles, "PaintCount") > before);
        before = TileCounter(tiles, "PaintCount");
        fixture.Host.ClearSpeechHighlight();
        DrawHost(fixture.Host);
        Assert.True(TileCounter(tiles, "PaintCount") > before);
        before = TileCounter(tiles, "PaintCount");
        fixture.Host.SetAppearance(new ReaderAppearanceSettings { Theme = ReaderTheme.Ink });
        DrawHost(fixture.Host);
        Assert.True(TileCounter(tiles, "PaintCount") > before);
        var top = await fixture.Host.CaptureVisiblePageAsync(CancellationToken.None);
        fixture.Host.ScrollByPixel(100);
        var moved = await fixture.Host.CaptureVisiblePageAsync(CancellationToken.None);
        Assert.NotNull(top);
        Assert.NotNull(moved);
        Assert.False(top.SequenceEqual(moved));
    }, CancellationToken.None);

    [Fact]
    public Task LongChapterScrollKeepsTileMemoryBounded() => session.Session.Dispatch(async () =>
    {
        await using var fixture = await ScrollFixture.Create([300, 300, 28]);
        var maximum = fixture.Host.GetScrollState().ScrollHeight - fixture.Host.Bounds.Height;
        for (var position = 0d; position < maximum; position += 200)
        {
            fixture.Host.SeekToPixelScroll(position);
            DrawHost(fixture.Host);
            var cache = GetField<object>(fixture.Host, "_scrollTiles");
            var snapshot = cache.GetType().GetProperty("Snapshot", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cache)!;
            var bytes = (long)snapshot.GetType().GetField("Item2")!.GetValue(snapshot)!;
            Assert.InRange(bytes, 1, 32L * 1024 * 1024);
        }
    }, CancellationToken.None);

    [Fact]
    public Task WebtoonWarmScrollMovesCachedPixelsWithoutRepainting() => session.Session.Dispatch(async () =>
    {
        await using var fixture = await ScrollFixture.Create([1320, 1510, 1770], webtoon: true);
        fixture.Host.SeekToPixelScroll(20);
        await Render();
        DrawHost(fixture.Host);
        await WaitForNeighbourAsync(fixture.Host);
        var tiles = GetField<object>(fixture.Host, "_scrollTiles");
        var before = TileCounter(tiles, "PaintCount");
        var cachedMilliseconds = double.MaxValue;
        for (var trial = 0; trial < 3; trial++)
        {
            fixture.Host.SeekToPixelScroll(20);
            DrawHost(fixture.Host);
            var clock = Stopwatch.StartNew();
            for (var step = 0; step < 60; step++)
            {
                fixture.Host.ScrollByPixel(1);
                DrawHost(fixture.Host);
            }
            cachedMilliseconds = Math.Min(cachedMilliseconds, clock.Elapsed.TotalMilliseconds);
        }
        Assert.Equal(before, TileCounter(tiles, "PaintCount"));
        Assert.True(TileCounter(tiles, "HitCount") >= 60);
        Assert.Null(GetField<object?>(fixture.Host, "_bitmap"));
        fixture.Host.UseCachedScrollRendering = false;
        var legacyMilliseconds = double.MaxValue;
        for (var trial = 0; trial < 3; trial++)
        {
            fixture.Host.SeekToPixelScroll(20);
            DrawHost(fixture.Host);
            var clock = Stopwatch.StartNew();
            for (var step = 0; step < 60; step++)
            {
                fixture.Host.ScrollByPixel(1);
                DrawHost(fixture.Host);
            }
            legacyMilliseconds = Math.Min(legacyMilliseconds, clock.Elapsed.TotalMilliseconds);
        }
        output.WriteLine($"60-frame webtoon warm scroll (best of 3): tile renderer {cachedMilliseconds:F2} ms, legacy raster renderer {legacyMilliseconds:F2} ms; 0 tile repaints.");
        Assert.True(cachedMilliseconds < legacyMilliseconds,
            $"Cached webtoon scrolling must beat repainting on every frame ({cachedMilliseconds:F2} ms vs {legacyMilliseconds:F2} ms).");
    }, CancellationToken.None);

    [Fact]
    public Task WebtoonCachedTilesMatchLegacyAcrossSeamsAndZoomFallback() => session.Session.Dispatch(async () =>
    {
        await using var fixture = await ScrollFixture.Create([1320, 1510, 1770], webtoon: true);
        foreach (var offset in new[] { 0d, 255d, 256d, 257d, fixture.NextStart - 400d })
        {
            fixture.Host.SeekToPixelScroll(offset);
            fixture.Host.UseCachedScrollRendering = false;
            var legacy = CaptureHost(fixture.Host);
            fixture.Host.UseCachedScrollRendering = true;
            var cached = CaptureHost(fixture.Host);
            Assert.Equal(legacy, cached);
        }
        fixture.Host.SetMangaZoom(2.0);
        DrawHost(fixture.Host);
        Assert.NotNull(GetField<object?>(fixture.Host, "_bitmap"));
        fixture.Host.ResetMangaZoom();
        DrawHost(fixture.Host);
        Assert.Null(GetField<object?>(fixture.Host, "_bitmap"));
    }, CancellationToken.None);

    private static long TileCounter(object cache, string name) =>
        (long)cache.GetType().GetProperty(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cache)!;

    [Fact]
    public Task VisibleOnlyBudgetDoesNotScheduleAnEndlessPrewarm() => session.Session.Dispatch(async () =>
    {
        await using var fixture = await ScrollFixture.Create([300, 300, 28]);
        var host = fixture.Host;
        DrawHost(host);
        var original = GetField<object>(host, "_scrollTiles");
        var type = original.GetType();
        var snapshot = type.GetProperty("Snapshot", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var empty = Activator.CreateInstance(type, 32L * 1024 * 1024)!;
        SetField(host, "_scrollTiles", empty);
        try
        {
            DrawHost(host);
            var (_, bytes) = ((int, long))snapshot.GetValue(empty)!;
            Assert.True(bytes > 0);
            var visibleOnly = Activator.CreateInstance(type, bytes)!;
            SetField(host, "_scrollTiles", visibleOnly);
            DrawHost(host);
            Assert.Null(GetField<object?>(host, "_bitmap"));
            Assert.Equal(int.MinValue, GetField<int>(host, "_scrollPrewarmTileIndex"));
            Assert.False(GetField<Avalonia.Threading.DispatcherTimer>(host, "_scrollTilePrewarmTimer").IsEnabled);
        }
        finally
        {
            ((IDisposable)original).Dispose();
            if (!ReferenceEquals(empty, GetField<object>(host, "_scrollTiles"))) ((IDisposable)empty).Dispose();
        }
    }, CancellationToken.None);

    private static async Task WaitForNeighbourAsync(NativeReaderHost host)
    {
        // Wait for actual prewarming instead of assuming a timer has fired.
        await WaitUntil(() =>
        {
            if (GetField<bool>(host, "_scrollPrewarmReady")) DrawHost(host);
            return GetField<int>(host, "_scrollPrewarmTileIndex") == int.MinValue;
        });
    }

    private static void DrawHost(NativeReaderHost host)
    {
        // DrawingGroup's recording context cannot draw cached bitmaps in
        // Avalonia 12. Render through the real Skia-backed target instead.
        using var target = new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(host.Bounds.Width),
            (int)Math.Ceiling(host.Bounds.Height)), new Vector(96, 96));
        target.Render(host);
    }

    private static byte[] CaptureHost(NativeReaderHost host)
    {
        using var target = new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(host.Bounds.Width),
            (int)Math.Ceiling(host.Bounds.Height)), new Vector(96, 96));
        target.Render(host);
        using var stream = new MemoryStream();
        target.Save(stream, PngBitmapEncoderOptions.Default);
        using var bitmap = SKBitmap.Decode(stream.ToArray());
        return bitmap.Bytes;
    }
}
