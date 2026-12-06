using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Layout;

namespace Libzora.Tests;

public sealed class TtsMultilingualPauseTests
{
    [Fact]
    public void LanguagePriorityFollowsEpubThenVoiceThenTextDetection()
    {
        Assert.Equal("fr-FR", TtsLanguageDetector.ResolveDocumentLanguage(
            "fr_FR",
            "en-US",
            "ja-JP-NanamiNeural",
            "你好，世界。"));

        Assert.Equal("ja-JP", TtsLanguageDetector.ResolveDocumentLanguage(
            "und",
            "ja-JP",
            "en-US-AriaNeural",
            "Hello world."));

        Assert.Equal("ko-KR", TtsLanguageDetector.ResolveDocumentLanguage(
            null,
            null,
            "ko-KR-SunHiNeural",
            "Hello world."));

        Assert.Equal("ar", TtsLanguageDetector.ResolveDocumentLanguage(
            null,
            null,
            "custom-voice",
            "مرحباً بكم في هذا الكتاب الجميل."));

        Assert.Equal("hi", TtsLanguageDetector.ResolveDocumentLanguage(
            null,
            null,
            null,
            "नमस्ते, यह एक हिंदी पुस्तक है।"));
    }

    [Fact]
    public void MixedLanguageBookResolvesPerSegmentLanguage()
    {
        Assert.Equal("en", TtsLanguageDetector.ResolveSegmentLanguage(
            "This is an English paragraph with enough words.",
            "zh-CN",
            "zh-CN",
            "zh-CN-XiaoxiaoNeural"));

        Assert.Equal("ja", TtsLanguageDetector.ResolveSegmentLanguage(
            "これは日本語の段落です。",
            "zh-CN",
            null,
            null));

        Assert.Equal("ar", TtsLanguageDetector.ResolveSegmentLanguage(
            "هذه فقرة باللغة العربية؟",
            "en-US",
            null,
            null));

        Assert.Equal("zh", TtsLanguageDetector.ResolveSegmentLanguage(
            "回到中文段落。",
            "en-US",
            null,
            null));
    }

    [Theory]
    [InlineData("zh", "你好，世界；注释：结束。真的吗？太棒了！等等……", new[] { 200, 300, 300, 400, 500, 500, 700 })]
    [InlineData("en", "Hello, world; note: done. Really? Great! Wait...", new[] { 200, 300, 300, 400, 500, 500, 700 })]
    [InlineData("ja", "こんにちは、世界；注：完了。本当？すごい！待って…", new[] { 200, 300, 300, 400, 500, 500, 700 })]
    [InlineData("ko", "안녕, 세상; 참고: 끝. 진짜? 대단해!", new[] { 200, 300, 300, 400, 500, 500 })]
    [InlineData("fr", "Bonjour, monde; note: fini. Vraiment? Super!", new[] { 200, 300, 300, 400, 500, 500 })]
    [InlineData("de", "Hallo, Welt; Hinweis: fertig. Wirklich? Toll!", new[] { 200, 300, 300, 400, 500, 500 })]
    [InlineData("es", "Hola, mundo; nota: fin. ¿En serio? ¡Genial!", new[] { 200, 300, 300, 400, 500, 500 })]
    [InlineData("ar", "مرحباً، بالعالم؛ بيان: انتهى۔ حقاً؟ ممتاز!", new[] { 200, 300, 300, 400, 500, 500 })]
    [InlineData("hi", "नमस्ते, दुनिया; टिप्पणी: समाप्त। सच? बढ़िया!", new[] { 200, 300, 300, 400, 500, 500 })]
    public void MultilingualPunctuationProducesExpectedStandardDurations(
        string language,
        string text,
        int[] expectedDurations)
    {
        var events = TtsPauseCalculator.AnalyzePauses(text, language);
        Assert.Equal(expectedDurations, events.Select(e => e.DurationMs).ToArray());
    }

