using System.Reflection;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Libzora.Core;
using Libzora.Layout;
using SkiaSharp;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed class NativeReaderScrollTileCacheTests
{
    [Fact]
    public void HiDpiBudgetIncludesBleedAndPartiallyVisibleTiles()
    {
        Assert.True(NativeReaderScrollTileCache.FitsDesktopViewport(3200, 1800, 256));
        // Eight aligned tiles fit, but moving a single pixel requires nine.
        Assert.False(NativeReaderScrollTileCache.FitsDesktopViewport(3840, 2048, 256));
        // Exactly 32 MiB before including the two bleed rows per tile.
        Assert.False(NativeReaderScrollTileCache.FitsDesktopViewport(4096, 1792, 256));
        Assert.False(NativeReaderScrollTileCache.FitsDesktopViewport(5120, 2880, 256));
        Assert.False(NativeReaderScrollTileCache.FitsDesktopViewport(1024, 2049, 128));
    }
}

[Collection("Settings UI")]
[Trait("Category", "Slow")]
public sealed class ReaderScrollTileCacheTests(SettingsUiSession session)
{
    [Fact]
    public Task DesktopProseReusesPixelsAndMatchesOriginalAcrossSeams() => Run(async host =>
    {
        using var original = new NativeReaderHost();
        Assert.False(original.UseCachedProseScrollRendering);
        Assert.False(host.UseCachedScrollRendering);
        await Load(original, host.Source!);
        Draw(host);
        host.SeekToPixelScroll(0.75);
        Draw(host);
        Assert.True(Field<NativeReaderScrollTileCache>(host, "_scrollTiles").Contains(4));
        foreach (var offset in new[] { 0, 127, 128, 129 })
        {
            host.SeekToPixelScroll(offset);
            original.SeekToPixelScroll(offset);
            Assert.Equal(Capture(original), Capture(host));
        }
        var cache = Field<NativeReaderScrollTileCache>(host, "_scrollTiles");
        var before = cache.PaintCount;
        for (var step = 0; step < 60; step++)
        {
            host.ScrollByPixel(1);
            Draw(host);
        }
        Assert.Equal(before, cache.PaintCount);
        Assert.True(cache.HitCount >= 60);
        Assert.Null(Field<object?>(host, "_bitmap"));
        Assert.InRange(cache.Snapshot.Bytes, 1, 32L * 1024 * 1024);
    });

    [Theory]
    [InlineData(ReaderCacheMode.Compact, 5)]
    [InlineData(ReaderCacheMode.Smart, 7)]
    [InlineData(ReaderCacheMode.Performance, 24)]
    public Task ScrollHistoryFollowsViewportBudget(ReaderCacheMode mode, int expected) => Run(host =>
    {
        host.SetCacheMode(mode);
        for (var row = 0; row <= 20; row++)
        {
            host.SeekToPixelScroll(row * 128);
            Draw(host);
        }
        var cache = Field<NativeReaderScrollTileCache>(host, "_scrollTiles");
        Assert.Equal((expected, 720L * 130 * 4 * expected), cache.Snapshot);
        var anchor = host.CaptureContentPosition();
        var pixels = Capture(host);
        host.SetCacheMode(ReaderCacheMode.Compact);
        Assert.Equal(pixels, Capture(host));
        Assert.Equal(anchor, host.CaptureContentPosition());
        Assert.InRange(Field<NativeReaderScrollTileCache>(host, "_scrollTiles").Snapshot.Count, 4, 5);
        return Task.CompletedTask;
    });

    [Fact]
    public Task IdleWarmupFollowsReversalWithoutMovingProgressAndStopsOnPowerSaving() => Run(async host =>
    {
        Draw(host);
        var cache = Field<NativeReaderScrollTileCache>(host, "_scrollTiles");
        host.SeekToPixelScroll(1280);
        Draw(host);
        Assert.Equal(14, Field<int>(host, "_scrollPrewarmTileIndex"));
        host.SeekToPixelScroll(1024);
        Draw(host);
        Assert.Equal(7, Field<int>(host, "_scrollPrewarmTileIndex"));
        var position = host.CaptureContentPosition();
        for (var attempt = 0; attempt < 100 && !cache.Contains(7); attempt++)
        {
            await Task.Delay(25);
            if (Field<bool>(host, "_scrollPrewarmReady")) Draw(host);
        }
        Assert.True(cache.Contains(7));
        Assert.False(cache.Contains(14));
        Assert.Equal(position, host.CaptureContentPosition());
        var paints = cache.PaintCount;
        host.ScrollByPixel(-1);
        Draw(host);
        Assert.Equal(paints, cache.PaintCount);
        var timer = Field<DispatcherTimer>(host, "_scrollTilePrewarmTimer");
        Assert.True(timer.IsEnabled);
        host.SetPowerSavingMode(true);
        Draw(host);
        Assert.False(timer.IsEnabled);
        Assert.Equal(int.MinValue, Field<int>(host, "_scrollPrewarmTileIndex"));
        host.SetPowerSavingMode(false);
        Draw(host);
        Assert.True(timer.IsEnabled);
        host.Stop();
        Assert.False(timer.IsEnabled);
        Assert.Equal((0, 0L), cache.Snapshot);
    });

