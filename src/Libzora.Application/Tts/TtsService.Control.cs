using System.Diagnostics;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.ApplicationServices.Tts;

/// <summary>
/// Pause, stop, skip, manual navigation and speech following.
/// </summary>
public sealed partial class TtsService : IDisposable
{
    public void UpdateSettings(TtsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var normalized = TtsSettings.Normalize(settings);
        var restartActiveSegment = false;
        var optionsChanged = false;
        lock (_gate)
        {
            if (_disposed) return;
            var previousOptions = BuildOptions(_settings);
            var nextOptions = BuildOptions(normalized);
            _settings = normalized;
            optionsChanged = !Equals(previousOptions, nextOptions);
            if (optionsChanged && _engine?.Id == FishAudioTtsEngine.ProviderId)
                _queue?.CancelPrefetch();
            if (optionsChanged
                && _loopTask is { IsCompleted: false }
                && _currentSegments is { Count: > 0 }
                && _currentSegmentIndex >= 0)
            {
                if (_state is TtsPlaybackState.Playing or TtsPlaybackState.Generating)
                {
                    _replayCurrentSegmentOnResume = false;
                    _requestedSegmentIndex = _currentSegmentIndex;
                    restartActiveSegment = true;
                    if (_engine?.Id == FishAudioTtsEngine.ProviderId)
                    {
                        try { _player?.Stop(); }
                        catch { }
                    }
                    try { _playbackCancellation?.Cancel(); }
                    catch (ObjectDisposedException) { }
                }
                else if (_state == TtsPlaybackState.Paused)
                {
                    _replayCurrentSegmentOnResume = true;
                }
            }
        }

        if (restartActiveSegment)
        {
            CancelPendingNavigation();
            if (_engine?.Id != FishAudioTtsEngine.ProviderId)
            {
                try { _player?.Stop(); }
                catch { }
            }
        }
    }

    private void OnExternalPauseStateChanged(bool paused)
    {
        TtsPlaybackState nextState;
        int segmentIndex;
        int segmentCount;
        var replayCurrentSegment = false;
        lock (_gate)
        {
            if (_disposed || _loopTask is null) return;
            if (paused)
            {
                if (_state is not (TtsPlaybackState.Playing or TtsPlaybackState.Generating)) return;
                nextState = TtsPlaybackState.Paused;
            }
            else
            {
                if (_state != TtsPlaybackState.Paused || _player is { IsPaused: true }) return;
                if (_replayCurrentSegmentOnResume
                    && _currentSegments is { Count: > 0 }
                    && _currentSegmentIndex >= 0)
                {
                    _replayCurrentSegmentOnResume = false;
                    _requestedSegmentIndex = _currentSegmentIndex;
                    replayCurrentSegment = true;
                    if (_engine?.Id == FishAudioTtsEngine.ProviderId)
                    {
                        _state = TtsPlaybackState.Generating;
                        _bufferGenerationPaused = false;
                        try { _player?.Stop(); }
                        catch { }
                    }
                    try { _playbackCancellation?.Cancel(); }
                    catch (ObjectDisposedException) { }
                    nextState = TtsPlaybackState.Generating;
                }
                else
                {
                    nextState = TtsPlaybackState.Playing;
                }
            }
            segmentIndex = _segmentIndex;
            segmentCount = _segmentCount;
        }
        if (replayCurrentSegment)
        {
            CancelPendingNavigation();
            if (_engine?.Id != FishAudioTtsEngine.ProviderId)
            {
                try { _player?.Stop(); }
                catch { }
            }
            return;
        }
        if (paused)
        {
            CancelPendingNavigation();
            if (_engine?.Id == FishAudioTtsEngine.ProviderId) _queue?.CancelPrefetch();
        }
        SetState(nextState, null, segmentIndex, segmentCount);
        if (paused) (_player as ITtsAudioPreloader)?.ClearPreparedAudio();
        else RefillCurrentAudioBuffer();
    }

