using Libzora.Core;
using NAudio.Wave;

namespace Libzora.Platform.Windows;

/// <summary>Windows MP3/WAV output for cached TTS audio with exact-format trailing silence.</summary>
public sealed class WindowsTtsAudioPlayer : ITtsAudioPlayer, ITtsPlaybackClock, ITtsAudioPausePlayer
{
    private readonly object _gate = new();
    private readonly Func<string, TimeSpan, ITtsWaveOutput> _outputFactory;
    private ITtsWaveOutput? _output;
    private TaskCompletionSource<object?>? _completion;
    private bool _paused;
    private bool _disposed;

    public WindowsTtsAudioPlayer()
        : this((audioPath, trailingPause) => new NAudioWaveOutput(CreateReader(audioPath), trailingPause))
    {
    }

    internal WindowsTtsAudioPlayer(Func<string, ITtsWaveOutput> outputFactory)
    {
        ArgumentNullException.ThrowIfNull(outputFactory);
        _outputFactory = (audioPath, _) => outputFactory(audioPath);
    }

    internal WindowsTtsAudioPlayer(Func<string, TimeSpan, ITtsWaveOutput> outputFactory)
    {
        ArgumentNullException.ThrowIfNull(outputFactory);
        _outputFactory = outputFactory;
    }

    public bool IsAvailable => !_disposed && OperatingSystem.IsWindows();

    public string? UnavailableReason
        => OperatingSystem.IsWindows()
            ? null
            : "Windows 音频播放器只能在 Windows 上使用。";

    public bool IsPaused
    {
        get
        {
            lock (_gate) return _paused;
        }
    }

    public bool TryGetPosition(out TimeSpan position)
    {
        lock (_gate)
        {
            if (_disposed || _output is null)
            {
                position = TimeSpan.Zero;
                return false;
            }
            try
            {
                position = _output.CurrentTime;
                return position >= TimeSpan.Zero;
            }
            catch (ObjectDisposedException)
            {
                position = TimeSpan.Zero;
                return false;
            }
        }
    }

    public Task PlayAsync(
        string audioPath,
        CancellationToken cancellationToken = default)
        => PlayCoreAsync(audioPath, TimeSpan.Zero, cancellationToken);

    public Task PlayWithPauseAsync(
        string audioPath,
        TimeSpan trailingPause,
        CancellationToken cancellationToken = default)
        => PlayCoreAsync(audioPath, trailingPause, cancellationToken);

