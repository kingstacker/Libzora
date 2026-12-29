using Libzora.Layout;
using SkiaSharp;
using Xunit;

namespace Libzora.Tests;

public sealed class PublisherCssStyleTests
{
    [Theory]
    [InlineData("#3698", 51, 102, 153, 136)]
    [InlineData("#33669980", 51, 102, 153, 128)]
    [InlineData("RGB(20% 40% 60% / 50%)", 51, 102, 153, 128)]
    [InlineData("rgba(51, 102, 153, .5)", 51, 102, 153, 128)]
    [InlineData("hsl(120deg 100% 50%)", 0, 255, 0, 255)]
    [InlineData("url('image.png') no-repeat Tomato", 255, 99, 71, 255)]
    public void ParsesSolidCssColors(string css, byte r, byte g, byte b, byte alpha)
    {
        Assert.Equal(new SKColor(r, g, b, alpha), MicroCss.ParseInlineStyle($"background:{css}").BackgroundColor);
    }

    [Fact]
    public void UnsupportedFunctionsDoNotLeakNestedColors()
    {
        Assert.Null(MicroCss.ParseInlineStyle("background:linear-gradient(red, blue)").BackgroundColor);
        Assert.Null(MicroCss.ParseInlineStyle("color:rgb(NaN,0,0)").TextColor);
    }

    [Fact]
    public void NestedEmphasisPreservesOffsetsAndScopesColors()
    {
        var content = Load("""
            <section style="color:teal;background:#fed"><blockquote style="padding:1em 2em"><p>甲<mark>乙<b style="color:red">丙</b></mark>丁</p></blockquote></section>
            """);
        Assert.Equal("甲乙丙丁", content.BodyText);
        var block = Assert.Single(content.Blocks);
        Assert.Equal(new SKColor(255, 238, 221), block.Style.BlockBackground);
        Assert.Equal(new SKColor(0, 128, 128), block.Style.BlockInk);
        Assert.Equal(2f, block.PaddingLeftEm);
        Assert.Equal(new[] { 0, 1, 2, 3 }, block.Items.Select(i => i.TextStart));
        Assert.Null(block.Items[0].Style.InlineBackground);
        Assert.Equal(SKColors.Yellow, block.Items[1].Style.InlineBackground);
        Assert.Equal(SKColors.Yellow, block.Items[2].Style.InlineBackground);
        Assert.Equal(SKColors.Red, block.Items[2].Style.InlineInk);
        Assert.Null(block.Items[3].Style.InlineBackground);
        Assert.Null(block.Items[3].Style.InlineInk);
    }

    [Fact]
    public void ContainerBridgesParagraphGapsAndKeepsDistinctEdges()
    {
        var content = Load("""
            <blockquote style="background:#def;border:2px solid navy;border-left-color:teal;padding:.5em"><p>甲</p><p>乙</p></blockquote>
            """);
        using var fonts = new TypesetFontLibrary(FontPath());
        using var engine = new TypesetEngine(fonts, ownsFonts: false);
        var page = engine.Compose(content, new TypesetLayoutOptions
        {
            BaseFontSize = 18, ViewportWidth = 360, ViewportHeight = 640,
        }).Pages[0];
        var fills = page.Decorations.Where(d => d.Kind == DecorationKind.BlockBackground).ToList();
        Assert.Equal(2, fills.Count);
        Assert.Equal(fills[0].Rect.Bottom, fills[1].Rect.Top, 2);
        Assert.Contains(page.Decorations, d => d.Kind == DecorationKind.BlockquoteBar && d.Fill == new SKColor(0, 128, 128));
        Assert.Contains(page.Decorations, d => d.Kind == DecorationKind.BlockBorder && d.Fill == new SKColor(0, 0, 128));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WrappedEmphasisPaintsAboveBlockAndBelowSelection(bool scroll)
    {
        var content = Load($"<blockquote style='background:#def;padding:1em;border:2px solid navy'><p><mark style='background:#ffb040'>{new string('中', 150)}</mark></p></blockquote>");
        using var fonts = new TypesetFontLibrary(FontPath());
        using var engine = new TypesetEngine(fonts, ownsFonts: false);
        var pages = engine.Compose(content, new TypesetLayoutOptions
        {
            BaseFontSize = 18, ViewportWidth = 300, ViewportHeight = 240, ContinuousScroll = scroll,
        }).Pages;
        var decorated = pages.Where(p => p.Decorations.Any(d => d.Kind == DecorationKind.BlockBackground)).ToList();
        Assert.NotEmpty(decorated);
        Assert.Equal(2, decorated.SelectMany(p => p.Decorations).Count(d => d.Kind == DecorationKind.BlockBorder && d.Rect.Width > d.Rect.Height));
        var page = decorated[0];
        var block = Assert.Single(page.Decorations, d => d.Kind == DecorationKind.BlockBackground);
        var lines = page.Decorations.Where(d => d.Kind == DecorationKind.InlineBackground).ToList();
        Assert.True(lines.Count > 1);
        var line = lines[0].Rect;
        Assert.True(line.Top > block.Rect.Top && line.Left > block.Rect.Left);
        using var image = new SKBitmap(300, 240);
        using var canvas = new SKCanvas(image);
        var painter = new TypesetPainter(fonts);
        painter.Paint(canvas, page);
        var pixels = image.Pixels;
        var index = Array.IndexOf(pixels, new SKColor(255, 176, 64));
        Assert.True(index >= 0);
        var night = new TypesetPaintTheme { Background = SKColors.Black, Text = SKColors.White };
        new TypesetPainter(fonts, night).Paint(canvas, page);
        var dark = image.Pixels[index];
        Assert.True(dark.Red > dark.Green && dark.Green > dark.Blue && dark.Red < 150);
        painter.Paint(canvas, page, selectionBands: lines.Select(d => d.Rect).ToList());
        Assert.Equal(TypesetPaintTheme.Paper.Selection, image.Pixels[index]);
    }

    private static ChapterContent Load(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"publisher-{Guid.NewGuid():N}.xhtml");
        try
        {
            File.WriteAllText(path, $"<html xmlns='http://www.w3.org/1999/xhtml'><body>{body}</body></html>");
            return new XhtmlChapterLoader(paragraphIndent: false).Load(path);
        }
        finally { File.Delete(path); }
    }

    private static string FontPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Libzora.App", "Assets", "Fonts", "KingHwaOldSong-v3.0.ttf");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("Missing bundled KingHwaOldSong font");
    }
}