    public void PauseOrResume()
    {
        var player = _player;
        if (_disposed || player is null) return;
        TtsPlaybackState state;
        lock (_gate) state = _state;
        if (state == TtsPlaybackState.Playing
            || (state == TtsPlaybackState.Generating && _engine?.Id == FishAudioTtsEngine.ProviderId))
        {
            lock (_gate)
            {
                _state = TtsPlaybackState.Paused;
                if (_engine?.Id == FishAudioTtsEngine.ProviderId) _queue?.CancelPrefetch();
                if (state == TtsPlaybackState.Generating && _currentSegmentIndex >= 0)
                {
                    _bufferGenerationPaused = true;
                    _requestedSegmentIndex = _currentSegmentIndex;
                    try { _playbackCancellation?.Cancel(); }
                    catch (ObjectDisposedException) { }
                }
            }
            player.Pause();
            (player as ITtsAudioPreloader)?.ClearPreparedAudio();
            CancelPendingNavigation();
            SetState(
                TtsPlaybackState.Paused,
                null,
                SegmentIndex,
                SegmentCount);
        }
        else if (state == TtsPlaybackState.Paused)
        {
            var replayCurrentSegment = false;
            lock (_gate)
            {
                if (_replayCurrentSegmentOnResume
                    && _currentSegments is { Count: > 0 }
                    && _currentSegmentIndex >= 0)
                {
                    _replayCurrentSegmentOnResume = false;
                    _requestedSegmentIndex = _currentSegmentIndex;
                    replayCurrentSegment = true;
                    if (_engine?.Id == FishAudioTtsEngine.ProviderId)
                    {
                        _state = TtsPlaybackState.Generating;
                        _bufferGenerationPaused = false;
                        try { _player?.Stop(); }
                        catch { }
                    }
                    try { _playbackCancellation?.Cancel(); }
                    catch (ObjectDisposedException) { }
                }
            }

            if (replayCurrentSegment)
            {
                CancelPendingNavigation();
                if (_engine?.Id != FishAudioTtsEngine.ProviderId)
                {
                    try { player.Stop(); }
                    catch { }
                }
                return;
            }

            var resumeGeneration = false;
            lock (_gate)
            {
                resumeGeneration = _bufferGenerationPaused;
                _bufferGenerationPaused = false;
            }
            player.Resume();
            SetState(
                resumeGeneration ? TtsPlaybackState.Generating : TtsPlaybackState.Playing,
                null,
                SegmentIndex,
                SegmentCount);
            RefillCurrentAudioBuffer();
        }
    }

