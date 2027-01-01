using System.Globalization;
using System.Text;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.ApplicationServices.Tts;

public sealed partial class TtsService
{
    private (string Document, int Viewport, int Segment)? _offlineResume;

    // The viewport points to the top of the page, not necessarily the spoken
    // sentence. Remember it only for the next start in this same viewport.
    public void RememberPositionForOfflineCache()
    {
        var doc = _documentAccessor();
        lock (_gate)
        {
            if (doc is not null && !_isSelectionPlayback && _currentDocumentKey == doc.Key
                && _currentSegments is { } segments && (uint)_currentSegmentIndex < (uint)segments.Count)
                _offlineResume = (doc.Key, doc.StartOffset, segments[_currentSegmentIndex].Start);
        }
    }

    private ReaderTtsDocument ResumeAfterOfflineCache(ReaderTtsDocument document)
    {
        lock (_gate)
        {
            var resume = _offlineResume;
            _offlineResume = null;
            return resume is { } position && document.Key == position.Document
                && document.StartOffset == position.Viewport && position.Segment < document.Text.Length
                ? document with { StartOffset = position.Segment } : document;
        }
    }

    public const int OfflineMaximumChapters = 20;
    public const int OfflineMaximumCharacters = 120_000;
    public const long OfflineMaximumBatchBytes = 512L * 1024 * 1024;

    public static bool IsOfflineChapterPrepared(TtsCacheManager cache, string book, string chapter,
        TtsSettings settings, string provider, string? bookRevision = null)
        => cache.IsChapterPrepared(book, chapter, BuildOptionsForProvider(settings, provider),
            OfflineRevision(settings, bookRevision));

    public static Task DeleteOfflineChapterAsync(TtsCacheManager cache, string book, string chapter,
        TtsSettings settings, string provider, string? bookRevision, CancellationToken token)
        => cache.DeletePreparedChapterAsync(book, chapter, BuildOptionsForProvider(settings, provider),
            OfflineRevision(settings, bookRevision), token);

    private static string OfflineRevision(TtsSettings settings, string? bookRevision)
        => (bookRevision ?? "") + ":" + settings.MaxCharactersPerRequest.ToString(CultureInfo.InvariantCulture);

    // Punctuation-only utterances can yield no audio frames from system speech.
    // Check Unicode scalars so supplementary CJK characters remain readable.
    public static bool HasOfflineSpeechText(string text) => HasOfflineSpeechText(text.AsSpan());

    private static bool HasOfflineSpeechText(ReadOnlySpan<char> text)
    {
        foreach (var rune in text.EnumerateRunes())
            if (Rune.IsLetter(rune) || Rune.IsNumber(rune)) return true;
        return false;
    }

    /// <summary>
    /// Generate chapter-level audio with the same segment identity and queue as playback.
    /// Each completed chapter is published atomically, independently of later chapters.
    /// Paragraph progress reports the original zero-based document index, ready count and
    /// total. Segment progress covers the whole batch, including cache hits and
    /// repeated occurrences. Only the chapter callback counts published manifests.
    /// </summary>
    public async Task PrepareOfflineChaptersAsync(IReadOnlyList<ReaderTtsDocument> documents,
        TtsSettings settings, Action<int>? progress = null, CancellationToken cancellationToken = default,
        Func<CancellationToken, Task>? beforeSynthesis = null, Action<int, int, int>? paragraphProgress = null,
        Action<int, int>? segmentProgress = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_engine is null || _queue is null)
            throw new InvalidOperationException("这台设备不支持朗读");
        if (documents.Count is 0 or > OfflineMaximumChapters
            || documents.Sum(document => (long)document.Text.Length) > OfflineMaximumCharacters)
            throw new InvalidOperationException("本次选择的正文过多，请分批缓存。");
        if (TtsEngineAdapter.IsNetworkEngine(_engine) && _networkMonitor?.IsOnline == false)
            throw new InvalidOperationException("当前处于离线状态，无法请求在线语音，请检查网络连接。");
        var availability = await _engine.CheckAvailabilityAsync(cancellationToken).ConfigureAwait(false);
        if (!availability.IsAvailable) throw new InvalidOperationException(availability.Message);