    [Fact]
    public Task SelectionAndVisualChangesDiscardTilesAndSnapshotsFollowLiveOffset() => Run(async host =>
    {
        var original = Capture(host);
        var layout = Field<ChapterLayout>(host, "_layout");
        var rect = layout.GetCharRect(0, layout.Pages[0].TextStartOffset + 2)!.Value;
        Assert.True(host.SelectWordAt(rect.MidX, rect.MidY));
        Assert.False(original.SequenceEqual(Capture(host)));
        Assert.NotNull(Field<object?>(host, "_bitmap"));
        Assert.Null(Field<object?>(host, "_scrollTiles"));
        host.ClearSelection();
        Assert.Equal(original, Capture(host));
        var cache = Field<NativeReaderScrollTileCache>(host, "_scrollTiles");
        foreach (var change in new Action[]
        {
            () => host.SetSearchHighlights([(10, 8)], null),
            () => host.SetSearchHighlights(null, null),
            () => host.SetSpeechHighlight(10, 8),
            host.ClearSpeechHighlight,
            () => host.SetAnnotations([new ReaderAnnotation { Id = Guid.NewGuid(), StartOffset = 10, EndOffset = 20 }]),
            () => host.SetAppearance(new ReaderAppearanceSettings { Theme = ReaderTheme.Ink })
        })
        {
            change();
            Assert.Equal((0, 0L), cache.Snapshot);
            Draw(host);
            Assert.True(cache.Snapshot.Count > 0);
        }
        var top = await host.CaptureVisiblePageAsync(CancellationToken.None);
        host.ScrollByPixel(100);
        var moved = await host.CaptureVisiblePageAsync(CancellationToken.None);
        Assert.NotNull(top);
        Assert.NotNull(moved);
        Assert.False(top.SequenceEqual(moved));
        Draw(host);
        Assert.Equal(moved, await host.CaptureVisiblePageAsync(CancellationToken.None));
        Assert.Same(layout, Field<ChapterLayout>(host, "_layout"));
        host.SeamlessWebtoonChapters = true;
        await host.Configure(new ReaderLayoutSettings(FlowMode: 0) { MangaMode = true }, 0, null, false, false);
        Draw(host);
        Assert.Null(Field<object?>(host, "_scrollTiles"));
        Assert.NotNull(Field<object?>(host, "_bitmap"));
    });

    private Task Run(Func<NativeReaderHost, Task> test) => session.Session.Dispatch(async () =>
    {
        var directory = Directory.CreateTempSubdirectory("libzora-scroll-");
        try
        {
            var path = Path.Combine(directory.FullName, "chapter.xhtml");
            await File.WriteAllTextAsync(path, "<html><body>" + string.Concat(Enumerable.Range(1, 100)
                .Select(i => $"<p>Morning light on the water. 第{i}段，风吹过树梢，阳光落在书页上。</p>")) + "</body></html>");
            using var host = (NativeReaderHost)new DesktopReaderHostFactory().Create(ReaderHostFormat.Epub);
            await Load(host, new Uri(path));
            await test(host);
        }
        finally { directory.Delete(recursive: true); }
        return true;
    }, CancellationToken.None);

    private static async Task Load(NativeReaderHost host, Uri chapter)
    {
        host.Measure(new Size(720, 512));
        host.Arrange(new Rect(0, 0, 720, 512));
        var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.NavigationCompleted += (_, args) => loaded.TrySetResult(args.IsSuccess);
        host.Navigate(chapter, new ReaderLayoutSettings(FlowMode: 0), false);
        Assert.True(await loaded.Task.WaitAsync(TimeSpan.FromSeconds(15)));
    }

    private static T Field<T>(NativeReaderHost host, string name) =>
        (T)typeof(NativeReaderHost).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;

    private static void Draw(NativeReaderHost host)
    {
        using var target = new RenderTargetBitmap(new PixelSize(1, 1), new Vector(96, 96));
        using var context = target.CreateDrawingContext();
        host.Render(context);
    }

    private static byte[] Capture(NativeReaderHost host)
    {
        using var target = new RenderTargetBitmap(new PixelSize(720, 512), new Vector(96, 96));
        using (var context = target.CreateDrawingContext()) host.Render(context);
        using var stream = new MemoryStream();
        target.Save(stream, PngBitmapEncoderOptions.Default);
        using var bitmap = SKBitmap.Decode(stream.ToArray());
        return bitmap.Bytes;
    }
}