    public Task SkipSegmentAsync(int direction)
    {
        direction = Math.Sign(direction);
        if (direction == 0 || _disposed || _player is null) return Task.CompletedTask;

        lock (_gate)
        {
            if (_currentSegments is not { Count: > 0 }
                || _currentSegmentIndex < 0
                || _state is TtsPlaybackState.Stopped or TtsPlaybackState.Error)
            {
                return Task.CompletedTask;
            }

            var target = Math.Clamp(
                _currentSegmentIndex + direction,
                0,
                _currentSegments.Count - 1);
            if (target == _currentSegmentIndex) return Task.CompletedTask;
            _replayCurrentSegmentOnResume = false;
            _requestedSegmentIndex = target;
            if (_engine?.Id == FishAudioTtsEngine.ProviderId) _queue?.CancelPrefetch();
            _player.Stop();
            try { _playbackCancellation?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        CancelPendingNavigation();
        // Cancellation and player stop precede releasing the control gate so
        // they cannot cancel a new window started by the resumed loop.
        return Task.CompletedTask;
    }

    private Task? BeginCancelPreview()
    {
        CancellationTokenSource? preview;
        Task? previewsIdle;
        bool shouldStopPlayer;
        lock (_gate)
        {
            preview = _previewCancellation;
            previewsIdle = _activePreviewCount == 0 ? null : _previewsIdle?.Task;
            shouldStopPlayer = _previewInProgress && _loopTask is null;
        }
        try { preview?.Cancel(); }
        catch (ObjectDisposedException) { }
        if (shouldStopPlayer)
        {
            try { _player?.Stop(); }
            catch { }
        }
        return previewsIdle;
    }

    public void CancelPreview() => _ = BeginCancelPreview();

    public async Task CancelPreviewAsync(CancellationToken cancellationToken = default)
    {
        var previewsIdle = BeginCancelPreview();
        if (previewsIdle is null) return;
        try { await previewsIdle.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
    }

    public Task StopAsync() => StopAsync(DefaultStopTimeout);

    public async Task StopAsync(TimeSpan timeout)
    {
        ValidateStopTimeout(timeout);
        var startedAt = Stopwatch.GetTimestamp();
        CancellationTokenSource? startup;
        CancellationTokenSource? preview;
        Task? loop;
        Task? previewsIdle;
        int stopGeneration;
        int stopStartGeneration;
        lock (_gate)
        {
            startup = _startCancellation;
            _startCancellation = null;
            preview = _previewCancellation;
            previewsIdle = _activePreviewCount == 0 ? null : _previewsIdle?.Task;
            stopStartGeneration = ++_startGeneration;
            loop = _loopTask;
            _loopTask = null;
            _requestedSegmentIndex = -1;
            _replayCurrentSegmentOnResume = false;
            _bufferGenerationPaused = false;
            _stopAfterCurrentChapter = false;
            stopGeneration = ++_generation;
            try { _playbackCancellation?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        CancelPendingNavigation();
        try { startup?.Cancel(); }
        catch { }
        try { preview?.Cancel(); }
        catch { }

        try { _player?.Stop(); }
        catch { }

        if (_queue is not null)
        {
            try
            {
                await _queue.StopAsync(RemainingStopTimeout(timeout, startedAt))
                    .ConfigureAwait(false);
            }
            catch
            {
                // Queue generation failures are isolated. Player and loop
                // cancellation below still release the active reader session.
            }
        }

        if (loop is not null)
        {
            try
            {
                var remaining = RemainingStopTimeout(timeout, startedAt);
                if (remaining <= TimeSpan.Zero)
                {
                    // The caller receives a bounded stop. The canceled loop
                    // owns its own cleanup and cannot publish through the
                    // generation guard after a new session starts.
                }
                else
                {
                    await loop.WaitAsync(remaining).ConfigureAwait(false);
                }
            }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { }
            catch { }
        }

        if (previewsIdle is not null)
        {
            try
            {
                var remaining = RemainingStopTimeout(timeout, startedAt);
                if (remaining > TimeSpan.Zero)
                    await previewsIdle.WaitAsync(remaining).ConfigureAwait(false);
            }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { }
            catch { }
        }

        ClearCurrentHighlight();
        SetState(
            TtsPlaybackState.Stopped,
            null,
            0,
            0,
            stopGeneration,
            stopStartGeneration);
    }

    /// <summary>Call when the user navigates manually, before changing the visible page.</summary>
    public void NotifyManualNavigation()
    {
        Interlocked.Increment(ref _navigationVersion);
        CancelPendingNavigation();
        if (_engine?.Id == FishAudioTtsEngine.ProviderId) _queue?.CancelPrefetch();
    }

    /// <summary>Call when reader typography or viewport reflows without changing reading position.</summary>
    public void NotifyLayoutChanged() => Interlocked.Increment(ref _layoutVersion);

    private void CancelPendingNavigation()
    {
        lock (_gate)
        {
            try { _navigationCancellation?.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private static bool IsUsableTimingMarkers(
        TtsTextSegment segment,
        IReadOnlyList<TtsTimingMarker>? markers)
    {
        if (markers is not { Count: > 0 }) return false;
        var previousStart = -1;
        var previousTime = -1d;
        foreach (var marker in markers)
        {
            if (marker.Start < previousStart
                || marker.Start < 0
                || marker.Length <= 0
                || (long)marker.Start + marker.Length > segment.Text.Length
                || !double.IsFinite(marker.Seconds)
                || marker.Seconds < previousTime
                || marker.Seconds < 0)
            {
                return false;
            }
            previousStart = marker.Start;
            previousTime = marker.Seconds;
        }
        return true;
    }

    /// <summary>
    /// Highlights each sentence of one merged request as its timestamp arrives.
    /// Uses the platform playback clock when available; otherwise a monotonic
    /// clock adjusted for pauses is close enough for sentence-sized ranges.
    /// </summary>
    private TtsPlaybackState GetStateSnapshot()
    {
        lock (_gate) return _state;
    }

    private async Task FollowTimingHighlightsAsync(
        ReaderTtsDocument document,
        TtsTextSegment segment,
        IReadOnlyList<TtsTimingMarker> markers,
        int generation,
        CancellationToken token)
    {
        var clock = _player as ITtsPlaybackClock;
        var stopwatch = Stopwatch.StartNew();
        var pausedTotal = TimeSpan.Zero;
        TimeSpan? pauseStarted = null;

        double ElapsedSeconds()
        {
            var elapsed = stopwatch.Elapsed;
            var paused = pausedTotal
                + (pauseStarted is { } started ? elapsed - started : TimeSpan.Zero);
            return Math.Max(0, (elapsed - paused).TotalSeconds);
        }

        foreach (var marker in markers)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var state = GetStateSnapshot();
                if (!IsGenerationCurrent(generation)
                    || HasPendingSegmentRequest(generation)
                    || state is not (TtsPlaybackState.Playing or TtsPlaybackState.Paused))
                {
                    return;
                }

                var paused = state == TtsPlaybackState.Paused || _player?.IsPaused == true;
                if (paused)
                {
                    pauseStarted ??= stopwatch.Elapsed;
                    await Task.Delay(50, token).ConfigureAwait(false);
                    continue;
                }
                if (pauseStarted is { } started)
                {
                    pausedTotal += stopwatch.Elapsed - started;
                    pauseStarted = null;
                }

                double position;
                if (clock is not null)
                {
                    if (!clock.TryGetPosition(out var measured))
                    {
                        await Task.Delay(50, token).ConfigureAwait(false);
                        continue;
                    }
                    position = measured.TotalSeconds;
                }
                else
                {
                    position = ElapsedSeconds();
                }

                if (position >= marker.Seconds) break;
                await Task.Delay(50, token).ConfigureAwait(false);
            }

            if (!IsGenerationCurrent(generation)
                || HasPendingSegmentRequest(generation)
                || GetStateSnapshot() != TtsPlaybackState.Playing)
            {
                return;
            }

            var mapped = document.MapHighlight?.Invoke(
                segment.Start + marker.Start,
                marker.Length)
                ?? (segment.Start + marker.Start, marker.Length);
            try
            {
                await document.Highlight(mapped.Item1, mapped.Item2).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return;
            }
        }
    }

    private async Task FollowSpeechPositionAsync(
        ReaderTtsDocument document, TtsTextSegment segment,
        IReadOnlyList<TtsTimingMarker>? sentenceMarkers,
        IReadOnlyList<TtsTimingMarker>? wordMarkers,
        int generation, long navigationVersion, CancellationToken token)
    {
        var livePlayer = LiveSpeechPlayer;
        var clock = _player as ITtsPlaybackClock;
        if (document.NavigateToSpeechOffset is null
            || (livePlayer is null && clock is null))
        {
            return;
        }

        var validWordMarkers = IsUsableTimingMarkers(segment, wordMarkers) ? wordMarkers : null;
        var validSentenceMarkers = IsUsableTimingMarkers(segment, sentenceMarkers) ? sentenceMarkers : null;

        static double? ResolveTargetSeconds(
            int breakRel,
            int segmentLength,
            IReadOnlyList<TtsTimingMarker>? words,
            IReadOnlyList<TtsTimingMarker>? sentences,
            double? totalDurationSeconds)
        {
            if (words is { Count: > 0 })
            {
                for (var i = 0; i < words.Count; i++)
                {
                    var marker = words[i];
                    if (marker.Start + marker.Length <= breakRel) continue;
                    if (marker.Start < breakRel && marker.Length > 1)
                    {
                        var spanEnd = i + 1 < words.Count
                            ? words[i + 1].Seconds
                            : (totalDurationSeconds is > 0 ? totalDurationSeconds.Value : marker.Seconds);
                        if (spanEnd > marker.Seconds)
                        {
                            var fraction = (breakRel - marker.Start) / (double)marker.Length;
                            return marker.Seconds + (spanEnd - marker.Seconds) * fraction;
                        }
                    }
                    return marker.Seconds;
                }

                var lastWord = words[^1];
                if (totalDurationSeconds is > 0 && totalDurationSeconds.Value > lastWord.Seconds
                    && segmentLength > lastWord.Start)
                {
                    var fraction = Math.Clamp(
                        (breakRel - lastWord.Start) / (double)(segmentLength - lastWord.Start),
                        0,
                        1);
                    return lastWord.Seconds + (totalDurationSeconds.Value - lastWord.Seconds) * fraction;
                }
            }

            if (sentences is { Count: > 0 })
            {
                for (var i = 0; i < sentences.Count; i++)
                {
                    var marker = sentences[i];
                    if (marker.Start >= breakRel && marker.Start - breakRel <= 4)
                        return marker.Seconds;
                }

                TtsTimingMarker? spanning = null;
                var spanningIndex = -1;
                for (var i = 0; i < sentences.Count; i++)
                {
                    if (sentences[i].Start < breakRel)
                    {
                        spanning = sentences[i];
                        spanningIndex = i;
                    }
                    else
                    {
                        break;
                    }
                }

                if (spanning is not null && spanning.Start + spanning.Length > breakRel)
                {
                    double? spanEnd = spanningIndex + 1 < sentences.Count
                        ? sentences[spanningIndex + 1].Seconds
                        : (totalDurationSeconds is > 0 ? totalDurationSeconds.Value : null);
                    if (spanEnd is > 0 && spanEnd.Value > spanning.Seconds && spanning.Length > 0)
                    {
                        var fraction = Math.Clamp(
                            (breakRel - spanning.Start) / (double)spanning.Length,
                            0,
                            1);
                        return spanning.Seconds + (spanEnd.Value - spanning.Seconds) * fraction;
                    }
                }

                for (var i = 0; i < sentences.Count; i++)
                {
                    if (sentences[i].Start >= breakRel)
                        return sentences[i].Seconds;
                }
            }

            if (totalDurationSeconds is > 0 && segmentLength > 0)
            {
                var fraction = Math.Clamp(breakRel / (double)segmentLength, 0, 1);
                return totalDurationSeconds.Value * fraction;
            }

            return null;
        }

        (int Offset, double? TargetSeconds)[] BuildTargets(
            IReadOnlyList<int>? pageBreaks,
            int minOffset,
            double? totalDurationSeconds)
        {
            if (pageBreaks is not { Count: > 0 }) return [];
            return pageBreaks
                .Where(offset => offset > segment.Start && offset < segment.End && offset > minOffset)
                .Distinct()
                .OrderBy(offset => offset)
                .Select(offset => (
                    Offset: offset,
                    TargetSeconds: livePlayer is not null
                        ? null
                        : ResolveTargetSeconds(
                            offset - segment.Start,
                            segment.Text.Length,
                            validWordMarkers,
                            validSentenceMarkers,
                            totalDurationSeconds)))
                .Where(target => livePlayer is not null || target.TargetSeconds is not null || totalDurationSeconds is null)
                .ToArray();
        }

        var layoutVersion = Volatile.Read(ref _layoutVersion);
        var lastNavigatedOffset = -1;
        double? knownDuration = livePlayer is null && clock is not null && clock.TryGetDuration(out var initialDuration) && initialDuration > TimeSpan.Zero
            ? initialDuration.TotalSeconds
            : null;
        var activeDocument = document;
        var targets = BuildTargets(activeDocument.PageBreakOffsets, lastNavigatedOffset, knownDuration);
        var targetIndex = 0;

        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!IsGenerationCurrent(generation) || HasPendingSegmentRequest(generation)
                || navigationVersion != Volatile.Read(ref _navigationVersion))
                return;

            var latestLayoutVersion = Volatile.Read(ref _layoutVersion);
            if (latestLayoutVersion != layoutVersion)
            {
                layoutVersion = latestLayoutVersion;
                var refreshed = _documentAccessor();
                if (refreshed is null || !string.Equals(refreshed.Key, document.Key, StringComparison.Ordinal))
                    return;
                activeDocument = refreshed;
                targets = BuildTargets(activeDocument.PageBreakOffsets, lastNavigatedOffset, knownDuration);
                targetIndex = 0;
            }

            if (targetIndex >= targets.Length)
            {
                await Task.Delay(100, token).ConfigureAwait(false);
                continue;
            }

            var target = targets[targetIndex];
            if (livePlayer is null && target.TargetSeconds is null)
            {
                if (clock!.TryGetDuration(out var duration) && duration > TimeSpan.Zero)
                {
                    knownDuration = duration.TotalSeconds;
                    targets = BuildTargets(activeDocument.PageBreakOffsets, lastNavigatedOffset, knownDuration);
                    targetIndex = 0;
                    continue;
                }
                await Task.Delay(40, token).ConfigureAwait(false);
                continue;
            }

            while (true)
            {
                token.ThrowIfCancellationRequested();
                var state = GetStateSnapshot();
                if (!IsGenerationCurrent(generation) || HasPendingSegmentRequest(generation)
                    || navigationVersion != Volatile.Read(ref _navigationVersion)) return;
                if (Volatile.Read(ref _layoutVersion) != layoutVersion) break;
                if (state == TtsPlaybackState.Paused)
                {
                    await Task.Delay(40, token).ConfigureAwait(false);
                    continue;
                }
                if (livePlayer is not null
                    ? livePlayer.TryGetSpeechPosition(out var offset) && offset >= target.Offset - segment.Start
                    : clock!.TryGetPosition(out var position) && position.TotalSeconds >= target.TargetSeconds!.Value)
                    break;
                await Task.Delay(40, token).ConfigureAwait(false);
            }

            if (Volatile.Read(ref _layoutVersion) != layoutVersion)
                continue;

            var current = _documentAccessor();
            if (current is null || current.Key != document.Key) return;
            var mapped = activeDocument.MapHighlight?.Invoke(target.Offset, 1) ?? (target.Offset, 1);
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
            var paused = false;
            lock (_gate)
            {
                if (_disposed || generation != _generation || _requestedSegmentIndex >= 0
                    || navigationVersion != Volatile.Read(ref _navigationVersion)) return;
                if (_state == TtsPlaybackState.Paused)
                {
                    paused = true;
                }
                else if (_state != TtsPlaybackState.Playing)
                {
                    return;
                }
                else
                {
                    _navigationCancellation = request;
                }
            }
            if (paused)
            {
                await Task.Delay(50, token).ConfigureAwait(false);
                continue;
            }
            try
            {
                await activeDocument.NavigateToSpeechOffset!(mapped.Item1, request.Token).WaitAsync(request.Token).ConfigureAwait(false);
                lastNavigatedOffset = target.Offset;
                targetIndex++;
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested)
            {
                if (token.IsCancellationRequested) throw;
                // A pause can cancel a UI dispatch; retry after resume.
                await Task.Delay(50, token).ConfigureAwait(false);
            }
            catch { return; }
            finally
            {
                lock (_gate)
                    if (ReferenceEquals(_navigationCancellation, request)) _navigationCancellation = null;
            }
        }
    }

    private bool IsStartupCurrent(
        int generation,
        CancellationTokenSource cancellation)
    {
        lock (_gate)
        {
            return !_disposed
                && generation == _startGeneration
                && ReferenceEquals(_startCancellation, cancellation);
        }
    }

    private bool IsGenerationCurrent(int generation)
    {
        lock (_gate) return !_disposed && generation == _generation;
    }

    private static TimeSpan RemainingStopTimeout(
        TimeSpan timeout,
        long startedAt)
    {
        if (timeout == Timeout.InfiniteTimeSpan)
            return Timeout.InfiniteTimeSpan;

        var remaining = timeout - Stopwatch.GetElapsedTime(startedAt);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private static void ValidateStopTimeout(TimeSpan timeout)
    {
        if (timeout != Timeout.InfiniteTimeSpan && timeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));
    }
}
