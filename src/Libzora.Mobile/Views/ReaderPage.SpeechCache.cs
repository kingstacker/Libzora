using System.Globalization;
using Libzora.ApplicationServices;
using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Mobile.Views;

public sealed record NativeSpeechCacheChapter(int Id, string Title, bool Cached);
public sealed record NativeSpeechCacheJobState(bool Running, int Completed, int Total, string? Error, int? WorkingChapterId = null);

public partial class ReaderPage
{
    private readonly object _speechCacheGate = new();
    private CancellationTokenSource? _speechCacheCancellation;
    private NativeSpeechCacheJobState _speechCacheState = new(false, 0, 0, null);

    // Capture the canonical spine, not TOC offsets: a TOC can repeat the same
    // file for fragment headings, and can omit readable spine entries.
    private sealed record SpeechCacheInput(int Index, string Title, string Path)
    {
        public string Key => Index.ToString(CultureInfo.InvariantCulture);
    }

    private SpeechCacheInput[] SpeechCacheChapters()
    {
        if (_disposed || _bookFile is null || _isPdf || _epubDocument is not { } doc) return [];
        var headings = _tocEntries.GroupBy(toc => toc.ChapterIndex)
            .ToDictionary(group => group.Key, group => group.First().DisplayTitle);
        return Enumerable.Range(0, doc.Chapters.Count).Where(index => !IsAuxiliaryChapter(index)).Select(index =>
        {
            var title = headings.GetValueOrDefault(index) ?? doc.ChapterTitles.ElementAtOrDefault(index);
            return new SpeechCacheInput(index, string.IsNullOrWhiteSpace(title)
                ? UiText.Get("第 {0} 章", index + 1) : title, doc.Chapters[index]);
        }).ToArray();
    }

    public int NativeSpeechCacheCurrentChapter => _chapterIndex;
    public bool NativeSpeechCacheIndexReady
        => _epubPreparationSession is not { } session
           || (session.CompletionTask.IsCompletedSuccessfully &&
               ReferenceEquals(session.CompletionTask.Result, _epubDocument));
    public async Task<NativeSpeechCacheChapter[]> NativeGetSpeechCacheChaptersAsync(TtsSettings settings,
        string provider, CancellationToken token)
    {
        var book = _bookFile?.Id.ToString("N");
        var revision = _bookFile?.Sha256;
        if (book is null) return [];
        var chapters = SpeechCacheChapters();
        var cache = _modules.Reader.TtsCache;
        return await Task.Run(() => chapters.Select(chapter =>
        {
            token.ThrowIfCancellationRequested();
            return new NativeSpeechCacheChapter(chapter.Index, chapter.Title,
                TtsService.IsOfflineChapterPrepared(cache, book, chapter.Key, settings, provider, revision));
        }).ToArray(), token).ConfigureAwait(false);
    }

    public NativeSpeechCacheJobState NativeGetSpeechCacheState()
    {
        lock (_speechCacheGate) return _speechCacheState;
    }

    public bool NativeSpeechCacheIsPlaybackActive
        => _speechPreparing || _speechRestarting
           || _tts is { State: not (TtsPlaybackState.Stopped or TtsPlaybackState.Error) };

