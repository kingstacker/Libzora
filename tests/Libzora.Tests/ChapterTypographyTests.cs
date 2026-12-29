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
    public void CleanRemovesPresentationWithoutMovingSourceRangesOrChangingCachedContent(bool scroll)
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
        var clean = Compose(ReaderTypographyMode.Clean);
        Assert.Equal(chapter.BodyText.Length, clean.BodyTextLength);
        Assert.Equal(0, clean.FragmentPages["target"]);
        var page = Assert.Single(clean.Pages);
        Assert.Contains(page.HotZones, zone => zone.Href == "#target");
        Assert.Equal(2, page.Runs.First().TextStart);
        Assert.Equal(4, page.Runs.Last().TextStart + page.Runs.Last().TextLength);
        Assert.All(page.Runs, run =>
        {
            Assert.True(run.Style.Bold);
            Assert.Null(run.Style.InlineInk);
            Assert.Null(run.Style.InlineBackground);
            Assert.Null(run.Style.BlockBackground);
            Assert.Equal(1f, run.Style.FontSizeFactor);
        });
        Assert.DoesNotContain(page.Decorations, rect => rect.Kind is DecorationKind.BlockBackground or DecorationKind.InlineBackground);
        Assert.Equal(style, item.Style);
        Assert.Equal(style, block.Style);
        var smart = Compose(ReaderTypographyMode.Smart).Pages[0];
        Assert.True(smart.Runs.First().OriginX > page.Runs.First().OriginX);
        Assert.Equal(2f, smart.Runs.First().Style.FontSizeFactor);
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
