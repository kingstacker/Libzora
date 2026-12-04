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
            Assert.Equal("https://api.fish.audio/v1/tts", request.RequestUri!.ToString());
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal(token, request.Headers.Authorization.Parameter);
            Assert.Equal("s3-pro-free", Assert.Single(request.Headers.GetValues("model")));
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("测试文本", body.RootElement.GetProperty("text").GetString());
            Assert.Equal(FishAudioTtsEngine.PresetVoices[0].Id, body.RootElement.GetProperty("reference_id").GetString());
            Assert.Equal("mp3", body.RootElement.GetProperty("format").GetString());
            Assert.Equal("s3-pro-free", body.RootElement.GetProperty("model").GetString());
            Assert.Equal(1.25, body.RootElement.GetProperty("prosody").GetProperty("speed").GetDouble());
            Assert.Equal(20 * Math.Log10(0.5), body.RootElement.GetProperty("prosody").GetProperty("volume").GetDouble(), 8);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        });
        using var client = new HttpClient(handler);
        using var engine = new FishAudioTtsEngine(() => token, client);
        var result = await engine.SynthesizeAsync("测试文本", new TtsOptions { Voice = FishAudioTtsEngine.PresetVoices[0].Id, RatePercent = 25, VolumePercent = -50 });
        Assert.True(result.IsSuccess);
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(result.AudioPath!));
        File.Delete(result.AudioPath!);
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
        Assert.Contains("无效或权限不足", result.ErrorMessage);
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
