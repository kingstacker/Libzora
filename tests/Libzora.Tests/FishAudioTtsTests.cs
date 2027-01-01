using System.Net;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class FishAudioTtsTests
{
    [Fact]
    public async Task RequestUsesBearerAndExpectedModelAndReturnsAudio()
    {
        var token = Guid.NewGuid().ToString("N");
        var handler = new Handler(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.fish.audio/v1/tts/stream/with-timestamp", request.RequestUri!.ToString());
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal(token, request.Headers.Authorization.Parameter);
            Assert.Equal("s3-pro-free", Assert.Single(request.Headers.GetValues("model")));
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("测试文本", body.RootElement.GetProperty("text").GetString());
            Assert.Equal(FishAudioTtsEngine.PresetVoices[0].Id, body.RootElement.GetProperty("reference_id").GetString());
            Assert.Equal("mp3", body.RootElement.GetProperty("format").GetString());
            Assert.False(body.RootElement.TryGetProperty("model", out _)); // Documented header, never an invented body parameter.
            Assert.Equal(1.25, body.RootElement.GetProperty("prosody").GetProperty("speed").GetDouble());
            Assert.Equal(20 * Math.Log10(0.5), body.RootElement.GetProperty("prosody").GetProperty("volume").GetDouble(), 8);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = SseContent(
                    "AQID",
                    [("测试", 0d), ("文本", 0.4d)])
            };
        });
        using var client = new HttpClient(handler);
        using var engine = new FishAudioTtsEngine(() => token, client);
        var result = await engine.SynthesizeAsync("测试文本", new TtsOptions { Voice = FishAudioTtsEngine.PresetVoices[0].Id, RatePercent = 25, VolumePercent = -50 });
        Assert.True(result.IsSuccess);
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(result.AudioPath!));
        File.Delete(result.AudioPath!);
    }

    [Fact]
    public async Task TimestampStreamProducesSentenceMarkers()
    {
        var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = SseContent(
                "AQID",
                [("第一句", 0d), ("第二句", 1.2d)])
        }));
        using var client = new HttpClient(handler);
        using var engine = new FishAudioTtsEngine(() => Guid.NewGuid().ToString("N"), client);
        var result = await engine.SynthesizeAsync("第一句。第二句。", new TtsOptions());
        Assert.True(result.IsSuccess);
        Assert.NotNull(result.TimingMarkers);
        var markers = result.TimingMarkers!.ToArray();
        Assert.Equal(2, markers.Length);
        Assert.Equal((0, 4), (markers[0].Start, markers[0].Length));
        Assert.Equal(0, markers[0].Seconds);
        Assert.Equal((4, 4), (markers[1].Start, markers[1].Length));
        Assert.Equal(1.2, markers[1].Seconds, 3);
        Assert.NotNull(result.WordTimingMarkers);
        Assert.Equal(2, result.WordTimingMarkers!.Count);
        Assert.Equal((4, 3), (result.WordTimingMarkers[1].Start, result.WordTimingMarkers[1].Length));

        var cacheRoot = TestHelpers.CreateTempDirectory();
        try
        {
            var cache = new TtsCacheManager(cacheRoot);
            var cached = await cache.WriteAsync("book", "chapter", "第一句。第二句。", new TtsOptions(), result.AudioPath!);
            await cache.WriteTimingAsync(cached, result.AudioPath!, result.TimingMarkers, result.WordTimingMarkers);
            var timingData = await cache.ReadTimingDataAsync(cached);
            Assert.Equal(result.TimingMarkers, timingData.SentenceMarkers);
            Assert.Equal(result.WordTimingMarkers, timingData.WordMarkers);
        }
        finally { TestHelpers.TryDelete(cacheRoot); }

        File.Delete(result.AudioPath!);
    }

    private static StringContent SseContent(
        string audioBase64,
        IReadOnlyList<(string Text, double Start)> tokens)
    {
        var segments = string.Join(",", tokens.Select(token =>
            $"{{\"text\":{JsonSerializer.Serialize(token.Text)},\"start\":{token.Start},\"end\":{token.Start + 0.4}}}"));
        var payload = "{\"audio_base64\":\"" + audioBase64
            + "\",\"chunk_seq\":0,\"chunk_audio_offset_sec\":0,\"alignment\":{\"segments\":["
            + segments + "]}}";
        return new StringContent("data: " + payload + "\n\n", System.Text.Encoding.UTF8,
            "text/event-stream");
    }

    [Fact]
    public async Task WarmConnectionUsesModelEndpointAndIgnoresNetworkFailure()
    {
        var token = Guid.NewGuid().ToString("N");
        var handler = new Handler(request =>
        {
            Assert.Equal("https://api.fish.audio/model", request.RequestUri!.ToString());
            Assert.Equal(token, request.Headers.Authorization!.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        using (var client = new HttpClient(handler))
        using (var engine = new FishAudioTtsEngine(() => token, client))
        {
            await engine.WarmConnectionAsync();
            Assert.Equal(1, handler.Count);
        }

        using var failingClient = new HttpClient(new Handler(_ => throw new HttpRequestException()));
        using var failingEngine = new FishAudioTtsEngine(() => token, failingClient);
        await failingEngine.WarmConnectionAsync();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task AuthorizationFailureDoesNotRetry(HttpStatusCode status)
    {
        var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(status)));
        using var client = new HttpClient(handler);
        using var engine = new FishAudioTtsEngine(() => Guid.NewGuid().ToString("N"), client);
        var result = await engine.SynthesizeAsync("文字", new TtsOptions());
        Assert.False(result.IsSuccess);
        Assert.Contains(status == HttpStatusCode.Unauthorized ? "无效或权限不足" : "账号权限不足", result.ErrorMessage);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task RateLimitRetriesTwiceWithExponentialBackoff()
    {
        var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)));
        var delays = new List<TimeSpan>();
        using var client = new HttpClient(handler);
        using var engine = new FishAudioTtsEngine(() => Guid.NewGuid().ToString("N"), client,
            delay: (delay, _) => { delays.Add(delay); return Task.CompletedTask; });
        var result = await engine.SynthesizeAsync("文字", new TtsOptions());
        Assert.False(result.IsSuccess);
        Assert.Contains("频繁", result.ErrorMessage);
        Assert.Equal(3, handler.Count);
        Assert.Equal(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) }, delays);
    }

    [Fact]
    public async Task MissingKeyDoesNotSendRequest()
    {
        var handler = new Handler(_ => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        using var engine = new FishAudioTtsEngine(() => null, client);
        Assert.Equal(FishAudioTtsEngine.MissingKeyMessage, (await engine.SynthesizeAsync("文字", new TtsOptions())).ErrorMessage);
        Assert.Equal(0, handler.Count);
    }

    [Fact]
    public async Task NetworkFailureHasAChineseMessage()
    {
        var handler = new Handler(_ => throw new HttpRequestException());
        using var client = new HttpClient(handler);
        using var engine = new FishAudioTtsEngine(() => Guid.NewGuid().ToString("N"), client);
        var result = await engine.SynthesizeAsync("文字", new TtsOptions());
        Assert.Contains("检查网络", result.ErrorMessage);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task TimeoutHasAChineseMessage()
    {
        using var client = new HttpClient(new TimeoutHandler());
        using var engine = new FishAudioTtsEngine(() => Guid.NewGuid().ToString("N"), client, TimeSpan.FromMilliseconds(50));
        var result = await engine.SynthesizeAsync("文字", new TtsOptions());
        Assert.Contains("超时", result.ErrorMessage);
    }

    [Fact]
    public void CacheSeparatesProviderVoiceTextAndParameters()
    {
        var cache = new TtsCacheManager();
        var options = new TtsOptions { Provider = FishAudioTtsEngine.ProviderId, Voice = FishAudioTtsEngine.PresetVoices[0].Id };
        var key = cache.GetCacheKey("文字", options);
        Assert.NotEqual(key, cache.GetCacheKey("文字", options with { Provider = "edge-tts" }));
        Assert.NotEqual(key, cache.GetCacheKey("文字", options with { Voice = FishAudioTtsEngine.PresetVoices[1].Id }));
        Assert.NotEqual(key, cache.GetCacheKey("另一段", options));
        Assert.NotEqual(key, cache.GetCacheKey("文字", options with { RatePercent = 10 }));
        Assert.NotEqual(key, cache.GetCacheKey("文字", options with { VolumePercent = -10 }));
        Assert.NotEqual(key, cache.GetCacheKey("文字", options with { PitchHz = 10 }));
    }

    [Fact]
    public async Task SettingsProtectTheKeyAndRestoreTheSelectedVoice()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var paths = new AppPaths(root);
            var store = new FishAudioSettingsStore(paths, new TestHelpers.PlaintextSecretProtector());
            var token = Guid.NewGuid().ToString("N");
            var voice = FishAudioTtsEngine.PresetVoices[1].Id;
            var customVoices = new[] { new TtsVoiceInfo("custom-voice-id", "自定义声音"), new TtsVoiceInfo("another-voice-id", "另一个声音") };
            await store.SaveAsync(true, voice, token, customVoices);
            var persisted = await File.ReadAllTextAsync(Path.Combine(paths.Data, "fish-audio-settings.json"));
            Assert.DoesNotContain(token, persisted);
            var loaded = await store.LoadAsync();
            Assert.True(loaded.Selected);
            Assert.Equal(voice, loaded.Voice);
            Assert.Equal(token, loaded.ApiKey);
            Assert.Equal(customVoices, loaded.CustomVoices);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task CallerCancellationCancelsTheHttpRequestInsteadOfReturningAnError()
    {
        using var client = new HttpClient(new TimeoutHandler());
        using var engine = new FishAudioTtsEngine(() => Guid.NewGuid().ToString("N"), client);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine.SynthesizeAsync("取消这段朗读。", new TtsOptions(), cancellation.Token));
    }

    [Theory]
    [InlineData(-100, -20.0)]
    [InlineData(-95, -20.0)]
    [InlineData(100, 6.020599913279624)]
    public async Task ExtremeVolumeClampsProsodyVolumeWithinFishApiBounds(int volumePercent, double expectedDb)
    {
        double? capturedVolume = null;
        var handler = new Handler(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            capturedVolume = body.RootElement.GetProperty("prosody").GetProperty("volume").GetDouble();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = SseContent("AQID", [("音量", 0d)])
            };
        });
        using var client = new HttpClient(handler);
        using var engine = new FishAudioTtsEngine(() => Guid.NewGuid().ToString("N"), client);

        var result = await engine.SynthesizeAsync("音量测试", new TtsOptions { VolumePercent = volumePercent });

        Assert.True(result.IsSuccess);
        Assert.NotNull(capturedVolume);
        Assert.InRange(capturedVolume!.Value, -20.0, 20.0);
        Assert.Equal(expectedDb, capturedVolume.Value, 8);
        File.Delete(result.AudioPath!);
    }

    [Fact]
    public async Task NetworkDisabledBlocksRequestsAndReturnsLocalizedError()
    {
        var handler = new Handler(_ => throw new InvalidOperationException("Should not make HTTP requests."));
        using var client = new HttpClient(handler);
        using var engine = new FishAudioTtsEngine(
            () => Guid.NewGuid().ToString("N"),
            client,
            networkEnabled: () => false);

        Assert.False(engine.IsAvailable);
        await engine.WarmConnectionAsync();
        var availability = await engine.CheckAvailabilityAsync();
        var result = await engine.SynthesizeAsync("离线测试", new TtsOptions());

        Assert.Equal(0, handler.Count);
        Assert.False(availability.IsAvailable);
        Assert.Equal(FishAudioTtsEngine.NetworkDisabledMessage, availability.Message);
        Assert.False(result.IsSuccess);
        Assert.Equal(FishAudioTtsEngine.NetworkDisabledMessage, result.ErrorMessage);
    }

    [Fact]
    public async Task SettingsRecoverFromCorruptJsonAndUnprotectFailure()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var paths = new AppPaths(root);
            paths.EnsureDirectories();
            await File.WriteAllTextAsync(Path.Combine(paths.Data, "fish-audio-settings.json"), "{invalid-json");

            var corruptLoaded = await new FishAudioSettingsStore(paths, new TestHelpers.PlaintextSecretProtector()).LoadAsync();
            Assert.False(corruptLoaded.Selected);
            Assert.Equal(string.Empty, corruptLoaded.Voice);
            Assert.Equal(string.Empty, corruptLoaded.ApiKey);
            Assert.Empty(corruptLoaded.CustomVoices);

            var voice = FishAudioTtsEngine.PresetVoices[1].Id;
            var customVoices = new[] { new TtsVoiceInfo("custom-voice", "自定义音色") };
            await new FishAudioSettingsStore(paths, new TestHelpers.PlaintextSecretProtector())
                .SaveAsync(true, voice, Guid.NewGuid().ToString("N"), customVoices);

            var loaded = await new FishAudioSettingsStore(paths, new FailingUnprotectProtector()).LoadAsync();
            Assert.True(loaded.Selected);
            Assert.Equal(voice, loaded.Voice);
            Assert.Equal(string.Empty, loaded.ApiKey);
            Assert.Equal(customVoices, loaded.CustomVoices);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    private sealed class FailingUnprotectProtector : ISecretProtector
    {
        public byte[] Protect(byte[] value) => (byte[])value.Clone();

        public byte[] Unprotect(byte[] value)
            => throw new System.Security.Cryptography.CryptographicException("Keychain item unavailable");
    }

    private sealed class TimeoutHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Count { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            return send(request);
        }
    }
}
