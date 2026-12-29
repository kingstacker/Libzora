using Libzora.Core;
using Libzora.Layout;
using SkiaSharp;
using Xunit;

namespace Libzora.Ui.Tests;

[CollectionDefinition("Reader decoded images", DisableParallelization = true)]
public sealed class ReaderDecodedImageCollection;

[Collection("Reader decoded images")]
public sealed class ReaderDecodedImageTests : IDisposable
{
    private const long MiB = 1024L * 1024;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("reader-images-");

    public ReaderDecodedImageTests() => NativeReaderHost.TrimDecodedImages(0);

    public void Dispose()
    {
        NativeReaderHost.TrimDecodedImages(0);
        _root.Delete(recursive: true);
    }

    [Theory]
    [InlineData(ReaderCacheMode.Smart, false, 48)]
    [InlineData(ReaderCacheMode.Smart, true, 96)]
    [InlineData(ReaderCacheMode.Compact, false, 24)]
    [InlineData(ReaderCacheMode.Compact, true, 48)]
    [InlineData(ReaderCacheMode.Performance, false, 128)]
    [InlineData(ReaderCacheMode.Performance, true, 128)]
    public void LimitsFollowModeAndPlatform(ReaderCacheMode mode, bool manga, int desktop)
    {
        Assert.Equal(desktop * MiB, NativeReaderHost.ImageBudget(mode, manga, false));
        Assert.Equal(desktop * MiB / 2, NativeReaderHost.ImageBudget(mode, manga, true));
    }

    [Fact]
    public void SliceDimensionsIncludeNormalizedCropDpiAndZoom()
    {
        var slice = new PlacedImage
        {
            Path = "strip", Rect = new SKRect(0, 0, 400, 128), SourceCrop = new SKRect(0, 0.875f, 1, 1),
        };
        Assert.Equal(2048, NativeReaderHost.ImageDimension(slice, 2));
        Assert.Equal(4096, NativeReaderHost.ImageDimension(slice, 4));
        var formula = new PlacedImage
        {
            Path = "formula", Rect = new SKRect(0, 0, 64, 256), RotationDegrees = 90,
            SourceCrop = new SKRect(0, 0, 0.5f, 1),
        };
        Assert.Equal(512, NativeReaderHost.ImageDimension(formula, 1));
    }

    [Theory]
    [InlineData(int.MaxValue, int.MaxValue)]
    [InlineData(1, int.MaxValue)]
    [InlineData(4096, 60000)]
    public void SizeLimitPrecedesBitmapAllocationAndCannotOverflow(int width, int height)
    {
        var info = NativeReaderHost.FitImageInfo(new SKSizeI(width, height), int.MaxValue, 6 * MiB);
        Assert.InRange(info.Width, 1, width);
        Assert.InRange(info.Height, 1, height);
        Assert.True((long)info.Width * info.Height * 4 <= 6 * MiB);
    }

