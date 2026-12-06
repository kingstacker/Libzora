using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class TtsAdjustmentTests
{
    [Fact]
    public async Task ChangingSpeedAndVolumeRegeneratesTheCurrentFishAudioSegment()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var engine = new RecordingEngine();
            var player = new HoldingPlayer();
            var document = new ReaderTtsDocument("chapter", "第一句。第二句。", 0,
                (_, _) => Task.CompletedTask, () => { });
            using var service = new TtsService(engine, new TtsCacheManager(root), player, () => document);
            await service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = 0 });
            await player.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            service.UpdateSettings(new TtsSettings { Speed = 1.5, Volume = 60, AutoAdvance = false, PrefetchCount = 0 });
            await engine.SecondRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TtsOptions[] requests;
            lock (engine.Requests) requests = engine.Requests.ToArray();
            Assert.Equal(0, requests[0].RatePercent);
            Assert.Equal(0, requests[0].VolumePercent);
            Assert.Equal(50, requests[1].RatePercent);
            Assert.Equal(-40, requests[1].VolumePercent);
            Assert.Equal(FishAudioTtsEngine.ProviderId, requests[1].Provider);
            await service.StopAsync();
        }
        finally { TestHelpers.TryDelete(root); }
    }

    private sealed class RecordingEngine : ITtsEngine
    {
        public List<TtsOptions> Requests { get; } = [];
        public TaskCompletionSource SecondRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Id => FishAudioTtsEngine.ProviderId;
        public bool IsAvailable => true;
        public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new TtsAvailability(true, "ready"));
        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([]);
        public async Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        {
            lock (Requests)
            {
                Requests.Add(options);
                if (Requests.Count == 2) SecondRequest.TrySetResult();
            }
            var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mp3");
            await File.WriteAllBytesAsync(path, [1, 2, 3], cancellationToken);
            return TtsResult.Success(path);
        }
        public void Dispose() { }
    }

    private sealed class HoldingPlayer : ITtsAudioPlayer
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPaused => false;
        public async Task PlayAsync(string audioPath, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        public void Pause() { }
        public void Resume() { }
        public void Stop() { }
        public void Dispose() { }
    }
}
