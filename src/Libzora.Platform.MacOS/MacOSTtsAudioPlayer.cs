using System.Runtime.InteropServices;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Platform.MacOS;

/// <summary>
/// Plays cached audio files in-process with AVFoundation's <c>AVAudioPlayer</c>,
/// with look-ahead preloading and exact-format trailing silence playback.
/// </summary>
/// <remarks>
/// The previous backend ran <c>/usr/bin/afplay</c> and paused it with
/// SIGSTOP/SIGCONT. While a child process was stopped, every other
/// <c>Process.Start</c> in the app stalled until playback resumed (Keychain
/// access via <c>security</c>, <c>diskutil</c> eject, edge-tts, updates), and a
/// crash during a pause left a frozen afplay behind. Playing in-process avoids
/// both: there is no child process to stop or orphan.
/// All AVAudioPlayer calls are serialized under <see cref="_gate"/>.
/// </remarks>
public sealed class MacOSTtsAudioPlayer : ITtsAudioPlayer, ITtsPlaybackClock, ITtsExternalPlaybackObserver, ITtsAudioPausePlayer, ITtsAudioPreloader
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan SilencePollInterval = TimeSpan.FromMilliseconds(25);

    private readonly object _gate = new();
    private Playback? _current;
    private IntPtr _preloadedPlayer;
    private string? _preloadedAudioPath;
    private bool _disposed;

    public event Action<bool>? ExternalPauseStateChanged;

    private sealed class Playback(IntPtr player, bool isSilence)
    {
        public IntPtr Player { get; } = player;
        public bool IsSilence { get; } = isSilence;
        public TaskCompletionSource<object?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Timer? Timer { get; set; }
        public bool Paused { get; set; }
    }

    public bool IsAvailable =>
        !_disposed
        && OperatingSystem.IsMacOS()
        && AVFoundation.IsAvailable;

    public string? UnavailableReason
        => OperatingSystem.IsMacOS()
            ? "无法加载 macOS 系统音频框架 AVFoundation。"
            : "macOS 音频播放器只能在 macOS 上使用。";

    public bool IsPaused
    {
        get
        {
            lock (_gate) return _current?.Paused == true;
        }
    }

    public bool TryGetPosition(out TimeSpan position)
    {
        lock (_gate)
        {
            if (_disposed || _current is not { } playback || playback.IsSilence)
            {
                position = TimeSpan.Zero;
                return false;
            }
            var seconds = AVFoundation.CurrentTime(playback.Player);
            if (!double.IsFinite(seconds) || seconds < 0)
            {
                position = TimeSpan.Zero;
                return false;
            }
            position = TimeSpan.FromSeconds(seconds);
            return true;
        }
    }

    public void PrepareNextAudio(string audioPath)
    {
        if (_disposed || !OperatingSystem.IsMacOS() || !AVFoundation.IsAvailable
            || string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath))
        {
            return;
        }

        var fullPath = Path.GetFullPath(audioPath);
        lock (_gate)
        {
            if (_disposed
                || (_preloadedPlayer != IntPtr.Zero
                    && string.Equals(_preloadedAudioPath, fullPath, StringComparison.Ordinal)))
            {
                return;
            }
        }

        IntPtr candidate;
        try { candidate = AVFoundation.CreatePlayer(fullPath); }
        catch { return; }

        var stale = IntPtr.Zero;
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

        if (stale != IntPtr.Zero)
            AVFoundation.StopAndRelease(stale);
    }

    public void ClearPreparedAudio()
    {
        IntPtr stale;
        lock (_gate)
        {
            stale = _preloadedPlayer;
            _preloadedPlayer = IntPtr.Zero;
            _preloadedAudioPath = null;
        }
        if (stale != IntPtr.Zero)
            AVFoundation.StopAndRelease(stale);
    }

    public Task PlayAsync(
        string audioPath,
        CancellationToken cancellationToken = default)
        => PlaySingleFileAsync(audioPath, isSilence: false, cancellationToken);

    public async Task PlayWithPauseAsync(
        string audioPath,
        TimeSpan trailingPause,
        CancellationToken cancellationToken = default)
    {
        var silenceTask = trailingPause > TimeSpan.Zero
            ? PrepareSilencePlayerAsync(audioPath, trailingPause, cancellationToken)
            : null;
        try
        {
            await PlaySingleFileAsync(audioPath, isSilence: false, cancellationToken).ConfigureAwait(false);
            if (silenceTask is null) return;

            cancellationToken.ThrowIfCancellationRequested();
            var (silencePath, silencePlayer) = await silenceTask.ConfigureAwait(false);
            silenceTask = null;
            if (!string.IsNullOrWhiteSpace(silencePath))
                await PlaySingleFileAsync(silencePath, isSilence: true, cancellationToken, silencePlayer)
                    .ConfigureAwait(false);
            else if (silencePlayer != IntPtr.Zero)
                AVFoundation.StopAndRelease(silencePlayer);
        }
        finally
        {
            await ReleaseUnusedPreparedSilenceAsync(silenceTask).ConfigureAwait(false);
        }
    }

    private Task PlaySingleFileAsync(
        string audioPath,
        bool isSilence,
        CancellationToken cancellationToken)
        => PlaySingleFileAsync(audioPath, isSilence, cancellationToken, preparedPlayerPtr: IntPtr.Zero);

    private Task PlaySingleFileAsync(
        string audioPath,
        bool isSilence,
        CancellationToken cancellationToken,
        IntPtr preparedPlayerPtr)
    {
        if (preparedPlayerPtr != IntPtr.Zero && (_disposed || cancellationToken.IsCancellationRequested))
            AVFoundation.StopAndRelease(preparedPlayerPtr);

        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(audioPath);
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException(UnavailableReason);
        if (!AVFoundation.IsAvailable)
            throw new InvalidOperationException(UnavailableReason);
        var fullPath = Path.GetFullPath(audioPath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("TTS 音频文件不存在。", fullPath);
        cancellationToken.ThrowIfCancellationRequested();

        var preloaded = preparedPlayerPtr;
        if (!isSilence && preloaded == IntPtr.Zero)
        {
            lock (_gate)
            {
                if (_preloadedPlayer != IntPtr.Zero
                    && string.Equals(_preloadedAudioPath, fullPath, StringComparison.Ordinal))
                {
                    preloaded = _preloadedPlayer;
                    _preloadedPlayer = IntPtr.Zero;
                    _preloadedAudioPath = null;
                }
            }
        }

        try
        {
            StopInternal(clearPrepared: false);
        }
        catch
        {
            if (preloaded != IntPtr.Zero) AVFoundation.StopAndRelease(preloaded);
            throw;
        }

        Playback playback;
        IntPtr playerPtr;
        try
        {
            playerPtr = preloaded != IntPtr.Zero ? preloaded : AVFoundation.CreatePlayer(fullPath);
        }
        catch
        {
            if (preloaded != IntPtr.Zero) AVFoundation.StopAndRelease(preloaded);
            throw;
        }
        var disposed = false;
        lock (_gate)
        {
            if (_disposed)
            {
                disposed = true;
                playback = new Playback(playerPtr, isSilence);
            }
            else
            {
                playback = new Playback(playerPtr, isSilence);
                _current = playback;
                if (AVFoundation.Play(playback.Player))
                {
                    var interval = isSilence ? SilencePollInterval : PollInterval;
                    playback.Timer = new Timer(_ => Poll(playback), null, interval, interval);
                }
            }
        }

        if (disposed)
        {
            AVFoundation.StopAndRelease(playerPtr);
            throw new ObjectDisposedException(nameof(MacOSTtsAudioPlayer));
        }

        if (playback.Timer is null)
        {
            Finish(playback, new InvalidOperationException("无法开始播放 TTS 音频。"));
            return playback.Completion.Task;
        }

        if (cancellationToken.CanBeCanceled)
        {
            var registration = cancellationToken.Register(() =>
                Finish(playback, new OperationCanceledException(cancellationToken)));
            _ = playback.Completion.Task.ContinueWith(
                _ => registration.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        return playback.Completion.Task;
    }

    private async Task<(string? Path, IntPtr Player)> PrepareSilencePlayerAsync(
        string audioPath,
        TimeSpan trailingPause,
        CancellationToken cancellationToken)
    {
        try
        {
            var silencePath = await TtsSilenceFileCache.Shared
                .GetOrCreateSilenceWavAsync(audioPath, trailingPause, cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(silencePath)
                || _disposed
                || cancellationToken.IsCancellationRequested
                || !OperatingSystem.IsMacOS()
                || !AVFoundation.IsAvailable)
            {
                return (null, IntPtr.Zero);
            }

            var fullPath = Path.GetFullPath(silencePath);
            var playerPtr = AVFoundation.CreatePlayer(fullPath);
            return (fullPath, playerPtr);
        }
        catch (OperationCanceledException)
        {
            return (null, IntPtr.Zero);
        }
        catch
        {
            return (null, IntPtr.Zero);
        }
    }

    private static async Task ReleaseUnusedPreparedSilenceAsync(
        Task<(string? Path, IntPtr Player)>? silenceTask)
    {
        if (silenceTask is null) return;
        try
        {
            var (_, playerPtr) = await silenceTask.ConfigureAwait(false);
            if (playerPtr != IntPtr.Zero)
                AVFoundation.StopAndRelease(playerPtr);
        }
        catch
        {
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            var playback = _current;
            if (playback is null || playback.Paused) return;
            AVFoundation.Pause(playback.Player);
            playback.Paused = true;
        }
    }

    public void Resume()
    {
        Playback? failed = null;
        lock (_gate)
        {
            var playback = _current;
            if (playback is null || !playback.Paused) return;
            if (AVFoundation.Play(playback.Player))
                playback.Paused = false;
            else
                failed = playback;
        }
        if (failed is not null)
            Finish(failed, new InvalidOperationException("无法恢复播放 TTS 音频，请检查音频输出设备。"));
    }

    public void Stop() => StopInternal(clearPrepared: true);

    private void StopInternal(bool clearPrepared)
    {
        Playback? playback;
        IntPtr stalePrepared = IntPtr.Zero;
        lock (_gate)
        {
            playback = _current;
            if (clearPrepared)
            {
                stalePrepared = _preloadedPlayer;
                _preloadedPlayer = IntPtr.Zero;
                _preloadedAudioPath = null;
            }
        }
        if (stalePrepared != IntPtr.Zero)
            AVFoundation.StopAndRelease(stalePrepared);
        if (playback is not null)
            Finish(playback, new OperationCanceledException());
    }

    private void Poll(Playback playback)
    {
        var interrupted = false;
        lock (_gate)
        {
            if (!ReferenceEquals(_current, playback) || playback.Paused) return;
            if (AVFoundation.IsPlaying(playback.Player)) return;

            if (!playback.IsSilence)
            {
                var duration = AVFoundation.Duration(playback.Player);
                var currentTime = AVFoundation.CurrentTime(playback.Player);
                if (double.IsFinite(duration) && double.IsFinite(currentTime)
                    && duration > 0.5 && currentTime > 0.05 && currentTime + 0.4 < duration)
                {
                    playback.Paused = true;
                    interrupted = true;
                }
            }
        }
        if (interrupted)
        {
            ExternalPauseStateChanged?.Invoke(true);
            return;
        }
        // Not paused and no longer playing: the segment reached its end.
        Finish(playback, null);
    }

    private void Finish(Playback playback, Exception? error)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, playback)) return;
            _current = null;
            playback.Timer?.Dispose();
            AVFoundation.StopAndRelease(playback.Player);
        }

        if (error is OperationCanceledException)
            playback.Completion.TrySetCanceled();
        else if (error is not null)
            playback.Completion.TrySetException(error);
        else
            playback.Completion.TrySetResult(null);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    /// <summary>Minimal Objective-C bridge to <c>AVAudioPlayer</c>.</summary>
    private static class AVFoundation
    {
        private const string ObjC = "/usr/lib/libobjc.A.dylib";
        private const string FrameworkPath = "/System/Library/Frameworks/AVFoundation.framework/AVFoundation";

        private static readonly Lazy<bool> Loaded = new(() =>
            OperatingSystem.IsMacOS()
            && NativeLibrary.TryLoad(FrameworkPath, out _)
            && objc_getClass("AVAudioPlayer") != IntPtr.Zero);

        public static bool IsAvailable => Loaded.Value;

        public static IntPtr CreatePlayer(string fullPath)
        {
            var pool = objc_autoreleasePoolPush();
            try
            {
                var nsPath = SendStr(objc_getClass("NSString"), Sel("stringWithUTF8String:"), fullPath);
                var url = SendPtr(objc_getClass("NSURL"), Sel("fileURLWithPath:"), nsPath);
                var allocated = Send(objc_getClass("AVAudioPlayer"), Sel("alloc"));
                var player = SendPtrError(allocated, Sel("initWithContentsOfURL:error:"), url, out var error);
                if (player == IntPtr.Zero)
                    throw new InvalidDataException($"无法读取 TTS 音频：{Describe(error)}");
                SendBool(player, Sel("prepareToPlay"));
                return player;
            }
            finally
            {
                objc_autoreleasePoolPop(pool);
            }
        }

        public static bool Play(IntPtr player) => WithPool(() => SendBool(player, Sel("play")));

        public static bool IsPlaying(IntPtr player) => WithPool(() => SendBool(player, Sel("isPlaying")));

        public static double CurrentTime(IntPtr player) => WithPool(() => SendDouble(player, Sel("currentTime")));

        public static double Duration(IntPtr player) => WithPool(() => SendDouble(player, Sel("duration")));

        public static void Pause(IntPtr player) => WithPool(() =>
        {
            SendVoid(player, Sel("pause"));
            return true;
        });

        public static void StopAndRelease(IntPtr player) => WithPool(() =>
        {
            SendVoid(player, Sel("stop"));
            SendVoid(player, Sel("release"));
            return true;
        });

        private static T WithPool<T>(Func<T> action)
        {
            var pool = objc_autoreleasePoolPush();
            try { return action(); }
            finally { objc_autoreleasePoolPop(pool); }
        }

        private static string Describe(IntPtr error)
        {
            if (error == IntPtr.Zero) return "未知错误";
            var text = Send(Send(error, Sel("localizedDescription")), Sel("UTF8String"));
            return Marshal.PtrToStringUTF8(text) ?? "未知错误";
        }

        private static IntPtr Sel(string name) => sel_registerName(name);

        [DllImport(ObjC, CharSet = CharSet.Ansi)]
        private static extern IntPtr objc_getClass(string name);

        [DllImport(ObjC, CharSet = CharSet.Ansi)]
        private static extern IntPtr sel_registerName(string name);

        [DllImport(ObjC)]
        private static extern IntPtr objc_autoreleasePoolPush();

        [DllImport(ObjC)]
        private static extern void objc_autoreleasePoolPop(IntPtr pool);

        [DllImport(ObjC, EntryPoint = "objc_msgSend")]
        private static extern IntPtr Send(IntPtr receiver, IntPtr selector);

        [DllImport(ObjC, EntryPoint = "objc_msgSend")]
        private static extern IntPtr SendPtr(IntPtr receiver, IntPtr selector, IntPtr argument);

        [DllImport(ObjC, EntryPoint = "objc_msgSend")]
        private static extern IntPtr SendStr(
            IntPtr receiver,
            IntPtr selector,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string argument);

        [DllImport(ObjC, EntryPoint = "objc_msgSend")]
        private static extern IntPtr SendPtrError(
            IntPtr receiver,
            IntPtr selector,
            IntPtr argument,
            out IntPtr error);

        [DllImport(ObjC, EntryPoint = "objc_msgSend")]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool SendBool(IntPtr receiver, IntPtr selector);

        [DllImport(ObjC, EntryPoint = "objc_msgSend")]
        private static extern double SendDouble(IntPtr receiver, IntPtr selector);

        [DllImport(ObjC, EntryPoint = "objc_msgSend")]
        private static extern void SendVoid(IntPtr receiver, IntPtr selector);
    }
}
