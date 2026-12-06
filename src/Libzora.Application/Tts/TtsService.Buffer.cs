using System.Diagnostics;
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
        if (LiveSpeechPlayer is not null) return;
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
        FillAudioBuffer(segments, index, document, settings,
            settings.PrefetchCount, token);
    }

    private TtsQueueItem BufferItem(
        ReaderTtsDocument document, TtsTextSegment segment, TtsSettings settings)
        => new(document.BookKey ?? document.Key, document.ChapterKey ?? document.Key,
            segment, BuildOptions(settings, ResolveSegmentLanguage(document, segment, settings)));

    private int AudioBufferDepth(int configuredDepth)
        => configuredDepth > 0 && _engine?.Id == FishAudioTtsEngine.ProviderId
            ? Math.Max(configuredDepth, FishAudioTtsEngine.BufferTargetSegments)
            : configuredDepth;

    private void FillAudioBuffer(
        IReadOnlyList<TtsTextSegment> segments, int index,
        ReaderTtsDocument document, TtsSettings settings, int depth,
        CancellationToken token)
    {
        if (_queue is null || depth <= 0 || GetStateSnapshot() == TtsPlaybackState.Paused)
            return;
        _queue.Prefetch(segments.Skip(index + 1).Take(AudioBufferDepth(depth))
            .Select(segment => BufferItem(document, segment, settings)), token);
    }

    private async Task WaitForStartupBufferAsync(
        IReadOnlyList<TtsTextSegment> segments, int index,
        ReaderTtsDocument document, TtsSettings settings, int depth,
        CancellationToken token)
    {
        if (_queue is null || depth <= 0 || index + 1 >= segments.Count) return;
        // A short chapter heading can finish before the next two requests
        // complete. Give both successors the same bounded startup budget;
        // never retry speculative failures or hold ready audio past the budget.
        var deadline = Stopwatch.GetTimestamp() + (long)(StartupBufferWait.TotalSeconds * Stopwatch.Frequency);
        var required = segments[index].Length <= 12 ? Math.Min(depth, 2) : 1;
        for (var offset = 1; offset <= required && index + offset < segments.Count; offset++)
        {
            var next = BufferItem(document, segments[index + offset], settings);
            if (_queue.TryGetCachedPath(next) is not null) continue;
            var pending = _queue.GetPendingTask(next);
            if (pending is null) break;
            var remaining = TimeSpan.FromSeconds((deadline - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency);
            if (remaining <= TimeSpan.Zero) break;
            try
            {
                var result = await pending.WaitAsync(remaining, token).ConfigureAwait(false);
                if (!result.IsSuccess) break;
            }
            catch (TimeoutException) { break; }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { break; }
        }
    }

    private async Task PrepareNextAudioWhenReadyAsync(
        IReadOnlyList<TtsTextSegment> segments, int index,
        ReaderTtsDocument document, TtsSettings settings,
        int generation, long navigationVersion, CancellationToken token)
    {
        if (_queue is null || _player is not ITtsAudioPreloader preloader
            || index + 1 >= segments.Count) return;
        var next = BufferItem(document, segments[index + 1], settings);
        var expectedBaseOptions = BuildOptions(settings) with { Language = string.Empty };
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
            IDisposable? newPin = null;
            IDisposable? oldPin = null;
            lock (_gate)
            {
                if (path is null || token.IsCancellationRequested || _disposed
                    || generation != _generation || _requestedSegmentIndex >= 0
                    || _currentSegmentIndex != index || _state != TtsPlaybackState.Playing
                    || navigationVersion != Volatile.Read(ref _navigationVersion)
                    || !Equals(expectedBaseOptions, BuildOptions(_settings) with { Language = string.Empty })) return;
                newPin = _cache.PinFile(path);
                oldPin = _preloadedAudioPin;
                _preloadedAudioPin = newPin;
                preloader.PrepareNextAudio(path);
            }
            oldPin?.Dispose();
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* Preloading is optional; playback remains authoritative. */ }
    }
}
