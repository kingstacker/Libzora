using Libzora.Core;

namespace Libzora.Tests;

public sealed class TtsStartupWindowTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void StartupRampPreservesSourceOffsetsAndDefaultMergingOutsideTheStartingWindow(int startingSentence)
    {
        var source = string.Concat(Enumerable.Range(0, 12).Select(i => $"{i:D2}第一句话好。"));
        var sentences = TtsTextSegmenter.SplitPlainTextSentences(source, 120);
        var start = sentences[startingSentence].Start + 1;
        var merged = TtsTextSegmenter.MergeAdjacentSegments(source, sentences, 32,
            start, unmergedSentenceCount: 2, firstMergedTargetCharacters: 16);

        var window = merged.SkipWhile(segment => segment.End <= start).ToArray();
        Assert.Equal(sentences[startingSentence], window[0]);
        Assert.Equal(sentences[startingSentence + 1], window[1]);
        Assert.Equal(16, window[2].Length);
        Assert.Equal(32, window[3].Length);
        Assert.Equal(source, string.Concat(merged.Select(segment => segment.Text)));
        Assert.All(merged, segment => Assert.Equal(source.Substring(segment.Start, segment.Length), segment.Text));
    }

    [Fact]
    public void StartingInWhitespaceStillKeepsTheFollowingSentencesSmall()
    {
        const string source = "  标题。\n第一句。第二句。第三句。第四句。";
        var sentences = TtsTextSegmenter.SplitPlainTextSentences(source, 120);
        var merged = TtsTextSegmenter.MergeAdjacentSegments(source, sentences, 300,
            0, unmergedSentenceCount: 3, firstMergedTargetCharacters: 20);
        Assert.Equal(sentences.Take(3), merged.Take(3));
        Assert.Equal("第三句。第四句。", merged[3].Text);
    }

    [Fact]
    public void StartupWindowAtChapterEndDoesNotOverflowOrDropTheFinalSentence()
    {
        const string source = "第一句。第二句。第三句。";
        var sentences = TtsTextSegmenter.SplitPlainTextSentences(source, 120);
        var merged = TtsTextSegmenter.MergeAdjacentSegments(source, sentences, 300,
            sentences[^1].Start, unmergedSentenceCount: int.MaxValue, firstMergedTargetCharacters: 150);
        Assert.Equal(source, string.Concat(merged.Select(segment => segment.Text)));
        Assert.Equal(sentences[^1], merged[^1]);
    }
}
