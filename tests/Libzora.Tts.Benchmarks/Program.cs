using System.Diagnostics;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using BenchmarkTts;

var root = Path.Combine(Path.GetTempPath(), "libzora-tts-benchmark-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    using var engine = new DelayedEngine();
    using var player = new TimedPlayer();
    var text = string.Concat(Enumerable.Range(0, 10).Select(i => $"{i:D2}" + new string((char)('甲' + i), 178) + "。"));
    var document = new ReaderTtsDocument("synthetic", text, 0, (_, _) => Task.CompletedTask, () => { });
    using var service = new TtsService(engine, new TtsCacheManager(root), player, () => document);
    var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    service.StateChanged += (_, e) =>
    {
        if (e.State == TtsPlaybackState.Stopped) finished.TrySetResult();
        else if (e.State == TtsPlaybackState.Error) finished.TrySetException(new Exception("Playback failed"));
    };
    player.ClickTicks = Stopwatch.GetTimestamp();
    await service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = 2 });
    await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        firstAudioMs = player.Starts[0],
        gapsMs = player.Gaps,
        segments = player.Starts.Count,
        synthesisCalls = engine.Calls,
        maxConcurrent = engine.MaxConcurrent
    }));
}
finally { Directory.Delete(root, recursive: true); }

sealed class DelayedEngine : ITtsEngine
{
    private int _active;
    public int Calls;
    public int MaxConcurrent;
    public string Id => FishAudioTtsEngine.ProviderId;
    public bool IsAvailable => true;
    public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new TtsAvailability(true, "ready"));
    public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([]);
    public async Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Calls);
        var active = Interlocked.Increment(ref _active);
        MaxConcurrent = Math.Max(MaxConcurrent, active);
        try
        {
            var index = int.Parse(text[..2]);
            await Task.Delay(index switch { 0 => 350, 1 => 1600, 2 => 650, 3 => 1400, _ => 900 }, cancellationToken);
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".mp3");
            await File.WriteAllTextAsync(path, "fixture", cancellationToken);
            return TtsResult.Success(path);
        }
        finally { Interlocked.Decrement(ref _active); }
    }
    public void Dispose() { }
}

sealed class TimedPlayer : ITtsAudioPlayer
{
    public long ClickTicks;
    private long _endTicks;
    public List<double> Starts { get; } = [];
    public List<double> Gaps { get; } = [];
    public bool IsAvailable => true;
    public bool IsPaused => false;
    public string? UnavailableReason => null;
    public async Task PlayAsync(string audioPath, CancellationToken cancellationToken = default)
    {
        var now = Stopwatch.GetTimestamp();
        Starts.Add(Stopwatch.GetElapsedTime(ClickTicks, now).TotalMilliseconds);
        if (_endTicks != 0) Gaps.Add(Stopwatch.GetElapsedTime(_endTicks, now).TotalMilliseconds);
        await Task.Delay(800, cancellationToken);
        _endTicks = Stopwatch.GetTimestamp();
    }
    public void Pause() { }
    public void Resume() { }
    public void Stop() { }
    public void Dispose() { }
}
