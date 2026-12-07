using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class FishAudioModelSelectionTests
{
    public static IEnumerable<object[]> Models => FishAudioModelCatalog.Models.Select(model => new object[] { model.Id });

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown-future-model")]
    [InlineData("s2.1-pro-free")]
    [InlineData("kokoro-en")]
    public void MissingAndHistoricalModelKeepsOriginalExplicitDefault(string? model)
    {
        Assert.Equal("s3-pro-free", FishAudioModelCatalog.DefaultModel);
        Assert.Equal("s3-pro-free", TtsOptions.Normalize(new() { Provider = "fish-audio", Model = model! }).Model);
    }

    [Theory]
    [MemberData(nameof(Models))]
    public async Task EveryListedModelUsesTimestampHeaderNotBodyAndPreservesLanguage(string model)
    {
        using var client = new HttpClient(new Handler(async (request, cancellationToken) =>
        {
            Assert.Equal("https://api.fish.audio/v1/tts/stream/with-timestamp", request.RequestUri!.ToString());
            Assert.Equal(model, request.Headers.GetValues("model").Single());
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.False(json.RootElement.TryGetProperty("model", out _));
            Assert.Equal("1988 年。", json.RootElement.GetProperty("text").GetString());
            Assert.Equal("zh-CN", json.RootElement.GetProperty("language").GetString());
            Assert.True(json.RootElement.GetProperty("normalize").GetBoolean());
            Assert.Equal("test-voice", json.RootElement.GetProperty("reference_id").GetString());
            return AudioResponse();
        }));
        using var engine = new FishAudioTtsEngine(() => "synthetic-test-key", client);
        var result = await engine.SynthesizeAsync("1988 年。", Options(model));
        Assert.True(result.IsSuccess);
        File.Delete(result.AudioPath!);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task UnsupportedAccountOrEndpointDoesNotRetryOrSwitchModel(HttpStatusCode status)
    {
        var count = 0;
        using var client = new HttpClient(new Handler((request, _) =>
        {
            count++;
            Assert.Equal("s1", request.Headers.GetValues("model").Single());
            return Task.FromResult(new HttpResponseMessage(status));
        }));
        using var engine = new FishAudioTtsEngine(() => "synthetic-test-key", client);
        var result = await engine.SynthesizeAsync("1988 年。", Options("s1"));
        Assert.False(result.IsSuccess);
        Assert.False(result.IsTransientFailure);
        Assert.Contains("s1", result.ErrorMessage);
        Assert.Contains("不会自动切换", result.ErrorMessage);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task OldSettingsAndRestartRoundTripKeepVoiceAndModelIndependent()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var paths = new AppPaths(root);
            paths.EnsureDirectories();
            var store = new FishAudioSettingsStore(paths, new TestHelpers.PlaintextSecretProtector());
            Assert.Equal("s3-pro-free", (await store.LoadAsync()).Model);
            await File.WriteAllTextAsync(Path.Combine(paths.Data, "fish-audio-settings.json"),
                "{\"Selected\":true,\"Voice\":\"legacy-voice\"}");
            var old = await store.LoadAsync();
            Assert.True(old.Selected);
            Assert.Equal("legacy-voice", old.Voice);
            Assert.Equal("s3-pro-free", old.Model);
            foreach (var model in FishAudioModelCatalog.Models)
            {
                await store.SaveAsync(true, "independent-voice", "synthetic-test-key", model.Id);
                var restarted = await new FishAudioSettingsStore(paths, new TestHelpers.PlaintextSecretProtector()).LoadAsync();
                Assert.Equal(model.Id, restarted.Model);
                Assert.Equal("independent-voice", restarted.Voice);
            }
            await store.SaveAsync(true, "independent-voice", "synthetic-test-key", "not-a-model");
            Assert.Equal("s3-pro-free", (await store.LoadAsync()).Model);
            Assert.Contains("2026-12-31", FishAudioModelCatalog.Find("s1").Description);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task CacheAndConcurrentSchedulingAreIsolatedByModelWithoutDeletingLegacyFiles()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var cache = new TtsCacheManager(root);
            var legacy = Path.Combine(root, "legacy-audio.mp3");
            await File.WriteAllBytesAsync(legacy, [1, 2, 3]);
            using var engine = new RecordingEngine();
            using var queue = new TtsPlaybackQueue(engine, cache);
            var free = Item("s3-pro-free");
            var pro = Item("s3-pro");
            Assert.NotEqual(cache.GetCacheKey(free.Segment.Text, free.Options), cache.GetCacheKey(pro.Segment.Text, pro.Options));
            Assert.Equal(cache.GetCacheKey(free.Segment.Text, free.Options), cache.GetCacheKey(free.Segment.Text, free.Options with { Model = "" }));
            var results = await Task.WhenAll(queue.GetOrCreateAsync(free), queue.GetOrCreateAsync(pro));
            Assert.All(results, result => Assert.True(result.IsSuccess));
            Assert.NotEqual(results[0].AudioPath, results[1].AudioPath);
            Assert.Equal(2, engine.Options.Count);
            Assert.True((await queue.GetOrCreateAsync(free)).FromCache);
            Assert.True(File.Exists(legacy));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task PreviewBodyAndPrefetchShareTheSelectedModel()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            using var engine = new RecordingEngine();
            var player = new HoldingPlayer();
            using var service = new TtsService(engine, new TtsCacheManager(root), player,
                () => new ReaderTtsDocument("synthetic", "第一句。第二句。", 0, (_, _) => Task.CompletedTask, () => { }));
            var settings = new TtsSettings { Model = "s2.1-pro", Voice = "independent-voice", AutoAdvance = false, PrefetchCount = 2 };
            await service.PreviewAsync(settings);
            player.Hold = true;
            await service.StartAsync(settings);
            await player.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await engine.ThirdRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.All(engine.Options, options => Assert.Equal("s2.1-pro", options.Model));
            Assert.True(engine.Options.Count >= 3); // Fixed preview, body, look-ahead.
            await service.StopAsync();
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task StopPreventsLateOldRequestFromWritingIntoNewSession()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            using var engine = new RecordingEngine { BlockFirst = true };
            var cache = new TtsCacheManager(root);
            using var queue = new TtsPlaybackQueue(engine, cache);
            var old = queue.GetOrCreateAsync(Item("s3-pro-free"));
            await engine.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await queue.BeginSessionAsync(TimeSpan.FromMilliseconds(10));
            var next = await queue.GetOrCreateAsync(Item("s3-pro"));
            engine.Release.TrySetResult(); // Simulates a provider ignoring cancellation.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await old);
            Assert.True(next.IsSuccess);
            Assert.False(File.Exists(cache.GetCachePath("book", "chapter", "1988 年。", Options("s3-pro-free"))));
            Assert.True(File.Exists(cache.GetCachePath("book", "chapter", "1988 年。", Options("s3-pro"))));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    private static TtsOptions Options(string model) => new() { Provider = "fish-audio", Model = model, Voice = "test-voice", Language = "zh-CN" };
    private static TtsQueueItem Item(string model) => new("book", "chapter", new(0, 7, "1988 年。"), Options(model));
    private static HttpResponseMessage AudioResponse() => new(HttpStatusCode.OK)
    { Content = new StringContent("data: {\"audio_base64\":\"AQID\"}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
    private sealed class RecordingEngine : ITtsEngine
    {
        public string Id => "fish-audio";
        public bool IsAvailable => true;
        public bool BlockFirst { get; init; }
        public ConcurrentQueue<TtsOptions> Options { get; } = new();
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ThirdRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default) => Task.FromResult(new TtsAvailability(true, "ready"));
        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default) => Task.FromResult(FishAudioTtsEngine.PresetVoices);
        public async Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        {
            Options.Enqueue(options);
            if (Options.Count >= 3) ThirdRequest.TrySetResult();
            if (BlockFirst && Options.Count == 1) { Started.TrySetResult(); await Release.Task; }
            var path = Path.Combine(Path.GetTempPath(), $"libzora-synthetic-model-{Guid.NewGuid():N}.mp3");
            await File.WriteAllBytesAsync(path, [1, 2, 3]);
            return TtsResult.Success(path);
        }
        public void Dispose() { }
    }
    private sealed class HoldingPlayer : ITtsAudioPlayer
    {
        public bool Hold { get; set; }
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPaused => false;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task PlayAsync(string audioPath, CancellationToken cancellationToken = default)
        { if (Hold) { Started.TrySetResult(); await Task.Delay(Timeout.Infinite, cancellationToken); } }
        public void Stop() { }
        public void Pause() { }
        public void Resume() { }
        public void Dispose() { }
    }
}