    private Task PlayCoreAsync(
        string audioPath,
        TimeSpan trailingPause,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(audioPath);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(UnavailableReason);
        if (!File.Exists(audioPath))
            throw new FileNotFoundException("TTS 音频文件不存在。", audioPath);
        cancellationToken.ThrowIfCancellationRequested();

        Stop();

        var output = _outputFactory(audioPath, trailingPause > TimeSpan.Zero ? trailingPause : TimeSpan.Zero);
        var completion = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = false;
        lock (_gate)
        {
            if (_disposed)
            {
                disposed = true;
            }
            else
            {
                _output = output;
                _completion = completion;
                _paused = false;
            }
        }
        if (disposed)
        {
            output.Dispose();
            throw new ObjectDisposedException(nameof(WindowsTtsAudioPlayer));
        }

        // NAudio reports decoder/output failures through the stopped event.
        // Forwarding only a null error would make a failed segment look like a
        // successful playback and let the reading position advance.
        output.PlaybackStopped += (_, args) => Complete(output, args.Exception);
        try
        {
            output.Init();
            output.Play();
        }
        catch (Exception exception)
        {
            Complete(output, exception);
        }

        CancellationTokenRegistration registration = default;
        registration = cancellationToken.Register(() =>
            Complete(output, new OperationCanceledException(cancellationToken)));
        _ = completion.Task.ContinueWith(
            _ => registration.Dispose(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return completion.Task;
    }

    public void Pause()
    {
        ITtsWaveOutput? output;
        lock (_gate)
        {
            output = _output;
            if (output is null) return;
            _paused = true;
        }

        try { output.Pause(); }
        catch { }
    }

    public void Resume()
    {
        ITtsWaveOutput? output;
        lock (_gate)
        {
            output = _output;
            if (output is null) return;
            _paused = false;
        }

        try { output.Play(); }
        catch { }
    }

    public void Stop()
    {
        ITtsWaveOutput? output;
        lock (_gate) output = _output;
        if (output is null) return;
        Complete(output, new OperationCanceledException());
    }

    private void Complete(ITtsWaveOutput output, Exception? error)
    {
        TaskCompletionSource<object?>? completion;
        lock (_gate)
        {
            if (!ReferenceEquals(_output, output)) return;
            _output = null;
            completion = _completion;
            _completion = null;
            _paused = false;
        }

        // Detach the playback state before stopping. WaveOut raises
        // PlaybackStopped synchronously from Stop() with a null error, and that
        // event must not overwrite a user Stop/cancellation with success.
        try { output.Stop(); }
        catch { }
        try { output.Dispose(); }
        catch { }

        if (completion is null) return;
        if (error is OperationCanceledException)
            completion.TrySetCanceled();
        else if (error is not null)
            completion.TrySetException(error);
        else
            completion.TrySetResult(null);
    }

    private static WaveStream CreateReader(string path)
    {
        var extension = Path.GetExtension(path);
        if (extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".mpeg", StringComparison.OrdinalIgnoreCase))
        {
            return new Mp3FileReader(path);
        }

        if (extension.Equals(".wav", StringComparison.OrdinalIgnoreCase))
            return new WaveFileReader(path);
        throw new InvalidDataException($"不支持的 TTS 音频格式：{extension}");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    /// <summary>
    /// Narrow seam around <see cref="WaveOut"/> so the completion and
    /// cancellation semantics can be tested without an audio device.
    /// </summary>
    internal interface ITtsWaveOutput : IDisposable
    {
        event EventHandler<StoppedEventArgs>? PlaybackStopped;
        TimeSpan CurrentTime { get; }
        void Init();
        void Play();
        void Pause();
        void Stop();
    }

    private sealed class NAudioWaveOutput : ITtsWaveOutput
    {
        private readonly WaveOut _output = new();
        private readonly WaveStream _reader;
        private readonly TimeSpan _trailingPause;

        public NAudioWaveOutput(WaveStream reader, TimeSpan trailingPause = default)
        {
            _reader = reader;
            _trailingPause = trailingPause > TimeSpan.Zero ? trailingPause : TimeSpan.Zero;
        }

        public event EventHandler<StoppedEventArgs>? PlaybackStopped
        {
            add => _output.PlaybackStopped += value;
            remove => _output.PlaybackStopped -= value;
        }

        public TimeSpan CurrentTime => _reader.CurrentTime;
        public void Init()
        {
            IWaveProvider provider = _trailingPause > TimeSpan.Zero
                ? new TrailingSilenceWaveProvider(_reader, _trailingPause)
                : _reader;
            _output.Init(provider);
        }
        public void Play() => _output.Play();
        public void Pause() => _output.Pause();
        public void Stop() => _output.Stop();

        public void Dispose()
        {
            try { _output.Dispose(); }
            finally { _reader.Dispose(); }
        }
    }

    private sealed class TrailingSilenceWaveProvider : IWaveProvider
    {
        private readonly IWaveProvider _source;
        private readonly byte _silenceByte;
        private long _remainingSilenceBytes;
        private bool _sourceExhausted;

        public TrailingSilenceWaveProvider(IWaveProvider source, TimeSpan trailingPause)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
            var format = source.WaveFormat;
            var rawBytes = (long)Math.Round(format.AverageBytesPerSecond * Math.Max(0, trailingPause.TotalSeconds));
            var blockAlign = Math.Max(1, format.BlockAlign);
            _remainingSilenceBytes = rawBytes - (rawBytes % blockAlign);
            _silenceByte = format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 8
                ? (byte)0x80
                : (byte)0x00;
        }

        public WaveFormat WaveFormat => _source.WaveFormat;

        public int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));

        public int Read(Span<byte> buffer)
        {
            var totalRead = 0;
            while (!_sourceExhausted && totalRead < buffer.Length)
            {
                var read = _source.Read(buffer[totalRead..]);
                if (read <= 0)
                {
                    _sourceExhausted = true;
                    break;
                }
                totalRead += read;
            }

            if (_sourceExhausted && _remainingSilenceBytes > 0 && totalRead < buffer.Length)
            {
                var silenceCount = (int)Math.Min(buffer.Length - totalRead, _remainingSilenceBytes);
                buffer.Slice(totalRead, silenceCount).Fill(_silenceByte);
                _remainingSilenceBytes -= silenceCount;
                totalRead += silenceCount;
            }

            return totalRead;
        }
    }
}
