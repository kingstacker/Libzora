using Libzora.Core;

namespace Libzora.ApplicationServices.Tts;

/// <summary>
/// Language resolution, punctuation pause timing, checkpoint persistence,
/// cache telemetry accessors, and network-recovery triggers.
/// </summary>
public sealed partial class TtsService
{
    public Task<TtsCacheMetricsSnapshot> GetCacheMetricsAsync(
        CancellationToken cancellationToken = default)
        => _cache.GetMetricsAsync(cancellationToken);

    public Task<TtsPlaybackCheckpoint?> GetLastPlaybackCheckpointAsync(
        string? bookKey = null,
        CancellationToken cancellationToken = default)
        => _cache.GetPlaybackCheckpointAsync(bookKey, cancellationToken);

    private string ResolveDocumentLanguage(ReaderTtsDocument document, TtsSettings settings)
        => TtsLanguageDetector.ResolveDocumentLanguage(
            document.Language,
            settings.VoiceCulture,
            settings.Voice,
            document.Text);

    private string ResolveSegmentLanguage(
        ReaderTtsDocument document,
        TtsTextSegment segment,
        TtsSettings settings)
        => TtsLanguageDetector.ResolveSegmentLanguage(
            segment.Text,
            document.Language,
            settings.VoiceCulture,
            settings.Voice,
            document.Text);

    private static TtsBoundaryKind ResolveSegmentBoundary(
        ReaderTtsDocument document,
        IReadOnlyList<TtsTextSegment> segments,
        int index,
        bool allowChapterEnd)
    {
        if (segments.Count == 0 || index < 0 || index >= segments.Count)
            return TtsBoundaryKind.None;

        if (index == segments.Count - 1)
            return allowChapterEnd ? TtsBoundaryKind.ChapterEnd : TtsBoundaryKind.None;

        var current = segments[index];
        var next = segments[index + 1];

        if (HasNewlineBetween(document.Text, current.End, next.Start))
            return TtsBoundaryKind.ParagraphEnd;

        if (document.ParagraphEndOffsets is { Count: > 0 } boundaries)
        {
            foreach (var offset in boundaries)
            {
                if (offset >= current.End && offset <= next.Start)
                    return TtsBoundaryKind.ParagraphEnd;
                if (offset > next.Start)
                    break;
            }
        }

        return TtsBoundaryKind.None;
    }

    private TimeSpan ComputeTrailingPause(
        ReaderTtsDocument document,
        IReadOnlyList<TtsTextSegment> segments,
        int index,
        TtsSettings settings,
        bool allowChapterEnd)
    {
        var boundary = ResolveSegmentBoundary(document, segments, index, allowChapterEnd);
        var language = ResolveSegmentLanguage(document, segments[index], settings);
        return TtsEngineAdapter.CalculateTrailingPause(
            _engine,
            segments[index].Text,
            language,
            boundary,
            TtsPauseMode.Standard,
            settings.Speed);
    }

    private static bool HasNewlineBetween(string text, int start, int end)
    {
        var from = Math.Clamp(start, 0, text.Length);
        var to = Math.Clamp(end, from, text.Length);
        for (var i = from; i < to; i++)
        {
            if (text[i] is '\r' or '\n') return true;
        }
        return false;
    }

    private void OnNetworkAvailabilityChanged(bool isOnline)
    {
        if (!isOnline || _disposed) return;
        RefillCurrentAudioBuffer();
    }

    private void TrackCheckpointSave(
        ReaderTtsDocument document,
        TtsTextSegment segment,
        int segmentIndex)
    {
        if (_disposed || string.IsNullOrWhiteSpace(document.BookKey))
            return;

        var checkpoint = new TtsPlaybackCheckpoint(
            document.BookKey,
            document.ChapterKey ?? document.Key,
            segment.Start,
            segmentIndex,
            DateTimeOffset.UtcNow);
        var task = SaveCheckpointCoreAsync(checkpoint);
        lock (_gate)
        {
            if (!_disposed) _pendingCheckpointTask = task;
        }
    }

    private async Task SaveCheckpointCoreAsync(TtsPlaybackCheckpoint checkpoint)
    {
        try
        {
            await _cache.SavePlaybackCheckpointAsync(checkpoint, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch
        {
            // Checkpoint writes are best-effort and must never interrupt audio playback.
        }
    }
}
