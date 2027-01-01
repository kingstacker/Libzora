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
        bool justify = true, bool balance = false, float fontSize = 18)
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
            BaseFontSize = fontSize, ViewportWidth = width + 48, InsetHorizontal = 24, ViewportHeight = 1600,
            NaturalLatinTypography = true, CjkLatinSpacing = true, HyphenateEnglish = true,
            HangingPunctuation = false, AvoidWidowsAndOrphans = balance, ParagraphIndent = false,
        };
        var page = Assert.Single(engine.Compose(chapter, options).Pages);
        var positions = new Dictionary<int, (float X, float Y)>();
        foreach (var run in page.Runs)
        {
            var logicalX = run.OriginX + (run.InkShiftX?[0] ?? 0);
            Assert.True(logicalX + run.FlowAdvance <= width + 24.1f, $"Overflow at width {width} in {text}");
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

    [Theory]
    [InlineData(16, "1954年")]
    [InlineData(20, "Mechanics")]
    [InlineData(26, "1954年")]
    public void JustifiedProseSharesSlackWithPreviousLineBeforeLongToken(float em, string token)
    {
        using var engine = CreateEngine();
        var text = new string('文', 29) + token + "继续阅读";
        var width = 16.1f * em;
        var left = Compose(engine, text, width, justify: false, fontSize: em);
        var actual = Compose(engine, text, width, fontSize: em);
        Assert.Equal(Enumerable.Range(0, text.Length), actual.Keys.Order());
        Assert.Equal(left[0].Y, left[15].Y);
        Assert.NotEqual(actual[0].Y, actual[15].Y);
        Assert.NotEqual(actual[28].Y, actual[29].Y);
        Assert.Equal(actual[29].Y, actual[28 + token.Length].Y);
        var rows = Enumerable.Range(0, 29).Select(i => actual[i]).GroupBy(p => p.Y).ToArray();
        Assert.Equal(2, rows.Length);
        foreach (var row in rows)
        {
            Assert.Equal(24 + width, row.Last().X + em, 1);
            Assert.InRange(row.ElementAt(1).X - row.First().X, em, 1.18f * em);
        }
        Assert.Equal(left[text.Length - 1].X, actual[text.Length - 1].X, 2);
    }

    [Fact]
    public void BalancingNeverMovesTextAcrossAnExplicitPageAnchor()
    {
        using var engine = CreateEngine();
        var text = new string('文', 29) + "1954年继续阅读";
        var chapter = new ChapterContent
        {
            ChapterPath = "anchor.xhtml", BodyText = text,
            Blocks = [new ContentBlock { Justify = true, Items = [new InlineItem { Text = text, TextStart = 0 }] }],
        };
        var options = new TypesetLayoutOptions
        {
            BaseFontSize = 20, ViewportWidth = 370, InsetHorizontal = 24, ViewportHeight = 800,
            CjkLatinSpacing = true, ParagraphIndent = false,
        };
        var pages = engine.Compose(chapter, options, pageStartTextOffset: 16).Pages;
        Assert.Equal(2, pages.Count);
        Assert.Equal(16, pages[1].TextStartOffset);
        Assert.Equal(Enumerable.Range(0, text.Length), pages.SelectMany(p => p.Runs)
            .SelectMany(r => Enumerable.Range(r.TextStart, r.TextLength)));
    }

    [Fact]
    public void FirstLineBeforeLongWordUsesOnlyBoundedCjkSpacing()
    {
        using var engine = CreateEngine();
        var text = new string('文', 12) + "Mechanics继续阅读";
        var actual = Compose(engine, text, 16 * 18);
        Assert.NotEqual(actual[11].Y, actual[12].Y);
        Assert.InRange(actual[11].X - actual[0].X, 11 * 18 * 1.15f, 11 * 18 * 1.25f);
        Assert.Equal(actual[12].Y, actual[20].Y);
    }

    [Fact]
    public void CanBreakAfterCommaWithoutDoublingTheGapBetweenLatinWords()
    {
        using var engine = CreateEngine();
        const string text = "于城市、城市化、环境、可持续发展、复杂性、圣塔菲研究所（Santa Fe Institute）的问题和主题。";
        const float em = 21.6f;
        var left = Compose(engine, text, 354, justify: false, fontSize: em);
        var actual = Compose(engine, text, 354, fontSize: em);
        var moved = text.IndexOf('复');
        Assert.Equal(left[0].Y, left[moved].Y);
        Assert.Equal(actual[0].Y, actual[moved - 1].Y);
        Assert.Equal(actual[moved + 1].Y, actual[moved].Y);
        var s = text.IndexOf('S');
        var f = text.IndexOf('F');
        Assert.Equal(actual[s].Y, actual[f].Y);
        var extra = actual[f].X - actual[s].X - (left[f].X - left[s].X);
        Assert.InRange(extra, 0, em * 0.25f + 0.01f);
    }

    [Fact]
    public void MixedLineWithMoreLatinLettersExpandsOnlyOutsideWords()
    {
        using var engine = CreateEngine();
        const string text = "科普杂志（Popular Mechanics）的一篇文章。";
        var start = text.IndexOf('P');
        var next = text.IndexOf('M');
        var left = Compose(engine, text, 180, justify: false);
        var actual = Compose(engine, text, 180);
        Assert.NotEqual(actual[start].Y, actual[next].Y);
        Assert.True(actual[start].X > left[start].X);
        for (var i = start; i < next - 1; i++)
        {
            Assert.Equal(actual[start].Y, actual[i].Y);
            Assert.Equal(left[i].X - left[start].X, actual[i].X - actual[start].X, 2);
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
    public void ParenthesizedDomainWrapsAtDotWhenClosingMarksWouldOverflow()
    {
        using var engine = CreateEngine();
        const string text = "访问网站（www.examplearchive.co.uk）。";
        var reference = Compose(engine, text, 900, justify: false);
        var open = text.IndexOf('（');
        var last = text.Length - 1;
        var width = reference[last].X - reference[open].X - 4;
        var actual = Compose(engine, text, width);
        Assert.Equal(Enumerable.Range(0, text.Length), actual.Keys.Order());
        Assert.Equal(actual[open].Y, actual[open + 1].Y);
        Assert.NotEqual(actual[open].Y, actual[last].Y);
        var start = actual.First(p => p.Value.Y == actual[last].Y).Key;
        Assert.Equal('.', text[start - 1]);
        Assert.Equal(actual[last - 2].Y, actual[last].Y);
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
