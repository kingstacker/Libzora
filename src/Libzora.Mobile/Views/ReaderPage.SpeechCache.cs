using System.Globalization;
using Avalonia.Threading;
using Libzora.ApplicationServices;
using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Mobile.Views;

public sealed record NativeSpeechCacheChapter(int Id, string Title, bool Cached, string State = "idle",
    int CompletedParagraphs = 0, int TotalParagraphs = 0, string? Error = null);

public sealed record NativeSpeechCacheJobState(bool Running, int Completed, int Total, string? Error, int? WorkingChapterId = null)
{
    public string? JobId { get; init; }
    public double? AudioFraction { get; init; }
    public bool Cancelled { get; init; }
    public NativeSpeechCacheChapter[] Chapters { get; init; } = [];
}

public partial class ReaderPage
{
    private readonly object _speechCacheGate = new();
    private CancellationTokenSource? _speechCacheCancellation;
    private bool _speechCacheDeleting;
    private SpeechCacheScope? _speechCacheScope;
    private EpubReaderDocument? _speechCacheDocument;
    // A quick job can finish before the reader's first poll. Keep its identity
    // and cancellation outcome independent of the live cancellation source.
    private string? _speechCacheJobId;
    private double? _speechCacheAudioFraction;
    private bool _speechCacheCancelled;
    // Only the latest batch is polled. Keep earlier rows for the full picker
    // until the reader starts a job for a different document or configuration.
    private int[] _speechCacheBatch = [];
    private readonly Dictionary<int, NativeSpeechCacheChapter> _speechCacheRows = [];

    private sealed record SpeechCacheScope(string Book, string? Revision, TtsOptions Options,
        int MaxCharacters, string? ConfigurationId)
    {
        public static SpeechCacheScope Create(BookFile file, TtsSettings settings, string provider, string? configurationId)
            => new(file.Id.ToString("N"), file.Sha256,
                TtsOptions.Normalize(settings.ToOptions() with { Provider = provider, Language = settings.VoiceCulture }),
                settings.MaxCharactersPerRequest, configurationId);

        public bool Matches(BookFile? file) => file is not null && file.Id.ToString("N") == Book && file.Sha256 == Revision;
    }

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

    public Task<long> NativeBookAudioBytesAsync(CancellationToken token)
    {
        var book = _bookFile?.Id.ToString("N");
        return book is null ? Task.FromResult(0L) : Task.Run(() => _modules.Reader.TtsCache.GetBookAudioBytes(book, token), token);
    }

    public async Task NativeDeleteSpeechCacheAsync(int? chapterIndex, TtsSettings settings, string provider,
        CancellationToken token, TtsAudioRemoval? removal = null)
    {
        if (_disposed || _bookFile is not { } file || !NativeSpeechCacheIndexReady || NativeSpeechCacheIsPlaybackActive)
            throw new InvalidOperationException(UiText.Get("请先停止听书和缓存任务。"));
        settings = settings.Clone();
        var scope = SpeechCacheScope.Create(file, settings, provider, null);
        var cache = _modules.Reader.TtsCache;
        lock (_speechCacheGate)
        {
            if (_speechCacheDeleting || _speechCacheCancellation is not null)
                throw new InvalidOperationException(UiText.Get("请先停止听书和缓存任务。"));
            _speechCacheDeleting = true;
        }
        try
        {
            if (chapterIndex is null)
            {
                await Task.Run(async () =>
                {
                    // The existing clear-book shortcut uses the same guarded audio-only path.
                    var request = removal ?? new TtsAudioRemoval(
                        (await cache.InspectAudioAsync(scope.Book, token)).Revision, "book", TtsCacheManager.AudioBookId(scope.Book));
                    await cache.RemoveAudioAsync(scope.Book, request, token);
                }, token).ConfigureAwait(false);
            }
            else
            {
                if (removal is not null) throw new InvalidOperationException();
                var chapter = SpeechCacheChapters().SingleOrDefault(item => item.Index == chapterIndex)
                    ?? throw new InvalidOperationException(UiText.Get("选中的章节不可用。"));
                await Task.Run(() => TtsService.DeleteOfflineChapterAsync(cache, scope.Book, chapter.Key,
                    settings, provider, scope.Revision, token), token).ConfigureAwait(false);
            }
            lock (_speechCacheGate)
            {
                if (_speechCacheScope is not { } previous || previous.Book != scope.Book) return;
                if (chapterIndex is null)
                {
                    _speechCacheRows.Clear();
                    _speechCacheBatch = [];
                }
                else
                {
                    if (previous with { ConfigurationId = null } != scope) return;
                    _speechCacheRows.Remove(chapterIndex.Value);
                    if (!_speechCacheBatch.Contains(chapterIndex.Value)) return;
                    _speechCacheBatch = _speechCacheBatch.Where(id => id != chapterIndex).ToArray();
                }
                // A shortened batch no longer describes the original request.
                _speechCacheJobId = null;
                _speechCacheCancelled = false;
            }
        }
        finally
        {
            lock (_speechCacheGate) _speechCacheDeleting = false;
        }
    }