    [Fact]
    public void ScanlineFallbackPreservesBothEndsOfAnOversizedPage()
    {
        using var original = new SKBitmap(2048, 1100);
        original.Erase(SKColors.Red);
        using (var canvas = new SKCanvas(original))
        using (var paint = new SKPaint { Color = SKColors.Blue })
            canvas.DrawRect(new SKRect(0, 550, 2048, 1100), paint);
        using var data = original.Encode(SKEncodedImageFormat.Jpeg, 95);
        using var codec = SKCodec.Create(data);
        var native = new SKImageInfo(2048, 1100, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var reduced = NativeReaderHost.DecodeScanlineBands(codec, native, native.WithSize(512, 275));
        Assert.NotNull(reduced);
        Assert.True(reduced.GetPixel(256, 0).Red > 240);
        Assert.True(reduced.GetPixel(256, 274).Blue > 240);
    }

    [Fact]
    public void PngIsResampledAndZoomUpgradeKeepsBothPinnedGenerationsDrawable()
    {
        var path = CreatePng("page", 1536, 768);
        using var firstPin = NativeReaderHost.PinImages([path, path]);
        var small = Assert.IsType<SKImage>(NativeReaderHost.ResolveDecodedImage(path, 256, 8 * MiB));
        Assert.Equal((256, 128), (small.Width, small.Height));
        Assert.Null(NativeReaderHost.ResolveDecodedImage(path, 1024, 8 * MiB, cachedOnly: true));
        using (NativeReaderHost.PinImages([path]))
        {
            var large = Assert.IsType<SKImage>(NativeReaderHost.ResolveDecodedImage(path, 1024, 8 * MiB));
            Assert.Equal((1024, 512), (large.Width, large.Height));
            NativeReaderHost.TrimDecodedImages(0);
            firstPin.Dispose();
            Assert.Same(large, NativeReaderHost.ResolveDecodedImage(path, 256, 8 * MiB, cachedOnly: true));
            using var pixels = new SKBitmap(2, 1);
            using var canvas = new SKCanvas(pixels);
            canvas.DrawImage(small, 0, 0);
            canvas.DrawImage(large, 1, 0);
            Assert.Equal(SKColors.Crimson, pixels.GetPixel(0, 0));
            Assert.Equal(SKColors.Crimson, pixels.GetPixel(1, 0));
        }
        Assert.False(Cached(path));
    }

    [Fact]
    public async Task ConcurrentLargeRequestsShareTheBoundedImageAndDoNotDecodeAgain()
    {
        var path = CreatePng("large", 2048, 1024);
        using var pin = NativeReaderHost.PinImages([path]);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(
            () => NativeReaderHost.ResolveDecodedImage(path, 8192, MiB))));
        var image = Assert.IsType<SKImage>(results[0]);
        Assert.Equal((512, 256), (image.Width, image.Height));
        Assert.All(results, result => Assert.Same(image, result));
        pin.Dispose();
        File.Delete(path);
        using var again = NativeReaderHost.PinImages([path]);
        Assert.Same(image, NativeReaderHost.ResolveDecodedImage(path, 16384, MiB));
    }

    [Fact]
    public void CancelledOrObsoleteWarmupDoesNotRepopulateAfterTrim()
    {
        var path = CreatePng("cancel");
        using var pin = NativeReaderHost.PinImages([path]);
        var epoch = NativeReaderHost.ImageCacheEpoch;
        Assert.Null(NativeReaderHost.ResolveDecodedImage(path, 128, MiB, warmEpoch: epoch, token: new(true)));
        NativeReaderHost.TrimDecodedImages(0);
        Assert.Null(NativeReaderHost.ResolveDecodedImage(path, 128, MiB, warmEpoch: epoch));
        Assert.False(Cached(path));
        Assert.NotNull(NativeReaderHost.ResolveDecodedImage(path, 128, MiB, warmEpoch: NativeReaderHost.ImageCacheEpoch));
    }

    [Fact]
    public void ByteAndCountLimitsUseLruAndSkipActivePins()
    {
        var paths = Enumerable.Range(0, 26).Select(i => CreatePng(i.ToString())).ToArray();
        using var active = NativeReaderHost.PinImages([paths[0]]);
        foreach (var path in paths)
        {
            using var pin = NativeReaderHost.PinImages([path]);
            Assert.NotNull(NativeReaderHost.ResolveDecodedImage(path, 128, 8 * MiB));
        }
        Assert.False(Cached(paths[1]));
        Assert.False(Cached(paths[2]));
        Assert.True(Cached(paths[3]));
        NativeReaderHost.TrimDecodedImages(2 * 128 * 128 * 4);
        Assert.True(Cached(paths[0]));
        Assert.False(Cached(paths[^2]));
        Assert.True(Cached(paths[^1]));
    }

    private static bool Cached(string path)
    {
        using var pin = NativeReaderHost.PinImages([path]);
        return NativeReaderHost.ResolveDecodedImage(path, 128, 8 * MiB, cachedOnly: true) is not null;
    }

    private string CreatePng(string name, int width = 128, int height = 128)
    {
        var path = Path.Combine(_root.FullName, name + ".png");
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.Crimson);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }
}
