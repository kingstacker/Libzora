using Libzora.Core;
using Xunit;

namespace Libzora.Tests;

public sealed class ReadingWordSamplerTests
{
    private readonly object _chapter = new();
    private readonly ReadingWordSampler _sampler = new();
    private ReadingWordPage Page(int index) => new(_chapter, index, index + 1, new string('文', 100).AsMemory());

    [Fact]
    public void OnlyTheOutgoingPageIsSampledAndRepaintsDoNotRestartTheClock()
    {
        var first = Page(0);
        var second = Page(1);
        Assert.Equal(default, _sampler.Observe(first, 0, false, true));
        Assert.Equal(default, _sampler.Observe(first, 9_000, false, true));
        Assert.Equal(new ReadingWordDelta(100, 10_000), _sampler.Observe(second, 10_000, true, true));
        Assert.Equal(default, _sampler.Observe(second, 17_000, true, false));
        Assert.Equal(new ReadingWordDelta(100, 0), _sampler.Observe(Page(2), 30_000, true, false));
    }

    [Fact]
    public void SpreadsCountBothPagesAndChapterTurnsUseOnlyTheOutgoingTail()
    {
        var spread = new ReadingWordPage(_chapter, 0, 2, "one two".AsMemory(), "三四".AsMemory());
        _sampler.Observe(spread, 0, false, true);
        Assert.Equal(new ReadingWordDelta(4, 0), _sampler.Observe(Page(2), 5_000, true, true));
        var tail = _sampler.FinishPage(15_000, true);
        Assert.Equal(new ReadingWordDelta(100, 10_000), tail);
        Assert.Equal(default, _sampler.FinishPage(22_000, true));
        Assert.Equal(default, _sampler.Observe(Page(0) with { Chapter = new object() }, 23_000, false, true));
    }

    [Fact]
    public void JumpsReflowsBackgroundAndListeningNeverCreditSkippedText()
    {
        _sampler.Observe(Page(0), 0, false, true);
        Assert.Equal(default, _sampler.Observe(Page(1), 10_000, false, true));
        Assert.Equal(default, _sampler.Observe(Page(5), 20_000, true, true));
        Assert.Equal(default, _sampler.Observe(Page(4), 30_000, true, true));
        Assert.Equal(default, _sampler.Observe(Page(5) with { Chapter = new object() }, 40_000, true, true));
        _sampler.Pause();
        Assert.Equal(default, _sampler.FinishPage(50_000, true));
        Assert.Equal(default, _sampler.Observe(Page(6), 60_000, true, true));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(2_500)]
    [InlineData(120_001)]
    public void SkimsAndIdleGapsAreNotReading(long elapsed)
    {
        _sampler.Observe(Page(0), 0, false, true);
        Assert.Equal(default, _sampler.Observe(Page(1), elapsed, true, true));
    }

    [Fact]
    public void RemainingTimeUsesWeightedPaceWithoutCountingUnmeasuredWords()
    {
        var pace = new ReadingPace(50_000, 180_000, 900);
        Assert.Equal(120, ReadingWordSampler.RemainingSeconds(600, pace.AverageWordsPerMinute));
        Assert.Equal(0, ReadingWordSampler.RemainingSeconds(0, pace.AverageWordsPerMinute));
        Assert.Null(ReadingWordSampler.RemainingSeconds(600, 0));
        Assert.Null(ReadingWordSampler.RemainingSeconds(double.NaN, 300));
    }
}
