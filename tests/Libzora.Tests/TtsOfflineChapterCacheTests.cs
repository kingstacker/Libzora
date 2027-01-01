using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class TtsOfflineChapterCacheTests
{
    [Fact]
    public async Task AudioStorageSeparatesVoicesBooksAndUnpublishedSegments()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var cache = new TtsCacheManager(root);
            var voice = new TtsOptions { Voice = "first", AudioFormat = "wav" };
            var alternate = voice with { Voice = "second" };
            var source = Path.Combine(root, "source.wav");
            File.WriteAllBytes(source, [1, 2, 3]);
            var complete = await cache.WriteAsync("a", "0", "ready", voice, source);
            var fragment = await cache.WriteAsync("a", "0", "partial", voice, source);
            var another = await cache.WriteAsync("a", "0", "ready", alternate, source);
            var other = await cache.WriteAsync("b", "1", "loose", voice, source);
            await cache.MarkChapterPreparedAsync("a", "0", voice, [complete], default, "old");
            await cache.MarkChapterPreparedAsync("a", "0", voice, [complete], default, "new");
            await cache.MarkChapterPreparedAsync("a", "0", alternate, [another], default);
            Assert.False(cache.IsChapterPrepared("a", "0", voice with { Voice = "third" }));
            var snapshot = await cache.InspectAudioAsync("a", default);
            Assert.Equal(9, cache.GetBookAudioBytes("a", default));
            Assert.Equal(2, snapshot.Groups.Length);
            var first = Assert.Single(snapshot.Groups, g => g.Voice == "first");
            Assert.Equal((6L, 3L), (first.Bytes, first.FragmentBytes));
            Assert.Equal(0, Assert.Single(snapshot.Groups, g => g.Voice == "second").FragmentBytes);
            await Assert.ThrowsAsync<IOException>(() => cache.RemoveAudioAsync("a", new(snapshot.Revision, "all"), default));
            await Assert.ThrowsAsync<IOException>(() => cache.RemoveAudioAsync(null, new(snapshot.Revision, "all"), default));
            await cache.RemoveAudioAsync("a", new(snapshot.Revision, "fragments", first.BookId), default);
            Assert.False(File.Exists(fragment));
            Assert.Null(await cache.TryGetMetadataAsync("a", "0", "partial", voice));
            Assert.True(cache.IsChapterPrepared("a", "0", voice, "old"));
            Assert.True(cache.IsChapterPrepared("a", "0", voice, "new"));
            var remove = new TtsAudioRemoval(snapshot.Revision, "voice", first.BookId, first.VoiceId);
            await Assert.ThrowsAsync<IOException>(() => cache.RemoveAudioAsync("a", remove, default));
            remove = remove with { Revision = (await cache.InspectAudioAsync("a", default)).Revision };
            using (cache.PinFile(complete))
                await Assert.ThrowsAsync<IOException>(() => cache.RemoveAudioAsync("a", remove, default));
            Assert.True(cache.IsChapterPrepared("a", "0", voice, "old"));
            await cache.RemoveAudioAsync("a", remove, default);
            Assert.False(File.Exists(complete));
            Assert.True(cache.IsChapterPrepared("a", "0", alternate));
            Assert.True(File.Exists(other));
            var global = await cache.InspectAudioAsync(null, default);
            Assert.Equal(2, global.Groups.Length);
            await cache.RemoveAudioAsync(null, new(global.Revision, "book", first.BookId), default);
            Assert.False(File.Exists(another));
            Assert.True(File.Exists(other));
            global = await cache.InspectAudioAsync(null, default);
            await cache.RemoveAudioAsync(null, new(global.Revision, "all"), default);
            Assert.Empty((await cache.InspectAudioAsync(null, default)).Groups);
            Assert.False(File.Exists(other));
            Assert.True(File.Exists(source));
            Assert.True(File.Exists(cache.MetadataDatabasePath));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task AudioCleanupKeepsNewlyPublishedAndUnrelatedFilesAndRejectsLinks()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var cache = new TtsCacheManager(root);
            var voice = new TtsOptions { AudioFormat = "wav" };
            var audio = cache.GetCachePath("a", "1", "old", voice);
            var folder = Path.GetDirectoryName(audio)!;
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(audio, [1, 2]);
            var unrelated = Path.Combine(folder, "original.wav");
            File.WriteAllBytes(unrelated, [3]);
            var snapshot = await cache.InspectAudioAsync(null, default);
            Assert.Equal(2, Assert.Single(snapshot.Groups).FragmentBytes);
            await Assert.ThrowsAsync<IOException>(() => cache.RemoveAudioAsync(null, new(snapshot.Revision, "fragments"), default));
            await cache.MarkChapterPreparedAsync("a", "1", voice, [audio], default);
            await Assert.ThrowsAsync<IOException>(() => cache.RemoveAudioAsync(null, new(snapshot.Revision, "allFragments"), default));
            Assert.True(cache.IsChapterPrepared("a", "1", voice));
            if (!OperatingSystem.IsWindows())
            {
                var link = Path.Combine(root, "book_0000000000000000");
                Directory.CreateSymbolicLink(link, Path.GetDirectoryName(folder)!);
                await Assert.ThrowsAsync<IOException>(() => cache.InspectAudioAsync(null, default));
                Directory.Delete(link);
            }
            var loose = cache.GetCachePath("a", "1", "unfinished", voice);
            File.WriteAllBytes(loose, [3, 4]);
            var outside = cache.GetCachePath("b", "2", "unfinished", voice);
            Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
            File.WriteAllBytes(outside, [5]);
            snapshot = await cache.InspectAudioAsync(null, default);
            await cache.RemoveAudioAsync(null, new(snapshot.Revision, "allFragments"), default);
            Assert.False(File.Exists(loose));
            Assert.False(File.Exists(outside));
            Assert.True(cache.IsChapterPrepared("a", "1", voice));
            snapshot = await cache.InspectAudioAsync(null, default);
            await cache.RemoveAudioAsync(null, new(snapshot.Revision, "all"), default);
            Assert.True(File.Exists(unrelated));
            Assert.False(File.Exists(audio));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task RemovingChapterPreservesSharedAudioAndOtherBooks()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var cache = new TtsCacheManager(root);
            var options = new TtsOptions { AudioFormat = "wav" };
            var source = Path.Combine(root, "sample.wav");
            File.WriteAllBytes(source, [1, 2]);
            var shared = await cache.WriteAsync("book", "0", "shared", options, source);
            File.WriteAllBytes(source, [3]);
            var unique = await cache.WriteAsync("book", "0", "unique", options, source);
            var other = await cache.WriteAsync("other", "0", "unique", options, source);
            await cache.MarkChapterPreparedAsync("book", "0", options, [shared, unique], default, "first");
            await cache.MarkChapterPreparedAsync("book", "0", options, [shared], default, "second");
            Assert.Equal(3, cache.GetBookAudioBytes("book", default));
            Assert.Equal(1, cache.GetBookAudioBytes("other", default));
            using (cache.PinFile(unique))
                await Assert.ThrowsAsync<IOException>(() => cache.DeletePreparedChapterAsync("book", "0", options, "first", default));
            Assert.True(cache.IsChapterPrepared("book", "0", options, "first"));
            await cache.DeletePreparedChapterAsync("book", "0", options, "first", default);
            Assert.False(cache.IsChapterPrepared("book", "0", options, "first"));
            Assert.True(cache.IsChapterPrepared("book", "0", options, "second"));
            Assert.False(File.Exists(unique));
            Assert.True(File.Exists(other));
            Assert.Null(await cache.TryGetMetadataAsync("book", "0", "unique", options));
            Assert.NotNull(await cache.TryGetMetadataAsync("book", "0", "shared", options));
            Assert.NotNull(await cache.TryGetMetadataAsync("other", "0", "unique", options));
            Assert.Equal(2, cache.GetBookAudioBytes("book", default));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    private static ReaderTtsDocument Document(string chapter, string text, int offset = 0)
        => new("book:" + chapter, text, offset, static (_, _) => Task.CompletedTask, static () => { },
            BookKey: "book", ChapterKey: chapter, Language: "en", HasNextChapter: false);

    private static TtsSettings Settings() => new() { Voice = "fixture-voice", Model = "drama-3", AutoAdvance = false };

    [Fact]
    public async Task SelectedChaptersPersistAndResumeMidSentenceOfflineWithExactModelAndVoice()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var cache = new TtsCacheManager(root);
            var speech = new FixtureEngine();
            var network = new FixtureNetwork { IsOnline = true };
            var player = new FixturePlayer();
            var settings = Settings();
            var first = Document("0", "This is a fictional heading. Another longer sentence follows the first.");
            var third = Document("2", "Only the selected third chapter is prepared.");
            var reading = first with { StartOffset = 11 };
            using var service = new TtsService(speech, cache, player, () => reading, networkMonitor: network);
            var progress = new List<int>();
            await service.PrepareOfflineChaptersAsync([first, third], settings, progress.Add);
            Assert.Equal([1, 2], progress);
            Assert.NotEmpty(speech.Options);
            Assert.All(speech.Options, options =>
            {
                Assert.Equal("drama-3", options.Model);
                Assert.Equal("fixture-voice", options.Voice);
                Assert.Equal(FishAudioTtsEngine.ProviderId, options.Provider);
            });

            var restartedCache = new TtsCacheManager(root);
            bool Prepared(string chapter, TtsSettings candidate) => TtsService.IsOfflineChapterPrepared(
                restartedCache, "book", chapter, candidate, speech.Id);
            Assert.True(Prepared("0", settings));
            Assert.False(Prepared("1", settings));
            Assert.True(Prepared("2", settings));
            var differentVoice = settings.Clone();
            differentVoice.Voice = "another-fixture-voice";
            Assert.False(Prepared("0", differentVoice));
            var differentModel = settings.Clone();
            differentModel.Model = "s3-pro";
            Assert.False(Prepared("0", differentModel));
            Assert.False(TtsService.IsOfflineChapterPrepared(restartedCache, "book", "0", settings, speech.Id, "new-revision"));

            var generations = speech.Options.Count;
            network.IsOnline = false;
            await service.StartAsync(settings);
            var playedPath = await player.Played.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await service.StopAsync();
            Assert.Equal(generations, speech.Options.Count);
            Assert.StartsWith(root, playedPath);
            Assert.All(Directory.GetFiles(root, "*.chapter-ready", SearchOption.AllDirectories), path =>
                Assert.DoesNotContain("fictional", File.ReadAllText(path)));
            File.Delete(playedPath);
            Assert.False(Prepared("0", settings));
            Assert.True(Prepared("2", settings));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task ExclusivePlayerIsStoppedOnlyAfterFullValidationAndOnlyForMissingAudio()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var engine = new FixtureEngine();
            using var service = new TtsService(engine, new TtsCacheManager(root), null, static () => null);
            var first = Document("0", "The first sentence. The next sentence.");
            var calls = 0;
            Task BeforeSynthesis(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                calls++;
                return Task.CompletedTask;
            }
            var tooManySegments = Document("1", string.Concat(Enumerable.Repeat("Read.\n", 3001)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.PrepareOfflineChaptersAsync(
                [first, tooManySegments], Settings(), beforeSynthesis: BeforeSynthesis));
            Assert.Empty(engine.Options);
            Assert.Equal(0, calls);
            await service.PrepareOfflineChaptersAsync([first], Settings(), beforeSynthesis: BeforeSynthesis);
            Assert.Equal(1, calls);
            var generated = engine.Options.Count;
            await service.PrepareOfflineChaptersAsync([first], Settings(), beforeSynthesis: BeforeSynthesis);
            Assert.Equal(1, calls);
            Assert.Equal(generated, engine.Options.Count);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task ParagraphProgressFollowsSpokenRangesAcrossSplitsDuplicatesAndCacheHits()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var cache = new TtsCacheManager(root);
            var speech = new FixtureEngine();
            var settings = Settings();
            using var service = new TtsService(speech, cache, null, static () => null);
            // Two sentences in the first paragraph. The second reuses the last
            // sentence's audio and has an implicit end at the end of the text.
            var first = Document("a", "第一句。第二句。第二句。") with { ParagraphEndOffsets = [8, 8, -1, 50] };
            // With no snapshot boundaries the Unicode paragraph separator falls
            // inside a single request. CRLF and unspoken lines are not paragraphs.
            var second = Document("b", "Alpha\u2029Beta\r\n--\nGamma");
            var events = new List<string>();
            var requests = new List<int>();
            var segments = new List<(int Ready, int Total)>();
            Task Prepare() => service.PrepareOfflineChaptersAsync([first, second], settings, completed =>
            {
                Assert.True(TtsService.IsOfflineChapterPrepared(cache, "book", completed == 1 ? "a" : "b", settings, speech.Id));
                events.Add($"ready:{completed}");
            }, paragraphProgress: (index, ready, total) =>
            {
                events.Add($"{index}:{ready}/{total}");
                requests.Add(speech.Options.Count);
            }, segmentProgress: (ready, total) => segments.Add((ready, total)));

            await Prepare();
            string[] expected = ["0:0/2", "0:1/2", "0:2/2", "ready:1", "1:0/3", "1:1/3", "1:2/3", "1:3/3", "ready:2"];
            Assert.Equal(expected, events);
            Assert.Equal([0, 2, 2, 2, 3, 3, 4], requests);
            (int, int)[] expectedSegments = [(0, 5), (1, 5), (2, 5), (3, 5), (4, 5), (5, 5)];
            Assert.Equal(expectedSegments, segments);
            segments.Clear();
            events.Clear();
            requests.Clear();
            await Prepare();
            Assert.Equal(expected, events);
            Assert.All(requests, count => Assert.Equal(4, count));
            Assert.Equal(expectedSegments, segments);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task SystemSpeechSkipsEmptyChaptersAndPunctuationWithoutLosingDocumentIndices()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var cache = new TtsCacheManager(root);
            var speech = new FixtureEngine(system: true);
            var settings = Settings();
            settings.AudioFormat = "wav";
            using var service = new TtsService(speech, cache, null, static () => null, networkMonitor: new FixtureNetwork());
            var empty = Document("empty", " \n ");
            var punctuation = Document("punctuation", "…… ——！？\n***");
            var title = Document("title", "01 大背景");
            var body = Document("body", "——\n𠀀\n……\n正文。") with { ParagraphEndOffsets = [2, 5, 8, 12] };
            Assert.False(TtsService.HasOfflineSpeechText(punctuation.Text));
            Assert.True(TtsService.HasOfflineSpeechText(title.Text));
            Assert.True(TtsService.HasOfflineSpeechText("𠀀"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.PrepareOfflineChaptersAsync(
                [empty, punctuation], settings));
            Assert.Empty(speech.Options);
            var chapters = new List<int>();
            var updates = new List<(int, int, int)>();
            await service.PrepareOfflineChaptersAsync([empty, title, punctuation, body], settings, chapters.Add,
                paragraphProgress: (index, ready, total) => updates.Add((index, ready, total)));
            Assert.Equal([(0, 0, 0), (1, 0, 1), (1, 1, 1), (2, 0, 0), (3, 0, 2), (3, 1, 2), (3, 2, 2)], updates);
            Assert.Equal([1, 2], chapters);
            Assert.Equal(["01 大背景", "𠀀", "正文。"], speech.Texts);
            Assert.All(speech.Options, options => Assert.Equal("wav", options.AudioFormat));
            bool Prepared(string chapter) => TtsService.IsOfflineChapterPrepared(cache, "book", chapter, settings, speech.Id);
            Assert.False(Prepared("empty"));
            Assert.False(Prepared("punctuation"));
            Assert.True(Prepared("title"));
            Assert.True(Prepared("body"));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task FailedLastFragmentDoesNotCountItsParagraphOrPublishTheChapter()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var cache = new TtsCacheManager(root);
            var speech = new FixtureEngine { FailOn = "Failed." };
            var settings = Settings();
            using var service = new TtsService(speech, cache, null, static () => null);
            var doc = Document("0", "Complete.\nPartial. Failed.");
            var updates = new List<(int, int)>();
            var chapters = new List<int>();
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.PrepareOfflineChaptersAsync(
                [doc], settings, chapters.Add, paragraphProgress: (_, ready, total) => updates.Add((ready, total))));
            Assert.Equal([(0, 2), (1, 2)], updates);
            Assert.Empty(chapters);
            Assert.False(TtsService.IsOfflineChapterPrepared(cache, "book", "0", settings, speech.Id));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task AllParagraphsReadyDoesNotPublishAChapterIfManifestIsCancelled()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var cache = new TtsCacheManager(root);
            var speech = new FixtureEngine();
            var settings = Settings();
            using var service = new TtsService(speech, cache, null, static () => null);
            using var cts = new CancellationTokenSource();
            var chapters = new List<int>();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.PrepareOfflineChaptersAsync(
                [Document("0", "Ready.")], settings, chapters.Add, cts.Token, paragraphProgress: (_, ready, total) =>
                {
                    if (ready == total) cts.Cancel();
                }));
            Assert.Single(speech.Options);
            Assert.Empty(chapters);
            Assert.False(TtsService.IsOfflineChapterPrepared(cache, "book", "0", settings, speech.Id));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task CancelLeavesFinishedChaptersButDoesNotMarkIncompleteChaptersReady()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var cache = new TtsCacheManager(root);
            var speech = new FixtureEngine();
            using var service = new TtsService(speech, cache, null, static () => null);
            using var cts = new CancellationTokenSource();
            var settings = Settings();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.PrepareOfflineChaptersAsync(
                [Document("0", "The finished chapter."), Document("1", "The unprocessed chapter.")],
                settings, _ => cts.Cancel(), cts.Token));
            Assert.True(TtsService.IsOfflineChapterPrepared(cache, "book", "0", settings, speech.Id));
            Assert.False(TtsService.IsOfflineChapterPrepared(cache, "book", "1", settings, speech.Id));
            Assert.Single(speech.Options);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task OfflineCloudMissAndOversizedSelectionCauseNoSynthesis()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var cache = new TtsCacheManager(root);
            var speech = new FixtureEngine();
            var network = new FixtureNetwork();
            using var service = new TtsService(speech, cache, null, static () => null, networkMonitor: network);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.PrepareOfflineChaptersAsync(
                [Document("0", "Fictional chapter.")], Settings()));
            network.IsOnline = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.PrepareOfflineChaptersAsync(
                [Document("0", new string('a', TtsService.OfflineMaximumCharacters + 1))], Settings()));
            Assert.Empty(speech.Options);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    private sealed class FixtureEngine(bool system = false) : ITtsEngine, ITtsEngineCapabilities
    {
        public string Id => system ? TtsSettings.DefaultProvider : FishAudioTtsEngine.ProviderId;
        public bool IsAvailable => true;
        public bool SupportsSsml => false;
        public int MaxCharactersPerRequest => system ? 600 : TtsTextSegmenter.DefaultMaximumCharacters;
        public bool IsNetworkEngine => !system;
        public TtsEnginePausePolicy PausePolicy => TtsEnginePausePolicy.NaturalPunctuation;
        public string? FailOn { get; init; }
        public List<string> Texts { get; } = [];
        public List<TtsOptions> Options { get; } = [];
        public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new TtsAvailability(true, "ready"));
        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([]);
        public async Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        {
            Options.Add(options);
            Texts.Add(text);
            if (text == FailOn) return TtsResult.Failure("Fixture synthesis failed.");
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + "." + options.AudioFormat);
            await File.WriteAllBytesAsync(path, [1, 2, 3], cancellationToken);
            return TtsResult.Success(path, options.AudioFormat);
        }
        public void Dispose() { }
    }

    private sealed class FixtureNetwork : ITtsNetworkMonitor
    {
        public bool IsOnline { get; set; }
        public event Action<bool>? NetworkAvailabilityChanged { add { } remove { } }
    }

    private sealed class FixturePlayer : ITtsAudioPlayer
    {
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPaused => false;
        public TaskCompletionSource<string> Played { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task PlayAsync(string audioPath, CancellationToken cancellationToken = default)
        {
            Played.TrySetResult(audioPath);
            return Task.CompletedTask;
        }
        public void Pause() { }
        public void Resume() { }
        public void Stop() { }
        public void Dispose() { }
    }
}