    [Fact]
    public void ExtensibleLanguageProfileAndEnginePolicyCanBeRegisteredWithoutCoreChanges()
    {
        const string customLang = "xx-libzoratest";
        const string customEngine = "custom-test-engine-" + nameof(ExtensibleLanguageProfileAndEnginePolicyCanBeRegisteredWithoutCoreChanges);

        TtsPunctuationMapper.RegisterLanguage(
            customLang,
            new TtsLanguagePunctuationRule([','], [';'], [':'], ['|'], ['¿'], ['!']));
        TtsPauseCalculator.RegisterLanguageProfile(
            customLang,
            new TtsPauseProfile(111, 222, 333, 444, 555, 666, 777, 888, 1777));
        TtsPauseCalculator.RegisterEnginePolicy(
            customEngine,
            new TtsEnginePausePolicy(0, 0, 0, 100, 0, 0, 0, 100, 150));

        var events = TtsPauseCalculator.AnalyzePauses(
            "Alpha, beta| gamma!",
            customLang,
            TtsBoundaryKind.ParagraphEnd,
            TtsPauseMode.Standard,
            customEngine);

        Assert.Equal(3, events.Count);
        Assert.Equal(111, events[0].DurationMs);
        Assert.Equal(444, events[1].DurationMs);
        // ParagraphEnd = 888ms minus engine trailing intrinsic 150ms = 738ms
        Assert.Equal(738, events[2].DurationMs);
        Assert.Equal(TtsPauseType.ParagraphEnd, events[2].Type);

        // Reserved Compact / Relaxed scaling modes
        var profile = TtsPauseCalculator.GetProfile(customLang);
        Assert.Equal((int)Math.Round(1777 * 0.7), profile.GetDurationMs(TtsPauseType.ChapterEnd, TtsPauseMode.Compact));
        Assert.Equal((int)Math.Round(1777 * 1.35), profile.GetDurationMs(TtsPauseType.ChapterEnd, TtsPauseMode.Relaxed));
    }

    [Fact]
    public void SpecialCasesAreHandledAcrossLanguages()
    {
        // 1. Consecutive punctuation produces a single pause
        var consecutive = TtsPauseCalculator.AnalyzePauses("Really?! Amazing!!! Wait…… End.", "en");
        Assert.Equal([500, 500, 700, 400], consecutive.Select(e => e.DurationMs).ToArray());

        // 2 & 3. Quotes and brackets do not pause independently; sentence end inside closing quote moves anchor past closing quote
        const string quoted = "她说：「你好。」继续（不要停顿）。";
        var quoteEvents = TtsPauseCalculator.AnalyzePauses(quoted, "zh");
        Assert.Equal(3, quoteEvents.Count);
        Assert.Equal(TtsPauseType.Colon, quoteEvents[0].Type);
        Assert.Equal(TtsPauseType.Period, quoteEvents[1].Type);
        Assert.Equal(quoted.IndexOf('」') + 1, quoteEvents[1].Position);
        Assert.Equal(TtsPauseType.Period, quoteEvents[2].Type);

        // French guillemet closing after space
        const string guillemet = "« Bonjour ! » Dit-il.";
        var frEvents = TtsPauseCalculator.AnalyzePauses(guillemet, "fr");
        Assert.Equal(2, frEvents.Count);
        Assert.Equal(guillemet.IndexOf('»') + 1, frEvents[0].Position);

        // 4 & 5. Paragraph end overrides sentence end; chapter end overrides paragraph end (no stacking)
        Assert.Equal(650, TtsPauseCalculator.AnalyzePauses("End.", "en", TtsBoundaryKind.ParagraphEnd).Single().DurationMs);
        Assert.Equal(1800, TtsPauseCalculator.AnalyzePauses("End.", "en", TtsBoundaryKind.ChapterEnd).Single().DurationMs);
        var newlineEvents = TtsPauseCalculator.AnalyzePauses("First sentence.\nSecond.", "en");
        Assert.Equal(2, newlineEvents.Count);
        Assert.Equal((TtsPauseType.ParagraphEnd, 650), (newlineEvents[0].Type, newlineEvents[0].DurationMs));
        Assert.Equal((TtsPauseType.Period, 400), (newlineEvents[1].Type, newlineEvents[1].DurationMs));

        // 6. Fullwidth & halfwidth
        Assert.Equal([200, 500], TtsPauseCalculator.AnalyzePauses("A，B! C", "zh").Select(e => e.DurationMs).ToArray());

        // 7 & 8. Abbreviations & decimals/numbers/times/URLs are not pauses or sentence ends
        const string tricky = "Dr. Smith met Mr. Jones at 12:30 for e.g. 3.14 hours costing 1,000 dollars via https://example.com/a.b today.";
        var trickyEvents = TtsPauseCalculator.AnalyzePauses(tricky, "en");
        Assert.Single(trickyEvents);
        Assert.Equal(tricky.Length, trickyEvents[0].Position);
        Assert.Equal(TtsPauseType.Period, trickyEvents[0].Type);

        // 9. Hyphens, dashes, apostrophes produce no sentence ends or pauses
        Assert.Empty(TtsPauseCalculator.AnalyzePauses("Don't stop well-known paths — keep going", "en"));

        // 10. All ellipsis forms produce 700ms
        Assert.Equal(700, TtsPauseCalculator.AnalyzePauses("Wait...", "en").Single().DurationMs);
        Assert.Equal(700, TtsPauseCalculator.AnalyzePauses("Wait…", "en").Single().DurationMs);
        Assert.Equal(700, TtsPauseCalculator.AnalyzePauses("Wait……", "zh").Single().DurationMs);
        Assert.Equal(700, TtsPauseCalculator.AnalyzePauses("Wait. . .", "en").Single().DurationMs);

        // 12. RTL Arabic with BiDi control characters parses pauses identically
        const string arabicRtl = "\u202Bمرحباً،\u200F كيف حالك؟ أنا بخير؛ شكراً۔\u202C";
        var arEvents = TtsPauseCalculator.AnalyzePauses(arabicRtl, "ar");
        Assert.Equal([200, 500, 300, 400], arEvents.Select(e => e.DurationMs).ToArray());
    }

