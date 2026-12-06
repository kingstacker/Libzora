using Android.Media;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.AndroidHead;

/// <summary>
/// Plays rendered TTS segments with look-ahead preparation, playback clock
/// position reporting, and exact-format trailing silence playback.
/// </summary>
internal sealed class AndroidTtsAudioPlayer
    : ITtsAudioPlayer, ITtsAudioPausePlayer, ITtsPlaybackClock, ITtsAudioPreloader
{
    private readonly object _gate = new();
    private MediaPlayer? _player;
    private TaskCompletionSource? _finished;
    private MediaPlayer? _preloadedPlayer;
    private string? _preloadedAudioPath;
    private bool _isPlayingSilence;
    private bool _disposed;

    public bool IsAvailable => !_disposed;

    public string? UnavailableReason => null;

    public bool IsPaused { get; private set; }

    public bool TryGetPosition(out TimeSpan position)
    {
        lock (_gate)
        {
            if (_disposed || _isPlayingSilence || _player is null)
            {
                position = default;
                return false;
            }
            try
            {
                if (!_player.IsPlaying && !IsPaused)
                {
                    position = default;
                    return false;
                }
                var ms = _player.CurrentPosition;
                if (ms < 0)
                {
                    position = default;
                    return false;
                }
                position = TimeSpan.FromMilliseconds(ms);
                return true;
            }
            catch
            {
                position = default;
                return false;
            }
        }
    }

    public bool TryGetDuration(out TimeSpan duration)
    {
        lock (_gate)
        {
            if (_disposed || _isPlayingSilence || _player is null)
            {
                duration = default;
                return false;
            }
            try
            {
                var ms = _player.Duration;
                if (ms <= 0)
                {
                    duration = default;
                    return false;
                }
                duration = TimeSpan.FromMilliseconds(ms);
                return true;
            }
            catch
            {
                duration = default;
                return false;
            }
        }
    }

    public void PrepareNextAudio(string audioPath)
    {
        if (_disposed || string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath))
            return;

        var fullPath = Path.GetFullPath(audioPath);
        lock (_gate)
        {
            if (_disposed
                || (_preloadedPlayer is not null
                    && string.Equals(_preloadedAudioPath, fullPath, StringComparison.Ordinal)))
            {
                return;
            }
        }

        MediaPlayer? candidate = null;
        try
        {
            candidate = new MediaPlayer();
            candidate.SetDataSource(fullPath);
            candidate.Prepare();
        }
        catch
        {
            DisposeQuietly(candidate);
            return;
        }

        MediaPlayer? stale = null;
        lock (_gate)
        {
            if (_disposed || string.Equals(_preloadedAudioPath, fullPath, StringComparison.Ordinal))
            {
                stale = candidate;
            }
            else
            {
                stale = _preloadedPlayer;
                _preloadedPlayer = candidate;
                _preloadedAudioPath = fullPath;
            }
        }
        DisposeQuietly(stale);
    }

    public void ClearPreparedAudio()
    {
        MediaPlayer? stale;
        lock (_gate)
        {
            stale = _preloadedPlayer;
            _preloadedPlayer = null;
            _preloadedAudioPath = null;
        }
        DisposeQuietly(stale);
    }

    public Task PlayAsync(string audioPath, CancellationToken cancellationToken = default)
        => PlaySingleFileAsync(audioPath, isSilence: false, cancellationToken);

    public async Task PlayWithPauseAsync(
        string audioPath,
        TimeSpan trailingPause,
        CancellationToken cancellationToken = default)
    {
        var silenceTask = trailingPause > TimeSpan.Zero
            ? TtsSilenceFileCache.Shared.GetOrCreateSilenceWavAsync(audioPath, trailingPause, cancellationToken)
            : null;
        try
        {
            await PlaySingleFileAsync(audioPath, isSilence: false, cancellationToken).ConfigureAwait(false);
            if (silenceTask is null) return;

            cancellationToken.ThrowIfCancellationRequested();
            var silencePath = await silenceTask.ConfigureAwait(false);
            silenceTask = null;
            if (!string.IsNullOrWhiteSpace(silencePath))
                await PlaySingleFileAsync(silencePath, isSilence: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (silenceTask is not null)
            {
                try { await silenceTask.ConfigureAwait(false); }
                catch { }
            }
        }
    }

    private async Task PlaySingleFileAsync(
        string audioPath,
        bool isSilence,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(audioPath);
        var fullPath = Path.GetFullPath(audioPath);
        cancellationToken.ThrowIfCancellationRequested();

        MediaPlayer? preloaded = null;
        if (!isSilence)
        {
            lock (_gate)
            {
                if (_preloadedPlayer is not null
                    && string.Equals(_preloadedAudioPath, fullPath, StringComparison.Ordinal))
                {
                    preloaded = _preloadedPlayer;
                    _preloadedPlayer = null;
                    _preloadedAudioPath = null;
                }
            }
        }

        StopCurrentPlayback();

        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = preloaded ?? new MediaPlayer();
        player.Completion += (_, _) => finished.TrySetResult();
        player.Error += (_, e) =>
        {
            e.Handled = true;
            finished.TrySetException(new InvalidOperationException("音频播放失败。"));
        };
        if (preloaded is null)
        {
            if (!File.Exists(fullPath))
            {
                player.Dispose();
                throw new FileNotFoundException("TTS 音频文件不存在。", fullPath);
            }
            player.SetDataSource(fullPath);
            player.Prepare();
        }

        lock (_gate)
        {
            if (_disposed)
            {
                DisposeQuietly(player);
                throw new ObjectDisposedException(nameof(AndroidTtsAudioPlayer));
            }
            _player = player;
            _finished = finished;
            _isPlayingSilence = isSilence;
            IsPaused = false;
        }
        player.Start();

        using var registration = cancellationToken.Register(StopCurrentPlayback);
        try
        {
            await finished.Task.ConfigureAwait(false);
        }
        finally
        {
            Release(player);
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (_player is not { IsPlaying: true } player) return;
            player.Pause();
            IsPaused = true;
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (_player is not { } player || !IsPaused) return;
            player.Start();
            IsPaused = false;
        }
    }

    public void Stop()
    {
        ClearPreparedAudio();
        StopCurrentPlayback();
    }

    private void StopCurrentPlayback()
    {
        MediaPlayer? player;
        lock (_gate)
        {
            player = _player;
            _finished?.TrySetCanceled();
        }
        if (player is not null) Release(player);
    }

    private void Release(MediaPlayer player)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_player, player)) return;
            _player = null;
            _finished = null;
            _isPlayingSilence = false;
            IsPaused = false;
        }
        try
        {
            player.Stop();
        }
        catch (Java.Lang.IllegalStateException)
        {
            // Already stopped by completion.
        }
        DisposeQuietly(player);
    }

    private static void DisposeQuietly(MediaPlayer? player)
    {
        if (player is null) return;
        try { player.Release(); }
        catch { }
        try { player.Dispose(); }
        catch { }
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
