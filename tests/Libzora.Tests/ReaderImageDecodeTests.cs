using Libzora.Layout;
using SkiaSharp;
using Xunit;

namespace Libzora.Tests;

public class ReaderImageDecodeTests : IDisposable
{
    private readonly string _root = TestHelpers.CreateTempDirectory();
    public void Dispose() => TestHelpers.TryDelete(_root);

    [Theory]
    [InlineData(SKEncodedImageFormat.Jpeg)]
    [InlineData(SKEncodedImageFormat.Png)]
    public void TallStripDecodesOnlyTheRequestedRowsAtScreenResolution(SKEncodedImageFormat format)
    {
        var path = Path.Combine(_root, "strip");
        // Three coloured regions make a decoder that reads from row zero,
        // or scales the full strip into one slice, observably incorrect.
        using (var source = new SKBitmap(1200, 12000))
        {
            source.Erase(SKColors.Red);
            source.Erase(SKColors.Blue, new SKRectI(0, 6000, 1200, 7500));
            using var encoded = source.Encode(format, 95);
            File.WriteAllBytes(path, encoded.ToArray());
        }
        using var band = NativeReaderImageDecoder.DecodeBand(path, 0.5f, 0.625f, 1170, 3_000_000,
            CancellationToken.None, out var range);
        Assert.NotNull(band);
        Assert.Equal(1170, band.Width);
        Assert.InRange(band.Height, 1462, 1463);
        Assert.Equal(new SKRect(0, 0.5f, 1, 0.625f), range);
        Assert.True(band.GetPixel(100, 40).Blue > 245);
        Assert.True(band.GetPixel(300, band.Height - 50).Blue > 245);

        using var zoom = NativeReaderImageDecoder.DecodeBand(path, 0.5f, 0.625f, 2400, 3_000_000,
            CancellationToken.None, out _);
        Assert.NotNull(zoom);
        Assert.Equal(1200, zoom.Width);
        Assert.Equal(1500, zoom.Height);
        using var thumb = NativeReaderImageDecoder.Decode(path, 300);
        Assert.NotNull(thumb);
        Assert.Equal(30, thumb.Width);
        Assert.Equal(300, thumb.Height);
        Assert.True(thumb.GetPixel(15, 160).Blue > 245);
        Assert.True(thumb.GetPixel(15, 250).Red > 245);
    }

    [Fact]
    public void PixelTargetIncludesZoomAndCropWithoutGrowingWithStripLength()
    {
        var slice = new PlacedImage
        {
            Path = "strip.png", Rect = new SKRect(0, 0, 384, 640), SourceCrop = new SKRect(0.125f, 0, 0.875f, 0.01f)
        };
        Assert.Equal(1536, NativeReaderHost.MangaPixelWidth(slice, 3));
        Assert.Equal(3072, NativeReaderHost.MangaPixelWidth(slice, 6));
        Assert.Equal(8192, NativeReaderHost.MangaPixelWidth(slice, 20));
    }

    [Fact]
    public void ByteBudgetKeepsVisibleBandsAndReplacesOnlyWithFresherPixels()
    {
        var cache = new NativeReaderHost.MangaImageCache();
        var a = new NativeReaderHost.MangaBand("strip", 0, 0.5f);
        var b = new NativeReaderHost.MangaBand("strip", 0.5f, 1);
        var first = new NativeReaderHost.MangaRequest(a, 8, 64, true);
        var second = new NativeReaderHost.MangaRequest(b, 8, 64, false);
        static SKImage Make(int width, SKColor color)
        {
            using var bitmap = new SKBitmap(width, width);
            bitmap.Erase(color);
            return SKImage.FromBitmap(bitmap);
        }
        var range = new SKRect(0, 0, 1, 0.5f);
        try
        {
            cache.SetWindow([a], 8 * 8 * 4);
            Assert.True(cache.Publish(first with { Width = 4 }, range, Make(4, SKColors.Red), default));
            Assert.False(cache.Ready(first));
            Assert.False(cache.Publish(second, range, Make(8, SKColors.Green), default));
            Assert.True(cache.Publish(first, range, Make(8, SKColors.Blue), default));
            Assert.True(cache.Ready(first));
            Assert.False(cache.Ready(second));
            Assert.False(cache.Publish(first, range, Make(10, SKColors.Red), new CancellationToken(true)));
            Assert.True(cache.Publish(first with { Width = 4 }, range, Make(4, SKColors.Red), default));
            using var target = new SKBitmap(8, 8);
            using var canvas = new SKCanvas(target);
            using var paint = new SKPaint();
            Assert.True(cache.Draw(canvas, a, new SKRect(0, 0, 8, 8), range, paint));
            Assert.Equal(SKColors.Blue, target.GetPixel(4, 4));
            cache.SetWindow([b], 8 * 8 * 4);
            Assert.True(cache.Publish(second, range, Make(8, SKColors.Green), default));
            Assert.False(cache.Ready(first));
            Assert.True(cache.Ready(second));
        }
        finally { cache.Clear(); }
    }

    [Fact]
    public void LowPowerReducesBudgetAndRapidTurnsBiasLookaheadInEitherDirection()
    {
        const long mib = 1024 * 1024;
        var mobile = NativeReaderHost.MangaImageBudget(true, false, 4096 * mib);
        Assert.True(mobile < NativeReaderHost.MangaImageBudget(false, false, 4096 * mib));
        Assert.True(mobile > NativeReaderHost.MangaImageBudget(true, true, 4096 * mib));
        Assert.True(mobile > NativeReaderHost.MangaImageBudget(true, false, 4096 * mib, pressure: true));
        Assert.True(mobile > NativeReaderHost.MangaImageBudget(true, false, 512 * mib));
        Assert.Equal([11, 12, 13, 9], NativeReaderHost.ImageLookaheadPages(10, 1, 1, true, true));
        Assert.Equal([9, 8, 7, 11], NativeReaderHost.ImageLookaheadPages(10, 1, -1, true, true));
        Assert.Equal([11], NativeReaderHost.ImageLookaheadPages(10, 1, 1, false, true));
    }

    [Fact]
    public void InvalidOrCancelledWorkNeverFallsBackToUnboundedDecode()
    {
        var path = Path.Combine(_root, "bad.png");
        File.WriteAllBytes(path, [0x89, 80, 78, 71]);
        Assert.Null(NativeReaderImageDecoder.Decode(path, 300));
        Assert.Null(NativeReaderImageDecoder.DecodeBand(path, 0.5f, 0.3f, 256, 65536, default, out _));
        Assert.Throws<OperationCanceledException>(() => NativeReaderImageDecoder.Decode(path, 300, new CancellationToken(true)));
    }
}
