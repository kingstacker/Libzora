using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class TtsOfflineChapterCacheTests
{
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
