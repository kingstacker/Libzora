using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.ApplicationServices.Tts;

public sealed partial class TtsService
{
    // Don't claim the system player during startup or if synthesis fails before first audio.
    private int _mediaPlaybackGeneration = -1;

    public TtsMediaInfo? GetMediaInfo(string title, string author, string chapter, string? coverPath)
    {
        lock (_gate)
        {
            if (!HasMediaSession()) return null;
            if (string.IsNullOrWhiteSpace(title)) title = "Libzora";
            if (string.IsNullOrWhiteSpace(chapter)) chapter = title;
            var album = _segmentIndex > 0 && _segmentCount > 0
                ? $"{chapter} · {_segmentIndex}/{_segmentCount}" : chapter;
            // Keep the same item playing during short synthesis and chapter gaps. A TTS
            // segment has no reliable chapter-wide duration to expose for seeking.
            return new(_generation, title, author, album, coverPath,
                _state == TtsPlaybackState.Paused, _settings.Speed, MediaCommands());
        }
    }

    private bool HasMediaSession() => !_disposed && _mediaPlaybackGeneration == _generation && _settings.SystemMediaControls
        && !_isSelectionPlayback && !_previewInProgress && _player is not null
        && _state is TtsPlaybackState.Playing or TtsPlaybackState.Paused
            or TtsPlaybackState.Generating or TtsPlaybackState.AdvancingChapter;

    private TtsMediaCommand MediaCommands()
    {
        if (_state == TtsPlaybackState.AdvancingChapter) return TtsMediaCommand.None;
        var commands = _state switch
        {
            TtsPlaybackState.Paused => TtsMediaCommand.Play | TtsMediaCommand.Toggle,
            TtsPlaybackState.Playing => TtsMediaCommand.Pause | TtsMediaCommand.Toggle,
            TtsPlaybackState.Generating when _currentSegmentIndex >= 0 && _engine?.Id == FishAudioTtsEngine.ProviderId
                => TtsMediaCommand.Pause | TtsMediaCommand.Toggle,
            _ => TtsMediaCommand.None
        };
        // A skip stops the underlying player; never let a headset skip restart paused audio.
        if (_state == TtsPlaybackState.Paused) return commands;
        if (CanSkipPrevious) commands |= TtsMediaCommand.Previous;
        if (CanSkipNext) commands |= TtsMediaCommand.Next;
        return commands;
    }

    public bool TryHandleMediaCommand(int generation, TtsMediaCommand command)
    {
        // Revalidate on delivery: a queued headphone event may outlive the book or the session.
        lock (_gate)
        {
            if (generation != _generation || !HasMediaSession() || (MediaCommands() & command) == 0)
                return false;
        }
        switch (command)
        {
            case TtsMediaCommand.Play:
            case TtsMediaCommand.Pause:
            case TtsMediaCommand.Toggle:
                PauseOrResume();
                return true;
            case TtsMediaCommand.Previous:
            case TtsMediaCommand.Next:
                _ = SkipSegmentAsync(command == TtsMediaCommand.Next ? 1 : -1);
                return true;
            default:
                return false;
        }
    }
}
