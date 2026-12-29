using Libzora.Layout;
using Xunit;

namespace Libzora.Tests;

public sealed class MixedScriptLineBreakingTests
{
    private static TypesetEngine CreateEngine()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var font = Path.Combine(dir.FullName, "src/Libzora.App/Assets/Fonts/KingHwaOldSong-v3.0.ttf");
            if (File.Exists(font)) return new TypesetEngine(new TypesetFontLibrary(font));
        }
        throw new FileNotFoundException("Bundled KingHwaOldSong font not found.");
    }

    private static Dictionary<int, (float X, float Y)> Compose(TypesetEngine engine, string text, float width,
        bool justify = true, bool balance = false)
    {
        var items = new List<InlineItem>();
        var offset = 0;
        foreach (var part in text.Split('|'))
        {
            items.Add(new InlineItem { Text = part, TextStart = offset, Style = new TypesetInlineStyle(Bold: false) });
            offset += part.Length;
        }
        var chapter = new ChapterContent
        {
            ChapterPath = "mixed.xhtml",
            BodyText = text.Replace("|", ""),
            Blocks = [new ContentBlock { Justify = justify, Items = items }],
        };
        var options = new TypesetLayoutOptions
        {
            BaseFontSize = 18, ViewportWidth = width + 48, InsetHorizontal = 24, ViewportHeight = 1600,
            NaturalLatinTypography = true, CjkLatinSpacing = true, HyphenateEnglish = true,
            HangingPunctuation = false, AvoidWidowsAndOrphans = balance, ParagraphIndent = false,
        };
        var page = Assert.Single(engine.Compose(chapter, options).Pages);
        var positions = new Dictionary<int, (float X, float Y)>();
        foreach (var run in page.Runs)
        {
            Assert.True(run.OriginX + run.FlowAdvance <= width + 24.1f, $"Overflow at width {width} in {text}");
            Assert.False(run.SyntheticHyphen);
            for (var i = 0; i < run.Clusters.Length; i++)
            {
                var source = run.TextStart + run.Clusters[i];
                Assert.InRange(source, 0, chapter.BodyText.Length - 1);
                positions.TryAdd(source, (run.OriginX + run.X[i], run.OriginY));
            }
        }
        return positions;
    }

    [Theory]
    [InlineData("10 000")]
    [InlineData("10磅∶5磅")]
    [InlineData("3∶4")]
    [InlineData("3/4")]
    [InlineData("3|/|4")]
    [InlineData("12.5%")]
    [InlineData("75％")]
    [InlineData("read|ing")]
    [InlineData("reading")]
    public void MixedTokensKeepSourceOffsetsAndNaturalInternalSpacing(string token)
    {
        using var engine = CreateEngine();
        const string prefix = "中文排版示例数字与英文";
        var text = prefix + token + "继续阅读这一段文字直到末尾。";
        var offsets = Enumerable.Range(prefix.Length, token.Replace("|", "").Length).ToArray();
        var reference = Compose(engine, text, 900, justify: false);
        for (var width = 170; width <= 310; width += 7)
        {
            var actual = Compose(engine, text, width);
            foreach (var i in offsets)
            {
                Assert.Equal(actual[prefix.Length].Y, actual[i].Y);
                var expected = reference[i].X - reference[prefix.Length].X;
                Assert.InRange(Math.Abs(actual[i].X - actual[prefix.Length].X - expected), 0f, 0.02f);
            }
        }
    }

    [Fact]
    public void LatinProseDoesNotUseThousandsSeparatorAsWordSpace()
    {
        using var engine = CreateEngine();
        const string text = "We saw 10 000 red and blue dots on the map";
        var start = text.IndexOf('1');
        var reference = Compose(engine, text, 900, justify: false);
        for (var width = 135; width <= 230; width += 7)
        {
            var actual = Compose(engine, text, width);
            Assert.Equal(actual[start].Y, actual[start + 5].Y);
            var expected = reference[start + 5].X - reference[start].X;
            Assert.InRange(Math.Abs(actual[start + 5].X - actual[start].X - expected), 0f, 0.02f);
        }
    }

    [Fact]
    public void OversizeRatiosAndWordsWrapWithoutLosingSourceCharacters()
    {
        using var engine = CreateEngine();
        const string text = "甲10磅∶5磅乙12345678901234567890丙abcdefghijklmnopqrst末";
        foreach (var width in new[] { 48, 60, 72 })
        {
            var positions = Compose(engine, text, width);
            Assert.Equal(Enumerable.Range(0, text.Length), positions.Keys.Order());
        }
    }

    [Fact]
    public void NestedQuotesStayWithTheRatioAndClosingPunctuation()
    {
        using var engine = CreateEngine();
        const string text = "一二三四五六七八九十“《3∶4》。”随后继续叙述。";
        for (var width = 168; width <= 252; width += 5)
        {
            var positions = Compose(engine, text, width);
            foreach (var line in positions.GroupBy(pair => pair.Value.Y))
            {
                Assert.False(TypesetText.IsProhibitedAtLineStart(text[line.Min(pair => pair.Key)]));
                Assert.False(TypesetText.IsProhibitedAtLineEnd(text[line.Max(pair => pair.Key)]));
            }
        }
    }

    [Fact]
    public void WidowControlBorrowsOneHanCharacterForASingleCharacterLastLine()
    {
        using var engine = CreateEngine();
        const string text = "一二三四五六七八九";
        var original = Compose(engine, text, 150);
        var balanced = Compose(engine, text, 150, balance: true);
        Assert.NotEqual(original[7].Y, original[8].Y);
        Assert.Equal(balanced[7].Y, balanced[8].Y);
        Assert.NotEqual(balanced[6].Y, balanced[7].Y);
    }
}
