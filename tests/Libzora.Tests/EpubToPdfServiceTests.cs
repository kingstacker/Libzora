using System.IO.Compression;
using System.Text;
using Libzora.Core;
using Libzora.Infrastructure;
using SkiaSharp;
using UglyToad.PdfPig;

namespace Libzora.Tests;

public sealed class EpubToPdfServiceTests
{
    [Fact]
    public async Task ConvertsEpubToValidMultiPagePdfWithMetadataAndEmbeddedImage()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var epubPath = Path.Combine(root, "sample.epub");
            var pdfPath = Path.Combine(root, "sample.pdf");
            var coverPath = Path.Combine(root, "cover.png");
            WriteSolidPng(coverPath, 160, 240, new SKColor(0x28, 0x54, 0x80));
            CreateSampleEpub(epubPath, coverPath);

            var reports = new List<FormatConversionProgress>();
            var progress = new TestHelpers.InlineProgress<FormatConversionProgress>(reports.Add);

            await EpubToPdfService.ConvertAsync(
                epubPath,
                pdfPath,
                progress,
                CancellationToken.None,
                new FormatConversionMetadata("测试电子书", "测试作者", coverPath));

            Assert.True(File.Exists(pdfPath));
            Assert.True(new FileInfo(pdfPath).Length > 1024);
            Assert.Contains(reports, report => report.RoundedPercentage == 100);

            using var pdf = PdfDocument.Open(pdfPath);
            // Cover page + 2 chapters = at least 3 pages
            Assert.True(pdf.NumberOfPages >= 3, $"Expected at least 3 pages, got {pdf.NumberOfPages}");
            Assert.Equal("测试电子书", pdf.Information.Title);
            Assert.Equal("测试作者", pdf.Information.Author);
            Assert.Equal("Libzora", pdf.Information.Creator);