    public int NativeSpeechCacheCurrentChapter => _chapterIndex;
    public bool NativeSpeechCacheIndexReady
        => _epubPreparationSession is not { } session
           || (session.CompletionTask.IsCompletedSuccessfully &&
               ReferenceEquals(session.CompletionTask.Result, _epubDocument));
    public async Task<NativeSpeechCacheChapter[]> NativeGetSpeechCacheChaptersAsync(TtsSettings settings,
        string provider, CancellationToken token, string? configurationId = null)
    {
        if (_bookFile is not { } file || _epubDocument is not { } document) return [];
        settings = settings.Clone();
        var scope = SpeechCacheScope.Create(file, settings, provider, configurationId);
        NativeSpeechCacheChapter? Row(int index) => _speechCacheScope == scope && ReferenceEquals(_speechCacheDocument, document)
            ? _speechCacheRows.GetValueOrDefault(index) : null;
        var chapters = SpeechCacheChapters();
        var cache = _modules.Reader.TtsCache;
        var result = await Task.Run(() => chapters.Select(chapter =>
        {
            token.ThrowIfCancellationRequested();
            NativeSpeechCacheChapter? row;
            lock (_speechCacheGate)
                row = Row(chapter.Index);
            var cached = TtsService.IsOfflineChapterPrepared(cache, scope.Book, chapter.Key, settings, provider, scope.Revision);
            // A manifest scan can overlap both retries and publication. Never
            // invalidate a newer callback using an earlier filesystem result.
            lock (_speechCacheGate)
            {
                var current = Row(chapter.Index);
                if (current is not null)
                {
                    if (!ReferenceEquals(current, row) || current.State is "preparing" or "queued" or "caching"
                        || current.Cached == cached) return current;
                    if (!cached)
                        _speechCacheRows[chapter.Index] = new(chapter.Index, chapter.Title, false);
                }
            }
            return new NativeSpeechCacheChapter(chapter.Index, chapter.Title, cached, cached ? "completed" : "idle");
        }).ToArray(), token).ConfigureAwait(false);
        return !_disposed && scope.Matches(_bookFile) && ReferenceEquals(document, _epubDocument) ? result : [];
    }

    public NativeSpeechCacheJobState NativeGetSpeechCacheState() => SpeechCacheSnapshot(null);

    public NativeSpeechCacheJobState NativeGetSpeechCacheState(TtsSettings settings, string provider, string? configurationId = null)
        => SpeechCacheSnapshot(_bookFile is { } file ? SpeechCacheScope.Create(file, settings.Clone(), provider, configurationId) : null);

    private NativeSpeechCacheJobState SpeechCacheSnapshot(SpeechCacheScope? scope)
    {
        lock (_speechCacheGate)
        {
            var running = _speechCacheCancellation is not null;
            // The operation still blocks starting another job while cancellation
            // drains, but its rows must never appear under a different voice.
            if (_disposed || _speechCacheScope is not { } saved || !saved.Matches(_bookFile)
                || !ReferenceEquals(_speechCacheDocument, _epubDocument)
                || (scope is not null && saved != scope)) return new(running, 0, 0, null);
            var rows = _speechCacheBatch.Select(id => _speechCacheRows[id]).ToArray();
            var working = rows.FirstOrDefault(row => row.State is "preparing" or "caching");
            var error = running ? null : rows.FirstOrDefault(row => row.Error is not null)?.Error;
            return new(running, rows.Count(row => row.Cached), rows.Length, error, working?.Id)
            {
                JobId = _speechCacheJobId,
                AudioFraction = running ? _speechCacheAudioFraction : null,
                Cancelled = _speechCacheCancellation?.IsCancellationRequested ?? _speechCacheCancelled,
                Chapters = rows
            };
        }
    }