    [Fact]
    public void EpubParagraphBoundariesArePreservedWithoutNewlinesOrOffsetShift()
    {
        var path = Path.Combine(Path.GetTempPath(), $"libzora-para-{Guid.NewGuid():N}.xhtml");
        try
        {
            File.WriteAllText(path, "<html xml:lang=\"fr\"><body><p>Premier paragraphe.</p><p>Deuxième paragraphe.</p></body></html>");
            var content = new XhtmlChapterLoader(false).Load(path);
            Assert.Equal("fr", content.Language);
            Assert.Equal("Premier paragraphe.Deuxième paragraphe.", content.BodyText);

            var speech = ReaderSpeechTextBuilder.Build(content, 0);
            Assert.NotNull(speech);
            Assert.Equal("fr", speech.Language);
            Assert.NotEmpty(speech.ParagraphEndOffsets);

            var segments = TtsTextSegmenter.SplitPlainTextSentences(
                speech.Text,
                paragraphEndOffsets: speech.ParagraphEndOffsets);
            Assert.Equal(2, segments.Count);
            Assert.Equal("Premier paragraphe.", segments[0].Text);
            Assert.Equal("Deuxième paragraphe.", segments[1].Text);

            var mapped = speech.MapToSource(segments[1].Start, segments[1].Length);
            Assert.Equal("Deuxième paragraphe.", content.BodyText.Substring(mapped.Start, mapped.Length));

            var events = TtsPauseCalculator.AnalyzePauses(
                speech.Text,
                speech.Language,
                paragraphEndOffsets: speech.ParagraphEndOffsets);
            Assert.Equal(2, events.Count);
            Assert.Equal((TtsPauseType.ParagraphEnd, 650), (events[0].Type, events[0].DurationMs));
            Assert.Equal((TtsPauseType.ParagraphEnd, 650), (events[1].Type, events[1].DurationMs));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SsmlBuilderEscapesXmlSetsLangAndDeduplicatesIntrinsicPauses()
    {
        var noIntrinsic = TtsSsmlBuilder.BuildSsml(
            "2 < 3, A & B. <speak>Done!</speak>",
            "en-US",
            TtsPauseMode.Standard,
            TtsEnginePausePolicy.None);

        Assert.Contains("xml:lang=\"en-US\"", noIntrinsic);
        Assert.Contains("2 &lt; 3,<break time=\"200ms\"/> A &amp; B.<break time=\"400ms\"/> &lt;speak&gt;Done!<break time=\"500ms\"/>&lt;/speak&gt;", noIntrinsic);
        Assert.EndsWith("</speak>", noIntrinsic);

        var natural = TtsSsmlBuilder.BuildSsml(
            "Hello, world. Really?!",
            "en-US",
            TtsPauseMode.Standard,
            TtsEnginePausePolicy.NaturalPunctuation);

        // Comma: 200 - 150 = 50ms >= 40ms threshold
        Assert.Contains("<break time=\"50ms\"/>", natural);
        // Period: 400 - 300 = 100ms
        Assert.Contains("<break time=\"100ms\"/>", natural);
        // Question: 500 - 350 = 150ms
        Assert.Contains("<break time=\"150ms\"/>", natural);
    }

    [Fact]
    public async Task PcmSilenceMatchesSourceAudioFormatAndCachesSilentWav()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"libzora-silence-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var sourceFormat = new TtsPcmFormat(TtsPcmFormat.PcmFormatCode, Channels: 2, SampleRate: 44100, BitsPerSample: 16);
            var wavBytes = TtsPcmSilence.BuildSilentWav(sourceFormat, TimeSpan.FromMilliseconds(100));
            var sourcePath = Path.Combine(dir, "sample.wav");
            await File.WriteAllBytesAsync(sourcePath, wavBytes);

            Assert.True(TtsPcmSilence.TryParseWavHeader(wavBytes, out var parsed));
            Assert.Equal(sourceFormat, parsed);

            // Verify 8-bit unsigned PCM uses 0x80 silence midpoint
            var pcm8 = TtsPcmSilence.GenerateSilencePcmBytes(
                new TtsPcmFormat(TtsPcmFormat.PcmFormatCode, 1, 8000, 8),
                TimeSpan.FromMilliseconds(50));
            Assert.Equal(400, pcm8.Length);
            Assert.All(pcm8, b => Assert.Equal((byte)0x80, b));

            // Minimal valid MPEG-1 Layer III frame header (48kHz, single channel = mono)
            var mp3Bytes = new byte[] { 0xFF, 0xFB, 0x54, 0xC0, 0x00, 0x00 };
            Assert.True(TtsPcmSilence.TryParseMp3Header(mp3Bytes, out var mp3Fmt));
            Assert.Equal(48000, mp3Fmt.SampleRate);
            Assert.Equal((ushort)1, mp3Fmt.Channels);

            var silenceCache = new TtsSilenceFileCache(Path.Combine(dir, "cache"));
            var first = await silenceCache.GetOrCreateSilenceWavAsync(sourcePath, TimeSpan.FromMilliseconds(400));
            var second = await silenceCache.GetOrCreateSilenceWavAsync(sourcePath, TimeSpan.FromMilliseconds(400));
            Assert.NotNull(first);
            Assert.Equal(first, second);

            var silentWav = await File.ReadAllBytesAsync(first!);
            Assert.True(TtsPcmSilence.TryParseWavHeader(silentWav, out var outFmt));
            Assert.Equal(sourceFormat, outFmt);
            // 44100 * 0.4s * 4 bytes/frame = 70560 PCM bytes + 44 header
            Assert.Equal(44 + 70560, silentWav.Length);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task TtsServiceAppliesMultilingualPausesHandlesControlsAndSwitchesChapters()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"libzora-e2e-pause-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var chapterIndex = 0;
            var docs = new[]
            {
                new ReaderTtsDocument(
                    "book:ch0",
                    "First.\nSecond?",
                    0,
                    (_, _) => Task.CompletedTask,
                    () => { },
                    BookKey: "book",
                    ChapterKey: "ch0",
                    Language: "en",
                    HasNextChapter: true),
                new ReaderTtsDocument(
                    "book:ch1",
                    "你好！再见。",
                    0,
                    (_, _) => Task.CompletedTask,
                    () => { },
                    BookKey: "book",
                    ChapterKey: "ch1",
                    Language: "zh",
                    HasNextChapter: false),
            };

            var engine = new FakeAudioEngine();
            var player = new PauseRecordingPlayer();
            using var service = new TtsService(
                engine,
                new TtsCacheManager(Path.Combine(dir, "cache")),
                player,
                () => docs[chapterIndex],
                _ =>
                {
                    if (chapterIndex == 0) { chapterIndex = 1; return Task.FromResult(true); }
                    return Task.FromResult(false);
                });

            await service.StartAsync(new TtsSettings { PrefetchCount = 0, AutoAdvance = true });
            await player.FinishedFourPlays.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(50);

            Assert.Equal(
                [
                    TimeSpan.FromMilliseconds(650),  // ch0 First.\n -> ParagraphEnd (overrides Period)
                    TimeSpan.FromMilliseconds(1800), // ch0 end with HasNextChapter -> ChapterEnd
                    TimeSpan.FromMilliseconds(500),  // ch1 你好！ -> Exclamation
                    TimeSpan.FromMilliseconds(1800), // ch1 chapter end -> ChapterEnd
                ],
                player.RecordedPauses.Take(4).ToArray());

            // Test Pause/Resume/Skip/Stop on a multi-segment session
            chapterIndex = 0;
            var gatedPlayer = new GatedPausePlayer();
            using var controlService = new TtsService(
                engine,
                new TtsCacheManager(Path.Combine(dir, "cache2")),
                gatedPlayer,
                () => docs[0]);

            await controlService.StartAsync(new TtsSettings { PrefetchCount = 1, AutoAdvance = false });
            await gatedPlayer.FirstPlayStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            controlService.PauseOrResume();
            Assert.Equal(TtsPlaybackState.Paused, controlService.State);
            controlService.PauseOrResume();
            Assert.Equal(TtsPlaybackState.Playing, controlService.State);
            await controlService.SkipSegmentAsync(1);
            await gatedPlayer.SecondPlayStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await controlService.StopAsync();
            Assert.Equal(TtsPlaybackState.Stopped, controlService.State);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void NaturalPunctuationEngineDeductsIntrinsicTrailingSilenceAndScalesWithSpeed()
    {
        var engine = new FakeNaturalPunctuationEngine();

        Assert.Equal(350, TtsEngineAdapter.CalculateTrailingPause(engine, "End.", "zh", TtsBoundaryKind.ParagraphEnd).TotalMilliseconds);
        Assert.Equal(100, TtsEngineAdapter.CalculateTrailingPause(engine, "End.", "zh", TtsBoundaryKind.None).TotalMilliseconds);
        Assert.Equal(200, TtsEngineAdapter.CalculateTrailingPause(engine, "Really?", "zh", TtsBoundaryKind.None).TotalMilliseconds);
        Assert.Equal(200, TtsEngineAdapter.CalculateTrailingPause(engine, "Done!", "zh", TtsBoundaryKind.None).TotalMilliseconds);
        Assert.Equal(400, TtsEngineAdapter.CalculateTrailingPause(engine, "Wait……", "zh", TtsBoundaryKind.None).TotalMilliseconds);
        Assert.Equal(0, TtsEngineAdapter.CalculateTrailingPause(engine, "Pause,", "zh", TtsBoundaryKind.None).TotalMilliseconds);
        Assert.Equal(0, TtsEngineAdapter.CalculateTrailingPause(engine, "Pause;", "zh", TtsBoundaryKind.None).TotalMilliseconds);
        Assert.Equal(0, TtsEngineAdapter.CalculateTrailingPause(engine, "Pause:", "zh", TtsBoundaryKind.None).TotalMilliseconds);
        Assert.Equal(1500, TtsEngineAdapter.CalculateTrailingPause(engine, "End.", "zh", TtsBoundaryKind.ChapterEnd).TotalMilliseconds);

        Assert.Equal(233, TtsEngineAdapter.CalculateTrailingPause(engine, "End.", "zh", TtsBoundaryKind.ParagraphEnd, playbackSpeed: 1.5).TotalMilliseconds);
        Assert.Equal(67, TtsEngineAdapter.CalculateTrailingPause(engine, "End.", "zh", TtsBoundaryKind.None, playbackSpeed: 1.5).TotalMilliseconds);
        Assert.Equal(175, TtsEngineAdapter.CalculateTrailingPause(engine, "End.", "zh", TtsBoundaryKind.ParagraphEnd, playbackSpeed: 2.0).TotalMilliseconds);
        Assert.Equal(50, TtsEngineAdapter.CalculateTrailingPause(engine, "End.", "zh", TtsBoundaryKind.None, playbackSpeed: 2.0).TotalMilliseconds);
        Assert.Equal(438, TtsEngineAdapter.CalculateTrailingPause(engine, "End.", "zh", TtsBoundaryKind.ParagraphEnd, playbackSpeed: 0.5).TotalMilliseconds);
        Assert.Equal(125, TtsEngineAdapter.CalculateTrailingPause(engine, "End.", "zh", TtsBoundaryKind.None, playbackSpeed: 0.5).TotalMilliseconds);

        var cache = new TtsCacheManager(Path.Combine(Path.GetTempPath(), $"libzora-key-{Guid.NewGuid():N}"));
        var key1x = cache.GetCacheKey("测试句。", new TtsOptions
        {
            Provider = "test",
            Voice = "v1",
            RatePercent = 0,
            SpeedHandledLocally = true,
            LocalPlaybackSpeed = 1.0,
        });
        var key15x = cache.GetCacheKey("测试句。", new TtsOptions
        {
            Provider = "test",
            Voice = "v1",
            RatePercent = 50,
            SpeedHandledLocally = true,
            LocalPlaybackSpeed = 1.5,
        });
        Assert.Equal(key1x, key15x);
    }

    private sealed class FakeNaturalPunctuationEngine : ITtsEngine, ITtsEngineCapabilities
    {
        public string Id => "fake-natural";
        public bool IsAvailable => true;
        public bool SupportsSsml => false;
        public int MaxCharactersPerRequest => 600;
        public bool IsNetworkEngine => false;
        public TtsEnginePausePolicy PausePolicy => TtsEnginePausePolicy.NaturalPunctuation;
        public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new TtsAvailability(true, "OK"));
        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([]);
        public Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult(TtsResult.Failure("Not used"));
        public void Dispose() { }
    }

    private sealed class FakeAudioEngine : ITtsEngine, ITtsEngineCapabilities
    {
        public string Id => "fake-plain";
        public bool IsAvailable => true;
        public bool SupportsSsml => false;
        public int MaxCharactersPerRequest => 600;
        public bool IsNetworkEngine => false;
        public TtsEnginePausePolicy PausePolicy => TtsEnginePausePolicy.None;
        public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new TtsAvailability(true, "OK"));
        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([]);
        public async Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        {
            var path = Path.Combine(Path.GetTempPath(), $"libzora-fake-eng-{Guid.NewGuid():N}.wav");
            await File.WriteAllBytesAsync(path, TtsPcmSilence.BuildSilentWav(TtsPcmFormat.Default, TimeSpan.FromMilliseconds(50)), cancellationToken);
            return TtsResult.Success(path, "wav");
        }
        public void Dispose() { }
    }

