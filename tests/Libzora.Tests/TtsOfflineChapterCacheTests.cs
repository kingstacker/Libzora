using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class TtsOfflineChapterCacheTests
{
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
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.PrepareOfflineChaptersAsync(
                [first, Document("1", "   ")], Settings(), beforeSynthesis: BeforeSynthesis));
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

    private sealed class FixtureEngine : ITtsEngine
    {
        public string Id => FishAudioTtsEngine.ProviderId;
        public bool IsAvailable => true;
        public List<TtsOptions> Options { get; } = [];
        public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new TtsAvailability(true, "ready"));
        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([]);
        public async Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        {
            Options.Add(options);
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".mp3");
            await File.WriteAllBytesAsync(path, [1, 2, 3], cancellationToken);
            return TtsResult.Success(path);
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
