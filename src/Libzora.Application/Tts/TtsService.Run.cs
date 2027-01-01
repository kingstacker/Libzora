using System.Diagnostics;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.ApplicationServices.Tts;

/// <summary>
/// Main playback loop.
/// </summary>
public sealed partial class TtsService : IDisposable
{
    private async Task RunAsync(
        int generation,
        TtsSettings settings,
        CancellationToken sessionToken,
        ReaderTtsDocument? selection,
        CancellationToken callerToken)
    {
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, callerToken);
        var cancellationToken = linkedCancellation.Token;
        try
        {
            var availability = await CheckEnvironmentAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!availability.IsAvailable)
                throw new InvalidOperationException(availability.Message);

            var firstDocument = true;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TtsSettings loopSettings;
                lock (_gate) loopSettings = _settings;
                var document = selection ?? await ResolveReadableDocumentAsync(
                        cancellationToken,
                        allowAdvance: firstDocument || loopSettings.AutoAdvance,
                        generation: generation)
                    .ConfigureAwait(false);
                if (!IsGenerationCurrent(generation)) return;
                if (document is null || string.IsNullOrWhiteSpace(document.Text))
                {
                    // Reaching the end after skipping image-only chapters is
                    // a normal end-of-book condition, not a playback error.
                    if (!firstDocument && loopSettings.AutoAdvance)
                        break;

                    throw new InvalidOperationException("当前阅读位置之后没有可朗读的正文。");
                }

                if (firstDocument && selection is null) document = ResumeAfterOfflineCache(document);
                var preparedSegments = selection is null ? GetPreparedChapterSegments(document, loopSettings) : null;
                var segments = preparedSegments ?? BuildSegments(
                    document,
                    loopSettings,
                    preserveLongSentences: LiveSpeechPlayer is not null,
                    startOffset: document.StartOffset);
                if (segments.Count == 0)
                    throw new InvalidOperationException("当前阅读位置之后没有可朗读的正文。");

                var startIndex = 0;
                if (firstDocument)
                {
                    if (preparedSegments is null)
                        (segments, startIndex) = AlignStartingSegment(segments, document.Text, document.StartOffset);
                    else
                        startIndex = FindStartingSegment(segments, document.StartOffset);
                }
                firstDocument = false;
                SetCurrentChapter(document, segments, startIndex, generation);

