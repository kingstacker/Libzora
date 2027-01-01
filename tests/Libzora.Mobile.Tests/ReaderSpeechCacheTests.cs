using System.Reflection;
using Libzora.ApplicationServices;
using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile.Views;
using Xunit;

namespace Libzora.Mobile.Tests;

[Collection("Mobile UI")]
public sealed class ReaderSpeechCacheTests(MobileUiSession session)
{
    private const string Provider = TtsSettings.DefaultProvider;
    private const string Configuration = "test-voice-revision";
    private static TtsSettings Settings => new() { Voice = "test-voice", AudioFormat = "wav" };

    [Fact]
    public Task VoiceCleanupRescansTheReaderAndCannotClearOtherBooks() => WithReaderAsync(
        ["<p>已缓存。</p>"], async (reader, file, root) =>
        {
            Start(reader, [0], new Engine(root));
            Assert.Equal(1, (await FinishedAsync(reader)).Completed);
            var cache = new TtsCacheManager(Path.Combine(root, "audio"));
            var snapshot = await cache.InspectAudioAsync(file.Id.ToString("N"), default);
            var group = Assert.Single(snapshot.Groups);
            var other = Settings;
            other.Voice = "another-voice";
            Assert.False(Assert.Single(await reader.NativeGetSpeechCacheChaptersAsync(other, Provider, default)).Cached);
            Assert.True(await reader.NativeBookAudioBytesAsync(default) > 0);
            await Assert.ThrowsAsync<IOException>(() => reader.NativeDeleteSpeechCacheAsync(null, other,
                Provider, default, new(snapshot.Revision, "all")));
            Assert.True(Assert.Single(await ChaptersAsync(reader)).Cached);
            await reader.NativeDeleteSpeechCacheAsync(null, other, Provider, default,
                new(snapshot.Revision, "voice", group.BookId, group.VoiceId));
            Assert.Equal(0, await reader.NativeBookAudioBytesAsync(default));
            Assert.False(Assert.Single(await ChaptersAsync(reader)).Cached);
            Assert.Empty(State(reader).Chapters);
        });

    [Fact]
    public Task BackgroundJobSurvivesChapterNavigationButNotDocumentReplacement() => WithReaderAsync(
        ["<p>第一章。</p>", "<p>第二章。</p>"], async (reader, _, root) =>
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            using var host = new NativeReaderHost();
            typeof(ReaderPage).GetField("_readerHost", flags)!.SetValue(reader, host);
            var engine = new Engine(root, holdAt: 1);
            Assert.Null(reader.NativeGetSpeechCacheState().JobId);
            var id = Start(reader, [0], engine);
            Assert.NotEqual(Guid.Empty, Guid.ParseExact(id, "N"));
            await engine.Holding.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await reader.NativeMoveChapterAsync(1).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, reader.NativeSpeechCacheCurrentChapter);
            var running = reader.NativeGetSpeechCacheState();
            Assert.Equal(id, running.JobId);
            Assert.True(running.Running);
            Assert.False(running.Cancelled);
            Assert.Equal(0, running.WorkingChapterId);
            Assert.Equivalent(State(reader), running, strict: true);

            engine.Release.TrySetResult();
            var finished = await FinishedAsync(reader);
            Assert.Equal(id, finished.JobId);
            Assert.Equal((1, 1), (finished.Completed, finished.Total));
            Assert.False(finished.Cancelled);
            Assert.Null(finished.Error);
            Assert.Equal(1, reader.NativeSpeechCacheCurrentChapter);
            reader.NativeCancelSpeechCache(); // A late cancel can't change an already completed job.
            Assert.Equivalent(finished, reader.NativeGetSpeechCacheState(), strict: true);

