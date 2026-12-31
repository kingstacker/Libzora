using Libzora.Core;
using Libzora.Layout;
using SkiaSharp;
using Xunit;

namespace Libzora.Tests;

public sealed class ChapterTypographyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetiredModeUsesSmartWithoutMovingSourceRangesOrChangingCachedContent(bool scroll)
    {
        var style = new TypesetInlineStyle(Bold: true) with
        {
            FontSizeFactor = 2f, LetterSpacingEm = 0.2f, BlockBackground = SKColors.Red,
            InlineInk = SKColors.Green, InlineBackground = SKColors.Blue,
        };
        var item = new InlineItem { Text = "甲乙", TextStart = 2, Style = style, LinkHref = "#target" };
        var block = new ContentBlock
        {
            Style = style, Items = [item], ElementId = "target", FragmentIds = ["target"],
            AlignRight = true, PaddingLeftEm = 3f, BorderLeftEm = 0.2f,
        };
        var chapter = new ChapterContent
        {
            ChapterPath = "chapter.xhtml", BodyText = "隐藏甲乙", Blocks = [block],
            FragmentTextOffsets = new Dictionary<string, int> { ["target"] = 2 },
        };
        using var engine = CreateEngine();
        ChapterLayout Compose(ReaderTypographyMode mode) => engine.Compose(chapter, new TypesetLayoutOptions
        {
            TypographyMode = mode, ParagraphIndent = false, ContinuousScroll = scroll,
        });
        var legacy = Compose((ReaderTypographyMode)2);
        Assert.Equal(chapter.BodyText.Length, legacy.BodyTextLength);
        Assert.Equal(0, legacy.FragmentPages["target"]);
        var page = Assert.Single(legacy.Pages);
        Assert.Contains(page.HotZones, zone => zone.Href == "#target");
        Assert.Equal(2, page.Runs.First().TextStart);
        Assert.Equal(4, page.Runs.Last().TextStart + page.Runs.Last().TextLength);
        Assert.All(page.Runs, run =>
        {
            Assert.True(run.Style.Bold);
            Assert.Equal(SKColors.Green, run.Style.InlineInk);
            Assert.Equal(SKColors.Blue, run.Style.InlineBackground);
            Assert.Equal(SKColors.Red, run.Style.BlockBackground);
            Assert.Equal(2f, run.Style.FontSizeFactor);
        });
        Assert.Contains(page.Decorations, rect => rect.Kind is DecorationKind.BlockBackground or DecorationKind.InlineBackground);
        Assert.Equal(style, item.Style);
        Assert.Equal(style, block.Style);
        var smart = Compose(ReaderTypographyMode.Smart).Pages[0];
        Assert.Equal(smart.Runs.First().OriginX, page.Runs.First().OriginX);
        Assert.Equal(2f, smart.Runs.First().Style.FontSizeFactor);
    }

    [Theory]
    [InlineData(ReaderTypographyMode.Smart, false)]
    [InlineData(ReaderTypographyMode.Smart, true)]
    [InlineData(ReaderTypographyMode.Original, false)]
    [InlineData(ReaderTypographyMode.Original, true)]
    public void ChapterIllustrationPreservesWidthAndAlignment(ReaderTypographyMode mode, bool scroll)
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            using var bitmap = new SKBitmap(160, 160);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(Path.Combine(root, "art.png"), png.ToArray());
            File.WriteAllText(Path.Combine(root, "book.css"), """
                div.opener { text-align: center; margin-top: 30%; }
                div.opener img { width: 40%; }
                section.opener img { width: 80%; }
                div.end { text-align: right; }
                div.end img { width: 15%; }
                """);
            var path = Path.Combine(root, "chapter.xhtml");
            File.WriteAllText(path, """
                <html xmlns="http://www.w3.org/1999/xhtml">
                <head><link rel="stylesheet" type="text/css" href="book.css"/></head>
                <body><div class="opener"><img src="art.png"/></div><h1>02<br/>章节标题</h1>
                <div class="end"><img src="art.png"/></div></body></html>
                """);
            var content = new XhtmlChapterLoader().Load(path);
            var options = new TypesetLayoutOptions
            {
                TypographyMode = mode, ContinuousScroll = scroll,
                ViewportWidth = 390, ViewportHeight = 844, InsetHorizontal = 16,
            };
            using var engine = CreateEngine();
            var layout = engine.Compose(content, options);
            var images = layout.Pages.SelectMany(page => page.Images).ToArray();
            Assert.Equal(2, images.Length);
            Assert.Equal(options.ContentWidth * 0.4f, images[0].Rect.Width, 2);
            Assert.Equal(options.ViewportWidth / 2f, images[0].Rect.MidX, 2);
            Assert.Equal(options.ViewportWidth - options.InsetHorizontal, images[1].Rect.Right, 2);
            Assert.Equal(content.BodyText.Length, layout.BodyTextLength);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public void OriginalKeepsExplicitIndentAndRemovesOnlyTheAutomaticFallback()
    {
        using var engine = CreateEngine();
        var blocks = new[] { false, true }.Select((explicitIndent, index) => new ContentBlock
        {
            TextIndentEm = 2f, ExplicitTextIndent = explicitIndent,
            Items = [new InlineItem { Text = "甲", TextStart = index }],
        }).ToArray();
        var chapter = new ChapterContent { ChapterPath = "book.xhtml", BodyText = "甲甲", Blocks = blocks };
        var page = Assert.Single(engine.Compose(chapter, new TypesetLayoutOptions
        {
            TypographyMode = ReaderTypographyMode.Original, BaseFontSize = 20f,
        }).Pages);
        Assert.Equal(40f, page.Runs.Last().OriginX - page.Runs.First().OriginX, 2);
        Assert.Equal(2f, blocks[0].TextIndentEm);
    }

    private static TypesetEngine CreateEngine()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Libzora.App", "Assets", "Fonts", "KingHwaOldSong-v3.0.ttf");
            if (File.Exists(path)) return new TypesetEngine(new TypesetFontLibrary(path));
        }
        throw new FileNotFoundException("Bundled KingHwaOldSong font not found.");
    }
}
