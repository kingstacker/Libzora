using Libzora;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class TtsTests
{
    [Fact]
    public async Task LocalEngineIgnoresLegacyOnlineProviderAndUsesSeparateWaveCache()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var engine = new FakeEngine { EngineId = LocalSystemTtsEngine.ProviderId };
            var player = new ClockPlayer();
            var cache = new TtsCacheManager(root);
            var document = new ReaderTtsDocument("chapter", "本地朗读。", 0,
                (_, _) => Task.CompletedTask, () => { });
            using var service = new TtsService(engine, cache, player, () => document);
            await service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = 0 });
            await player.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var request = Assert.Single(engine.Requests);
            Assert.Equal(LocalSystemTtsEngine.ProviderId, request.Options.Provider);
            Assert.Equal("wav", request.Options.AudioFormat);
            Assert.Single(Directory.GetFiles(root, "*.wav", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(root, "*.mp3", SearchOption.AllDirectories));
            await service.StopAsync();
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task TimingCacheRejectsMissingOrChangedAudio()
    {
        var root = CreateTemporaryDirectory();
        var source = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(source, [1, 2, 3]);
            var cache = new TtsCacheManager(root);
            var audio = await cache.WriteAsync("book", "chapter", "text", new TtsOptions(), source);
            Assert.Null(await cache.ReadTimingAsync(audio));
            var markers = new[] { new TtsTimingMarker(0, 2, 0.25) };
            await cache.WriteTimingAsync(audio, source, markers);
            Assert.Equal(markers, await cache.ReadTimingAsync(audio));
            await File.WriteAllBytesAsync(audio, [4, 5, 6]);
            Assert.Null(await cache.ReadTimingAsync(audio));
            await cache.WriteTimingAsync(audio, source, markers);
            Assert.Null(await cache.ReadTimingAsync(audio));
        }
        finally
        {
            File.Delete(source);
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task PlaybackQueueReturnsMarkersOnCacheHit()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var engine = new FakeEngine { TimingMarkers = [new(0, 1, 0.2)] };
            using var queue = new TtsPlaybackQueue(engine, new TtsCacheManager(root));
            var first = await queue.GetOrCreateAsync(QueueItem("文字"));
            var second = await queue.GetOrCreateAsync(QueueItem("文字"));
            Assert.False(first.FromCache);
            Assert.True(second.FromCache);
            Assert.Equal(engine.TimingMarkers, first.TimingMarkers);
            Assert.Equal(engine.TimingMarkers, second.TimingMarkers);
            Assert.Equal(1, engine.SynthesisCount);
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task CrossPageNavigationFollowsPlaybackClockAndKeepsWholeSentenceHighlighted()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            const string text = "一二三四五六七八。";
            var engine = new FakeEngine { TimingMarkers = [new(0, 2, 0), new(4, 2, 1)] };
            var player = new ClockPlayer();
            var navigated = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var highlights = new List<(int, int)>();
            var document = new ReaderTtsDocument("chapter", text, 0,
                (start, length) => { highlights.Add((start, length)); return Task.CompletedTask; },
                () => { }, MapHighlight: (start, length) => (start + 10, length),
                PageBreakOffsets: [4],
                NavigateToSpeechOffset: (offset, token) => { token.ThrowIfCancellationRequested(); navigated.TrySetResult(offset); return Task.CompletedTask; });
            using var service = new TtsService(engine, new TtsCacheManager(root), player, () => document);
            await service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = 0 });
            await player.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(100);
            Assert.False(navigated.Task.IsCompleted);
            player.Seconds = 1;
            Assert.Equal(14, await navigated.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(new[] { (10, text.Length) }, highlights);
            await service.StopAsync();
            Assert.Single(engine.Requests);
            Assert.Equal(text, Assert.Single(engine.Requests).Text);
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task ManualNavigationInvalidatesQueuedSpeechPosition()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var engine = new FakeEngine { TimingMarkers = [new(0, 1, 0), new(2, 1, 0)] };
            var player = new ClockPlayer();
            var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var moved = false;
            var document = new ReaderTtsDocument("chapter", "一二三四。", 0,
                (_, _) => Task.CompletedTask, () => { }, PageBreakOffsets: [2],
                NavigateToSpeechOffset: async (_, token) =>
                {
                    dispatched.TrySetResult();
                    await release.Task;
                    moved = !token.IsCancellationRequested;
                    completed.TrySetResult();
                });
            using var service = new TtsService(engine, new TtsCacheManager(root), player, () => document);
            await service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = 0 });
            await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));
            service.NotifyManualNavigation();
            release.TrySetResult();
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(moved);
            await service.StopAsync();
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task LiveSpeechFollowsRangeAfterResumeWithoutGeneratingAudio()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            const string text = "一二三四五六七八。";
            var engine = new FakeEngine();
            var player = new LivePlayer();
            var navigated = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var highlights = new List<(int, int)>();
            var document = new ReaderTtsDocument("chapter", text, 0,
                (start, length) => { highlights.Add((start, length)); return Task.CompletedTask; },
                () => { }, MapHighlight: (start, length) => (start + 10, length),
                PageBreakOffsets: [4],
                NavigateToSpeechOffset: (offset, token) => { token.ThrowIfCancellationRequested(); navigated.TrySetResult(offset); return Task.CompletedTask; });
            using var service = new TtsService(engine, new TtsCacheManager(root), player, () => document);
            await service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = 2 });
            Assert.Equal(text, await player.Started.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            player.Position = 3;
            await Task.Delay(100);
            Assert.False(navigated.Task.IsCompleted);
            service.PauseOrResume();
            player.Position = 4;
            await Task.Delay(100);
            Assert.False(navigated.Task.IsCompleted);
            service.PauseOrResume();
            Assert.Equal(14, await navigated.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(new[] { (10, text.Length) }, highlights);
            Assert.Equal(0, engine.SynthesisCount);
            await service.StopAsync();
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task LiveSpeechDoesNotSplitLongSentencesAtRequestLimit()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var text = new string('字', 1400) + "。";
            var player = new LivePlayer();
            var document = new ReaderTtsDocument("chapter", text, 0,
                (_, _) => Task.CompletedTask, () => { }, PageBreakOffsets: [700]);
            using var service = new TtsService(new FakeEngine(), new TtsCacheManager(root), player, () => document);
            await service.StartAsync(new TtsSettings { AutoAdvance = false, MaxCharactersPerRequest = 120 });
            Assert.Equal(text, await player.Started.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            await service.StopAsync();
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task SkipDuringHighlightDoesNotStartObsoleteLiveUtterance()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var engine = new FakeEngine();
            var player = new LivePlayer();
            var highlighting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var document = new ReaderTtsDocument("chapter", "第一句。第二句。", 0,
                async (start, _) => { if (start == 0) { highlighting.TrySetResult(); await release.Task; } }, () => { });
            using var service = new TtsService(engine, new TtsCacheManager(root), player, () => document);
            await service.StartAsync(new TtsSettings { AutoAdvance = false });
            await highlighting.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await service.SkipSegmentAsync(1);
            release.TrySetResult();
            Assert.Equal("第二句。", await player.Started.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(0, engine.SynthesisCount);
            await service.StopAsync();
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Theory]
    [InlineData("edge-tts 7.2.8", false)]
    [InlineData("edge-tts 7.3.0", false)]
    [InlineData("edge-tts 7.3.1", true)]
    [InlineData("7.3.2", true)]
    [InlineData("edge-tts 8.0.0", true)]
    [InlineData("unknown", false)]
    public void EngineRequiresCurrentWebSocketAuthentication(string version, bool expected)
        => Assert.Equal(expected, EdgeTtsEngine.IsCompatibleVersion(version));

    [Theory]
    [InlineData("你好。", "en-US-GuyNeural", TtsOptions.DefaultVoice)]
    [InlineData("你好。", "zh-CN-YunxiNeural", "zh-CN-YunxiNeural")]
    [InlineData("word", TtsOptions.DefaultVoice, TtsSelectionVoicePolicy.EnglishVoice)]
    [InlineData("This is a sentence.", "en-GB-SoniaNeural", TtsSelectionVoicePolicy.EnglishVoice)]
    [InlineData("An American voice.", "en-US-GuyNeural", "en-US-GuyNeural")]
    [InlineData("你好，hello。", TtsOptions.DefaultVoice, TtsSelectionVoicePolicy.MixedVoice)]
    [InlineData("你好，hello。", "en-US-GuyNeural", TtsSelectionVoicePolicy.MixedVoice)]
    [InlineData("你好，hello。", "en-US-AndrewMultilingualNeural", "en-US-AndrewMultilingualNeural")]
    public void SelectionMatchesChineseOrAmericanEnglishVoice(string text, string preferred, string expected)
        => Assert.Equal(expected, TtsSelectionVoicePolicy.SelectVoice(text, preferred));

    [Fact]
    public void ReaderVoiceListIncludesChineseAndAmericanEnglishOnly()
    {
        Assert.True(TtsSelectionVoicePolicy.IsSupportedVoice(new("zh-CN-XiaoxiaoNeural", "Chinese")));
        Assert.True(TtsSelectionVoicePolicy.IsSupportedVoice(new("en-US-AriaNeural", "American")));
        Assert.False(TtsSelectionVoicePolicy.IsSupportedVoice(new("en-GB-SoniaNeural", "British")));
        Assert.Contains(EdgeTtsEngine.PresetVoices, voice => voice.Id == TtsSelectionVoicePolicy.EnglishVoice);
        Assert.Contains(EdgeTtsEngine.PresetVoices, voice => voice.Id == TtsSelectionVoicePolicy.MixedVoice);
    }

    [Theory]
    [InlineData("en-US-AriaNeural", null, "English")]
    [InlineData("zh-CN-XiaoxiaoNeural", null, "声音试听")]
    [InlineData("Samantha", "en-US", "English")]
    [InlineData("Tingting", "zh-CN", "声音试听")]
    public void VoicePreviewUsesTheSelectedLanguage(
        string voice,
        string? culture,
        string expected)
        => Assert.Contains(expected, TtsService.GetPreviewText(voice, culture));

    [Theory]
    [InlineData("In Walden, Henry David Thoreau writes about simple living.", "en")]
    [InlineData("这是中文正文内容，偶尔夹杂 PDF 或 AI 词汇。", "zh")]
    [InlineData("", "zh")]
    [InlineData(null, "zh")]
    public void DominantLanguageDetectionDistinguishesEnglishAndChineseBooks(string? text, string expected)
        => Assert.Equal(expected, TtsSelectionVoicePolicy.DetectDominantLanguage(text));

    [Theory]
    [InlineData("word")]
    [InlineData("Only this sentence.")]
    [InlineData("只读这句话。")]
    [InlineData("中英混合 hello。")]
    public async Task SelectionReadsOnlyItsTextWithoutAdvancingOrPrefetchingAnotherChapter(string text)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var engine = new FakeEngine();
            var player = new FakePlayer();
            var fullDocument = new ReaderTtsDocument("book:chapter", "Unselected beginning. " + text + " Unselected ending.",
                0, (_, _) => throw new InvalidOperationException("Full-document highlight used for selection"), () => { });
            var advanceCount = 0;
            var prefetchCount = 0;
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = false;
            var activeStates = new List<TtsStateChangedEventArgs>();
            using var service = new TtsService(engine, new TtsCacheManager(root), player, () => fullDocument,
                _ => { advanceCount++; return Task.FromResult(true); },
                prefetchDocumentAccessor: _ => { prefetchCount++; return Task.FromResult<ReaderTtsDocument?>(fullDocument); });
            service.StateChanged += (_, args) =>
            {
                if (args.State is not (TtsPlaybackState.Stopped or TtsPlaybackState.Error))
                    activeStates.Add(args);
                if (args.State == TtsPlaybackState.Generating) started = true;
                if (started && args.State == TtsPlaybackState.Stopped) finished.TrySetResult();
            };
            var settings = new TtsSettings { AutoAdvance = true, Voice = TtsSelectionVoicePolicy.SelectVoice(text, null) };
            var selection = fullDocument with { Text = text, Highlight = (_, _) => Task.CompletedTask };
            await service.StartSelectionAsync(selection, settings);
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.NotEmpty(activeStates);
            Assert.All(activeStates, args => Assert.True(args.IsSelection));
            Assert.False(service.IsSelectionPlayback);
            var request = Assert.Single(engine.Requests);
            Assert.Equal(text, request.Text);
            Assert.Equal(settings.Voice, request.Options.Voice);
            Assert.Equal(1, player.PlayCount);
            Assert.Equal(0, advanceCount);
            Assert.Equal(0, prefetchCount);
            Assert.True(settings.AutoAdvance);
            Assert.Equal(TtsPlaybackState.Stopped, service.State);
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task NewSelectionCancelsThePreviousGenerationAndCanBeStopped()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var engine = new FakeEngine { BlockGeneration = true };
            var player = new FakePlayer();
            var document = new ReaderTtsDocument("book:chapter", "Whole chapter.", 0,
                (_, _) => Task.CompletedTask, () => { });
            using var service = new TtsService(engine, new TtsCacheManager(root), player, () => document);
            await service.StartSelectionAsync(document with { Text = "First selection." }, new TtsSettings());
            await engine.GenerationStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            engine.BlockGeneration = false;
            var played = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            service.StateChanged += (_, args) => { if (args.State == TtsPlaybackState.Playing) played.TrySetResult(); };
            await service.StartSelectionAsync(document with { Text = "Second selection." }, new TtsSettings());
            await played.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await service.StopAsync();
            Assert.Equal(["First selection.", "Second selection."], engine.Requests.Select(request => request.Text));
            Assert.Equal(1, player.PlayCount);
            Assert.Equal(TtsPlaybackState.Stopped, service.State);
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task PlaybackQueueStopIsBoundedAndNewSessionStartsWhenProviderIgnoresCancellation()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var engine = new IgnoringCancellationEngine("Blocked selection.");
            using var queue = new TtsPlaybackQueue(
                engine,
                new TtsCacheManager(root));
            Task<TtsResult>? blockedTask = null;
            try
            {
                var blockedToken = await queue.BeginSessionAsync(
                    TimeSpan.FromMilliseconds(100));
                blockedTask = queue.GetOrCreateAsync(
                    QueueItem("Blocked selection."),
                    blockedToken);
                await engine.BlockedStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

                await queue.StopAsync(TimeSpan.FromMilliseconds(100))
                    .WaitAsync(TimeSpan.FromSeconds(1));

                var nextToken = await queue.BeginSessionAsync(
                        TimeSpan.FromMilliseconds(100))
                    .WaitAsync(TimeSpan.FromSeconds(1));
                var nextResult = await queue.GetOrCreateAsync(
                        QueueItem("Second selection."),
                        nextToken)
                    .WaitAsync(TimeSpan.FromSeconds(2));
                Assert.True(nextResult.IsSuccess);
                Assert.Equal(2, engine.RequestCount);
            }
            finally
            {
                engine.ReleaseBlocked();
                if (blockedTask is not null)
                {
                    try { await blockedTask.WaitAsync(TimeSpan.FromSeconds(2)); }
                    catch (OperationCanceledException) { }
                }
            }
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task ServiceStopIsBoundedWhenProviderIgnoresCancellationAndNextSelectionStarts()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var engine = new IgnoringCancellationEngine("Blocked selection.");
            var document = new ReaderTtsDocument(
                "book:chapter",
                "Whole chapter.",
                0,
                (_, _) => Task.CompletedTask,
                () => { });
            var player = new FakePlayer();
            using var service = new TtsService(
                engine,
                new TtsCacheManager(root),
                player,
                () => document);
            try
            {
                await service.StartSelectionAsync(
                    document with { Text = "Blocked selection." },
                    new TtsSettings());
                await engine.BlockedStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

                await service.StopAsync(TimeSpan.FromMilliseconds(100))
                    .WaitAsync(TimeSpan.FromSeconds(1));
                Assert.Equal(TtsPlaybackState.Stopped, service.State);

                var secondPlaying = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                service.StateChanged += (_, args) =>
                {
                    if (args.State == TtsPlaybackState.Playing)
                        secondPlaying.TrySetResult();
                };
                await service.StartSelectionAsync(
                    document with { Text = "Second selection." },
                    new TtsSettings());
                await secondPlaying.Task.WaitAsync(TimeSpan.FromSeconds(3));
                var playbackDeadline = DateTime.UtcNow.AddSeconds(3);
                while (player.PlayCount == 0 && DateTime.UtcNow < playbackDeadline)
                    await Task.Delay(10);
                Assert.Equal(1, player.PlayCount);
                Assert.Equal(2, engine.RequestCount);
            }
            finally
            {
                engine.ReleaseBlocked();
                await service.StopAsync(TimeSpan.FromSeconds(1));
            }
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task StoppingDuringEnvironmentSetupSuppressesLateSetupCompletion()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var setup = new IgnoringCancellationEnvironmentSetup();
            using var service = new TtsService(
                new FakeEngine(),
                new TtsCacheManager(root),
                new FakePlayer(),
                () => null,
                environmentSetup: setup);
            try
            {
                var start = service.StartAsync(new TtsSettings());
                await setup.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));

                await service.StopAsync(TimeSpan.FromMilliseconds(100))
                    .WaitAsync(TimeSpan.FromSeconds(1));
                setup.Release();
                await start.WaitAsync(TimeSpan.FromSeconds(2));

                Assert.Equal(TtsPlaybackState.Stopped, service.State);
                Assert.Null(service.Message);
            }
            finally
            {
                setup.Release();
            }
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public void TextSnapshotMapsTtsOffsetsBackToBodyText()
    {
        var snapshot = new ReaderTtsTextSnapshot(
            "甲乙\n丙",
            2,
            [10, 11, 24, 25]);

        Assert.Equal(2, snapshot.StartOffset);
        Assert.Equal((10, 2), snapshot.MapToSource(0, 2));
        Assert.Equal((24, 2), snapshot.MapToSource(2, 2));
        Assert.Equal(2, snapshot.GetTextOffsetAtOrAfterSource(12));
    }

    [Fact]
    public void SegmenterRemovesMarkupAndPreservesNaturalChunks()
    {
        var source =
            "<p>"
            + new string('甲', 150)
            + "。</p><p>"
            + new string('乙', 150)
            + "！最后一句</p>";

        var segments = TtsTextSegmenter.Split(source, maxCharacters: 200);

        Assert.Equal(2, segments.Count);
        Assert.Equal(new string('甲', 150) + "。", segments[0].Text);
        Assert.StartsWith(new string('乙', 150) + "！", segments[1].Text);
        Assert.DoesNotContain("<p>", string.Concat(segments.Select(item => item.Text)));
    }

    [Fact]
    public void SegmenterKeepsEntitiesAsReadableText()
    {
        var prepared = TtsTextSegmenter.Prepare(
            "<p>引号：“你好” &amp; 世界。</p>");

        Assert.Equal("引号：“你好” & 世界。\n", prepared.Text);
        Assert.Equal((3, 1), prepared.MapToSource(0, 1));
    }

    [Fact]
    public void SegmenterDoesNotSplitAConfiguredAsciiWord()
    {
        const string source =
            "这是一个很长的句子，里面有一个 edge-tts-command-name 需要保持完整，然后结束。";

        var segments = TtsTextSegmenter.Split(source, maxCharacters: 120);

        Assert.Equal(
            source,
            string.Concat(segments.Select(segment => segment.Text)));
        Assert.Contains(
            segments,
            segment => segment.Text.Contains(
                "edge-tts-command-name",
                StringComparison.Ordinal));
    }

    [Fact]
    public void SentenceSegmenterKeepsOneSpokenSentencePerSegment()
    {
        const string source = "第一句内容。第二句内容！“第三句？”\n第四句。";

        var segments = TtsTextSegmenter.SplitSentences(source, maxCharacters: 120);

        Assert.Equal(
            ["第一句内容。", "第二句内容！", "“第三句？”", "第四句。"],
            segments.Select(segment => segment.Text).ToArray());
    }

    [Fact]
    public void MergeKeepsTheStartingGroupSentenceSized()
    {
        const string source = "第一句。第二句。第三句。第四句。";
        var sentences = TtsTextSegmenter.SplitSentences(source, maxCharacters: 120);

        var merged = TtsTextSegmenter.MergeAdjacentSegments(
            source,
            sentences,
            8,
            unmergedOffset: 0);

        Assert.Equal(
            ["第一句。", "第二句。第三句。", "第四句。"],
            merged.Select(segment => segment.Text).ToArray());

        var midMerged = TtsTextSegmenter.MergeAdjacentSegments(
            source,
            sentences,
            8,
            unmergedOffset: 5);

        Assert.Equal(
            ["第一句。", "第二句。", "第三句。第四句。"],
            midMerged.Select(segment => segment.Text).ToArray());
    }

    [Fact]
    public void SentenceSegmenterKeepsCrossPageSentenceTogether()
    {
        const string source = "本页末尾，下一页继续说完。";
        var pageBreak = source.IndexOf("下一", StringComparison.Ordinal);

        var segments = TtsTextSegmenter.SplitSentencesAtPageBreaks(
            source,
            [pageBreak],
            maxCharacters: 120);

        Assert.Equal(
            [source],
            segments.Select(segment => segment.Text).ToArray());
        Assert.Equal([0], segments.Select(segment => segment.Start).ToArray());
    }

    [Fact]
    public void SentenceSegmenterDoesNotDuplicateAVisiblePageBoundary()
    {
        const string source = "第一页句子。第二页句子。";
        var pageBreak = source.IndexOf("第二", StringComparison.Ordinal);

        var segments = TtsTextSegmenter.SplitSentencesAtPageBreaks(
            source,
            [pageBreak],
            maxCharacters: 120);

        Assert.Equal(
            ["第一页句子。", "第二页句子。"],
            segments.Select(segment => segment.Text).ToArray());
    }

    [Fact]
    public void SettingsConvertToEdgeArgumentsAndNormalize()
    {
        var settings = TtsSettings.Normalize(new TtsSettings
        {
            Provider = "microsoft",
            Voice = " ",
            Speed = double.NaN,
            Volume = 999,
            Pitch = -999,
        });

        var options = settings.ToOptions();

        Assert.Equal(TtsSettings.DefaultProvider, settings.Provider);
        Assert.Equal(TtsOptions.DefaultVoice, settings.Voice);
        Assert.Equal("+0%", options.RateArgument);
        Assert.Equal("+100%", options.VolumeArgument);
        Assert.Equal("-100Hz", options.PitchArgument);
    }

    [Theory]
    [InlineData(
        @"C:\Users\reader\AppData\Local\Microsoft\WindowsApps\PythonSoftwareFoundation.Python.3.12_qbz5n2kfra8p0\python.exe",
        true)]
    [InlineData(
        @"C:\Users\reader\AppData\Local\Programs\Python\Python312\python.exe",
        false)]
    public void StorePythonIsRejectedForPipxVirtualEnvironments(
        string path,
        bool expected)
    {
        Assert.Equal(
            expected,
            TtsEnvironmentSetupService.IsMicrosoftStorePythonPath(path));
    }

    [Fact]
    public async Task CacheKeyChangesWhenVoiceOrAudioOptionsChange()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var cache = new TtsCacheManager(root);
            var first = cache.GetCachePath(
                "book",
                "chapter-1",
                "相同文字",
                new TtsOptions());
            var second = cache.GetCachePath(
                "book",
                "chapter-1",
                "相同文字",
                new TtsOptions { Voice = "zh-CN-YunxiNeural" });

            Assert.NotEqual(first, second);

            var sourcePath = Path.Combine(
                Path.GetTempPath(),
                "libzora-tts-source-" + Guid.NewGuid().ToString("N") + ".mp3");
            await File.WriteAllBytesAsync(
                sourcePath,
                [1, 2, 3]);
            var cached = await cache.WriteAsync(
                "book",
                "chapter-1",
                "相同文字",
                new TtsOptions(),
                sourcePath);
            try { File.Delete(sourcePath); }
            catch { }
            var statistics = await cache.GetStatisticsAsync();

            Assert.True(File.Exists(cached));
            Assert.Equal(1, statistics.FileCount);
            Assert.Equal(3, statistics.TotalBytes);

            await cache.DeleteBookAsync("book");
            Assert.Equal(
                new TtsCacheStatistics(0, 0),
                await cache.GetStatisticsAsync());
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task TtsCacheIncludesProviderMetadataAndEvictsOldEntriesAtCapacity()
    {
        var root = CreateTemporaryDirectory();
        var sourceOne = Path.Combine(Path.GetTempPath(), "libzora-tts-source-" + Guid.NewGuid().ToString("N") + ".mp3");
        var sourceTwo = Path.Combine(Path.GetTempPath(), "libzora-tts-source-" + Guid.NewGuid().ToString("N") + ".mp3");
        try
        {
            var cache = new TtsCacheManager(root, maximumBytes: 5);
            var mp3 = new TtsOptions();
            var wav = new TtsOptions
            {
                Provider = "local",
                Model = "local-v1",
                AudioFormat = "wav",
                SampleRate = 16000
            };
            Assert.NotEqual(
                cache.GetCacheKey("文字", mp3),
                cache.GetCacheKey("文字", wav));

            await File.WriteAllBytesAsync(sourceOne, [1, 2, 3, 4]);
            await File.WriteAllBytesAsync(sourceTwo, [5, 6, 7, 8]);
            var first = await cache.WriteAsync(
                "book",
                "chapter-1",
                "第一段",
                mp3,
                sourceOne);
            var second = await cache.WriteAsync(
                "book",
                "chapter-2",
                "第二段",
                wav,
                sourceTwo);

            var statistics = await cache.GetStatisticsAsync();
            Assert.Equal(1, statistics.FileCount);
            Assert.Equal(4, statistics.TotalBytes);
            Assert.False(File.Exists(first));
            Assert.True(File.Exists(second));
        }
        finally
        {
            try { File.Delete(sourceOne); } catch { }
            try { File.Delete(sourceTwo); } catch { }
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task TimingMarkersHighlightEachSentenceDuringOneRequest()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var sentence = new string('甲', 119) + "。";
            var text = string.Concat(Enumerable.Repeat(sentence, 6));
            var engine = new FakeEngine
            {
                EngineId = FishAudioTtsEngine.ProviderId,
                TimingMarkers = [new TtsTimingMarker(0, 4, 0), new TtsTimingMarker(4, 4, 1)]
            };
            var player = new SteppingClockPlayer();
            var highlights = new List<(int Start, int Length)>();
            var document = new ReaderTtsDocument(
                "chapter",
                text,
                0,
                (start, length) =>
                {
                    lock (highlights) highlights.Add((start, length));
                    return Task.CompletedTask;
                },
                () => { });
            using var service = new TtsService(
                engine,
                new TtsCacheManager(root),
                player,
                () => document);

            await service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = 0 });
            await WaitForPlaybackAsync(1);
            player.ReleasePlayback();
            await WaitForPlaybackAsync(2);
            // Segment 2 is the small first-body sentence, starting at offset 120.
            await WaitForHighlightAsync((120, 4));
            player.Seconds = 1.2;
            await WaitForHighlightAsync((124, 4));
            await service.StopAsync();

            async Task WaitForPlaybackAsync(int count)
            {
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
                while (DateTime.UtcNow < deadline)
                {
                    if (player.PlaybackCount >= count) return;
                    await Task.Delay(20);
                }
                Assert.Fail($"Playback {count} never started.");
            }

            async Task WaitForHighlightAsync((int Start, int Length) expected)
            {
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
                while (DateTime.UtcNow < deadline)
                {
                    lock (highlights)
                        if (highlights.Contains(expected)) return;
                    await Task.Delay(30);
                }
                string actual; lock (highlights) actual = string.Join(",", highlights); Assert.Fail($"Missing highlight {expected}; got {actual}.");
            }
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task FishAudioKeepsTitleAndFirstBodySentenceSmallThenRampsToMergedAudio()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var sentences = Enumerable.Range(0, 8)
                .Select(i => $"{i:D2}" + new string('甲', 47) + "。").ToArray();
            var sentence = sentences[0];
            var text = string.Concat(sentences);
            var engine = new FakeEngine { EngineId = FishAudioTtsEngine.ProviderId };
            var player = new FakePlayer();
            var document = new ReaderTtsDocument(
                "chapter", text, 0,
                (_, _) => Task.CompletedTask, () => { });
            var stopped = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var service = new TtsService(engine, new TtsCacheManager(root), player, () => document);
            service.StateChanged += (_, args) =>
            {
                if (args.State == TtsPlaybackState.Stopped) stopped.TrySetResult(true);
            };

            await service.StartAsync(new TtsSettings
            {
                AutoAdvance = false,
                PrefetchCount = FishAudioTtsEngine.BufferLowWaterSegments,
            });
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var requests = engine.Requests.ToArray();
            Assert.Equal(sentence, requests[0].Text);
            Assert.Contains(requests, request => request.Text == sentences[1]);
            Assert.Contains(requests, request => request.Text == sentences[2]);
            Assert.Contains(requests, request => request.Text == sentences[3]);
            Assert.Contains(requests, request => request.Text == string.Concat(sentences[4..]));
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task PlaybackQueueReportsBufferedOrPendingItems()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var engine = new FakeEngine();
            using var queue = new TtsPlaybackQueue(engine, new TtsCacheManager(root));
            Assert.False(queue.IsBufferedOrPending(QueueItem("缓存探测")));
            await queue.GetOrCreateAsync(QueueItem("缓存探测"));
            Assert.True(queue.IsBufferedOrPending(QueueItem("缓存探测")));
            Assert.False(queue.IsBufferedOrPending(QueueItem("另一段")));
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task FishAudioPrefetchesNextChapterNearTheEnd()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var engine = new FakeEngine { EngineId = FishAudioTtsEngine.ProviderId };
            var player = new FakePlayer();
            var document = new ReaderTtsDocument(
                "book:chapter",
                "第一句。第二句。",
                0,
                (_, _) => Task.CompletedTask,
                () => { },
                BookKey: "book",
                ChapterKey: "chapter");
            var nextDocument = new ReaderTtsDocument(
                "book:chapter2",
                "下一章甲。下一章乙。",
                0,
                (_, _) => Task.CompletedTask,
                () => { },
                BookKey: "book",
                ChapterKey: "chapter2");
            var stopped = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var service = new TtsService(
                engine,
                new TtsCacheManager(root),
                player,
                () => document,
                _ => Task.FromResult(true),
                prefetchDocumentAccessor: _ => Task.FromResult<ReaderTtsDocument?>(nextDocument));
            service.StateChanged += (_, args) =>
            {
                if (args.State == TtsPlaybackState.Stopped)
                    stopped.TrySetResult(true);
            };

            await service.StartAsync(new TtsSettings
            {
                AutoAdvance = false,
                PrefetchCount = FishAudioTtsEngine.BufferLowWaterSegments,
            });
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(150);

            Assert.Contains(engine.Requests, request => request.Text.StartsWith("下一章"));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task ServicePrefetchesAndPlaysEverySegment()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var engine = new FakeEngine();
            var player = new FakePlayer();
            var document = new ReaderTtsDocument(
                "book:chapter",
                new string('字', 257),
                0,
                (_, _) => Task.CompletedTask,
                () => { },
                BookKey: "book",
                ChapterKey: "chapter");
            var stopped = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var service = new TtsService(
                engine,
                new TtsCacheManager(root),
                player,
                () => document);
            service.StateChanged += (_, args) =>
            {
                if (args.State == TtsPlaybackState.Stopped)
                    stopped.TrySetResult(true);
            };

            await service.StartAsync(new TtsSettings
            {
                MaxCharactersPerRequest = 120,
                AutoAdvance = false,
            });
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(3, player.PlayCount);
            // The first two chunks contain the same text and therefore share
            // one SHA256 cache entry.
            Assert.Equal(2, engine.SynthesisCount);
            Assert.Equal(TtsPlaybackState.Stopped, service.State);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServicePreservesLiteralMarkupAndMapsHighlightsToSource(bool startAtSecondSentence)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            const string text = "前句 &amp; <tag>。下一句。";
            var secondStart = text.IndexOf("下一", StringComparison.Ordinal);
            // Model a source gap such as omitted ruby after the first character.
            var offsets = Enumerable.Range(0, text.Length)
                .Select(index => index == 0 ? index : index + 3)
                .ToArray();
            var snapshot = new ReaderTtsTextSnapshot(text, 0, offsets);
            var engine = new FakeEngine();
            var highlights = new List<(int Start, int Length)>();
            var document = new ReaderTtsDocument(
                "book:chapter", text, startAtSecondSentence ? secondStart : 0,
                (start, length) =>
                {
                    highlights.Add((start, length));
                    return Task.CompletedTask;
                },
                () => { }, snapshot.MapToSource,
                PageBreakOffsets: [text.IndexOf("<tag>", StringComparison.Ordinal)]);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var service = new TtsService(engine, new TtsCacheManager(root), new FakePlayer(), () => document);
            service.StateChanged += (_, args) =>
            {
                if (args.State == TtsPlaybackState.Stopped) stopped.TrySetResult();
            };

            await service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = 0 });
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));

            var expectedTexts = startAtSecondSentence
                ? new[] { "下一句。" }
                : new[] { "前句 &amp; <tag>。", "下一句。" };
            Assert.Equal(expectedTexts, engine.Requests.Select(request => request.Text));
            var expectedHighlights = startAtSecondSentence
                ? new[] { snapshot.MapToSource(secondStart, text.Length - secondStart) }
                : new[] { snapshot.MapToSource(0, secondStart), snapshot.MapToSource(secondStart, text.Length - secondStart) };
            Assert.Equal(expectedHighlights, highlights);
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task ServiceKeepsCrossPageSentenceInOneAudioRequest()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            const string text = "本页末尾，下一页继续说完。";
            var pageBreak = text.IndexOf("下一", StringComparison.Ordinal);
            var engine = new FakeEngine();
            var player = new FakePlayer();
            var highlights = new List<(int Start, int Length)>();
            var document = new ReaderTtsDocument(
                "book:chapter",
                text,
                0,
                (start, length) =>
                {
                    highlights.Add((start, length));
                    return Task.CompletedTask;
                },
                () => { },
                BookKey: "book",
                ChapterKey: "chapter",
                PageBreakOffsets: [pageBreak]);
            var stopped = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            using var service = new TtsService(
                engine,
                new TtsCacheManager(root),
                player,
                () => document);
            service.StateChanged += (_, args) =>
            {
                if (args.State == TtsPlaybackState.Stopped)
                    stopped.TrySetResult(true);
            };

            await service.StartAsync(new TtsSettings
            {
                AutoAdvance = false,
                MaxCharactersPerRequest = 120,
            });
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(1, player.PlayCount);
            Assert.Single(highlights);
            Assert.Equal(0, highlights[0].Start);
            Assert.Equal(text.Length, highlights[0].Length);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task ServiceStartsFromVisiblePageOffsetWhenSentenceCrossesPage()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            const string text = "上一页前半句，下一页开头继续说完。下一句。";
            var pageStart = text.IndexOf("下一页", StringComparison.Ordinal);
            var secondSentenceStart = text.IndexOf("下一句", StringComparison.Ordinal);
            var engine = new FakeEngine();
            var player = new FakePlayer();
            var highlights = new List<(int Start, int Length)>();
            var document = new ReaderTtsDocument(
                "book:chapter",
                text,
                pageStart,
                (start, length) =>
                {
                    highlights.Add((start, length));
                    return Task.CompletedTask;
                },
                () => { },
                BookKey: "book",
                ChapterKey: "chapter",
                PageBreakOffsets: [pageStart]);
            var stopped = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            using var service = new TtsService(
                engine,
                new TtsCacheManager(root),
                player,
                () => document);
            service.StateChanged += (_, args) =>
            {
                if (args.State == TtsPlaybackState.Stopped)
                    stopped.TrySetResult(true);
            };

            await service.StartAsync(new TtsSettings
            {
                AutoAdvance = false,
                PrefetchCount = 0,
            });
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(
                ["下一页开头继续说完。", "下一句。"],
                engine.Requests.Select(request => request.Text));
            Assert.Equal(
                [(pageStart, secondSentenceStart - pageStart), (secondSentenceStart, text.Length - secondSentenceStart)],
                highlights);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task ServiceSkipsPunctuationOnlyRemainderAtPageStart()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            const string text = "上一页完整说完。”下一句开始。";
            var pageStart = text.IndexOf("。”", StringComparison.Ordinal);
            var nextSentenceStart = text.IndexOf("下一句", StringComparison.Ordinal);
            var engine = new FakeEngine();
            var player = new FakePlayer();
            var highlights = new List<(int Start, int Length)>();
            var document = new ReaderTtsDocument(
                "book:chapter",
                text,
                pageStart,
                (start, length) =>
                {
                    highlights.Add((start, length));
                    return Task.CompletedTask;
                },
                () => { },
                BookKey: "book",
                ChapterKey: "chapter");
            var stopped = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            using var service = new TtsService(
                engine,
                new TtsCacheManager(root),
                player,
                () => document);
            service.StateChanged += (_, args) =>
            {
                if (args.State == TtsPlaybackState.Stopped)
                    stopped.TrySetResult(true);
            };

            await service.StartAsync(new TtsSettings
            {
                AutoAdvance = false,
                PrefetchCount = 0,
            });
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(["下一句开始。"], engine.Requests.Select(request => request.Text));
            Assert.Equal([(nextSentenceStart, text.Length - nextSentenceStart)], highlights);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task ServiceSkipsImageOnlyDocumentsBeforeStartingPlayback()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var engine = new FakeEngine();
            var player = new FakePlayer();
            var readable = new ReaderTtsDocument(
                "book:text",
                "后面的正文。",
                0,
                (_, _) => Task.CompletedTask,
                () => { },
                BookKey: "book",
                ChapterKey: "text");
            var current = 0;
            var advanceCount = 0;
            var stopped = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            using var service = new TtsService(
                engine,
                new TtsCacheManager(root),
                player,
                () => current == 0 ? null : readable,
                _ =>
                {
                    advanceCount++;
                    current++;
                    return Task.FromResult(true);
                });
            service.StateChanged += (_, args) =>
            {
                if (args.State == TtsPlaybackState.Stopped)
                    stopped.TrySetResult(true);
            };

            await service.StartAsync(new TtsSettings { AutoAdvance = false });
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(1, advanceCount);
            Assert.Equal(1, player.PlayCount);
            Assert.Equal(TtsPlaybackState.Stopped, service.State);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public async Task TimingMarkersContinueHighlightingAfterPauseAndResume()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            const string text = "一二三四五六七八。";
            var engine = new FakeEngine
            {
                EngineId = FishAudioTtsEngine.ProviderId,
                TimingMarkers = [new TtsTimingMarker(0, 4, 0), new TtsTimingMarker(4, 5, 1.0)]
            };
            var player = new ClockPlayer();
            var highlights = new List<(int Start, int Length)>();
            var document = new ReaderTtsDocument(
                "chapter",
                text,
                0,
                (start, length) =>
                {
                    lock (highlights) highlights.Add((start, length));
                    return Task.CompletedTask;
                },
                () => { });
            using var service = new TtsService(engine, new TtsCacheManager(root), player, () => document);

            await service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = 0 });
            await player.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitForHighlightAsync((0, 4));

            service.PauseOrResume();
            Assert.Equal(TtsPlaybackState.Paused, service.State);
            player.Seconds = 1.5;
            await Task.Delay(120);
            lock (highlights) Assert.DoesNotContain((4, 5), highlights);

            service.PauseOrResume();
            Assert.Equal(TtsPlaybackState.Playing, service.State);
            await WaitForHighlightAsync((4, 5));
            await service.StopAsync();

            async Task WaitForHighlightAsync((int Start, int Length) expected)
            {
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
                while (DateTime.UtcNow < deadline)
                {
                    lock (highlights)
                        if (highlights.Contains(expected)) return;
                    await Task.Delay(30);
                }
                string actual;
                lock (highlights) actual = string.Join(",", highlights);
                Assert.Fail($"Missing highlight {expected}; got {actual}.");
            }
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task TtsSettingsStoreRoundTripsShowAllVoicesAndVoiceCulture()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppPaths(root);
            var store = new TtsSettingsStore(paths);
            await store.SaveAsync(new TtsSettings
            {
                Voice = "Samantha",
                VoiceCulture = "en-US",
                ShowAllVoices = true,
                Speed = 1.25
            });

            var loaded = await new TtsSettingsStore(paths).LoadAsync();
            Assert.Equal("Samantha", loaded.Voice);
            Assert.Equal("en-US", loaded.VoiceCulture);
            Assert.True(loaded.ShowAllVoices);
            Assert.Equal(1.25, loaded.Speed);
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task NextChapterPrefetchUsesUpdatedSettingsAfterUpdateSettings()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var engine = new FakeEngine();
            var player = new SteppingClockPlayer();
            var document = new ReaderTtsDocument(
                "book:ch1",
                "第一句。",
                0,
                (_, _) => Task.CompletedTask,
                () => { },
                BookKey: "book",
                ChapterKey: "ch1");
            var nextDocument = new ReaderTtsDocument(
                "book:ch2",
                "下一章正文。",
                0,
                (_, _) => Task.CompletedTask,
                () => { },
                BookKey: "book",
                ChapterKey: "ch2");
            using var service = new TtsService(
                engine,
                new TtsCacheManager(root),
                player,
                () => document,
                prefetchDocumentAccessor: _ => Task.FromResult<ReaderTtsDocument?>(nextDocument));

            await service.StartAsync(new TtsSettings
            {
                Voice = "voice-a",
                Speed = 1.0,
                AutoAdvance = true,
                PrefetchCount = 2
            });
            await WaitForPlaybackCountAsync(1);

            service.UpdateSettings(new TtsSettings
            {
                Voice = "voice-b",
                Speed = 1.5,
                AutoAdvance = true,
                PrefetchCount = 2
            });
            await WaitForPlaybackCountAsync(2);

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
            while (DateTime.UtcNow < deadline
                && !engine.Requests.Any(r =>
                    r.Text == "下一章正文。"
                    && r.Options.Voice == "voice-b"
                    && r.Options.RatePercent == 50))
            {
                await Task.Delay(30);
            }

            Assert.Contains(
                engine.Requests,
                r => r.Text == "下一章正文。"
                    && r.Options.Voice == "voice-b"
                    && r.Options.RatePercent == 50);
            await service.StopAsync();

            async Task WaitForPlaybackCountAsync(int target)
            {
                var timeout = DateTime.UtcNow + TimeSpan.FromSeconds(3);
                while (DateTime.UtcNow < timeout)
                {
                    if (player.PlaybackCount >= target) return;
                    await Task.Delay(20);
                }
                Assert.Fail($"Expected PlaybackCount >= {target}, actual {player.PlaybackCount}.");
            }
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task CancelPreviewAsyncStopsActivePreviewAndAllowsImmediateStartAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var engine = new FakeEngine();
            var player = new SteppingClockPlayer();
            var document = new ReaderTtsDocument("chapter", "正文朗读。", 0, (_, _) => Task.CompletedTask, () => { });
            using var service = new TtsService(engine, new TtsCacheManager(root), player, () => document);

            var previewTask = service.PreviewAsync(new TtsSettings());
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
            while (DateTime.UtcNow < deadline && player.PlaybackCount < 1)
                await Task.Delay(20);
            Assert.Equal(1, player.PlaybackCount);

            await service.CancelPreviewAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => previewTask);

            await service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = 0 });
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
            while (DateTime.UtcNow < deadline && player.PlaybackCount < 2)
                await Task.Delay(20);
            Assert.Equal(2, player.PlaybackCount);
            await service.StopAsync();
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task StopAfterCurrentChapterStopsAtChapterEndWithoutAdvancing()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var engine = new FakeEngine();
            var player = new FakePlayer();
            var advanceCalled = false;
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var document = new ReaderTtsDocument("book:0", "本章唯一一句。", 0, (_, _) => Task.CompletedTask, () => { });
            using var service = new TtsService(
                engine,
                new TtsCacheManager(root),
                player,
                () => document,
                advanceChapterAsync: _ =>
                {
                    advanceCalled = true;
                    return Task.FromResult(true);
                });
            service.StateChanged += (_, args) =>
            {
                if (args.State == TtsPlaybackState.Stopped) stopped.TrySetResult();
            };

            service.StopAfterCurrentChapter = true;
            await service.StartAsync(new TtsSettings { AutoAdvance = true, PrefetchCount = 0 });
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.False(advanceCalled);
            Assert.False(service.StopAfterCurrentChapter);
            Assert.Equal(1, player.PlayCount);
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public void LocalSystemEngineParsesMacVoicesWithNumericRegionCodes()
    {
        const string sample = """
            Eddy (Spanish (Latin America)) es_419    # ¡Hola!
            Majed               ar_001    # مرحبا
            Tingting            zh_CN     # 您好
            """;

        var voices = LocalSystemTtsEngine.ParseMacVoices(sample);

        Assert.Collection(
            voices,
            v =>
            {
                Assert.Equal("Eddy (Spanish (Latin America))", v.Id);
                Assert.Equal("es-419", v.Culture);
            },
            v =>
            {
                Assert.Equal("Majed", v.Id);
                Assert.Equal("ar-001", v.Culture);
            },
            v =>
            {
                Assert.Equal("Tingting", v.Id);
                Assert.Equal("zh-CN", v.Culture);
            });
    }

    [Fact]
    public void ReaderTtsTextSnapshotWithStartOffsetPreservesSourceMapping()
    {
        var snapshot = new ReaderTtsTextSnapshot("一二三四", 0, [10, 20, 30, 40], [2]);
        var moved = snapshot.WithStartOffset(2);

        Assert.Equal(2, moved.StartOffset);
        Assert.Same(snapshot.Text, moved.Text);
        Assert.Same(snapshot.PageBreakOffsets, moved.PageBreakOffsets);
        Assert.Equal(snapshot.MapToSource(2, 2), moved.MapToSource(2, 2));
        Assert.Equal(4, snapshot.WithStartOffset(99).StartOffset);
        Assert.Equal(0, snapshot.WithStartOffset(-5).StartOffset);
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "libzora-tts-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTemporaryDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }

    private static TtsQueueItem QueueItem(string text)
        => new(
            "book",
            "chapter",
            new TtsTextSegment(0, text.Length, text),
            new TtsOptions());

    private sealed class FakeEngine : ITtsEngine
    {
        private int _synthesisCount;
        public System.Collections.Concurrent.ConcurrentQueue<(string Text, TtsOptions Options)> Requests { get; } = new();
        public bool BlockGeneration { get; set; }
        public IReadOnlyList<TtsTimingMarker>? TimingMarkers { get; set; }
        public IReadOnlyList<TtsTimingMarker>? WordTimingMarkers { get; set; }
        public TaskCompletionSource GenerationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int SynthesisCount => Volatile.Read(ref _synthesisCount);

        public string EngineId { get; init; } = TtsSettings.DefaultProvider;
        public string Id => EngineId;
        public bool IsAvailable => true;

        public Task<TtsAvailability> CheckAvailabilityAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(new TtsAvailability(true, "fake"));

        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([]);

        public async Task<TtsResult> SynthesizeAsync(
            string text,
            TtsOptions options,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _synthesisCount);
            Requests.Enqueue((text, options));
            if (BlockGeneration)
            {
                GenerationStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            var path = Path.Combine(
                Path.GetTempPath(),
                "libzora-fake-" + Guid.NewGuid().ToString("N") + ".mp3");
            await File.WriteAllBytesAsync(path, [1], cancellationToken);
            return TtsResult.Success(path) with
            {
                TimingMarkers = TimingMarkers,
                WordTimingMarkers = WordTimingMarkers
            };
        }

        public void Dispose()
        {
        }
    }

    private sealed class IgnoringCancellationEngine(string blockedText) : ITtsEngine
    {
        private int _requestCount;
        public TaskCompletionSource BlockedStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource BlockedRelease { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int RequestCount => Volatile.Read(ref _requestCount);
        public string Id => TtsSettings.DefaultProvider;
        public bool IsAvailable => true;

        public Task<TtsAvailability> CheckAvailabilityAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(new TtsAvailability(true, "fake"));

        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([]);

        public async Task<TtsResult> SynthesizeAsync(
            string text,
            TtsOptions options,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _requestCount);
            if (string.Equals(text, blockedText, StringComparison.Ordinal))
            {
                BlockedStarted.TrySetResult();
                await BlockedRelease.Task;
            }
            else if (string.Equals(
                         text,
                         "Second selection.",
                         StringComparison.Ordinal))
            {
                SecondStarted.TrySetResult();
            }

            var path = Path.Combine(
                Path.GetTempPath(),
                "libzora-ignore-cancel-" + Guid.NewGuid().ToString("N") + ".mp3");
            await File.WriteAllBytesAsync(path, [1]);
            return TtsResult.Success(path);
        }

        public void ReleaseBlocked() => BlockedRelease.TrySetResult();

        public void Dispose()
        {
        }
    }

    private sealed class IgnoringCancellationEnvironmentSetup : ITtsEnvironmentSetup
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<TtsSetupResult> EnsureReadyAsync(
            IProgress<TtsSetupProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await _release.Task;
            return new TtsSetupResult(true, "ready");
        }

        public void Release() => _release.TrySetResult();
    }

    private sealed class LivePlayer : ITtsAudioPlayer, ITtsLiveSpeechPlayer
    {
        private readonly object _sync = new();
        private TaskCompletionSource? _finished;
        public TaskCompletionSource<string> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Position = -1;
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPaused { get; private set; }
        public bool TryGetSpeechPosition(out int offset)
        {
            lock (_sync)
            {
                offset = Volatile.Read(ref Position);
                return _finished is not null && !IsPaused && offset >= 0;
            }
        }
        public async Task SpeakAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TaskCompletionSource finished;
            lock (_sync) { _finished = finished = new(TaskCreationOptions.RunContinuationsAsynchronously); Position = -1; }
            Started.TrySetResult(text);
            try { await finished.Task.WaitAsync(cancellationToken); }
            finally { lock (_sync) if (ReferenceEquals(_finished, finished)) _finished = null; }
        }
        public Task PlayAsync(string audioPath, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Live speech must not play a cached file.");
        public void Pause() { lock (_sync) IsPaused = true; }
        public void Resume() { lock (_sync) IsPaused = false; }
        public void Stop() { lock (_sync) _finished?.TrySetCanceled(); }
        public void Dispose() => Stop();
    }

    [Fact]
    public async Task ExternalAudioInterruptionSyncsPausedAndResumedStates()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var cache = new TtsCacheManager(Path.Combine(root, "cache"));
            var player = new InterruptibleLivePlayer();
            var states = new List<TtsPlaybackState>();
            var doc = new ReaderTtsDocument("book:0", new string('句', 300) + "。" + new string('段', 300) + "。", 0,
                (_, _) => Task.CompletedTask, () => { });
            using var service = new TtsService(
                new DummyEngine(),
                cache,
                player,
                () => doc);
            service.StateChanged += (_, args) => states.Add(args.State);

            var run = service.StartAsync(new TtsSettings());
            await player.Speaking.Task.WaitAsync(TimeSpan.FromSeconds(5));

            player.SimulateExternalPause(true);
            Assert.Equal(TtsPlaybackState.Paused, service.State);

            player.SimulateExternalPause(false);
            Assert.Equal(TtsPlaybackState.Playing, service.State);

            service.UpdateSettings(new TtsSettings { Speed = 1.5 });
            player.ReleaseSentence();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            await player.SecondSentenceDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(50, player.LastRatePercent);
            Assert.Contains(TtsPlaybackState.Paused, states);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    private sealed class DummyEngine : ITtsEngine
    {
        public string Id => TtsSettings.DefaultProvider;
        public bool IsAvailable => true;
        public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TtsAvailability(true, "OK"));
        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([]);
        public Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult(TtsResult.Failure("Not used for live player"));
        public void Dispose() { }
    }

    private sealed class InterruptibleLivePlayer : ITtsAudioPlayer, ITtsLiveSpeechPlayer, ITtsExternalPlaybackObserver
    {
        private TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _sentenceCalls;
        public TaskCompletionSource Speaking { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondSentenceDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int LastRatePercent { get; private set; }
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPaused { get; private set; }
        public event Action<bool>? ExternalPauseStateChanged;

        public async Task SpeakAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        {
            LastRatePercent = options.RatePercent;
            var call = Interlocked.Increment(ref _sentenceCalls);
            if (call == 1)
            {
                Speaking.TrySetResult();
                await _gate.Task.WaitAsync(cancellationToken);
            }
            else if (call >= 2)
            {
                SecondSentenceDone.TrySetResult();
            }
        }

        public void SimulateExternalPause(bool paused)
        {
            IsPaused = paused;
            ExternalPauseStateChanged?.Invoke(paused);
        }

        public void ReleaseSentence() => _gate.TrySetResult();
        public bool TryGetSpeechPosition(out int offset) { offset = 0; return false; }
        public Task PlayAsync(string audioPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Pause() => IsPaused = true;
        public void Resume() => IsPaused = false;
        public void Stop() => _gate.TrySetCanceled();
        public void Dispose() => Stop();
    }

    [Fact]
    public async Task LiveSpeechSwitchesVoiceImmediatelyOnCurrentSegment()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var engine = new FakeEngine();
            var spoken = new List<(string Text, string Voice)>();
            var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var player = new VoiceTrackingLivePlayer((text, options) =>
            {
                lock (spoken)
                {
                    spoken.Add((text, options.Voice));
                    if (spoken.Count == 1) firstStarted.TrySetResult();
                    if (spoken.Count == 2) secondStarted.TrySetResult();
                }
            });
            var document = new ReaderTtsDocument("chapter", "第一句。第二句。", 0, (_, _) => Task.CompletedTask, () => { });
            using var service = new TtsService(engine, new TtsCacheManager(root), player, () => document);
            await service.StartAsync(new TtsSettings { Voice = "voice-a", AutoAdvance = false });
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

            service.UpdateSettings(new TtsSettings { Voice = "voice-b", AutoAdvance = false });
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

            lock (spoken)
            {
                Assert.Equal(2, spoken.Count);
                Assert.Equal(("第一句。", "voice-a"), spoken[0]);
                Assert.Equal(("第一句。", "voice-b"), spoken[1]);
            }
            await service.StopAsync();
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    private sealed class VoiceTrackingLivePlayer(Action<string, TtsOptions> onSpeak) : ITtsAudioPlayer, ITtsLiveSpeechPlayer
    {
        private readonly object _sync = new();
        private TaskCompletionSource? _finished;
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPaused { get; private set; }
        public bool TryGetSpeechPosition(out int offset) { offset = -1; return false; }
        public async Task SpeakAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TaskCompletionSource finished;
            lock (_sync) _finished = finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            onSpeak(text, options);
            try { await finished.Task.WaitAsync(cancellationToken); }
            finally { lock (_sync) if (ReferenceEquals(_finished, finished)) _finished = null; }
        }
        public Task PlayAsync(string audioPath, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Live speech must not play a cached file.");
        public void Pause() { lock (_sync) IsPaused = true; }
        public void Resume() { lock (_sync) IsPaused = false; }
        public void Stop() { lock (_sync) _finished?.TrySetCanceled(); }
        public void Dispose() => Stop();
    }

    private sealed class SteppingClockPlayer : ITtsAudioPlayer, ITtsPlaybackClock
    {
        private readonly object _sync = new();
        private TaskCompletionSource? _playback;
        private int _playbackCount;
        public double Seconds;

        public int PlaybackCount => Volatile.Read(ref _playbackCount);
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPaused => false;

        public async Task PlayAsync(string audioPath, CancellationToken cancellationToken = default)
        {
            TaskCompletionSource playback;
            lock (_sync)
            {
                playback = _playback = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                Interlocked.Increment(ref _playbackCount);
            }
            try { await playback.Task.WaitAsync(cancellationToken); }
            finally
            {
                lock (_sync)
                    if (ReferenceEquals(_playback, playback)) _playback = null;
            }
        }

        public void ReleasePlayback()
        {
            lock (_sync) _playback?.TrySetResult();
        }

        public bool TryGetPosition(out TimeSpan position)
        {
            position = TimeSpan.FromSeconds(Volatile.Read(ref Seconds));
            return true;
        }

        public void Pause() { }
        public void Resume() { }
        public void Stop() => ReleasePlayback();
        public void Dispose() => Stop();
    }

    private sealed class ClockPlayer : ITtsAudioPlayer, ITtsPlaybackClock
    {
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public double Seconds;
        public double? DurationSeconds;
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPaused { get; private set; }
        public bool TryGetPosition(out TimeSpan position)
        {
            position = TimeSpan.FromSeconds(Volatile.Read(ref Seconds));
            return !IsPaused && !_finished.Task.IsCompleted;
        }
        public bool TryGetDuration(out TimeSpan duration)
        {
            if (DurationSeconds is { } seconds && seconds > 0)
            {
                duration = TimeSpan.FromSeconds(seconds);
                return true;
            }
            duration = default;
            return false;
        }
        public async Task PlayAsync(string audioPath, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await _finished.Task.WaitAsync(cancellationToken);
        }
        public void Pause() => IsPaused = true;
        public void Resume() => IsPaused = false;
        public void Stop() => _finished.TrySetCanceled();
        public void Dispose() => Stop();
    }

    [Fact]
    public async Task CrossPageNavigationUsesWordTimingMarkersMidSentence()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var text = new string('词', 80) + "。";
            var engine = new FakeEngine
            {
                EngineId = FishAudioTtsEngine.ProviderId,
                TimingMarkers = [new TtsTimingMarker(0, text.Length, 0)],
                WordTimingMarkers = [new TtsTimingMarker(0, 10, 0), new TtsTimingMarker(40, 10, 1.5)]
            };
            var player = new ClockPlayer();
            var navigated = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var document = new ReaderTtsDocument(
                "chapter",
                text,
                0,
                (_, _) => Task.CompletedTask,
                () => { },
                PageBreakOffsets: [40],
                NavigateToSpeechOffset: (offset, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    navigated.TrySetResult(offset);
                    return Task.CompletedTask;
                });
            using var service = new TtsService(engine, new TtsCacheManager(root), player, () => document);
            await service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = 0 });
            await player.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            player.Seconds = 1.0;
            await Task.Delay(120);
            Assert.False(navigated.Task.IsCompleted);
            player.Seconds = 1.5;
            Assert.Equal(40, await navigated.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            await service.StopAsync();
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task CrossPageNavigationInterpolatesWithDurationFallbackWhenWordMarkersAbsent()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var text = new string('字', 100) + "。";
            var engine = new FakeEngine
            {
                EngineId = FishAudioTtsEngine.ProviderId,
                TimingMarkers = [new TtsTimingMarker(0, text.Length, 0)]
            };
            var player = new ClockPlayer { DurationSeconds = 4.0 };
            var navigated = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var document = new ReaderTtsDocument(
                "chapter",
                text,
                0,
                (_, _) => Task.CompletedTask,
                () => { },
                PageBreakOffsets: [50],
                NavigateToSpeechOffset: (offset, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    navigated.TrySetResult(offset);
                    return Task.CompletedTask;
                });
            using var service = new TtsService(engine, new TtsCacheManager(root), player, () => document);
            await service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = 0 });
            await player.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            player.Seconds = 1.5;
            await Task.Delay(120);
            Assert.False(navigated.Task.IsCompleted);
            player.Seconds = 2.1;
            Assert.Equal(50, await navigated.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            await service.StopAsync();
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task TimingHighlightsContinueAfterPauseAndResume()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var sentence = new string('甲', 119) + "。";
            var text = string.Concat(Enumerable.Repeat(sentence, 6));
            var engine = new FakeEngine
            {
                EngineId = FishAudioTtsEngine.ProviderId,
                TimingMarkers = [new TtsTimingMarker(0, 4, 0), new TtsTimingMarker(120, 4, 1.0)]
            };
            var player = new SteppingClockPlayer();
            var highlights = new List<(int Start, int Length)>();
            var document = new ReaderTtsDocument(
                "chapter",
                text,
                0,
                (start, length) =>
                {
                    lock (highlights) highlights.Add((start, length));
                    return Task.CompletedTask;
                },
                () => { });
            using var service = new TtsService(engine, new TtsCacheManager(root), player, () => document);
            await service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = 0 });
            await WaitForPlaybackCountAsync(player, 1);
            player.ReleasePlayback();
            await WaitForPlaybackCountAsync(player, 2);
            player.ReleasePlayback();
            await WaitForPlaybackCountAsync(player, 3);
            player.ReleasePlayback();
            await WaitForPlaybackCountAsync(player, 4);
            player.ReleasePlayback();
            await WaitForPlaybackCountAsync(player, 5);
            // Exercise the steady-state merged pair, not a small startup chunk.

            service.PauseOrResume();
            Assert.Equal(TtsPlaybackState.Paused, service.State);
            await Task.Delay(120);
            service.PauseOrResume();
            Assert.Equal(TtsPlaybackState.Playing, service.State);

            player.Seconds = 1.1;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
            while (DateTime.UtcNow < deadline)
            {
                lock (highlights)
                    if (highlights.Contains((600, 4))) break;
                await Task.Delay(30);
            }
            lock (highlights)
                Assert.Contains((600, 4), highlights);
            await service.StopAsync();
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task LayoutChangeRefreshesCrossPageBreaksWithoutAbortingSpeechFollow()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            const string text = "一二三四五六七八九十。";
            var player = new LivePlayer();
            var navigated = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            ReaderTtsDocument? activeDoc = null;
            activeDoc = new ReaderTtsDocument(
                "chapter",
                text,
                0,
                (_, _) => Task.CompletedTask,
                () => { },
                PageBreakOffsets: [9],
                NavigateToSpeechOffset: (offset, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    navigated.TrySetResult(offset);
                    return Task.CompletedTask;
                });
            using var service = new TtsService(new FakeEngine(), new TtsCacheManager(root), player, () => activeDoc);
            await service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = 0 });
            await player.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));

            activeDoc = activeDoc with { PageBreakOffsets = [4] };
            service.NotifyLayoutChanged();
            player.Position = 4;
            Assert.Equal(4, await navigated.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            await service.StopAsync();
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task LiveSpeechPreparesNextSentenceDuringPlayback()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var prepared = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var player = new PreparingLivePlayer(text => prepared.TrySetResult(text));
            var document = new ReaderTtsDocument("chapter", "第一句。第二句。", 0, (_, _) => Task.CompletedTask, () => { });
            using var service = new TtsService(new FakeEngine(), new TtsCacheManager(root), player, () => document);
            await service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = 0 });
            Assert.Equal("第二句。", await prepared.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            await service.StopAsync();
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task ExternalResumeReplaysCurrentSegmentAfterSettingsChangeWhilePaused()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var engine = new FakeEngine();
            var player = new InterruptibleLivePlayer();
            var doc = new ReaderTtsDocument("chapter", "第一句。第二句。", 0, (_, _) => Task.CompletedTask, () => { });
            using var service = new TtsService(engine, new TtsCacheManager(root), player, () => doc);
            var run = service.StartAsync(new TtsSettings { AutoAdvance = false });
            await player.Speaking.Task.WaitAsync(TimeSpan.FromSeconds(5));

            player.SimulateExternalPause(true);
            Assert.Equal(TtsPlaybackState.Paused, service.State);
            service.UpdateSettings(new TtsSettings { Speed = 1.6, AutoAdvance = false });

            player.SimulateExternalPause(false);
            await player.SecondSentenceDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(60, player.LastRatePercent);
            await service.StopAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    private static async Task WaitForPlaybackCountAsync(SteppingClockPlayer player, int count)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            if (player.PlaybackCount >= count) return;
            await Task.Delay(20);
        }
        Assert.Fail($"Playback {count} never started.");
    }

    private sealed class PreparingLivePlayer(Action<string> onPrepare) : ITtsAudioPlayer, ITtsLiveSpeechPlayer
    {
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPaused => false;
        public void PrepareNext(string text, TtsOptions options) => onPrepare(text);
        public bool TryGetSpeechPosition(out int offset) { offset = -1; return false; }
        public async Task SpeakAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
            => await _finished.Task.WaitAsync(cancellationToken);
        public Task PlayAsync(string audioPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Pause() { }
        public void Resume() { }
        public void Stop() => _finished.TrySetCanceled();
        public void Dispose() => Stop();
    }

    private sealed class FakePlayer : ITtsAudioPlayer
    {
        public int PlayCount { get; private set; }
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPaused => false;

        public Task PlayAsync(
            string audioPath,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.True(File.Exists(audioPath));
            PlayCount++;
            return Task.CompletedTask;
        }

        public void Pause()
        {
        }

        public void Resume()
        {
        }

        public void Stop()
        {
        }

        public void Dispose()
        {
        }
    }
}
