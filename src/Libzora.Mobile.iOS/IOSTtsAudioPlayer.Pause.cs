using AVFoundation;
using Foundation;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile.Views;

namespace Libzora.iOSHead;

internal sealed partial class IOSTtsAudioPlayer : ITtsAudioPausePlayer, INativeSpeechMediaClock
{
    public event Action? AudioStarted;

    public (double Elapsed, double Duration)? ReadSegmentTime()
    {
        lock (_gate)
        {
            if (_isPlayingSilence || _player is not { } player || !(player.Playing || IsPaused)) return null;
            return (player.CurrentTime, player.Duration);
        }
    }

    public async Task PlayWithPauseAsync(
        string audioPath,
        TimeSpan trailingPause,
        CancellationToken cancellationToken = default)
    {
        var shouldPause = trailingPause > TimeSpan.Zero;
#if DEBUG
        if (IOSTtsBufferDiagnostics.Enabled) shouldPause = false;
#endif
        var silenceTask = shouldPause
            ? PrepareSilencePlayerAsync(audioPath, trailingPause, cancellationToken)
            : null;
        try
        {
            await PlaySingleFileAsync(audioPath, isSilence: false, cancellationToken).ConfigureAwait(false);
            if (silenceTask is null) return;

            cancellationToken.ThrowIfCancellationRequested();
            var (silencePath, silencePlayer) = await silenceTask.ConfigureAwait(false);
            silenceTask = null;
            if (!string.IsNullOrWhiteSpace(silencePath) && silencePlayer is not null)
                await PlaySingleFileAsync(silencePath, isSilence: true, cancellationToken, silencePlayer)
                    .ConfigureAwait(false);
        }
        finally
        {
            await DisposeUnusedPreparedSilenceAsync(silenceTask).ConfigureAwait(false);
        }
    }

    private Task PlaySingleFileAsync(
        string audioPath,
        bool isSilence,
        CancellationToken cancellationToken)
        => PlaySingleFileAsync(audioPath, isSilence, cancellationToken, preparedPlayer: null);

    private async Task PlaySingleFileAsync(
        string audioPath,
        bool isSilence,
        CancellationToken cancellationToken,
        AVAudioPlayer? preparedPlayer)
    {
        AVAudioPlayer? player = preparedPlayer;
        if (!isSilence && player is null)
        {
            lock (_gate)
            {
                if (string.Equals(_preloadedAudioPath, audioPath, StringComparison.Ordinal) && _preloadedPlayer is not null)
                {
                    player = _preloadedPlayer;
                    _preloadedPlayer = null;
                    _preloadedAudioPath = null;
                }
            }
        }

        try
        {
            StopInternal(clearDesiredNext: !isSilence, disposePreloaded: false);
            PrepareAudioSession();

            if (player is null)
            {
                if (!File.Exists(audioPath))
                    throw new InvalidOperationException("朗读音频文件不存在。");

                player = isSilence ? OpenSilenceAudioPlayer(audioPath) : OpenAudioPlayer(audioPath);
                if (player is null)
                {
#if DEBUG
                    if (!isSilence) IOSTtsBufferDiagnostics.Failure("decode");
#endif
                    throw new InvalidOperationException("无法打开朗读音频。");
                }
                player.PrepareToPlay();
            }
        }
        catch
        {
            player?.Dispose();
            throw;
        }

        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.FinishedPlaying += (_, _) => finished.TrySetResult();
        player.DecoderError += (_, _) => finished.TrySetException(new InvalidOperationException("朗读音频解码失败。"));

        var pausedByInterruption = false;
        lock (_gate)
        {
            _player = player;
            _finished = finished;
            _isPlayingSilence = isSilence;
            if (_interrupted)
            {
                IsPaused = true;
                _resumeAfterInterruption = true;
                pausedByInterruption = true;
            }
            else
            {
                IsPaused = false;
            }
        }

        if (pausedByInterruption)
        {
            ExternalPauseStateChanged?.Invoke(true);
        }
        else if (!player.Play())
        {
#if DEBUG
            if (!isSilence) IOSTtsBufferDiagnostics.Failure("start");
#endif
            Release(player);
            throw new InvalidOperationException("音频播放失败。");
        }

#if DEBUG
        if (!isSilence && !pausedByInterruption) IOSTtsBufferDiagnostics.AudioStarted();
#endif
        using var registration = cancellationToken.Register(Stop);
        try
        {
            if (!isSilence) AudioStarted?.Invoke();
            await finished.Task.ConfigureAwait(false);
#if DEBUG
            if (!isSilence) IOSTtsBufferDiagnostics.AudioEnded();
#endif
        }
        finally
        {
            Release(player);
        }
    }

    private static async Task<(string? Path, AVAudioPlayer? Player)> PrepareSilencePlayerAsync(
        string audioPath,
        TimeSpan trailingPause,
        CancellationToken cancellationToken)
    {
        try
        {
            var silencePath = await TtsSilenceFileCache.Shared
                .GetOrCreateSilenceWavAsync(audioPath, trailingPause, cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(silencePath))
                return (null, null);

            cancellationToken.ThrowIfCancellationRequested();
            var player = OpenSilenceAudioPlayer(silencePath);
            if (player is null)
                return (null, null);

            player.PrepareToPlay();
            return (silencePath, player);
        }
        catch (OperationCanceledException)
        {
            return (null, null);
        }
        catch
        {
            return (null, null);
        }
    }

    private static async Task DisposeUnusedPreparedSilenceAsync(
        Task<(string? Path, AVAudioPlayer? Player)>? silenceTask)
    {
        if (silenceTask is null) return;
        try
        {
            var (_, player) = await silenceTask.ConfigureAwait(false);
            player?.Dispose();
        }
        catch
        {
        }
    }

    private static AVAudioPlayer? OpenSilenceAudioPlayer(string silencePath)
        => AVAudioPlayer.FromUrl(NSUrl.FromFilename(silencePath), AVFileTypes.Wave, out _)
            ?? AVAudioPlayer.FromUrl(NSUrl.FromFilename(silencePath));
}
