using System.Diagnostics;
using AVFoundation;
using Foundation;
using Libzora.Core;

namespace Libzora.iOSHead;

/// <summary>
/// Plays cached audio files with AVAudioPlayer or speaks sentences directly
/// with AVSpeechSynthesizer, pre-queueing the next utterance/audio file so
/// sentence transitions scale cleanly with reading speed.
/// </summary>
internal sealed class IOSTtsAudioPlayer : ITtsAudioPlayer, ITtsPlaybackClock, ITtsLiveSpeechPlayer, ITtsAudioPreloader, ITtsExternalPlaybackObserver
{
    private sealed class LiveSlot(
        AVSpeechUtterance utterance,
        string text,
        TtsOptions options,
        TaskCompletionSource finished)
    {
        public AVSpeechUtterance Utterance { get; } = utterance;
        public string Text { get; } = text;
        public TtsOptions Options { get; } = options;
        public TaskCompletionSource Finished { get; } = finished;
        public double CharsPerSecond { get; } = EstimateCharsPerSecond(text, options.RatePercent);
        public int Position = -1;
        public bool HasRangeCallback;
        public long StartTicks;
        public long PausedTicks;
        public long PauseStartTicks;
    }

    private readonly object _gate = new();
    private static bool _audioSessionActive;
    private AVAudioPlayer? _player;
    private TaskCompletionSource? _finished;
    private AVAudioPlayer? _preloadedPlayer;
    private string? _preloadedAudioPath;
    private NSObject? _interruptionObserver;
    private NSObject? _routeChangeObserver;
    private readonly AVSpeechSynthesizer _liveSpeech = new();
    private LiveSlot? _activeLive;
    private LiveSlot? _queuedLive;
    private string? _desiredNextText;
    private TtsOptions? _desiredNextOptions;
    private AVSpeechUtterance? _pendingUtterance;
    private bool _pauseLiveOnStart;
    private bool _resumeAfterInterruption;
    private bool _interrupted;
    private bool _disposed;

    public event Action<bool>? ExternalPauseStateChanged;

    public IOSTtsAudioPlayer()
    {
        _liveSpeech.DidStartSpeechUtterance += (_, e) =>
        {
            lock (_gate)
            {
                var slot = MatchLiveSlotLocked(e.Utterance);
                if (slot is not null && slot.StartTicks == 0)
                    slot.StartTicks = Stopwatch.GetTimestamp();
            }
        };
        _liveSpeech.WillSpeakRangeOfSpeechString += (_, e) =>
        {
            lock (_gate)
            {
                var slot = MatchLiveSlotLocked(e.Utterance);
                if (slot is null || IsPaused) return;
                var range = e.CharacterRange;
                if ((ulong)range.Location <= int.MaxValue && (ulong)range.Length <= int.MaxValue && range.Length > 0)
                {
                    if (range.Location == 0 && (long)range.Length >= slot.Text.Length - 2 && slot.Text.Length > 12)
                        return;
                    var endOffset = (long)range.Location + (long)range.Length - 1;
                    if (endOffset < slot.Text.Length)
                    {
                        slot.HasRangeCallback = true;
                        if ((int)endOffset >= slot.Position)
                            slot.Position = (int)endOffset;
                    }
                }
            }
        };
        _liveSpeech.DidFinishSpeechUtterance += (_, e) => CompleteLive(e.Utterance, false);
        _liveSpeech.DidCancelSpeechUtterance += (_, e) => CompleteLive(e.Utterance, true);
    }

    public bool IsAvailable => true;

    public string? UnavailableReason => null;

    public bool IsPaused { get; private set; }

    public bool TryGetPosition(out TimeSpan position)
    {
        lock (_gate)
        {
            if (_player is { Playing: true } player && !IsPaused)
            {
                position = TimeSpan.FromSeconds(player.CurrentTime);
                return true;
            }
        }
        position = default;
        return false;
    }

    public bool TryGetDuration(out TimeSpan duration)
    {
        lock (_gate)
        {
            if (_player is { Duration: > 0 } player)
            {
                duration = TimeSpan.FromSeconds(player.Duration);
                return true;
            }
        }
        duration = default;
        return false;
    }

