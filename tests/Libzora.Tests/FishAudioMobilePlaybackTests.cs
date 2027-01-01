using System.Collections.Concurrent;
using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class FishAudioMobilePlaybackTests
{
    [Fact]
    public async Task CloudEngineUsesMp3CacheEvenWhenPlayerAlsoSupportsLiveSystemSpeech()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var engine = new CloudEngine();
            var player = new HybridPlayer();
            var cache = new TtsCacheManager(root);
            using var service = new TtsService(engine, cache, player, () => Document("第一句。第二句。"));
            var ended = ObserveEnd(service);
            await service.StartAsync(new TtsSettings
            {
                AudioFormat = "wav", Voice = FishAudioTtsEngine.PresetVoices[1].Id,
                Speed = 1.2, AutoAdvance = false, PrefetchCount = 2
            });
            await ended.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TtsPlaybackState.Stopped, service.State);
            Assert.Equal(2, player.Paths.Count);
            Assert.Equal(0, player.LiveCalls);
            Assert.All(engine.Options, options =>
            {
                Assert.Equal("fish-audio", options.Provider);
                Assert.Equal("mp3", options.AudioFormat);
                Assert.Equal(FishAudioTtsEngine.PresetVoices[1].Id, options.Voice);
                Assert.Equal(20, options.RatePercent);
            });
            Assert.All(player.Paths, path => Assert.EndsWith(".mp3", path));
            var requestCount = engine.Options.Count;
            ended = ObserveEnd(service);
            await service.StartAsync(new TtsSettings
            {
                AudioFormat = "wav", Voice = FishAudioTtsEngine.PresetVoices[1].Id,
                Speed = 1.2, AutoAdvance = false, PrefetchCount = 2
            });
            await ended.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(requestCount, engine.Options.Count);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task MissingCloudKeyIsAnErrorAndNeverFallsBackToLiveSpeech()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            using var engine = new FishAudioTtsEngine(() => null);
            var player = new HybridPlayer();
            using var service = new TtsService(engine, new TtsCacheManager(root), player, () => Document("第一句。"));
            await service.StartAsync(new TtsSettings { AutoAdvance = false });
            Assert.Equal(TtsPlaybackState.Error, service.State);
            Assert.Equal(0, player.LiveCalls);
            Assert.Empty(player.Paths);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task PauseAndStopCancelCloudLookAheadRequests()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var engine = new CloudEngine { BlockLookAhead = true };
            var player = new HybridPlayer { HoldPlayback = true };
            using var service = new TtsService(engine, new TtsCacheManager(root), player, () => Document("第一句。第二句。"));
            await service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = 2 });
            await player.Playing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await engine.LookAheadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            service.PauseOrResume();
            Assert.Equal(TtsPlaybackState.Paused, service.State);
            await engine.LookAheadCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await service.StopAsync();
            Assert.Equal(TtsPlaybackState.Stopped, service.State);
            Assert.Equal(0, player.LiveCalls);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task ChangingModelCancelsOldLookAheadAndClearsPreparedAudio()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var engine = new CloudEngine { BlockLookAhead = true };
            var player = new HybridPlayer { HoldPlayback = true };
            using var service = new TtsService(engine, new TtsCacheManager(root), player, () => Document("第一句。第二句。"));
            var settings = new TtsSettings { Model = "s3-pro-free", AutoAdvance = false, PrefetchCount = 2 };
            await service.StartAsync(settings);
            await player.Playing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await engine.LookAheadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            service.UpdateSettings(new TtsSettings { Model = "s3-pro", AutoAdvance = false, PrefetchCount = 2 });
            await engine.LookAheadCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(player.ClearPreparedCalls > 0);
            Assert.Equal("s3-pro", service.Settings.Model);
            await service.StopAsync();
            Assert.Equal(0, player.LiveCalls);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    private static ReaderTtsDocument Document(string text) => new("book:0", text, 0,
        (_, _) => Task.CompletedTask, () => { });

    private static Task ObserveEnd(TtsService service)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.StateChanged += (_, e) =>
        {
            if (e.State is TtsPlaybackState.Stopped or TtsPlaybackState.Error) done.TrySetResult();
        };
        return done.Task;
    }

    private sealed class CloudEngine : ITtsEngine
    {
        public ConcurrentQueue<TtsOptions> Options { get; } = new();
        public bool BlockLookAhead { get; init; }
        public TaskCompletionSource LookAheadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource LookAheadCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Id => FishAudioTtsEngine.ProviderId;
        public bool IsAvailable => true;
        public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new TtsAvailability(true, "ready"));
        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(FishAudioTtsEngine.PresetVoices);
        public async Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        {
            Options.Enqueue(options);
            if (BlockLookAhead && text == "第二句。")
            {
                LookAheadStarted.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, cancellationToken); }
                catch (OperationCanceledException) { LookAheadCancelled.TrySetResult(); throw; }
            }
            var path = Path.Combine(Path.GetTempPath(), $"libzora-fish-test-{Guid.NewGuid():N}.mp3");
            await File.WriteAllBytesAsync(path, [1, 2, 3], cancellationToken);
            return TtsResult.Success(path);
        }
        public void Dispose() { }
    }

    private sealed class HybridPlayer : ITtsAudioPlayer, ITtsLiveSpeechPlayer, ITtsAudioPreloader
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> Paths { get; } = new();
        public int LiveCalls { get; private set; }
        public int ClearPreparedCalls { get; private set; }
        public void PrepareNextAudio(string audioPath) { }
        public void ClearPreparedAudio() => ClearPreparedCalls++;
        public bool HoldPlayback { get; init; }
        public TaskCompletionSource Playing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPaused { get; private set; }
        public async Task PlayAsync(string audioPath, CancellationToken cancellationToken = default)
        {
            Paths.Enqueue(audioPath);
            Playing.TrySetResult();
            if (HoldPlayback) await _release.Task.WaitAsync(cancellationToken);
        }
        public Task SpeakAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        {
            LiveCalls++;
            throw new InvalidOperationException("Cloud playback must not invoke system speech.");
        }
        public bool TryGetSpeechPosition(out int offset) { offset = 0; return false; }
        public void Pause() => IsPaused = true;
        public void Resume() => IsPaused = false;
        public void Stop() => _release.TrySetResult();
        public void Dispose() => Stop();
    }
}