    private sealed class PauseRecordingPlayer : ITtsAudioPlayer, ITtsAudioPausePlayer
    {
        public List<TimeSpan> RecordedPauses { get; } = [];
        public TaskCompletionSource FinishedFourPlays { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPaused => false;
        public Task PlayAsync(string audioPath, CancellationToken cancellationToken = default)
            => PlayWithPauseAsync(audioPath, TimeSpan.Zero, cancellationToken);
        public Task PlayWithPauseAsync(string audioPath, TimeSpan trailingPause, CancellationToken cancellationToken = default)
        {
            RecordedPauses.Add(trailingPause);
            if (RecordedPauses.Count >= 4) FinishedFourPlays.TrySetResult();
            return Task.CompletedTask;
        }
        public void Pause() { }
        public void Resume() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class GatedPausePlayer : ITtsAudioPlayer, ITtsAudioPausePlayer
    {
        private readonly object _gate = new();
        private TaskCompletionSource? _current;
        private int _plays;
        public TaskCompletionSource FirstPlayStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondPlayStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPaused { get; private set; }
        public Task PlayAsync(string audioPath, CancellationToken cancellationToken = default)
            => PlayWithPauseAsync(audioPath, TimeSpan.Zero, cancellationToken);
        public async Task PlayWithPauseAsync(string audioPath, TimeSpan trailingPause, CancellationToken cancellationToken = default)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate) { _current = tcs; IsPaused = false; }
            var n = Interlocked.Increment(ref _plays);
            if (n == 1) FirstPlayStarted.TrySetResult();
            else if (n >= 2) SecondPlayStarted.TrySetResult();
            using var reg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            await tcs.Task.ConfigureAwait(false);
        }
        public void Pause() { IsPaused = true; }
        public void Resume() { IsPaused = false; }
        public void Stop() { lock (_gate) _current?.TrySetCanceled(); }
        public void Dispose() => Stop();
    }
}
