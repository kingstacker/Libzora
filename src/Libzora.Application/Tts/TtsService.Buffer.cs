using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.ApplicationServices.Tts;

public sealed partial class TtsService
{
    // This is additional waiting AFTER the first audio is ready, not a timeout
    // for synthesis. A slow/limited provider must still let ready audio play.
    internal static readonly TimeSpan StartupBufferWait = TimeSpan.FromSeconds(2);

    private async Task WaitWhileBufferPausedAsync(CancellationToken token)
    {
        if (_engine?.Id != FishAudioTtsEngine.ProviderId) return;
        while (GetStateSnapshot() == TtsPlaybackState.Paused)
            await Task.Delay(25, token).ConfigureAwait(false);
    }

    private void RefillCurrentAudioBuffer()
    {
        if (_engine?.Id != FishAudioTtsEngine.ProviderId) return;
        IReadOnlyList<TtsTextSegment>? segments;
        int index;
        string? key;
        TtsSettings settings;
        CancellationToken token;
        lock (_gate)
        {
            if (_disposed || _requestedSegmentIndex >= 0 || _loopTask is null
                || _state != TtsPlaybackState.Playing || _bufferGenerationPaused) return;
            segments = _currentSegments;
            index = _currentSegmentIndex;
            key = _currentDocumentKey;
            settings = _settings;
            token = _sessionToken;
        }
        var document = _documentAccessor();
        if (segments is null || index < 0 || document is null || document.Key != key) return;
        FillAudioBuffer(segments, index, document, BuildOptions(settings),
            settings.PrefetchCount, token);
    }

    private static TtsQueueItem BufferItem(
        ReaderTtsDocument document, TtsTextSegment segment, TtsOptions options)
        => new(document.BookKey ?? document.Key, document.ChapterKey ?? document.Key,
            segment, options);

    private void FillAudioBuffer(
        IReadOnlyList<TtsTextSegment> segments, int index,
        ReaderTtsDocument document, TtsOptions options, int depth,
        CancellationToken token)
    {
        if (_queue is null || depth <= 0 || GetStateSnapshot() == TtsPlaybackState.Paused)
            return;
        _queue.Prefetch(segments.Skip(index + 1).Take(depth)
            .Select(segment => BufferItem(document, segment, options)), token);
    }

    private async Task WaitForStartupBufferAsync(
        IReadOnlyList<TtsTextSegment> segments, int index,
        ReaderTtsDocument document, TtsOptions options, int depth,
        CancellationToken token)
    {
        if (_queue is null || depth <= 0 || index + 1 >= segments.Count) return;
        // Only the immediate successor is required: a ready third segment must
        // not hide an unready second one, nor delay a ready first+second pair.
        var next = BufferItem(document, segments[index + 1], options);
        if (_queue.TryGetCachedPath(next) is not null) return;
        var pending = _queue.GetPendingTask(next);
        if (pending is null) return; // Failure/cancellation: foreground retries on demand.
        try
        {
            await pending.WaitAsync(StartupBufferWait, token).ConfigureAwait(false);
        }
        catch (TimeoutException) { }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        // Prefetch returns failure results; do not retry them inside the startup
        // barrier or let speculative failure prevent the first audio playing.
    }

    private async Task PrepareNextAudioWhenReadyAsync(
        IReadOnlyList<TtsTextSegment> segments, int index,
        ReaderTtsDocument document, TtsOptions options,
        int generation, long navigationVersion, CancellationToken token)
    {
        if (_queue is null || _player is not ITtsAudioPreloader preloader
            || index + 1 >= segments.Count) return;
        var next = BufferItem(document, segments[index + 1], options);
        try
        {
            var path = _queue.TryGetCachedPath(next);
            if (path is null && _queue.GetPendingTask(next) is { } pending)
            {
                var result = await pending.WaitAsync(token).ConfigureAwait(false);
                if (result.IsSuccess) path = result.AudioPath;
            }
            // Serialize the final prepare with control changes: a result that
            // arrives after pause/voice change/skip must never prime old audio.
            lock (_gate)
            {
                if (path is null || token.IsCancellationRequested || _disposed
                    || generation != _generation || _requestedSegmentIndex >= 0
                    || _currentSegmentIndex != index || _state != TtsPlaybackState.Playing
                    || navigationVersion != Volatile.Read(ref _navigationVersion)
                    || !Equals(options, BuildOptions(_settings))) return;
                preloader.PrepareNextAudio(path);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* Preloading is optional; playback remains authoritative. */ }
    }
}
