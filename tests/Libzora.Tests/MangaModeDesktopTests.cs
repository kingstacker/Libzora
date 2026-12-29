using Libzora.Core;
using Libzora.Layout;
using SkiaSharp;
using Xunit;

namespace Libzora.Tests;

public sealed class MangaModeDesktopTests
{
    [Fact]
    public void OversizedPngProducesBoundedPreviewAndCropWithoutFullFrameManagedCopy()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "sheet.png");
            WriteSheet(path, 3200, 4800, SKColors.White);
            using var preview = SampledPngDecoder.TryDecode(path, 400);
            Assert.NotNull(preview);
            Assert.Equal((267, 400), (preview.Width, preview.Height));
            Assert.Equal(SKColors.White, preview.GetPixel(10, 10));
            Assert.Equal(SKColors.Black, preview.GetPixel(130, 200));
            var start = GC.GetAllocatedBytesForCurrentThread();
            var result = ImageCropDetector.GetCachedImageCropBox(path);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            Assert.True(allocated < 4 * 1024 * 1024, $"Allocated {allocated} bytes during crop detection.");
            var crop = Assert.IsType<SKRect>(result);
            Assert.InRange(crop.Left, .08f, .10f);
            Assert.InRange(crop.Right, .90f, .92f);
            Assert.InRange(crop.Top, .18f, .20f);
            Assert.InRange(crop.Bottom, .80f, .82f);
            Assert.Single(root.EnumerateFileSystemInfos()); // No sidecars next to source files.
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void PngBandsRespectOriginalRowsPremultiplicationAndLimits()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "transparent.png");
            WriteSheet(path, 160, 240, new SKColor(255, 0, 0, 128));
            using var first = SampledPngDecoder.TryDecode(path, 80, 24, 0, 48);
            using var middle = SampledPngDecoder.TryDecode(path, 80, 24, 48, 96);
            Assert.NotNull(first);
            Assert.NotNull(middle);
            Assert.Equal((80, 24), (middle.Width, middle.Height));
            Assert.Equal(new SKColor(255, 0, 0, 128), first.GetPixel(40, 23));
            Assert.Equal(SKColors.Black, middle.GetPixel(40, 0));
            Assert.Equal(new SKColor(255, 0, 0, 128), middle.GetPixel(1, 0));
            Assert.Null(SampledPngDecoder.TryDecode(path, int.MaxValue, 2, 0, 48));
            Assert.Null(SampledPngDecoder.TryDecode(path, 8192, 8192, 0, 48));
            Assert.Null(SampledPngDecoder.TryDecode(path, 10, 10, -1, 48));
            Assert.Null(SampledPngDecoder.TryDecode(path, 10, 10, 0, 241));
            Assert.Throws<OperationCanceledException>(() => SampledPngDecoder.TryDecode(path, 40, new CancellationToken(true)));
            Assert.Throws<OperationCanceledException>(() => ImageCropDetector.GetCachedImageCropBox(path,
                cancellationToken: new CancellationToken(true)));
            var png = File.ReadAllBytes(path);
            png[^1] ^= 1; // Corrupt the final IEND checksum after all pixel rows.
            File.WriteAllBytes(path, png);
            Assert.Null(SampledPngDecoder.TryDecode(path, 40));
            Assert.Null(ImageCropDetector.GetCachedImageCropBox(path));
            File.WriteAllBytes(path, png[..(png.Length / 2)]);
            Assert.Null(SampledPngDecoder.TryDecode(path, 40));
            Assert.Null(ImageCropDetector.DetectNormalizedCropBox([], int.MaxValue, int.MaxValue));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void PackedPalettePreviewHandlesEveryRowFilterSplitIdatAndHostileHeader()
    {
        // Synthetic 4x5 indexed PNG. Each row packs palette indices 0,1,2,3 in
        // two bits each. Row filters are None, Sub, Up, Average and Paeth in order.
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAQAAAAFAgMAAAAfw6VIAAAADFBMVEX/AAAA/wAAAP/////7AGD2AAAABHRSTlMAgP//" +
            "7IBv5QAAAARJREFUeJxjkA5+hcAAAAAOSURBVGaUZmJg5mNhAAACDABPTiq54gAAAABJRU5ErkJggg==");
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "palette.png");
            File.WriteAllBytes(path, png);
            using var bitmap = SampledPngDecoder.TryDecode(path, 5);
            Assert.NotNull(bitmap);
            for (int y = 0; y < 5; y++)
            {
                Assert.Equal(0, bitmap.GetPixel(0, y).Alpha);
                Assert.Equal(new SKColor(0, 255, 0, 128), bitmap.GetPixel(1, y));
                Assert.Equal(SKColors.Blue, bitmap.GetPixel(2, y));
                Assert.Equal(SKColors.White, bitmap.GetPixel(3, y));
            }
            // Width 2,000,000,000 with a matching IHDR CRC, not merely a bad checksum.
            Convert.FromHexString("77359400").CopyTo(png, 16);
            Convert.FromHexString("34EBBC2C").CopyTo(png, 29);
            File.WriteAllBytes(path, png);
            Assert.Null(SampledPngDecoder.TryDecode(path, 5));
            Assert.Null(ImageCropDetector.GetCachedImageCropBox(path));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void CropCacheSeparatesPaddingAndReplacedFilesAndPersistsOnlyInPreparedReaderCache()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var book = root.CreateSubdirectory(Path.Combine("reader-cache", new string('a', 64)));
            File.WriteAllText(Path.Combine(book.FullName, ".libzora-extracted"), "ready");
            var path = Path.Combine(book.FullName, "sheet.png");
            WriteSheet(path, 193, 281, SKColors.Transparent);
            var timestamp = File.GetLastWriteTimeUtc(path);
            var first = Assert.IsType<SKRect>(ImageCropDetector.GetCachedImageCropBox(path, .01f));
            var padded = Assert.IsType<SKRect>(ImageCropDetector.GetCachedImageCropBox(path, .04f));
            Assert.True(padded.Width > first.Width && padded.Height > first.Height);
            Assert.Equal(2, book.GetFiles(".libzora-crop-v1-*").Length);
            Assert.Equal(first, ImageCropDetector.GetCachedImageCropBox(path, .01f));
            WriteSheet(path, 193, 281, SKColors.Black);
            File.SetLastWriteTimeUtc(path, timestamp);
            Assert.Null(ImageCropDetector.GetCachedImageCropBox(path, .01f));
            Assert.Equal(3, book.GetFiles(".libzora-crop-v1-*").Length);
            Assert.Empty(book.GetFiles("*.tmp"));
        }
        finally { root.Delete(recursive: true); }
    }

    private static void WriteSheet(string path, int width, int height, SKColor border)
    {
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(border);
        using var paint = new SKPaint { Color = SKColors.Black };
        canvas.DrawRect(new SKRect(width * .1f, height * .2f, width * .9f, height * .8f), paint);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using var output = File.Create(path);
        png.SaveTo(output);
    }

    [Fact]
    public void AppSettingsStoresAndNormalizesPerBookMangaSettingsWithoutLeakingAcrossBooks()
    {
        var mangaId = Guid.NewGuid();
        var novelId = Guid.NewGuid();
        var settings = new AppSettings().WithMangaSettings(mangaId, new MangaBookSettings
        {
            Enabled = true,
            Direction = MangaReadingDirection.RightToLeft,
            AutoCrop = true,
            BlackBackground = true,
            TwoPageSpread = true
        });

        var normalized = AppSettings.Normalize(settings);
        Assert.True(normalized.TryGetMangaSettings(mangaId, out var saved));
        Assert.True(saved.Enabled);
        Assert.Equal(MangaReadingDirection.RightToLeft, saved.Direction);
        Assert.Equal(MangaReadingDirection.RightToLeft, saved.LastPaginatedDirection);
        Assert.True(saved.AutoCrop);
        Assert.True(saved.BlackBackground);
        Assert.True(saved.TwoPageSpread);
        Assert.False(normalized.TryGetMangaSettings(novelId, out _));
    }

    [Fact]
    public void ReaderLayoutDefaultsAllowsScrollAndSpreadWhenMangaModeOverridesVerticalWriting()
    {
        var scrollManga = ReaderLayoutDefaults.Normalize(new ReaderLayoutSettings(
            BodyPadding: 48,
            FlowMode: 0,
            VerticalWriting: true,
            TwoPageMode: false)
        {
            MangaMode = true,
            MangaAutoCrop = true
        });
        Assert.Equal(0, scrollManga.BodyPadding);
        Assert.Equal(0, scrollManga.FlowMode);
        Assert.False(scrollManga.VerticalWriting);
        Assert.False(scrollManga.TwoPageMode);

        var spreadManga = ReaderLayoutDefaults.Normalize(new ReaderLayoutSettings(
            BodyPadding: 48,
            FlowMode: 1,
            VerticalWriting: true,
            TwoPageMode: true)
        {
            MangaMode = true,
            MangaRightToLeft = true
        });
        Assert.Equal(0, spreadManga.BodyPadding);
        Assert.Equal(1, spreadManga.FlowMode);
        Assert.False(spreadManga.VerticalWriting);
        Assert.True(spreadManga.TwoPageMode);
        Assert.True(spreadManga.MangaRightToLeft);
    }
}
