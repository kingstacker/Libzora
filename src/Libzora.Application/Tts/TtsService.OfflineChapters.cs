using System.Globalization;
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

    /// <summary>
    /// Generate chapter-level audio with the same segment identity and queue as playback.
    /// Each completed chapter is published atomically, independently of later chapters.
    /// </summary>
    public async Task PrepareOfflineChaptersAsync(IReadOnlyList<ReaderTtsDocument> documents,
        TtsSettings settings, Action<int>? progress = null, CancellationToken cancellationToken = default,
        Func<CancellationToken, Task>? beforeSynthesis = null)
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
            var segments = BuildOfflineChapterSegments(document, normalized);
            if (segments.Count is 0 or > 3000)
                throw new InvalidOperationException("当前阅读位置之后没有可朗读的正文。");
            return (Document: document, Segments: segments);
        }).ToArray();
        for (int i = 0; i < plans.Length; i++)
        {
            var (doc, segments) = plans[i];
            var book = doc.BookKey ?? doc.Key;
            var chapter = doc.ChapterKey ?? doc.Key;
            var audio = new HashSet<string>(StringComparer.Ordinal);
            var pins = new List<IDisposable>(segments.Count);
            try
            {
                foreach (var segment in segments)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var item = OfflineQueueItem(doc, segment, normalized);
                    var cached = _queue.TryGetCachedPath(item);
                    // Pin the canonical path before generation so quota trimming
                    // can't invalidate the current chapter as it is completed.
                    var path = cached ?? _cache.GetCachePath(book, chapter, segment.Text, item.Options);
                    if (!audio.Add(path)) continue;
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
                await _cache.MarkChapterPreparedAsync(book, chapter, baseOptions, audio, cancellationToken,
                        OfflineRevision(normalized, doc.OfflineCacheRevision))
                    .ConfigureAwait(false);
            }
            finally
            {
                foreach (var pin in pins) pin.Dispose();
            }
            progress?.Invoke(i + 1);
        }
    }

    private IReadOnlyList<TtsTextSegment> BuildOfflineChapterSegments(ReaderTtsDocument document, TtsSettings settings)
        => BuildSegments(document, settings, preserveLongSentences: false, startOffset: 0);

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
