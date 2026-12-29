using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed partial class ReaderPageTransitionTests
{
    [Fact]
    public void ImageLookaheadPrioritizesTravelDirectionAndBothPagesOfASpread()
    {
        Assert.Equal(new[] { 9, 8, 11 }, NativeReaderHost.ImageLookaheadPages(10, 1, -1, true));
        Assert.Equal(new[] { 11, 12, 9 }, NativeReaderHost.ImageLookaheadPages(10, 1, 1, true));
        Assert.Equal(new[] { 8, 9 }, NativeReaderHost.ImageLookaheadPages(10, 2, -1, false));
        Assert.Equal(new[] { 12, 13 }, NativeReaderHost.ImageLookaheadPages(10, 2, 1, false));
    }

    [Fact]
    public Task ScrollTileBudgetTracksPinnedBytesAcrossReversalAndSceneChange() => session.Session.Dispatch(async () =>
    {
        static WriteableBitmap Tile() => new(new PixelSize(2, 2), new Vector(96, 96),
            PixelFormats.Bgra8888, AlphaFormat.Premul);
        using var cache = new NativeReaderScrollTileCache(48);
        var scene = new object();
        cache.BeginDraw(scene, -1, 0);
        Assert.True(cache.Store(-1, Tile(), 16));
        Assert.True(cache.Store(0, Tile(), 16));
        Assert.True(cache.Store(1, Tile(), 16));
        cache.BeginDraw(scene, 0, 1);
        Assert.NotNull(cache.Get(-1));
        Assert.True(cache.Store(2, Tile(), 16));
        Assert.False(cache.Contains(-1));
        cache.BeginDraw(scene, -1, 1);
        Assert.True(cache.Store(-1, Tile(), 16));
        Assert.False(cache.Contains(2));
        Assert.False(cache.CanStore(1));
        cache.BeginDraw(new object(), -1, 1);
        Assert.True(cache.CanStore(48));
        Assert.Equal((0, 0L), cache.Snapshot);
        await Task.CompletedTask;
    }, CancellationToken.None);

    [Fact]
    public Task PowerSavingCancelsPendingTileWarmup() => session.Session.Dispatch(async () =>
    {
        await using var fixture = await ScrollFixture.Create([100, 28, 28]);
        var host = fixture.Host;
        host.SeekToPixelScroll(1000);
        DrawHost(host);
        host.SetPowerSavingMode(true);
        DrawHost(host);
        Assert.Equal(int.MinValue, GetField<int>(host, "_scrollPrewarmTileIndex"));
        Assert.False(GetField<bool>(host, "_scrollPrewarmReady"));
        Assert.False(GetField<Avalonia.Threading.DispatcherTimer>(host, "_scrollTilePrewarmTimer").IsEnabled);
    }, CancellationToken.None);

    [Fact]
    public Task EnteringAnImageFreeSliceCancelsObsoleteImageWork() => session.Session.Dispatch(async () =>
    {
        await using var fixture = await ScrollFixture.Create([100, 28, 28]);
        var host = fixture.Host;
        DrawHost(host);
        using var obsolete = new CancellationTokenSource();
        var token = obsolete.Token;
        SetField(host, "_imagePrefetchCancellation", obsolete);
        host.SeekToPixelScroll(1000);
        DrawHost(host);
        Assert.True(token.IsCancellationRequested);
        Assert.Null(GetField<CancellationTokenSource?>(host, "_imagePrefetchCancellation"));
    }, CancellationToken.None);

    [Fact]
    public Task BackwardChapterNavigationPrioritizesPreviousComposition() => session.Session.Dispatch(async () =>
    {
        await using var fixture = await ScrollFixture.Create([28, 28, 28], flow: 1);
        await fixture.Navigate(2);
        var first = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Host.PaginatedComposeStarting = (path, _, _) =>
        {
            // The foreground navigation also fires this hook; compare neighbors only.
            if (path != fixture.Chapters[1]) first.TrySetResult(path);
        };
        fixture.Host.PaginatedChapterPreloadEnabled = true;
        await fixture.Navigate(1);
        Assert.Equal(fixture.Chapters[0], await first.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }, CancellationToken.None);
}