        var normalized = TtsSettings.Normalize(settings);
        var baseOptions = BuildOptions(normalized);
        var totalBytes = 0L;
        // Snapshot the full plan before producing audio so malformed or overly
        // long chapter selection never spends provider requests for a partial plan.
        var plans = documents.Select(document =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return (Document: document, Segments: BuildOfflineChapterSegments(document, normalized, enforceLimit: true));
        }).ToArray();
        var totalSegments = plans.Sum(plan => plan.Segments.Count);
        var completedSegments = 0;
        segmentProgress?.Invoke(0, totalSegments);
        var completedChapters = 0;
        for (int i = 0; i < plans.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (doc, segments) = plans[i];
            var lastSegments = paragraphProgress is null ? [] : OfflineParagraphLastSegments(doc, segments);
            var completedParagraphs = 0;
            paragraphProgress?.Invoke(i, 0, lastSegments.Count);
            if (segments.Count == 0) continue;
            var book = doc.BookKey ?? doc.Key;
            var chapter = doc.ChapterKey ?? doc.Key;
            var audio = new HashSet<string>(StringComparer.Ordinal);
            var pins = new List<IDisposable>(segments.Count);
            try
            {
                for (var segmentIndex = 0; segmentIndex < segments.Count; segmentIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var segment = segments[segmentIndex];
                    var item = OfflineQueueItem(doc, segment, normalized);
                    var cached = _queue.TryGetCachedPath(item);
                    // Pin the canonical path before generation so quota trimming
                    // can't invalidate the current chapter as it is completed.
                    var path = cached ?? _cache.GetCachePath(book, chapter, segment.Text, item.Options);
                    if (audio.Add(path))
                    {
                        pins.Add(_cache.PinFile(path));
                        // A stale picker may include already cached content. Only
                        // stop an incompatible player on the first actual miss.
                        if (cached is null && beforeSynthesis is not null)
                        {
                            await beforeSynthesis(cancellationToken).ConfigureAwait(false);
                            beforeSynthesis = null;
                        }
                        var result = cached is not null
                            ? await _queue.ReadPreparedAudioAsync(item, cancellationToken).ConfigureAwait(false)
                            : await _queue.GetOrCreateForOfflineAsync(item, cancellationToken).ConfigureAwait(false);
                        if (!result.IsSuccess || !string.Equals(result.AudioPath, path, StringComparison.Ordinal))
                            throw new InvalidOperationException(result.ErrorMessage ?? "部分缓存音频不可用。");
                        totalBytes = checked(totalBytes + new FileInfo(path).Length);
                        if (totalBytes > Math.Min(OfflineMaximumBatchBytes, _cache.MaximumBytes / 2))
                            throw new InvalidOperationException("本次音频缓存已达容量上限，请分批缓存。");
                    }
                    completedSegments++;
                    segmentProgress?.Invoke(completedSegments, totalSegments);
                    // Repeated text reuses a pinned file, but each occurrence still
                    // contributes to the paragraphs at its own source position.
                    while (completedParagraphs < lastSegments.Count && lastSegments[completedParagraphs] == segmentIndex)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        completedParagraphs++;
                        paragraphProgress?.Invoke(i, completedParagraphs, lastSegments.Count);
                    }
                }
                await _cache.MarkChapterPreparedAsync(book, chapter, baseOptions, audio, cancellationToken,
                        OfflineRevision(normalized, doc.OfflineCacheRevision))
                    .ConfigureAwait(false);
            }
            finally
            {
                foreach (var pin in pins) pin.Dispose();
            }
            completedChapters++;
            progress?.Invoke(completedChapters);
        }
        if (completedChapters == 0)
            throw new InvalidOperationException("当前阅读位置之后没有可朗读的正文。");
    }

    private IReadOnlyList<TtsTextSegment> BuildOfflineChapterSegments(
        ReaderTtsDocument document, TtsSettings settings, bool enforceLimit = false)
    {
        if (!HasOfflineSpeechText(document.Text)) return [];
        var segments = BuildSegments(document, settings, preserveLongSentences: false, startOffset: 0);
        if (enforceLimit && segments.Count > 3000)
            throw new InvalidOperationException("本章音频片段过多，无法缓存。");
        return segments.Where(segment => HasOfflineSpeechText(segment.Text)).ToArray();
    }

    // Both ranges use the snapshot's UTF-16 offsets. Walk them in order: a long
    // paragraph waits for its last spoken fragment, and several paragraphs can
    // finish on the very same segment. Ignore unspoken gaps and punctuation.
    private static List<int> OfflineParagraphLastSegments(
        ReaderTtsDocument document, IReadOnlyList<TtsTextSegment> segments)
    {
        if (segments.Count == 0) return [];
        var text = document.Text;
        var ends = document.ParagraphEndOffsets?
            .Where(end => end > 0 && end <= text.Length).Distinct().Order().ToList() ?? [];
        if (ends.Count == 0)
        {
            for (var i = 0; i < text.Length; i++)
                if (text[i] is '\r' or '\n' or '\u2028' or '\u2029') ends.Add(i + 1);
        }
        if (ends.Count == 0 || ends[^1] < text.Length) ends.Add(text.Length);

        var lastSegments = new List<int>(ends.Count);
        var start = 0;
        var index = 0;
        foreach (var end in ends)
        {
            var last = -1;
            while (index < segments.Count && segments[index].Start < end)
            {
                var segment = segments[index];
                var overlap = text.AsSpan()[Math.Max(start, segment.Start)..Math.Min(end, segment.End)];
                if (HasOfflineSpeechText(overlap)) last = index;
                if (segment.End > end) break;
                index++;
            }
            if (last >= 0) lastSegments.Add(last);
            start = end;
        }
        return lastSegments;
    }

    private TtsQueueItem OfflineQueueItem(ReaderTtsDocument document, TtsTextSegment segment, TtsSettings settings)
        => new(document.BookKey ?? document.Key, document.ChapterKey ?? document.Key, segment,
            BuildOptions(settings, ResolveSegmentLanguage(document, segment, settings)));

    private IReadOnlyList<TtsTextSegment>? GetPreparedChapterSegments(ReaderTtsDocument document, TtsSettings settings)
    {
        if (_queue is null || document.BookKey is null || document.ChapterKey is null
            || !_cache.IsChapterPrepared(document.BookKey, document.ChapterKey, BuildOptions(settings),
                OfflineRevision(settings, document.OfflineCacheRevision)))
            return null;
        var segments = BuildOfflineChapterSegments(document, settings);
        // The chapter may have been replaced without changing its ID. Match
        // actual current text and options, not merely the download marker.
        return segments.Count > 0
            && segments.All(segment => _queue.TryGetCachedPath(OfflineQueueItem(document, segment, settings)) is not null)
            ? segments : null;
    }
}