            var field = typeof(ReaderPage).GetField("_epubDocument", flags)!;
            var document = Assert.IsType<EpubReaderDocument>(field.GetValue(reader));
            field.SetValue(reader, document with { });
            Assert.Null(reader.NativeGetSpeechCacheState().JobId);
            Assert.Empty(State(reader).Chapters);
            Assert.Equal(0, (await ChaptersAsync(reader))[0].TotalParagraphs);
        });

    [Fact]
    public Task EmptyUnreadableAndMissingChaptersDoNotShiftProgressOrAbortTheBatch() => WithReaderAsync(
        ["", "<p>第一段。</p><p>第二段。</p>", "<h1>01 大背景</h1>", "<p>……</p>", null],
        async (reader, _, root) =>
        {
            var engine = new Engine(root);
            var id = Start(reader, [3, 0, 4, 2, 1], engine);
            var job = await FinishedAsync(reader);
            Assert.Equal(id, job.JobId);
            Assert.False(job.Cancelled);
            Assert.NotNull(job.Error);
            Assert.Equal(5, job.Total);
            Assert.Equal(2, job.Completed);
            Assert.Null(job.WorkingChapterId);
            Assert.Equal(new[] { 3, 0, 4, 2, 1 }, job.Chapters.Select(row => row.Id));
            Assert.Equal(3, engine.Requests);
            foreach (var row in job.Chapters.Take(3))
            {
                Assert.False(row.Cached);
                Assert.Equal("failed", row.State);
                Assert.Equal(row.Id == 4 ? UiText.Get("未能读取章节正文，请检查电子书文件。")
                    : UiText.Get("选中的章节没有可朗读的正文。"), row.Error);
            }
            var rows = await ChaptersAsync(reader);
            Assert.Equal(("completed", true, 1, 1), Progress(rows[2]));
            Assert.Equal(("completed", true, 2, 2), Progress(rows[1]));
            Assert.Equal(rows[1], job.Chapters[^1]);
            await reader.NativeDeleteSpeechCacheAsync(2, Settings, Provider, default);
            Assert.Null(reader.NativeGetSpeechCacheState().JobId);
            Assert.Equal(1, State(reader).Completed);
            Assert.DoesNotContain(State(reader).Chapters, row => row.Id == 2);
            Assert.Equal("idle", (await ChaptersAsync(reader))[2].State);
            await reader.NativeDeleteSpeechCacheAsync(null, Settings, Provider, default);
            Assert.Empty(State(reader).Chapters);
            Assert.All(await ChaptersAsync(reader), row => Assert.Equal(("idle", false, 0, 0), Progress(row)));
        });

    [Fact]
    public Task CancelRetainsOnlyPublishedChaptersAndRetriesOnlyMissingAudioForThisConfiguration() => WithReaderAsync(
        ["<p>第一段。</p><p>第二段。</p>", "<p>排队。</p>", "<p>先完成。</p>"],
        async (reader, file, root) =>
        {
            var engine = new Engine(root, holdAt: 3);
            var settings = Settings;
            var id = Start(reader, [2, 0, 1], engine, settings);
            settings.Voice = "changed-after-start";
            await engine.Holding.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var running = State(reader);
            Assert.True(running.Running);
            Assert.Equal(0, running.WorkingChapterId);
            Assert.Equal(0.5, running.AudioFraction); // 2 of 4 audio segments but only 1 of 3 chapters.
            Assert.Equal(("completed", true, 1, 1), Progress(running.Chapters[0]));
            Assert.Equal(("caching", false, 1, 2), Progress(running.Chapters[1]));
            Assert.Equal("queued", running.Chapters[2].State);
            Assert.Equal(id, running.JobId);
            var differentVoice = reader.NativeGetSpeechCacheState(settings, Provider, Configuration);
            Assert.True(differentVoice.Running);
            Assert.Null(differentVoice.JobId);
            Assert.Null(differentVoice.AudioFraction);
            Assert.Empty(differentVoice.Chapters);
            var differentRevision = reader.NativeGetSpeechCacheState(Settings, Provider, "different-revision");
            Assert.Null(differentRevision.JobId);
            Assert.Empty(differentRevision.Chapters);
            Assert.Throws<InvalidOperationException>(() => Start(reader, [1], new Engine(root)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => reader.NativeDeleteSpeechCacheAsync(null, Settings, Provider, default));
            reader.NativeCancelSpeechCache();
            var stopped = await FinishedAsync(reader);
            Assert.Equal(id, stopped.JobId);
            Assert.Null(stopped.AudioFraction);
            Assert.True(stopped.Cancelled);
            Assert.Null(stopped.Error);
            Assert.Equal(1, stopped.Completed);
            Assert.Null(stopped.WorkingChapterId);
            Assert.Equal(("cancelled", false, 1, 2), Progress(stopped.Chapters[1]));
            Assert.Equal(("cancelled", false, 0, 0), Progress(stopped.Chapters[2]));
            Assert.Equal("caching", running.Chapters[1].State); // earlier snapshot is immutable
            var reopened = await ChaptersAsync(reader);
            Assert.Equal(stopped.Chapters[1], reopened[0]);
            Assert.Equal(stopped.Chapters[0], reopened[2]);
            Assert.All(await reader.NativeGetSpeechCacheChaptersAsync(settings, Provider, default, Configuration),
                row => Assert.Equal("idle", row.State));
            file.Sha256 = "changed-revision";
            Assert.Null(reader.NativeGetSpeechCacheState().JobId);
            Assert.False(State(reader).Cancelled);
            Assert.Empty(State(reader).Chapters);
            Assert.All(await ChaptersAsync(reader), row => Assert.Equal("idle", row.State));
            file.Sha256 = "original-revision";

            var retry = new Engine(root);
            var retryId = Start(reader, [0], retry);
            Assert.NotEqual(id, retryId);
            var finished = await FinishedAsync(reader);
            Assert.Equal(retryId, finished.JobId);
            Assert.False(finished.Cancelled);
            Assert.Equal(1, retry.Requests);
            Assert.Equal(("completed", true, 2, 2), Progress(Assert.Single(finished.Chapters)));
            reopened = await ChaptersAsync(reader);
            Assert.Equal("cancelled", reopened[1].State);
            Assert.Equal(("completed", true, 1, 1), Progress(reopened[2]));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FailedJobKeepsRealProgressWithoutExposingProviderOrStorageDetails(bool storageFailure) => WithReaderAsync(
        ["<p>第一段。</p><p>第二段。</p>", "<p>待缓存。</p>"], async (reader, _, root) =>
        {
            var id = Start(reader, [0, 1], new Engine(root, failAt: 2, storageFailure: storageFailure));
            var job = await FinishedAsync(reader);
            Assert.Equal(id, job.JobId);
            Assert.False(job.Cancelled); // Skipped rows after a failure aren't a cancelled job.
            Assert.Equal("cancelled", job.Chapters[1].State);
            Assert.Equal(0, job.Completed);
            Assert.Equal(storageFailure ? UiText.Get("未能写入听书缓存，请检查设备存储后重试。")
                : UiText.Get("系统语音未能生成音频，请尝试更换语音后重试。"), job.Error);
            var row = (await ChaptersAsync(reader))[0];
            Assert.Equal(job.Error, row.Error);
            Assert.Equal(("failed", false, 1, 2), Progress(row));
            Assert.Empty(Directory.EnumerateFiles(root, "*.chapter-ready", SearchOption.AllDirectories));
        });

    [Fact]
    public Task PreflightEnforcesTheWholeSelectionBeforeRequestingAnyAudio()
    {
        var body = "<p>" + new string('文', TtsService.OfflineMaximumCharacters / 2 + 1) + "</p>";
        return WithReaderAsync([body, "<p>……</p>", body], async (reader, _, root) =>
        {
            var engine = new Engine(root);
            Assert.Throws<InvalidOperationException>(() => Start(reader, Enumerable.Range(0, 21).ToArray(), engine));
            Assert.Throws<InvalidOperationException>(() => Start(reader, [0, 0], engine));
            Assert.Null(reader.NativeGetSpeechCacheState().JobId);
            Start(reader, [0, 1, 2], engine);
            var job = await FinishedAsync(reader);
            Assert.Equal(0, engine.Requests);
            Assert.Equal(0, job.Completed);
            Assert.Equal(UiText.Get("本次选择的正文过多，请分批缓存。"), job.Error);
            Assert.All(job.Chapters, row => Assert.Equal("failed", row.State));
        });
    }

    private static (string, bool, int, int) Progress(NativeSpeechCacheChapter row) =>
        (row.State, row.Cached, row.CompletedParagraphs, row.TotalParagraphs);

    private static string Start(ReaderPage reader, int[] chapters, Engine engine, TtsSettings? settings = null) =>
        reader.NativeStartSpeechCache(chapters, settings ?? Settings, Provider, () => engine,
            _ => Task.CompletedTask, configurationId: Configuration);

    private static NativeSpeechCacheJobState State(ReaderPage reader) =>
        reader.NativeGetSpeechCacheState(Settings, Provider, Configuration);

    private static Task<NativeSpeechCacheChapter[]> ChaptersAsync(ReaderPage reader) =>
        reader.NativeGetSpeechCacheChaptersAsync(Settings, Provider, default, Configuration);

    private static async Task<NativeSpeechCacheJobState> FinishedAsync(ReaderPage reader)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (reader.NativeGetSpeechCacheState().Running) await Task.Delay(10, timeout.Token);
        var finished = reader.NativeGetSpeechCacheState();
        Assert.Equivalent(State(reader), finished, strict: true);
        return finished;
    }

    private Task WithReaderAsync(string?[] bodies, Func<ReaderPage, BookFile, string, Task> verify) =>
        session.Session.Dispatch(async () =>
        {
            var root = Directory.CreateTempSubdirectory("libzora-speech-cache-").FullName;
            try
            {
                var paths = new AppPaths(root);
                paths.EnsureDirectories();
                var services = new MobileServices(paths, new Protector(), new BookMetadataService(),
                    new UnavailableBookFormatConverter(), new NoFileImportSource(),
                    TtsCacheDirectory: Path.Combine(root, "audio"));
                using var modules = MobileComposition.Create(services);
                var shell = new MobileShell(modules, services, new MobilePreferencesStore(paths));
                var book = new Book { Id = Guid.NewGuid(), Title = "合成书籍" };
                var file = new BookFile { Id = Guid.NewGuid(), BookId = book.Id, Format = "epub", Sha256 = "original-revision" };
                book.Files = [file];
                var reader = new ReaderPage(book, modules, shell);
                var files = bodies.Select((_, i) => Path.Combine(root, $"chapter-{i}.xhtml")).ToArray();
                for (var i = 0; i < bodies.Length; i++)
                    if (bodies[i] is { } body) await File.WriteAllTextAsync(files[i], $"<html><body>{body}</body></html>");
                var document = new EpubReaderDocument(root, files, [], files.Select((_, i) => $"测试章节 {i}").ToArray());
                const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
                typeof(ReaderPage).GetField("_bookFile", flags)!.SetValue(reader, file);
                typeof(ReaderPage).GetField("_epubDocument", flags)!.SetValue(reader, document);
                try { await verify(reader, file, root); }
                finally
                {
                    reader.NativeCancelSpeechCache();
                    await FinishedAsync(reader);
                }
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            }
        });

    private sealed class Protector : ISecretProtector
    {
        public byte[] Protect(byte[] value) => value.ToArray();
        public byte[] Unprotect(byte[] value) => value.ToArray();
    }

    private sealed class Engine(string root, int holdAt = -1, int failAt = -1, bool storageFailure = false) : ITtsEngine
    {
        public string Id => Provider;
        public bool IsAvailable => true;
        public int Requests { get; private set; }
        public TaskCompletionSource Holding { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TtsAvailability(true, "ready"));
        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([]);
        public async Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        {
            Requests++;
            if (Requests == holdAt)
            {
                Holding.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            if (Requests == failAt)
            {
                if (storageFailure) throw new IOException(root);
                return TtsResult.Failure($"{root} / {text} / private-provider-details");
            }
            var audio = Path.Combine(root, $"{Guid.NewGuid():N}.wav");
            await File.WriteAllBytesAsync(audio, [1, 2, 3], cancellationToken);
            return TtsResult.Success(audio, "wav");
        }
        public void Dispose() { }
    }
}
