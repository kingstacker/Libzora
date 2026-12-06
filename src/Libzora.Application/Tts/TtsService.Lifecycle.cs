using System.Diagnostics;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.ApplicationServices.Tts;

/// <summary>
/// Progress helper, loop cleanup and disposal.
/// </summary>
public sealed partial class TtsService : IDisposable
{
    /// <summary>
    /// IProgress<T> that reports inline on the caller's thread. Unlike
    /// Progress<T> it never defers callbacks to a SynchronizationContext, so
    /// state transitions cannot be reordered by a busy UI thread.
    /// </summary>
    private sealed class SynchronousProgress<T> : IProgress<T>
    {
        private readonly Action<T> _callback;

        public SynchronousProgress(Action<T> callback)
            => _callback = callback ?? throw new ArgumentNullException(nameof(callback));

        public void Report(T value) => _callback(value);
    }

    private void ClearCurrentHighlight()
    {
        try { _documentAccessor()?.ClearHighlight(); }
        catch { }
    }

    private async Task RemoveLoopTaskWhenCompleteAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch { }

        lock (_gate) _loopTasks.Remove(task);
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
        Task? pendingCheckpoint;
        int stopGeneration;
        int stopStartGeneration;
        lock (_gate)
        {
            startup = _startCancellation;
            _startCancellation = null;
            preview = _previewCancellation;
            previewsIdle = _activePreviewCount == 0 ? null : _previewsIdle?.Task;
            pendingCheckpoint = _pendingCheckpointTask;
            _pendingCheckpointTask = null;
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

        ReleasePreloadedPin();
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
            }
        }

        if (loop is not null)
        {
            try
            {
                var remaining = RemainingStopTimeout(timeout, startedAt);
                if (remaining > TimeSpan.Zero)
                    await loop.WaitAsync(remaining).ConfigureAwait(false);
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

        if (pendingCheckpoint is not null)
        {
            try
            {
                var remaining = RemainingStopTimeout(timeout, startedAt);
                if (remaining > TimeSpan.Zero)
                    await pendingCheckpoint.WaitAsync(remaining).ConfigureAwait(false);
            }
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

    private void ReleasePreloadedPin()
    {
        IDisposable? pin;
        lock (_gate)
        {
            pin = _preloadedAudioPin;
            _preloadedAudioPin = null;
        }
        pin?.Dispose();
    }

    public void Dispose()
    {
        CancellationTokenSource? startup;
        CancellationTokenSource? preview;
        Task[] pendingOperations;
        Task previewsIdle;
        Task? pendingCheckpoint;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            startup = _startCancellation;
            _startCancellation = null;
            preview = _previewCancellation;
            pendingCheckpoint = _pendingCheckpointTask;
            _pendingCheckpointTask = null;
            _startGeneration++;
            _generation++;
            _loopTask = null;
            _requestedSegmentIndex = -1;
            _stopAfterCurrentChapter = false;
            try { _playbackCancellation?.Cancel(); }
            catch (ObjectDisposedException) { }

            pendingOperations = _loopTasks
                .Concat(_startupTask is null ? [] : [_startupTask])
                .Where(task => !task.IsCompleted)
                .Distinct()
                .ToArray();
            previewsIdle = _activePreviewCount == 0
                ? Task.CompletedTask
                : _previewsIdle!.Task;
        }

        ReleasePreloadedPin();
        try { startup?.Cancel(); }
        catch { }
        try { preview?.Cancel(); }
        catch { }
        try { _player?.Stop(); }
        catch { }
        if (_player is ITtsExternalPlaybackObserver observer)
            observer.ExternalPauseStateChanged -= OnExternalPauseStateChanged;
        if (_networkMonitor is not null)
            _networkMonitor.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        try { _queue?.Dispose(); }
        catch { }

        _ = CompleteDisposeAsync(pendingOperations, previewsIdle, pendingCheckpoint);
    }

    private async Task CompleteDisposeAsync(
        IReadOnlyList<Task> pendingOperations,
        Task previewsIdle,
        Task? pendingCheckpoint)
    {
        try { await Task.WhenAll(pendingOperations).ConfigureAwait(false); }
        catch { }
        try { await previewsIdle.ConfigureAwait(false); }
        catch { }
        if (pendingCheckpoint is not null)
        {
            try { await pendingCheckpoint.ConfigureAwait(false); }
            catch { }
        }

        if (_queue is not null)
        {
            try { await _queue.WaitForIdleAsync().ConfigureAwait(false); }
            catch { }
        }

        try { _player?.Dispose(); }
        catch { }
        try { _engine?.Dispose(); }
        catch { }
        try { _lifecycle.Dispose(); }
        catch { }
        try { _previewGate.Dispose(); }
        catch { }
    }
}