    public void NativeStartSpeechCache(IReadOnlyList<int> chapterIds, TtsSettings settings, ITtsEngine engine)
    {
        var engineTransferred = false;
        try
        {
            var book = _bookFile?.Id.ToString("N");
            var revision = _bookFile?.Sha256;
            var document = _epubDocument;
            if (_disposed || _isPdf || book is null || document is null)
                throw new InvalidOperationException(UiText.Get("当前书籍不支持章节缓存。"));
            if (chapterIds.Count is 0 or > TtsService.OfflineMaximumChapters
                || chapterIds.Count != chapterIds.Distinct().Count())
                throw new InvalidOperationException(UiText.Get("请选择 1 至 20 个不同的章节。"));
            if (!NativeSpeechCacheIndexReady)
                throw new InvalidOperationException(UiText.Get("目录还在准备，请稍后刷新。"));
            if (NativeSpeechCacheIsPlaybackActive)
                throw new InvalidOperationException(UiText.Get("请先停止听书，再缓存章节。"));

            var readable = SpeechCacheChapters().ToDictionary(chapter => chapter.Index);
            var chapters = chapterIds.Select(index => readable.TryGetValue(index, out var chapter)
                ? chapter : throw new InvalidOperationException(UiText.Get("选中的章节不可用。"))).ToArray();
            var indent = _layout.ParagraphIndent;
            var language = document.Language;
            lock (_speechCacheGate)
            {
                if (_speechCacheCancellation is not null)
                    throw new InvalidOperationException(UiText.Get("已有章节正在缓存。"));
                var job = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                _speechCacheCancellation = job;
                _speechCacheState = new(true, 0, chapters.Length, null, chapters[0].Index);
                _ = Task.Run(() => CacheSpeechChaptersAsync(book, revision, chapters, indent, language, settings, engine, job));
                engineTransferred = true;
            }
        }
        finally
        {
            if (!engineTransferred) engine.Dispose();
        }
    }

    public void NativeCancelSpeechCache()
    {
        lock (_speechCacheGate) _speechCacheCancellation?.Cancel();
    }

    private async Task CacheSpeechChaptersAsync(string book, string? revision, SpeechCacheInput[] chapters,
        bool indent, string? language, TtsSettings settings, ITtsEngine engine, CancellationTokenSource job)
    {
        var token = job.Token;
        string? error = null;
        try
        {
            using var network = new SystemTtsNetworkMonitor();
            using var tts = new TtsService(engine, _modules.Reader.TtsCache, null, static () => null,
                networkMonitor: network);
            using var operation = MobileDataCoordinator.TryBeginOperation()
                ?? throw new InvalidOperationException(UiText.Get("当前书籍不支持章节缓存。"));
            var documents = new List<ReaderTtsDocument>(chapters.Length);
            var characters = 0L;
            foreach (var chapter in chapters)
            {
                token.ThrowIfCancellationRequested();
                // Reject very large source files before a full XHTML parse.
                // This also prevents the picker from accidentally sending a
                // single unbounded chapter to the cloud.
                if (new FileInfo(chapter.Path).Length > 4 * 1024 * 1024)
                    throw new InvalidOperationException(UiText.Get("本次选择的正文过多，请分批缓存。"));
                var snapshot = ReaderSpeechTextBuilder.Load(chapter.Path, indent, token);
                if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.Text))
                    throw new InvalidOperationException(UiText.Get("选中的章节没有可朗读的正文。"));
                characters += snapshot.Text.Length;
                if (characters > TtsService.OfflineMaximumCharacters)
                    throw new InvalidOperationException(UiText.Get("本次选择的正文过多，请分批缓存。"));
                documents.Add(new ReaderTtsDocument(
                    $"{book}:{chapter.Key}", snapshot.Text, 0,
                    static (_, _) => Task.CompletedTask, static () => { },
                    BookKey: book, ChapterKey: chapter.Key,
                    Language: language ?? snapshot.Language,
                    ParagraphEndOffsets: snapshot.ParagraphEndOffsets,
                    OfflineCacheRevision: revision));
            }
            await tts.PrepareOfflineChaptersAsync(documents, settings, completed =>
            {
                lock (_speechCacheGate)
                    if (ReferenceEquals(_speechCacheCancellation, job))
                        _speechCacheState = _speechCacheState with
                        {
                            Completed = completed,
                            WorkingChapterId = completed < chapters.Length ? chapters[completed].Index : null
                        };
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            // Do not surface paths, chapter text, credentials or arbitrary
            // provider output. Completed chapters, if any, remain available.
            error = UiText.Get("章节缓存未完成，请检查网络、语音设置和设备存储后重试。");
        }
        finally
        {
            lock (_speechCacheGate)
            {
                if (ReferenceEquals(_speechCacheCancellation, job))
                {
                    _speechCacheCancellation = null;
                    _speechCacheState = _speechCacheState with { Running = false, Error = error, WorkingChapterId = null };
                }
                job.Dispose();
            }
        }
    }
}