    public bool NativeSpeechCacheIsPlaybackActive
        => _speechPreparing || _speechRestarting
           || _tts is { State: not (TtsPlaybackState.Stopped or TtsPlaybackState.Error) };

    private bool _speechCacheExclusive;
    public bool NativeSpeechCacheBlocksPlayback
    {
        get { lock (_speechCacheGate) return _speechCacheDeleting || (_speechCacheExclusive && _speechCacheCancellation is not null); }
    }

    // iOS live speech and file rendering both use AVSpeech. Fish instead
    // shares a player-owned queue, even if the download starts before playback.
    public bool NativeSpeechCacheRequiresStop(string provider)
        => provider != FishAudioTtsEngine.ProviderId && NativeSpeechCacheIsPlaybackActive;

    public string NativeStartSpeechCache(IReadOnlyList<int> chapterIds, TtsSettings settings, string provider,
        Func<ITtsEngine> createEngine, Func<CancellationToken, Task> validateConfiguration, bool stopPlayback = false,
        string? configurationId = null)
    {
        var document = _epubDocument;
        if (_disposed || _isPdf || _bookFile is not { } file || document is null)
            throw new InvalidOperationException(UiText.Get("当前书籍不支持章节缓存。"));
        settings = settings.Clone();
        var scope = SpeechCacheScope.Create(file, settings, provider, configurationId);
        if (chapterIds.Count is 0 or > TtsService.OfflineMaximumChapters
            || chapterIds.Count != chapterIds.Distinct().Count())
            throw new InvalidOperationException(UiText.Get("请选择 1 至 20 个不同的章节。"));
        if (!NativeSpeechCacheIndexReady)
            throw new InvalidOperationException(UiText.Get("目录还在准备，请稍后刷新。"));
        var readable = SpeechCacheChapters().ToDictionary(chapter => chapter.Index);
        var chapters = chapterIds.Select(index => readable.TryGetValue(index, out var chapter)
            ? chapter : throw new InvalidOperationException(UiText.Get("选中的章节不可用。"))).ToArray();
        if (NativeSpeechCacheRequiresStop(provider) && !stopPlayback)
            throw new InvalidOperationException(UiText.Get("请先停止听书，再缓存章节。"));

        var indent = _layout.ParagraphIndent;
        var language = document.Language;
        var shared = provider == FishAudioTtsEngine.ProviderId;
        var playbackRevision = _speechNavigationRestartRevision;
        async Task ValidateAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            try { await validateConfiguration(token); }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                throw new SpeechCacheFailure(UiText.Get("朗读设置已更改，请重新确认缓存。"));
            }
            token.ThrowIfCancellationRequested();
            if (_disposed || !scope.Matches(_bookFile) || !ReferenceEquals(document, _epubDocument) || !NativeSpeechCacheIndexReady)
                throw new SpeechCacheFailure(UiText.Get("选中的章节不可用。"));
        }
        Task BeforeSynthesis(CancellationToken token) => Dispatcher.UIThread.InvokeAsync(async () =>
        {
            await ValidateAsync(token);
            if (!NativeSpeechCacheRequiresStop(provider)) return;
            if (!stopPlayback || playbackRevision != _speechNavigationRestartRevision)
                throw new SpeechCacheFailure(UiText.Get("请先停止听书，再缓存章节。"));
            _tts?.RememberPositionForOfflineCache();
            await NativeStopSpeechAsync();
            token.ThrowIfCancellationRequested();
            await SaveProgressSoonAsync(force: true);
            await ValidateAsync(token);
            if (NativeSpeechCacheIsPlaybackActive)
                throw new SpeechCacheFailure(UiText.Get("请先停止听书，再缓存章节。"));
        });

        lock (_speechCacheGate)
        {
            if (_speechCacheCancellation is not null || _speechCacheDeleting)
                throw new InvalidOperationException(UiText.Get("已有章节正在缓存。"));
            TtsService tts;
            try { tts = SpeechCacheService(provider, createEngine, shared); }
            catch (Exception error) { throw new InvalidOperationException(SpeechCacheError(error, shared)); }
            var job = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _speechCacheCancellation = job;
            _speechCacheJobId = Guid.NewGuid().ToString("N");
            _speechCacheAudioFraction = null;
            _speechCacheCancelled = false;
            _speechCacheExclusive = !shared;
            if (_speechCacheScope != scope || !ReferenceEquals(_speechCacheDocument, document)) _speechCacheRows.Clear();
            _speechCacheScope = scope;
            _speechCacheDocument = document;
            _speechCacheBatch = chapters.Select(chapter => chapter.Index).ToArray();
            foreach (var chapter in chapters)
            {
                var previous = _speechCacheRows.GetValueOrDefault(chapter.Index);
                _speechCacheRows[chapter.Index] = previous is { Cached: false }
                    ? previous with { State = "queued", Error = null }
                    : new(chapter.Index, chapter.Title, false, "queued");
            }
            _ = Task.Run(() => CacheSpeechChaptersAsync(scope, chapters, indent, language,
                settings, tts, shared, job, BeforeSynthesis));
            return _speechCacheJobId;
        }
    }

    private TtsService SpeechCacheService(string provider, Func<ITtsEngine> createEngine, bool shared)
    {
        if (shared && _tts is { } player)
            return player.EngineId == provider ? player
                : throw new SpeechCacheFailure(UiText.Get("朗读设置已更改，请重新确认缓存。"));
        var engine = createEngine();
        try
        {
            if (engine.Id != provider)
                throw new SpeechCacheFailure(UiText.Get("朗读设置已更改，请重新确认缓存。"));
            if (!shared) return new TtsService(engine, _modules.Reader.TtsCache, null, static () => null);
            var createPlayer = _shell.Services.CreateTtsPlayer
                ?? throw new SpeechCacheFailure(UiText.Get("这台设备不支持朗读"));
            return _tts = CreateSpeech(engine, createPlayer());
        }
        catch
        {
            engine.Dispose();
            throw;
        }
    }

    public void NativeCancelSpeechCache()
    {
        lock (_speechCacheGate) _speechCacheCancellation?.Cancel();
    }

    // Only local, fixed UI strings may leave the job. Engine and filesystem
    // exceptions can embed book text, credentials or absolute paths.
    private sealed class SpeechCacheFailure(string message) : InvalidOperationException(message);

    private static string SpeechCacheError(Exception error, bool online) => error switch
    {
        SpeechCacheFailure known => known.Message,
        IOException or UnauthorizedAccessException or System.Data.Common.DbException =>
            UiText.Get("未能写入听书缓存，请检查设备存储后重试。"),
        { Message: "本次音频缓存已达容量上限，请分批缓存。" } => UiText.Get("本次音频缓存已达容量上限，请分批缓存。"),
        { Message: "本次选择的正文过多，请分批缓存。" or "本章音频片段过多，无法缓存。" } => UiText.Get("本次选择的正文过多，请分批缓存。"),
        { Message: "当前阅读位置之后没有可朗读的正文。" } => UiText.Get("选中的章节没有可朗读的正文。"),
        { Message: "当前处于离线状态，无法请求在线语音，请检查网络连接。" } when online =>
            UiText.Get("当前处于离线状态，无法请求在线语音，请检查网络连接。"),
        _ when online => UiText.Get("章节缓存未完成，请检查网络、语音设置和设备存储后重试。"),
        { Message: "所选系统语音未下载，请在系统设置中下载后重试。" or "这台设备没有可用的系统语音，请在系统设置中下载语音后重试。" } =>
            UiText.Get("所选系统语音未下载，请在系统设置中下载后重试。"),
        TimeoutException or { Message: "系统语音合成超时。" } => UiText.Get("系统语音合成超时。"),
        _ => UiText.Get("系统语音未能生成音频，请尝试更换语音后重试。")
    };

    private async Task CacheSpeechChaptersAsync(SpeechCacheScope scope, SpeechCacheInput[] chapters,
        bool indent, string? language, TtsSettings settings, TtsService tts, bool shared,
        CancellationTokenSource job, Func<CancellationToken, Task> beforeSynthesis)
    {
        var token = job.Token;
        string? error = null;
        int? synthesizing = null;
        void Update(int id, string state, int? completed = null, int? total = null, string? failure = null)
        {
            lock (_speechCacheGate)
            {
                if (!ReferenceEquals(_speechCacheCancellation, job) || token.IsCancellationRequested) return;
                var row = _speechCacheRows[id];
                _speechCacheRows[id] = row with
                {
                    State = state, Cached = state == "completed", Error = failure,
                    CompletedParagraphs = completed ?? row.CompletedParagraphs,
                    TotalParagraphs = total ?? row.TotalParagraphs
                };
            }
        }
        void Empty(int id) => Update(id, "failed", 0, 0, UiText.Get("选中的章节没有可朗读的正文。"));

        try
        {
            using var ownedService = shared ? null : tts;
            using var operation = MobileDataCoordinator.TryBeginOperation()
                ?? throw new SpeechCacheFailure(UiText.Get("请稍后重试。"));
            var documents = new List<ReaderTtsDocument>(chapters.Length);
            var chapterIds = new List<int>(chapters.Length);
            var characters = 0L;
            foreach (var chapter in chapters)
            {
                token.ThrowIfCancellationRequested();
                Update(chapter.Index, "preparing");
                ReaderTtsTextSnapshot? snapshot;
                try
                {
                    // Reject oversized source files before a full XHTML parse.
                    if (new FileInfo(chapter.Path).Length > 4 * 1024 * 1024)
                        throw new SpeechCacheFailure(UiText.Get("本次选择的正文过多，请分批缓存。"));
                    snapshot = ReaderSpeechTextBuilder.Load(chapter.Path, indent, token);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException)
                {
                    Update(chapter.Index, "failed", failure: UiText.Get("未能读取章节正文，请检查电子书文件。"));
                    continue;
                }
                characters += snapshot?.Text.Length ?? 0;
                if (characters > TtsService.OfflineMaximumCharacters)
                    throw new SpeechCacheFailure(UiText.Get("本次选择的正文过多，请分批缓存。"));
                if (snapshot is null || !TtsService.HasOfflineSpeechText(snapshot.Text))
                {
                    Empty(chapter.Index);
                    continue;
                }
                documents.Add(new ReaderTtsDocument(
                    $"{scope.Book}:{chapter.Key}", snapshot.Text, 0,
                    static (_, _) => Task.CompletedTask, static () => { },
                    BookKey: scope.Book, ChapterKey: chapter.Key,
                    Language: language ?? snapshot.Language,
                    ParagraphEndOffsets: snapshot.ParagraphEndOffsets,
                    OfflineCacheRevision: scope.Revision));
                chapterIds.Add(chapter.Index);
                Update(chapter.Index, "queued");
            }
            if (documents.Count == 0) return;

            // Keep one service call so the *whole* selection shares the byte
            // budget. Document indexes are not spine IDs or completion counts.
            await tts.PrepareOfflineChaptersAsync(documents, settings, _ =>
            {
                // Only the post-manifest callback may publish completion.
                if (synthesizing is { } id) Update(id, "completed");
                synthesizing = null;
            }, token, beforeSynthesis, paragraphProgress: (index, completed, total) =>
            {
                var id = chapterIds[index];
                if (total == 0)
                {
                    Empty(id);
                    return;
                }
                synthesizing = id;
                Update(id, "caching", completed, total);
            }, segmentProgress: (ready, total) =>
            {
                lock (_speechCacheGate)
                {
                    if (ReferenceEquals(_speechCacheCancellation, job) && !token.IsCancellationRequested && total > 0)
                        _speechCacheAudioFraction = (double)ready / total;
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { error = SpeechCacheError(ex, shared); }
        finally
        {
            lock (_speechCacheGate)
            {
                if (ReferenceEquals(_speechCacheCancellation, job))
                {
                    foreach (var id in _speechCacheBatch)
                    {
                        var row = _speechCacheRows[id];
                        if (row.State is "completed" or "failed") continue;
                        var cancelled = token.IsCancellationRequested || (synthesizing is not null && synthesizing != id);
                        _speechCacheRows[id] = row with
                        {
                            State = cancelled ? "cancelled" : "failed",
                            Error = cancelled ? null : error ?? UiText.Get("请稍后重试。")
                        };
                    }
                    // A failed chapter also skips queued rows, but only a
                    // requested cancellation should suppress the error notice.
                    _speechCacheCancelled = token.IsCancellationRequested;
                    _speechCacheCancellation = null;
                }
                job.Dispose();
            }
        }
    }
}