                var documentChanged = false;
                var nextChapterPrefetchStarted = false;
                TtsOptions? nextChapterPrefetchedOptions = null;
                var startupBufferNeeded = true;
                for (var index = startIndex; index < segments.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await WaitWhileBufferPausedAsync(cancellationToken).ConfigureAwait(false);
                    var current = _documentAccessor();
                    if (current is null)
                        throw new InvalidOperationException("阅读器章节已关闭。");
                    if (!string.Equals(current.Key, document.Key, StringComparison.Ordinal))
                    {
                        documentChanged = true;
                        break;
                    }

                    SetCurrentSegment(index, segments.Count, generation);
                    var segment = segments[index];
                    var navigationVersion = Volatile.Read(ref _navigationVersion);
                    TtsSettings activeSettings;
                    lock (_gate) activeSettings = _settings;
                    var segmentLanguage = ResolveSegmentLanguage(document, segment, activeSettings);
                    var options = BuildOptions(activeSettings, segmentLanguage);
                    var baseOptions = BuildOptions(activeSettings);
                    var item = new TtsQueueItem(
                        document.BookKey ?? document.Key,
                        document.ChapterKey ?? document.Key,
                        segment,
                        options);

                    SetState(
                        TtsPlaybackState.Generating,
                        null,
                        index + 1,
                        segments.Count,
                        generation);
                    TtsResult? result = null;
                    // Prepared audio starts at the containing segment rather than
                    // re-synthesizing a suffix when resuming mid-segment.
                    var livePlayer = preparedSegments is null ? LiveSpeechPlayer : null;
                    if (livePlayer is null)
                    {
                        using var generationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        lock (_gate)
                        {
                            if (_disposed || generation != _generation) return;
                            if (_requestedSegmentIndex >= 0) generationCancellation.Cancel();
                            else _playbackCancellation = generationCancellation;
                        }
                        var audioTask = preparedSegments is null
                            ? _queue!.GetOrCreateForPlaybackAsync(item, generationCancellation.Token)
                            : _queue!.ReadPreparedAudioAsync(item, generationCancellation.Token);
                        if (preparedSegments is null)
                            FillAudioBuffer(segments, index, document, activeSettings,
                                activeSettings.PrefetchCount, cancellationToken);

                        // Start the next-chapter request after the current item
                        // and its local look-ahead have entered the queue. This
                        // preserves first-sentence latency while allowing the
                        // next chapter to be ready when the transition arrives.
                        // A remote engine queues the next-chapter window only
                        // near the end so it cannot starve current audio.
                        if (nextChapterPrefetchedOptions is not null
                            && !Equals(nextChapterPrefetchedOptions, baseOptions))
                        {
                            nextChapterPrefetchStarted = false;
                        }
                        var nextChapterPrefetchDue =
                            _engine?.Id != FishAudioTtsEngine.ProviderId
                            || index + AudioBufferDepth(activeSettings.PrefetchCount) >= segments.Count;
                        if (!nextChapterPrefetchStarted
                            && selection is null
                            && preparedSegments is null
                            && activeSettings.PrefetchCount > 0
                            && nextChapterPrefetchDue
                            && _prefetchDocumentAccessor is not null)
                        {
                            nextChapterPrefetchStarted = true;
                            nextChapterPrefetchedOptions = baseOptions;
                            _ = ObserveNextChapterPrefetchAsync(
                                document,
                                activeSettings,
                                cancellationToken);
                        }

                        try
                        {
                            result = await audioTask.ConfigureAwait(false);
                            if (preparedSegments is null && startupBufferNeeded && result.IsSuccess
                                && _engine?.Id == FishAudioTtsEngine.ProviderId)
                            {
                                await WaitForStartupBufferAsync(segments, index, document,
                                    activeSettings, activeSettings.PrefetchCount,
                                    generationCancellation.Token).ConfigureAwait(false);
                            }
                            startupBufferNeeded = false;
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested
                            && TryTakeRequestedSegment(generation, out var target))
                        {
                            index = target - 1;
                            startupBufferNeeded = true;
                            continue;
                        }
                        finally
                        {
                            lock (_gate)
                                if (ReferenceEquals(_playbackCancellation, generationCancellation)) _playbackCancellation = null;
                        }
                        if (!IsGenerationCurrent(generation)) return;
                        if (!result.IsSuccess || string.IsNullOrWhiteSpace(result.AudioPath))
                        {
                            throw new InvalidOperationException(
                                result.ErrorMessage ?? "TTS 没有生成音频。");
                        }

                    }

                    await WaitWhileBufferPausedAsync(cancellationToken).ConfigureAwait(false);
                    if (TryTakeRequestedSegment(generation, out var requestedIndex))
                    {
                        index = requestedIndex - 1;
                        startupBufferNeeded = true;
                        continue;
                    }

                    if (livePlayer is null)
                    {
                        current = _documentAccessor();
                        if (current is null)
                            throw new InvalidOperationException("阅读器章节已关闭。");
                        if (!string.Equals(current.Key, document.Key, StringComparison.Ordinal))
                        {
                            documentChanged = true;
                            break;
                        }
                    }

                    if (!IsGenerationCurrent(generation)) return;
                    var highlightDocument = selection ?? current;
                    var timingMarkers = result?.TimingMarkers;
                    var useTimingHighlights = _engine?.Id == FishAudioTtsEngine.ProviderId
                        && livePlayer is null
                        && timingMarkers is { Count: > 1 }
                        && IsUsableTimingMarkers(segment, timingMarkers);
                    if (!useTimingHighlights)
                    {
                        var highlight = highlightDocument.MapHighlight?.Invoke(
                            segment.Start,
                            segment.Length)
                            ?? (segment.Start, segment.Length);
                        await highlightDocument.Highlight(
                                highlight.Start,
                                highlight.Length)
                            .ConfigureAwait(false);
                    }

                    var allowChapterEnd = selection is null;
                    var trailingPause = ComputeTrailingPause(
                        document, segments, index, activeSettings, allowChapterEnd);
                    using var audioPin = _cache.PinFile(result?.AudioPath);

                    using var playbackCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    lock (_gate)
                    {
                        if (_disposed || generation != _generation) return;
                        if (_requestedSegmentIndex >= 0) playbackCancellation.Cancel();
                        else _playbackCancellation = playbackCancellation;
                    }
                    SetState(
                        TtsPlaybackState.Playing,
                        null,
                        index + 1,
                        segments.Count,
                        generation);
                    using var positionCancellation = CancellationTokenSource.CreateLinkedTokenSource(playbackCancellation.Token);
                    var positionTask = FollowSpeechPositionAsync(
                        highlightDocument, segment, timingMarkers, result?.WordTimingMarkers,
                        generation, navigationVersion, positionCancellation.Token);
                    var timingTask = useTimingHighlights
                        ? FollowTimingHighlightsAsync(
                            highlightDocument,
                            segment,
                            timingMarkers!,
                            generation,
                            positionCancellation.Token)
                        : Task.CompletedTask;
                    Task preloadTask = Task.CompletedTask;
                    try
                    {
                        if (livePlayer is not null)
                        {
                            if (selection is null && index + 1 < segments.Count)
                            {
                                var nextSeg = segments[index + 1];
                                var nextOptions = BuildOptions(activeSettings,
                                    ResolveSegmentLanguage(document, nextSeg, activeSettings));
                                var nextTrailingPause = ComputeTrailingPause(
                                    document, segments, index + 1, activeSettings, allowChapterEnd);
                                livePlayer.PrepareNext(nextSeg.Text, nextOptions, nextTrailingPause);
                            }
                            var speakTask = livePlayer.SpeakAsync(
                                segment.Text, options, trailingPause, playbackCancellation.Token);
                            if (selection is null)
                                TrackCheckpointSave(document, segment, index);
                            await speakTask.ConfigureAwait(false);
                        }
                        else
                        {
                            var playTask = _player is ITtsAudioPausePlayer pausePlayer && trailingPause > TimeSpan.Zero
                                ? pausePlayer.PlayWithPauseAsync(result!.AudioPath!, trailingPause, playbackCancellation.Token)
                                : _player!.PlayAsync(result!.AudioPath!, playbackCancellation.Token);
                            if (selection is null)
                                TrackCheckpointSave(document, segment, index);
                            if (!playTask.IsCompleted)
                                preloadTask = PrepareNextAudioWhenReadyAsync(
                                    segments, index, document, activeSettings, generation,
                                    navigationVersion, positionCancellation.Token);
                            await playTask.ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (playbackCancellation.IsCancellationRequested)
                    {
                        if (!IsGenerationCurrent(generation)) return;
                        if (cancellationToken.IsCancellationRequested || !HasPendingSegmentRequest(generation)) throw;
                        // SkipSegmentAsync intentionally stops only the current player.
                    }
                    finally
                    {
                        positionCancellation.Cancel();
                        await preloadTask.ConfigureAwait(false);
                        CancelPendingNavigation();
                        lock (_gate)
                            if (ReferenceEquals(_playbackCancellation, playbackCancellation)) _playbackCancellation = null;
                        try { await positionTask.ConfigureAwait(false); }
                        catch (OperationCanceledException) { }
                        catch { }
                        try { await timingTask.ConfigureAwait(false); }
                        catch (OperationCanceledException) { }
                        catch { }
                    }

                    if (TryTakeRequestedSegment(generation, out requestedIndex))
                    {
                        index = requestedIndex - 1;
                        startupBufferNeeded = true;
                    }
                }

                if (documentChanged)
                {
                    _queue?.CancelPrefetch();
                    if (selection is not null) break;
                    continue;
                }
                if (selection is not null) break;
                bool autoAdvance;
                bool stopAfterChapter;
                lock (_gate)
                {
                    autoAdvance = _settings.AutoAdvance;
                    stopAfterChapter = _stopAfterCurrentChapter;
                    if (stopAfterChapter) _stopAfterCurrentChapter = false;
                }
                if (!autoAdvance || stopAfterChapter || _advanceChapterAsync is null) break;

                SetState(
                    TtsPlaybackState.AdvancingChapter,
                    null,
                    segments.Count,
                    segments.Count,
                    generation);
                if (!await _advanceChapterAsync(cancellationToken)
                        .ConfigureAwait(false))
                {
                    break;
                }
            }

            SetState(TtsPlaybackState.Stopped, null, 0, 0, generation);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SetState(TtsPlaybackState.Stopped, null, 0, 0, generation);
        }
        catch (Exception exception)
        {
            SoftwareLog.ErrorWithoutMessage("tts.playback", exception);
            try { _player?.Stop(); }
            catch { }
            SetState(
                TtsPlaybackState.Error,
                exception.Message,
                0,
                0,
                generation);
        }
        finally
        {
            var generationIsCurrent = false;
            lock (_gate) generationIsCurrent = generation == _generation;
            if (generationIsCurrent && selection is not null)
            {
                try { selection.ClearHighlight(); }
                catch { }
            }
            if (generationIsCurrent) ClearCurrentHighlight();
            lock (_gate)
            {
                if (generation == _generation)
                {
                    _loopTask = null;
                    _currentSegments = null;
                    _currentDocumentKey = null;
                    _currentSegmentIndex = -1;
                    _requestedSegmentIndex = -1;
                }
            }
        }
    }
}