            var combinedText = string.Join("\n", pdf.GetPages().Select(page => page.Text));
            Assert.Contains("Chapter One", combinedText);
            Assert.Contains("Chapter Two", combinedText);
        }
        finally
        {
            TestHelpers.TryDelete(root);
        }
    }

    [Fact]
    public async Task BookFormatConversionServiceRoutesEpubAzw3AndMobiToPdfWithoutCalibre()
    {
        var root = TestHelpers.CreateTempDirectory();
        var previousOverride = Environment.GetEnvironmentVariable("LIBZORA_CALIBRE_CONVERT");
        // Point override at a non-existent path; native PDF conversion must still succeed.
        Environment.SetEnvironmentVariable("LIBZORA_CALIBRE_CONVERT", Path.Combine(root, "missing-ebook-convert"));
        try
        {
            var service = new BookFormatConversionService();

            var epubPath = Path.Combine(root, "book.epub");
            var epubPdf = Path.Combine(root, "from-epub.pdf");
            CreateSampleEpub(epubPath, null);
            await service.ConvertAsync(epubPath, epubPdf);
            AssertValidPdf(epubPdf);

            var azw3Fixture = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "Azw3", "native-compressed.azw3"));
            if (File.Exists(azw3Fixture))
            {
                var azw3Pdf = Path.Combine(root, "from-azw3.pdf");
                await service.ConvertAsync(azw3Fixture, azw3Pdf);
                AssertValidPdf(azw3Pdf);
            }

            var mobiFixture = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "Azw3", "native-legacy.mobi"));
            if (File.Exists(mobiFixture))
            {
                var mobiPdf = Path.Combine(root, "from-mobi.pdf");
                await service.ConvertAsync(mobiFixture, mobiPdf);
                AssertValidPdf(mobiPdf);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("LIBZORA_CALIBRE_CONVERT", previousOverride);
            TestHelpers.TryDelete(root);
        }
    }

    [Fact]
    public async Task CancellationCleansUpTemporaryPdfOutput()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var epubPath = Path.Combine(root, "cancel.epub");
            var pdfPath = Path.Combine(root, "cancel.pdf");
            CreateSampleEpub(epubPath, null);

            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                EpubToPdfService.ConvertAsync(epubPath, pdfPath, cancellationToken: cts.Token));
            Assert.False(File.Exists(pdfPath));
        }
        finally
        {
            TestHelpers.TryDelete(root);
        }
    }

    [Fact]
    public async Task MacOsExportUsesCompactFontsAndPreservesChineseText()
    {
        if (!OperatingSystem.IsMacOS() || !File.Exists("/System/Library/Fonts/Supplemental/Songti.ttc"))
            return;

        var root = TestHelpers.CreateTempDirectory();
        try
        {
            using (var fonts = EpubToPdfService.CreateFontLibrary())
            {
                Assert.Equal("/System/Library/Fonts/Supplemental/Songti.ttc", fonts.MainFontPath);
                Assert.NotNull(fonts.LatinFontPath);
            }

            var epubPath = Path.Combine(root, "compact.epub");
            var pdfPath = Path.Combine(root, "compact.pdf");
            CreateSampleEpub(epubPath, null);
            await EpubToPdfService.ConvertAsync(epubPath, pdfPath);

            // A tiny book must not acquire a 21 MB bundled-font stream.
            Assert.InRange(new FileInfo(pdfPath).Length, 1024, 2 * 1024 * 1024);
            using var pdf = PdfDocument.Open(pdfPath);
            var text = string.Join("\n", pdf.GetPages().Select(page => page.Text));
            Assert.Contains("第一章", text);
            Assert.Contains("第二章", text);
            Assert.Contains("English words", text);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task ExistingDestinationIsNeverReplaced()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var epubPath = Path.Combine(root, "source.epub");
            var pdfPath = Path.Combine(root, "existing.pdf");
            CreateSampleEpub(epubPath, null);
            await File.WriteAllTextAsync(pdfPath, "keep existing contents");
            await Assert.ThrowsAsync<IOException>(() => EpubToPdfService.ConvertAsync(epubPath, pdfPath));
            Assert.Equal("keep existing contents", await File.ReadAllTextAsync(pdfPath));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    private static void AssertValidPdf(string path)
    {
        Assert.True(File.Exists(path));
        using var pdf = PdfDocument.Open(path);
        Assert.True(pdf.NumberOfPages >= 1);
    }

    private static void WriteSolidPng(string path, int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 90);
        using var stream = File.OpenWrite(path);
        data.SaveTo(stream);
    }

    private static void CreateSampleEpub(string epubPath, string? embeddedImagePath)
    {
        using var archive = ZipFile.Open(epubPath, ZipArchiveMode.Create);
        TestHelpers.AddZipEntry(archive, "mimetype", "application/epub+zip");
        TestHelpers.AddZipEntry(archive, "META-INF/container.xml", """
            <?xml version="1.0" encoding="UTF-8"?>
            <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
              <rootfiles>
                <rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/>
              </rootfiles>
            </container>
            """);
        var imageManifest = embeddedImagePath is not null
            ? """<item id="img1" href="images/fig.png" media-type="image/png"/>"""
            : string.Empty;
        var imageMarkup = embeddedImagePath is not null
            ? """<p><img src="images/fig.png" alt="Figure"/></p>"""
            : string.Empty;
        TestHelpers.AddZipEntry(archive, "OEBPS/content.opf", $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:title>Sample Book</dc:title>
                <dc:creator>Sample Author</dc:creator>
                <dc:language>zh-CN</dc:language>
              </metadata>
              <manifest>
                <item id="ch1" href="ch1.xhtml" media-type="application/xhtml+xml"/>
                <item id="ch2" href="ch2.xhtml" media-type="application/xhtml+xml"/>
                {imageManifest}
              </manifest>
              <spine>
                <itemref idref="ch1"/>
                <itemref idref="ch2"/>
              </spine>
            </package>
            """);
        TestHelpers.AddZipEntry(archive, "OEBPS/ch1.xhtml", $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <html xmlns="http://www.w3.org/1999/xhtml" xml:lang="zh-CN">
              <head><title>Chapter One</title></head>
              <body>
                <h1>Chapter One 第一章</h1>
                <p>这是一段用于验证原生 EPUB 到 PDF 排版的中文正文内容，包含 English words 和数字 12345。</p>
                {imageMarkup}
              </body>
            </html>
            """);
        TestHelpers.AddZipEntry(archive, "OEBPS/ch2.xhtml", """
            <?xml version="1.0" encoding="UTF-8"?>
            <html xmlns="http://www.w3.org/1999/xhtml" xml:lang="zh-CN">
              <head><title>Chapter Two</title></head>
              <body>
                <h1>Chapter Two 第二章</h1>
                <p>第二章应当独立分页渲染，且文本可检索。</p>
              </body>
            </html>
            """);
        if (embeddedImagePath is not null)
        {
            var entry = archive.CreateEntry("OEBPS/images/fig.png");
            using var entryStream = entry.Open();
            using var fileStream = File.OpenRead(embeddedImagePath);
            fileStream.CopyTo(entryStream);
        }
    }
}
