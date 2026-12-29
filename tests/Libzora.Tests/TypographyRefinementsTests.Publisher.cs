using Libzora.Core;
using Libzora.Layout;
using SkiaSharp;
using Xunit;

namespace Libzora.Tests;

public sealed partial class TypographyRefinementsTests
{
    [Fact]
    public void SelectionRepaintsOnlyCoveredGlyphGroupsAndLeavesCachedRunIntact()
    {
        using var fonts = new TypesetFontLibrary(_fontPath);
        using var engine = new TypesetEngine(fonts, ownsFonts: false);
        var content = new XhtmlChapterLoader(paragraphIndent: false).Load(WriteChapter("<p>甲乙丙丁戊</p>"));
        var page = engine.Compose(content, new TypesetLayoutOptions { BaseFontSize = 30, ViewportWidth = 360, ViewportHeight = 200 }).Pages[0];
        var run = Assert.Single(page.Runs);
        SKRect Band(int start, int end) => new(run.OriginX + run.X[start] + 1, 0, run.OriginX + run.X[end] - 1, 200);
        using var bitmap = new SKBitmap(360, 200);
        using var canvas = new SKCanvas(bitmap);
        var painter = new TypesetPainter(fonts, new TypesetPaintTheme
        {
            Background = SKColors.White, Text = SKColors.Black, Selection = SKColors.White, SelectionText = SKColors.Red,
        });
        bool HasRed(int index) => Enumerable.Range((int)(run.OriginX + run.X[index]) + 2, 25)
            .Any(x => Enumerable.Range(0, 200).Any(y => bitmap.GetPixel(x, y) is { Red: > 180, Green: < 80 }));
        painter.Paint(canvas, page, selectionBands: [Band(0, 2), Band(3, 4)]);
        Assert.Equal(new[] { true, true, false, true, false }, Enumerable.Range(0, 5).Select(HasRed));
        painter.Paint(canvas, page, selectionBands: [new SKRect(0, 0, 360, 200)]);
        Assert.All(Enumerable.Range(0, 5), i => Assert.True(HasRed(i)));
        painter.Paint(canvas, page);
        Assert.DoesNotContain(SKColors.Red, bitmap.Pixels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublisherHeadingPaintsOnePaddedBlockBehindText(bool scroll)
    {
        var path = Path.Combine(_tempDir, "heading.xhtml");
        File.WriteAllText(path, """
            <html xmlns="http://www.w3.org/1999/xhtml"><head><style>h2 { background:#e3e4de; color:#535744; padding:1px 10px; text-align:left }</style></head>
            <body><h2>标题<br/>第二行</h2><p>3∶4 和 10磅∶5磅</p></body></html>
            """);
        var content = new XhtmlChapterLoader(paragraphIndent: false).Load(path);
        Assert.False(content.Blocks[0].Center);
        Assert.Contains("3∶4 和 10磅∶5磅", content.BodyText);
        using var fonts = new TypesetFontLibrary(_fontPath);
        using var engine = new TypesetEngine(fonts, ownsFonts: false);
        var page = engine.Compose(content, new TypesetLayoutOptions
        {
            BaseFontSize = 18, ViewportWidth = 360, ViewportHeight = 500, ContinuousScroll = scroll,
        }).Pages[0];
        var band = Assert.Single(page.Decorations, d => d.Kind == DecorationKind.BlockBackground);
        Assert.Equal(page.InsetHorizontal, band.Rect.Left, 2);
        Assert.Equal(page.Width - page.InsetHorizontal, band.Rect.Right, 2);
        Assert.True(band.Rect.Height > 36);
        Assert.Equal(new SKColor(0x53, 0x57, 0x44), page.Runs[0].Style.BlockInk);
        Assert.DoesNotContain((ushort)0, page.Runs.SelectMany(r => r.Glyphs));
        using var bitmap = new SKBitmap(360, 500);
        using var canvas = new SKCanvas(bitmap);
        var painter = new TypesetPainter(fonts);
        var x = (int)band.Rect.Left + 2;
        var y = (int)band.Rect.MidY;
        painter.Paint(canvas, page);
        Assert.Equal(new SKColor(0xe3, 0xe4, 0xde), bitmap.GetPixel(x, y));
        painter.Paint(canvas, page, highlightBands: [band.Rect]);
        Assert.Equal(TypesetPaintTheme.Paper.Highlight, bitmap.GetPixel(x, y));
        var night = new TypesetPaintTheme { Background = SKColors.Black, Text = SKColors.White };
        new TypesetPainter(fonts, night).Paint(canvas, page);
        Assert.InRange(bitmap.GetPixel(x, y).Red, (byte)1, (byte)80);
    }

    [Fact]
    public void MissingRatioUsesColonGlyphWithoutChangingClusters()
    {
        using var fonts = new TypesetFontLibrary(_fontPath);
        var shaper = new GlyphShaper(fonts);
        Assert.True(shaper.Shape("∶", 0, 1, _fontPath, 18).ContainsNotdef);
        Assert.True(shaper.TryShapeWithFallback("3∶4", 18, false, out _, out var ratio));
        var colon = shaper.Shape("3:4", 0, 3, _fontPath, 18);
        Assert.Equal(colon.GlyphIds, ratio.GlyphIds);
        Assert.Equal(colon.Clusters, ratio.Clusters);
    }
}
