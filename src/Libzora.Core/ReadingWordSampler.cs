namespace Libzora.Core;

/// <summary>A committed page or spread. Text offsets refer to the source, never rendered glyphs.</summary>
public readonly record struct ReadingWordPage(
    object Chapter, int First, int Next, ReadOnlyMemory<char> Text, ReadOnlyMemory<char> Second = default)
{
    public int Words => ReadingPace.CountWords(Text.Span) + ReadingPace.CountWords(Second.Span);
}

public readonly record struct ReadingWordDelta(int Words, long SampleMilliseconds);

/// <summary>One foreground reader session. Only a confirmed forward movement can finish a page.</summary>
public sealed class ReadingWordSampler
{
    private ReadingWordPage? _page;
    private long _started;

    public void Pause() => _page = null;

    public ReadingWordDelta Observe(ReadingWordPage page, long now, bool forward, bool learning)
    {
        var previous = _page;
        if (previous is { } same && ReferenceEquals(same.Chapter, page.Chapter)
            && same.First == page.First && same.Next == page.Next && same.Text.Equals(page.Text)
            && same.Second.Equals(page.Second)) return default;

        var delta = forward && previous is { } from && ReferenceEquals(from.Chapter, page.Chapter)
            && from.Next == page.First ? FinishPage(now, learning) : default;
        _page = page;
        _started = now;
        return delta;
    }

    // At a chapter handoff the next host can be preloaded or replace the
    // current one. Capture the outgoing page before awaiting navigation; the
    // caller commits this delta only after the adjacent chapter is installed.
    public ReadingWordDelta FinishPage(long now, bool learning)
    {
        var elapsed = now - _started;
        if (_page is not { } page || elapsed < 2_000 || elapsed > ReadingActivityClock.IdleLimit.TotalMilliseconds)
            return default;
        var words = page.Words;
        // Reject rapid skimming. A short heading can count towards the total
        // but must not set the user's pace for all subsequent books.
        if (words == 0 || words * 1_000L > elapsed * 30) return default;
        var sample = learning && words >= 30 && elapsed >= 5_000 && words * 60_000L >= elapsed * 30;
        _page = null; // Repeated attempts to turn past the end cannot credit it twice.
        return new(words, sample ? elapsed : 0);
    }

    public static double? RemainingSeconds(double remainingWords, double wordsPerMinute) =>
        wordsPerMinute > 0 && double.IsFinite(wordsPerMinute) && remainingWords >= 0 && double.IsFinite(remainingWords)
            ? remainingWords * 60 / wordsPerMinute : null;
}
