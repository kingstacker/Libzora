using AVFoundation;
using Foundation;

namespace Libzora.iOSHead;

internal sealed partial class IOSTtsAudioPlayer
{
    private static AVAudioPlayer? OpenAudioPlayer(string audioPath)
    {
#if DEBUG
        // The offline timing fixture uses generated PCM rather than a network
        // MP3. Tell the decoder its format despite the shared cache suffix.
        if (IOSTtsBufferDiagnostics.Enabled)
            return AVAudioPlayer.FromUrl(NSUrl.FromFilename(audioPath), AVFileTypes.Wave, out _);
#endif
        return AVAudioPlayer.FromUrl(NSUrl.FromFilename(audioPath));
    }

    public void PrepareNextAudio(string audioPath)
    {
        if (string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath))
            return;
        lock (_gate)
        {
            if (_disposed
                || (string.Equals(_preloadedAudioPath, audioPath, StringComparison.Ordinal)
                    && _preloadedPlayer is not null))
            {
                return;
            }
        }

        var candidate = OpenAudioPlayer(audioPath);
        if (candidate is null) return;
        candidate.PrepareToPlay();

        AVAudioPlayer? stale = null;
        lock (_gate)
        {
            if (_disposed || string.Equals(_preloadedAudioPath, audioPath, StringComparison.Ordinal))
            {
                stale = candidate;
            }
            else
            {
                stale = _preloadedPlayer;
                _preloadedPlayer = candidate;
                _preloadedAudioPath = audioPath;
            }
        }
        stale?.Dispose();
    }

    public void ClearPreparedAudio()
    {
        AVAudioPlayer? stale;
        lock (_gate)
        {
            stale = _preloadedPlayer;
            _preloadedPlayer = null;
            _preloadedAudioPath = null;
        }
        stale?.Dispose();
    }
}
