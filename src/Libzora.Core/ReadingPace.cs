namespace Libzora.Core;

/// <summary>Only words with a measured duration contribute to pace. Later words still count toward the lifetime total.</summary>
public sealed record ReadingPace(long TotalWords, long SampleMilliseconds, long SampleWords)
{
    public double AverageWordsPerMinute => SampleMilliseconds > 0 && SampleWords > 0
        ? SampleWords * 60_000d / SampleMilliseconds : 0;

    public static int CountWords(ReadOnlySpan<char> text)
    {
        var (characters, words) = ReaderReadingTimeEstimate.CountUnits(text);
        return characters + words;
    }
}