    public bool TryGetSpeechPosition(out int offset)
    {
        lock (_gate)
        {
            if (_activeLive is not { } slot || IsPaused)
            {
                offset = -1;
                return false;
            }
            if (slot.HasRangeCallback && slot.Position >= 0)
            {
                offset = slot.Position;
                return true;
            }
            if (slot.StartTicks > 0 && slot.Text.Length > 0)
            {
                var now = Stopwatch.GetTimestamp();
                var pauseExtra = slot.PauseStartTicks > 0 ? now - slot.PauseStartTicks : 0;
                var activeTicks = Math.Max(0, now - slot.StartTicks - slot.PausedTicks - pauseExtra);
                var activeSeconds = activeTicks / (double)Stopwatch.Frequency;
                if (activeSeconds >= 0.45)
                {
                    offset = Math.Clamp(
                        (int)Math.Floor(activeSeconds * slot.CharsPerSecond),
                        0,
                        slot.Text.Length - 1);
                    return true;
                }
            }
            offset = -1;
            return false;
        }
    }

    public void PrepareNext(string text, TtsOptions options)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            lock (_gate)
            {
                _desiredNextText = null;
                _desiredNextOptions = null;
            }
            return;
        }

        var normalized = TtsOptions.Normalize(options);
        var shouldEnqueueNow = false;
        lock (_gate)
        {
            if (_disposed) return;
            _desiredNextText = text;
            _desiredNextOptions = normalized;
            shouldEnqueueNow = _activeLive is not null
                && _queuedLive is null
                && !IsPaused
                && !_interrupted;
        }

        if (shouldEnqueueNow)
            _liveSpeech.BeginInvokeOnMainThread(EnqueueDesiredNextOnMainThread);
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

        var candidate = AVAudioPlayer.FromUrl(NSUrl.FromFilename(audioPath));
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

    public async Task SpeakAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = TtsOptions.Normalize(options);

        LiveSlot? adopted = null;
        var enqueueDesiredNext = false;
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_queuedLive is { } queued
                && string.Equals(queued.Text, text, StringComparison.Ordinal)
                && Equals(queued.Options, normalized))
            {
                _queuedLive = null;
                _activeLive = queued;
                adopted = queued;
                enqueueDesiredNext = !IsPaused
                    && !_interrupted
                    && !string.IsNullOrWhiteSpace(_desiredNextText)
                    && _desiredNextOptions is not null;
            }
        }

        if (adopted is not null)
        {
            if (enqueueDesiredNext)
                _liveSpeech.BeginInvokeOnMainThread(EnqueueDesiredNextOnMainThread);

            using var adoptedRegistration = cancellationToken.Register(() => StopLive(adopted));
            try { await adopted.Finished.Task.ConfigureAwait(false); }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_activeLive, adopted))
                    {
                        _activeLive = null;
                        if (_queuedLive is null)
                            IsPaused = false;
                    }
                }
                adopted.Utterance.Dispose();
            }
            return;
        }

        StopInternal(clearDesiredNext: false, disposePreloaded: true);
        var utterance = BuildUtterance(text, normalized);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slot = new LiveSlot(utterance, text, normalized, finished);
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _pendingUtterance = utterance;
            _pauseLiveOnStart = false;
        }

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interruptedOnStart = false;
        _liveSpeech.BeginInvokeOnMainThread(() =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                PrepareAudioSession();
                lock (_gate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(_pendingUtterance, utterance)) throw new OperationCanceledException();
                    _pendingUtterance = null;
                    _activeLive = slot;
                    try
                    {
                        _liveSpeech.SpeakUtterance(utterance);
                        if (_interrupted)
                        {
                            _liveSpeech.PauseSpeaking(AVSpeechBoundary.Immediate);
                            IsPaused = true;
                            _resumeAfterInterruption = true;
                            slot.PauseStartTicks = Stopwatch.GetTimestamp();
                            interruptedOnStart = true;
                        }
                        else if (_pauseLiveOnStart)
                        {
                            _liveSpeech.PauseSpeaking(AVSpeechBoundary.Immediate);
                            IsPaused = true;
                            slot.PauseStartTicks = Stopwatch.GetTimestamp();
                        }
                        else
                        {
                            EnqueueDesiredNextLocked();
                        }
                    }
                    catch
                    {
                        _activeLive = null;
                        throw;
                    }
                }
                if (interruptedOnStart)
                    ExternalPauseStateChanged?.Invoke(true);
                started.TrySetResult();
            }
            catch (OperationCanceledException)
            {
                lock (_gate)
                    if (ReferenceEquals(_pendingUtterance, utterance)) _pendingUtterance = null;
                started.TrySetCanceled();
            }
            catch (Exception exception)
            {
                lock (_gate)
                    if (ReferenceEquals(_pendingUtterance, utterance)) _pendingUtterance = null;
                started.TrySetException(exception);
            }
        });
        try
        {
            await started.Task.ConfigureAwait(false);
            using var registration = cancellationToken.Register(() => StopLive(slot));
            await finished.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_pendingUtterance, utterance))
                    _pendingUtterance = null;
                if (ReferenceEquals(_activeLive, slot))
                {
                    _activeLive = null;
                    if (_queuedLive is null)
                        IsPaused = false;
                }
            }
            utterance.Dispose();
        }
    }

    private void EnqueueDesiredNextOnMainThread()
    {
        lock (_gate)
        {
            EnqueueDesiredNextLocked();
        }
    }

    private void EnqueueDesiredNextLocked()
    {
        if (_disposed
            || _activeLive is null
            || _queuedLive is not null
            || IsPaused
            || _interrupted
            || string.IsNullOrWhiteSpace(_desiredNextText)
            || _desiredNextOptions is null)
        {
            return;
        }

        var nextText = _desiredNextText;
        var nextOptions = _desiredNextOptions;
        _desiredNextText = null;
        _desiredNextOptions = null;

        var utterance = BuildUtterance(nextText, nextOptions);
        var slot = new LiveSlot(
            utterance,
            nextText,
            nextOptions,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        _queuedLive = slot;
        try
        {
            _liveSpeech.SpeakUtterance(utterance);
        }
        catch
        {
            _queuedLive = null;
            utterance.Dispose();
        }
    }

    private static AVSpeechUtterance BuildUtterance(string text, TtsOptions options) => new(text)
    {
        Voice = IOSTtsEngine.SelectVoice(options.Voice, text),
        Rate = IOSTtsEngine.MapRate(options.RatePercent),
        PitchMultiplier = Math.Clamp(1f + options.PitchHz / 100f, 0.5f, 2f),
        Volume = Math.Clamp((options.VolumePercent + 100) / 100f, 0f, 1f),
        PreUtteranceDelay = 0,
        PostUtteranceDelay = IOSTtsEngine.SentencePostDelaySeconds(options.RatePercent),
    };

    private static double EstimateCharsPerSecond(string text, int ratePercent)
    {
        var speed = Math.Clamp(1.0 + ratePercent / 100.0, 0.5, 2.0);
        var baseRate = string.Equals(
            TtsSelectionVoicePolicy.DetectDominantLanguage(text),
            "en",
            StringComparison.Ordinal)
            ? 14.0
            : 4.3;
        return baseRate * speed;
    }

    private LiveSlot? MatchLiveSlotLocked(AVSpeechUtterance utterance)
    {
        var handle = utterance.Handle;
        if (_activeLive is not null && _activeLive.Utterance.Handle == handle)
            return _activeLive;
        if (_queuedLive is not null && _queuedLive.Utterance.Handle == handle)
            return _queuedLive;
        return null;
    }

    private void CompleteLive(AVSpeechUtterance utterance, bool cancelled)
    {
        lock (_gate)
        {
            var slot = MatchLiveSlotLocked(utterance);
            if (slot is null) return;
            if (cancelled) slot.Finished.TrySetCanceled();
            else slot.Finished.TrySetResult();
        }
    }

    private void StopLive(LiveSlot slot)
    {
        LiveSlot? queuedToDispose = null;
        lock (_gate)
        {
            var isActive = ReferenceEquals(_activeLive, slot);
            var isQueued = ReferenceEquals(_queuedLive, slot);
            if (!isActive && !isQueued) return;
            if (isActive) _activeLive = null;
            if (isQueued) _queuedLive = null;
            else
            {
                queuedToDispose = _queuedLive;
                _queuedLive = null;
            }
            _desiredNextText = null;
            _desiredNextOptions = null;
            slot.Finished.TrySetCanceled();
            queuedToDispose?.Finished.TrySetCanceled();
            IsPaused = false;
            _liveSpeech.StopSpeaking(AVSpeechBoundary.Immediate);
        }
        queuedToDispose?.Utterance.Dispose();
    }

    private void PrepareAudioSession()
    {
        // Configure SpokenAudio Playback once per active session so sentence-to-sentence
        // transitions do not incur redundant CoreAudio IPC roundtrips.
        if (!Volatile.Read(ref _audioSessionActive))
        {
            var session = AVAudioSession.SharedInstance();
            session.SetCategory(AVAudioSessionCategory.Playback, AVAudioSessionMode.SpokenAudio, (AVAudioSessionCategoryOptions)0, out _);
            if (session.SetActive(true, out _))
                Volatile.Write(ref _audioSessionActive, true);
        }
        _interruptionObserver ??= AVAudioSession.Notifications.ObserveInterruption(OnInterruption);
        _routeChangeObserver ??= AVAudioSession.Notifications.ObserveRouteChange(OnRouteChange);
    }

    public static void DeactivateSessionIfIdle()
    {
        try
        {
            Volatile.Write(ref _audioSessionActive, false);
            AVAudioSession.SharedInstance().SetActive(false, AVAudioSessionSetActiveOptions.NotifyOthersOnDeactivation);
        }
        catch
        {
            // Best-effort deactivation; ignore transient audio session errors.
        }
    }

    public async Task PlayAsync(string audioPath, CancellationToken cancellationToken = default)
    {
        AVAudioPlayer? player = null;
        lock (_gate)
        {
            if (string.Equals(_preloadedAudioPath, audioPath, StringComparison.Ordinal) && _preloadedPlayer is not null)
            {
                player = _preloadedPlayer;
                _preloadedPlayer = null;
                _preloadedAudioPath = null;
            }
        }

        StopInternal(clearDesiredNext: true, disposePreloaded: false);
        PrepareAudioSession();

        if (player is null)
        {
            if (!File.Exists(audioPath))
                throw new InvalidOperationException("朗读音频文件不存在。");

            player = AVAudioPlayer.FromUrl(NSUrl.FromFilename(audioPath))
                ?? throw new InvalidOperationException("无法打开朗读音频。");
            player.PrepareToPlay();
        }

        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.FinishedPlaying += (_, _) => finished.TrySetResult();
        player.DecoderError += (_, _) => finished.TrySetException(new InvalidOperationException("朗读音频解码失败。"));

        var pausedByInterruption = false;
        lock (_gate)
        {
            _player = player;
            _finished = finished;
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
            Release(player);
            throw new InvalidOperationException("音频播放失败。");
        }

        using var registration = cancellationToken.Register(Stop);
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
            if (_pendingUtterance is not null)
            {
                _pauseLiveOnStart = true;
                IsPaused = true;
                return;
            }
            if (_activeLive is not null || _queuedLive is not null)
            {
                if (_liveSpeech.PauseSpeaking(AVSpeechBoundary.Immediate))
                {
                    IsPaused = true;
                    MarkLivePausedLocked();
                }
                return;
            }
            if (_player is not { Playing: true } player) return;
            player.Pause();
            IsPaused = true;
        }
    }

    public void Resume()
    {
        var enqueueNext = false;
        lock (_gate)
        {
            if (!IsPaused) return;
            if (_pendingUtterance is not null)
            {
                _pauseLiveOnStart = false;
                IsPaused = false;
                return;
            }
            if (_activeLive is not null || _queuedLive is not null)
            {
                if (_liveSpeech.ContinueSpeaking())
                {
                    IsPaused = false;
                    MarkLiveResumedLocked();
                    enqueueNext = _queuedLive is null
                        && !_interrupted
                        && !string.IsNullOrWhiteSpace(_desiredNextText)
                        && _desiredNextOptions is not null;
                }
                goto Done;
            }
            if (_player is not { } player) return;
            if (player.Play())
            {
                IsPaused = false;
            }
        }
    Done:
        if (enqueueNext)
            _liveSpeech.BeginInvokeOnMainThread(EnqueueDesiredNextOnMainThread);
    }

    public void Stop() => StopInternal(clearDesiredNext: true, disposePreloaded: true);

    private void StopInternal(bool clearDesiredNext, bool disposePreloaded)
    {
        AVAudioPlayer? player;
        AVAudioPlayer? preloaded = null;
        LiveSlot? active;
        LiveSlot? queued;
        lock (_gate)
        {
            player = _player;
            active = _activeLive;
            queued = _queuedLive;
            if (_pendingUtterance is not null) IsPaused = false;
            _pendingUtterance = null;
            _pauseLiveOnStart = false;
            if (clearDesiredNext)
            {
                _desiredNextText = null;
                _desiredNextOptions = null;
            }
            if (disposePreloaded)
            {
                preloaded = _preloadedPlayer;
                _preloadedPlayer = null;
                _preloadedAudioPath = null;
            }
            _activeLive = null;
            _queuedLive = null;
            _finished?.TrySetCanceled();
            active?.Finished.TrySetCanceled();
            queued?.Finished.TrySetCanceled();
            if (active is not null || queued is not null)
            {
                IsPaused = false;
                _liveSpeech.StopSpeaking(AVSpeechBoundary.Immediate);
            }
        }

        preloaded?.Dispose();
        queued?.Utterance.Dispose();
        if (player is not null)
        {
            Release(player);
        }
    }

    private void Release(AVAudioPlayer player)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_player, player))
            {
                return;
            }

            _player = null;
            _finished = null;
            IsPaused = false;
        }

        player.Stop();
        player.Dispose();
    }

    private void MarkLivePausedLocked()
    {
        var now = Stopwatch.GetTimestamp();
        if (_activeLive is { PauseStartTicks: 0 } live)
            live.PauseStartTicks = now;
        if (_queuedLive is { StartTicks: > 0, PauseStartTicks: 0 } queued)
            queued.PauseStartTicks = now;
    }

    private void MarkLiveResumedLocked()
    {
        var now = Stopwatch.GetTimestamp();
        if (_activeLive is { PauseStartTicks: > 0 } live)
        {
            live.PausedTicks += now - live.PauseStartTicks;
            live.PauseStartTicks = 0;
        }
        if (_queuedLive is { PauseStartTicks: > 0 } queued)
        {
            queued.PausedTicks += now - queued.PauseStartTicks;
            queued.PauseStartTicks = 0;
        }
    }

    /// <summary>
    /// A call or alarm pauses the player without finishing it. Mark it paused so
    /// the speech bar's resume works, and continue when the system says to.
    /// </summary>
    private void OnInterruption(object? sender, AVAudioSessionInterruptionEventArgs e)
    {
        if (e.InterruptionType == AVAudioSessionInterruptionType.Began)
        {
            var pausedNow = false;
            lock (_gate)
            {
                _interrupted = true;
                _resumeAfterInterruption = !IsPaused && (_player is not null || _activeLive is not null || _queuedLive is not null);
                if (_resumeAfterInterruption)
                {
                    if (_activeLive is not null || _queuedLive is not null)
                    {
                        _liveSpeech.PauseSpeaking(AVSpeechBoundary.Immediate);
                        MarkLivePausedLocked();
                    }
                    if (_player is { Playing: true } player) player.Pause();
                    IsPaused = true;
                    pausedNow = true;
                }
            }
            if (pausedNow) ExternalPauseStateChanged?.Invoke(true);
            return;
        }

        if (e.InterruptionType == AVAudioSessionInterruptionType.Ended)
        {
            bool resume;
            lock (_gate)
            {
                _interrupted = false;
                resume = _resumeAfterInterruption && e.Option == AVAudioSessionInterruptionOptions.ShouldResume;
                _resumeAfterInterruption = false;
            }
            if (resume)
            {
                Volatile.Write(ref _audioSessionActive, false);
                PrepareAudioSession();
                Resume();
                if (!IsPaused) ExternalPauseStateChanged?.Invoke(false);
            }
            else
            {
                Volatile.Write(ref _audioSessionActive, false);
            }
        }
    }

    private void OnRouteChange(object? sender, AVAudioSessionRouteChangeEventArgs e)
    {
        if (e.Reason != AVAudioSessionRouteChangeReason.OldDeviceUnavailable)
            return;
        bool wasActive;
        lock (_gate)
        {
            wasActive = !IsPaused && (_player is not null || _activeLive is not null || _queuedLive is not null || _pendingUtterance is not null);
        }
        if (!wasActive) return;
        Pause();
        if (IsPaused) ExternalPauseStateChanged?.Invoke(true);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }
        Stop();
        _interruptionObserver?.Dispose();
        _interruptionObserver = null;
        _routeChangeObserver?.Dispose();
        _routeChangeObserver = null;
        _liveSpeech.Dispose();
    }
}
