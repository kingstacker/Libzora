namespace Libzora.Core;

[Flags]
public enum TtsMediaCommand
{
    None = 0,
    Play = 1,
    Pause = 2,
    Toggle = 4,
    Previous = 8,
    Next = 16
}

/// <summary>One continuous reading session. Segment numbers are one-based, not timestamps.</summary>
public sealed record TtsMediaInfo(
    int Generation, string Title, string Author, string Album, string? CoverPath,
    bool Paused, double Speed, TtsMediaCommand Commands)
{
    public bool Allows(TtsMediaCommand command) => command != TtsMediaCommand.None && (Commands & command) == command;
}

/// <summary>Owned by the reader window. System callbacks may arrive off the UI thread.</summary>
public interface ITtsMediaControls : IDisposable
{
    void Update(TtsMediaInfo info, Action<TtsMediaCommand> dispatch);
    void Clear();
}
