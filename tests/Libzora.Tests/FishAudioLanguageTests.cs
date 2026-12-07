using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class FishAudioLanguageTests
{
    [Theory]
    [InlineData("1988 年", "zh_CN", "zh-CN")]
    [InlineData("故事发生在 1988 年，主人公当时只有 12 岁。", "zh-CN", "zh-CN")]
    [InlineData("1988 年", "ja_JP", "ja-JP")]
    [InlineData("1988年に日本で生まれました。", "ja", "ja")]
    [InlineData("1988", "en_US", "en-US")]
    [InlineData("The story begins in 1988, when they were 12 years old.", "en", "en")]
    [InlineData("Le total est de 1988 euros.", "fr_FR", "fr-FR")]
    public async Task RequestCarriesNormalizationLanguageWithoutRewritingSource(
        string text, string language, string expected)
    {
        using var client = new HttpClient(new Handler(async request =>
        {
            Assert.Equal("https://api.fish.audio/v1/tts/stream/with-timestamp", request.RequestUri!.ToString());
            Assert.Equal("s3-pro-free", Assert.Single(request.Headers.GetValues("model")));
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal(text, body.RootElement.GetProperty("text").GetString());
            Assert.Equal(expected, body.RootElement.GetProperty("language").GetString());
            Assert.True(body.RootElement.GetProperty("normalize").GetBoolean());
            return AudioResponse();
        }));
        using var engine = new FishAudioTtsEngine(() => "test-only-placeholder", client);
        var result = await engine.SynthesizeAsync(text, Options(language));
        try { Assert.True(result.IsSuccess, result.ErrorMessage); }
        finally { if (result.AudioPath is { } path) File.Delete(path); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("und")]
    [InlineData("auto")]
    public async Task UnspecifiedLanguageLeavesFishAutoDetectionEnabled(string language)
    {
        using var client = new HttpClient(new Handler(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.False(body.RootElement.TryGetProperty("language", out _));
            Assert.True(body.RootElement.GetProperty("normalize").GetBoolean());
            return AudioResponse();
        }));
        using var engine = new FishAudioTtsEngine(() => "test-only-placeholder", client);
        var result = await engine.SynthesizeAsync("1988", Options(language));
        try { Assert.True(result.IsSuccess, result.ErrorMessage); }
        finally { if (result.AudioPath is { } path) File.Delete(path); }
    }

    [Theory]
    [InlineData("1988 年", "zh-CN", null, null, "zh-CN")]
    [InlineData("1988 年", "ja-JP", null, null, "ja-JP")]
    [InlineData("1988", "en-US", null, null, "en-US")]
    [InlineData("1988 年", null, "ja-JP", "这是中文正文。", "ja-JP")]
    [InlineData("1988 年", null, null, "1988 年\nこれは日本語の本文です。", "ja")]
    [InlineData("1988", null, null, "1988\nThe story begins with their journey.", "en")]
    [InlineData("1988 年", null, null, "1988 年\n这是中文故事的正文，主人公十二岁。", "zh")]
    [InlineData("This is an English paragraph.", "zh-CN", null, "这是中文正文。", "en")]
    [InlineData("これは日本語です。", "zh-CN", null, "这是中文正文。", "ja")]
    public void ShortSegmentsUseBookOrVoiceIntentAndDocumentContext(
        string text, string? bookLanguage, string? voiceLanguage, string? context, string expected)
        => Assert.Equal(expected, TtsLanguageDetector.ResolveSegmentLanguage(
            text, bookLanguage, voiceLanguage, FishAudioTtsEngine.PresetVoices[0].Id, context));

    [Theory]
    [InlineData("1988 年\n这是中文正文，记录当年的故事。", "zh-CN", "zh-CN")]
    [InlineData("1988 年\nこれは日本語の本文です。", "ja-JP", "ja-JP")]
    [InlineData("1988\nThe story begins with their journey.", "en-US", "en-US")]
    [InlineData("1988 年\n这是中文正文，记录当年的故事。", null, "zh")]
    [InlineData("1988 年\nこれは日本語の本文です。", null, "ja")]
    [InlineData("1988\nThe story begins with their journey.", null, "en")]
    public async Task ReaderServicePassesContextLanguageToFirstShortFishRequest(
        string text, string? bookLanguage, string expected)
    {
        var root = TestHelpers.CreateTempDirectory();
        var requests = new ConcurrentQueue<(string Text, string? Language)>();
        using var client = new HttpClient(new Handler(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            requests.Enqueue((body.RootElement.GetProperty("text").GetString()!,
                body.RootElement.GetProperty("language").GetString()));
            return AudioResponse();
        }));
        using var engine = new FishAudioTtsEngine(() => "test-only-placeholder", client);
        using var player = new ImmediatePlayer();
        using var service = new TtsService(engine, new TtsCacheManager(root), player, () =>
            new ReaderTtsDocument("book:chapter", text, 0, (_, _) => Task.CompletedTask,
                () => { }, BookKey: "book", ChapterKey: "chapter", Language: bookLanguage));
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.StateChanged += (_, args) =>
        {
            if (args.State is TtsPlaybackState.Stopped or TtsPlaybackState.Error) ended.TrySetResult();
        };
        try
        {
            await service.StartAsync(new TtsSettings
            {
                Provider = FishAudioTtsEngine.ProviderId,
                Voice = FishAudioTtsEngine.PresetVoices[0].Id,
                AutoAdvance = false,
                PrefetchCount = 0
            });
            await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TtsPlaybackState.Stopped, service.State);
            Assert.True(requests.TryPeek(out var first));
            Assert.Equal(text.Split('\n')[0], first.Text);
            Assert.Equal(expected, first.Language);
            Assert.All(requests, item => Assert.Equal(expected, item.Language));
        }
        finally
        {
            await service.StopAsync();
            TestHelpers.TryDelete(root);
        }
    }

    [Fact]
    public async Task CacheSeparatesLanguagesAndReusesOnlyMatchingLanguage()
    {
        var root = TestHelpers.CreateTempDirectory();
        var requestedLanguages = new List<string?>();
        using var client = new HttpClient(new Handler(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            requestedLanguages.Add(body.RootElement.GetProperty("language").GetString());
            return AudioResponse();
        }));
        using var engine = new FishAudioTtsEngine(() => "test-only-placeholder", client);
        using var queue = new TtsPlaybackQueue(engine, new TtsCacheManager(root));
        try
        {
            var chinese = await queue.GetOrCreateForPlaybackAsync(Item("zh-CN"));
            var japanese = await queue.GetOrCreateForPlaybackAsync(Item("ja-JP"));
            var english = await queue.GetOrCreateForPlaybackAsync(Item("en-US"));
            var chineseAgain = await queue.GetOrCreateForPlaybackAsync(Item("zh_CN"));
            Assert.True(chinese.IsSuccess && japanese.IsSuccess && english.IsSuccess && chineseAgain.IsSuccess);
            Assert.False(chinese.FromCache);
            Assert.False(japanese.FromCache);
            Assert.False(english.FromCache);
            Assert.True(chineseAgain.FromCache);
            Assert.Equal(chinese.AudioPath, chineseAgain.AudioPath);
            Assert.NotEqual(chinese.AudioPath, japanese.AudioPath);
            Assert.NotEqual(chinese.AudioPath, english.AudioPath);
            Assert.Equal(new[] { "zh-CN", "ja-JP", "en-US" }, requestedLanguages);
        }
        finally
        {
            await queue.StopAsync();
            TestHelpers.TryDelete(root);
        }
    }

    [Fact]
    public async Task LegacyFishCacheIsNotReplayedAndOtherProvidersKeepTheirKeys()
    {
        var root = TestHelpers.CreateTempDirectory();
        var requests = 0;
        using var client = new HttpClient(new Handler(_ =>
        {
            requests++;
            return Task.FromResult(AudioResponse());
        }));
        using var engine = new FishAudioTtsEngine(() => "test-only-placeholder", client);
        var cache = new TtsCacheManager(root);
        using var queue = new TtsPlaybackQueue(engine, cache);
        try
        {
            var item = Item("zh-CN");
            var currentPath = cache.GetCachePath("book", "chapter", item.Segment.Text, item.Options);
            var oldPath = Path.Combine(Path.GetDirectoryName(currentPath)!, LegacyKey(item.Segment.Text, item.Options) + ".mp3");
            Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
            await File.WriteAllBytesAsync(oldPath, [9, 9, 9]);
            var result = await queue.GetOrCreateForPlaybackAsync(item);
            Assert.True(result.IsSuccess);
            Assert.False(result.FromCache);
            Assert.Equal(1, requests);
            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(result.AudioPath!));
            Assert.True(File.Exists(oldPath));
            var edgeOptions = item.Options with { Provider = "edge-tts" };
            Assert.Equal(LegacyKey(item.Segment.Text, edgeOptions), cache.GetCacheKey(item.Segment.Text, edgeOptions));
        }
        finally
        {
            await queue.StopAsync();
            TestHelpers.TryDelete(root);
        }
    }

    // Snapshot of the pre-language-normalization cache contract, not the new
    // implementation, so an accidental removal of the Fish revision fails.
    private static string LegacyKey(string text, TtsOptions options)
    {
        var normalized = TtsOptions.Normalize(options);
        var canonical = string.Join("\u001f", text, normalized.Provider, normalized.Model,
            normalized.Voice, normalized.Language, normalized.AudioFormat,
            normalized.SampleRate.ToString(CultureInfo.InvariantCulture),
            normalized.SpeedHandledLocally ? "0" : normalized.RatePercent.ToString(CultureInfo.InvariantCulture),
            normalized.PitchHz.ToString(CultureInfo.InvariantCulture),
            normalized.VolumePercent.ToString(CultureInfo.InvariantCulture));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private static TtsOptions Options(string language) => new()
    {
        Provider = FishAudioTtsEngine.ProviderId,
        Voice = FishAudioTtsEngine.PresetVoices[0].Id,
        Language = language
    };

    private static TtsQueueItem Item(string language)
        => new("book", "chapter", new TtsTextSegment(0, 4, "1988"), Options(language));

    private static HttpResponseMessage AudioResponse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("data: {\"audio_base64\":\"AQID\"}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
    };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request);
    }

    private sealed class ImmediatePlayer : ITtsAudioPlayer
    {
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPaused => false;
        public Task PlayAsync(string audioPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Pause() { }
        public void Resume() { }
        public void Stop() { }
        public void Dispose() { }
    }
}
