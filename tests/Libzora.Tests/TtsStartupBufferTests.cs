using System.Collections.Concurrent;
using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class TtsStartupBufferTests
{
    [Fact]
    public async Task StartupWaitsForSecondButNotThirdAndRefillsImmediately()
    {
        using var fixture = new Fixture();
        await fixture.Start(2);
        await fixture.Engine.WaitForCalls(0, 1);
        await fixture.Engine.WaitForCalls(1, 1);
        fixture.Engine.Complete(0);
        await fixture.Engine.WaitForCalls(2, 1);
        await Task.Delay(80);
        Assert.Empty(fixture.Player.Played);
        fixture.Engine.Complete(1);
        await fixture.Player.WaitForPlay(1);
        Assert.Equal(0, fixture.Player.Played.Single());
        Assert.False(fixture.Engine.IsCompleted(2));
        fixture.Player.Release();
        await fixture.Player.WaitForPlay(2);
        await fixture.Engine.WaitForCalls(3, 1);
        Assert.Equal([0, 1], fixture.Player.Played.ToArray());
        fixture.Engine.Complete(2);
        fixture.Player.Release();
        await fixture.Player.WaitForPlay(3);
        Assert.Equal([0, 1, 2], fixture.Player.Played.ToArray());
    }

    [Fact]
    public async Task ShortStartupSentencesAreQueuedTogetherAndStateChangesDoNotCancelFishLookAhead()
    {
        using var fixture = new Fixture(i => $"{i:D2}这是启动缓冲验证。");
        await fixture.Start(2);
        await fixture.Engine.WaitForCalls(1, 1);
        Assert.Empty(fixture.Player.Played);
        fixture.Engine.Complete(0);
        // The third request is already queued and takes the first freed slot;
        // it must not wait until either preceding sentence finishes playback.
        await fixture.Engine.WaitForCalls(2, 1);
        fixture.Engine.Complete(1);
        await Task.Delay(80);
        Assert.Empty(fixture.Player.Played);
        fixture.Engine.Complete(2);
        await fixture.Player.WaitForPlay(1);
        Assert.Equal(0, fixture.Engine.Cancelled);
        fixture.Player.Release();
        await fixture.Player.WaitForPlay(2);
        Assert.Equal([0, 1], fixture.Player.Played.ToArray());
        Assert.Equal(1, fixture.Engine.Calls(1));
        await Wait(() => fixture.Player.Prepared.Contains(2));
        Assert.Equal(0, fixture.Engine.Cancelled);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task FishPrefetchUsesLongWindowWhenEnabledAndRespectsOff(int depth)
    {
        using var fixture = new Fixture();
        await fixture.Start(depth);
        fixture.Engine.Complete(0);
        if (depth > 0)
        {
            await fixture.Engine.WaitForCalls(1, 1);
            fixture.Engine.Complete(1);
        }
        await fixture.Player.WaitForPlay(1);
        var lookAhead = depth == 0 ? 0 : FishAudioTtsEngine.BufferTargetSegments;
        for (var i = 2; i <= lookAhead; i++)
        {
            await fixture.Engine.WaitForCalls(i, 1);
            fixture.Engine.Complete(i);
        }
        await Task.Delay(80);
        Assert.Equal(lookAhead + 1, fixture.Engine.TotalCalls);
        Assert.Equal(0, fixture.Engine.Calls(lookAhead + 1));
    }

    [Fact]
    public async Task SlowSecondFallsBackAfterBoundedStartupWait()
    {
        using var fixture = new Fixture();
        await fixture.Start(2);
        fixture.Engine.Complete(0);
        await fixture.Player.WaitForPlay(1);
        Assert.False(fixture.Engine.IsCompleted(1));
        Assert.Equal(TtsPlaybackState.Playing, fixture.Service.State);
    }

    [Fact]
    public async Task FailedLookAheadDoesNotPreventFirstPlayingAndIsRetriedOnPromotion()
    {
        using var fixture = new Fixture();
        await fixture.Start(2);
        await fixture.Engine.WaitForCalls(1, 1);
        fixture.Engine.Fail(1);
        fixture.Engine.Complete(0);
        await fixture.Player.WaitForPlay(1);
        fixture.Engine.Complete(2);
        fixture.Player.Release();
        await fixture.Engine.WaitForCalls(1, 2);
        fixture.Engine.Complete(1);
        await fixture.Player.WaitForPlay(2);
        Assert.Equal([0, 1], fixture.Player.Played.ToArray());
    }

    [Fact]
    public async Task PauseDuringStartupCancelsAllRequestsAndResumeDoesNotUseLateAudio()
    {
        using var fixture = new Fixture();
        await fixture.Start(2);
        await fixture.Engine.WaitForCalls(1, 1);
        fixture.Service.PauseOrResume();
        await Wait(() => fixture.Engine.Cancelled >= 2);
        Assert.Equal(TtsPlaybackState.Paused, fixture.Service.State);
        var calls = fixture.Engine.TotalCalls;
        await Task.Delay(100);
        Assert.Equal(calls, fixture.Engine.TotalCalls);
        Assert.Empty(fixture.Player.Played);
        // Call counters also include canceled startup attempts. Wait for live
        // requests from this resume, not a particular historical call count.
        fixture.Service.PauseOrResume();
        await Wait(() => fixture.Engine.HasPending(0) && fixture.Engine.HasPending(1));
        fixture.Engine.Complete(0);
        fixture.Engine.Complete(1);
        await fixture.Player.WaitForPlay(1);
        Assert.Equal(0, fixture.Player.Played.Single());
    }

    [Fact]
    public async Task StopDuringStartupCancelsAllAndKeepsStopped()
    {
        using var fixture = new Fixture();
        await fixture.Start(2);
        await fixture.Engine.WaitForCalls(1, 1);
        await fixture.Service.StopAsync();
        await Wait(() => fixture.Engine.Cancelled >= 2);
        Assert.Equal(TtsPlaybackState.Stopped, fixture.Service.State);
        Assert.Empty(fixture.Player.Played);
    }

    [Fact]
    public async Task ChangingVoiceDuringStartupCancelsOldWindow()
    {
        using var fixture = new Fixture();
        await fixture.Start(2);
        await fixture.Engine.WaitForCalls(1, 1);
        fixture.Service.UpdateSettings(new TtsSettings
        {
            Voice = "new-voice", AutoAdvance = false, PrefetchCount = 2
        });
        await fixture.Engine.WaitForCalls(0, 2);
        await fixture.Engine.WaitForCalls(1, 2);
        Assert.True(fixture.Engine.Cancelled >= 2);
        fixture.Engine.Complete(0);
        fixture.Engine.Complete(1);
        await fixture.Player.WaitForPlay(1);
        Assert.All(fixture.Engine.PendingVoices, voice => Assert.Equal("new-voice", voice));
    }

    [Fact]
    public async Task SkipDuringStartupCancelsOldWindowAndStartsRequestedSentence()
    {
        using var fixture = new Fixture();
        await fixture.Start(2);
        await fixture.Engine.WaitForCalls(1, 1);
        await fixture.Service.SkipSegmentAsync(1);
        await fixture.Engine.WaitForCalls(1, 2);
        fixture.Engine.Complete(1);
        await fixture.Engine.WaitForCalls(2, 1);
        fixture.Engine.Complete(2);
        await fixture.Player.WaitForPlay(1);
        Assert.Equal(1, fixture.Player.Played.Single());
        Assert.True(fixture.Engine.Cancelled >= 2);
    }

    [Fact]
    public async Task CachedAudioDoesNotWaitForTwoBlockedSynthesisSlots()
    {
        using var fixture = new Fixture();
        using var queue = new TtsPlaybackQueue(fixture.Engine, fixture.Cache);
        var cached = queue.GetOrCreateAsync(fixture.Item(0));
        await fixture.Engine.WaitForCalls(0, 1);
        fixture.Engine.Complete(0);
        Assert.True((await cached).IsSuccess);
        queue.Prefetch([fixture.Item(1), fixture.Item(2)]);
        await fixture.Engine.WaitForCalls(1, 1);
        await fixture.Engine.WaitForCalls(2, 1);
        var playback = await queue.GetOrCreateForPlaybackAsync(fixture.Item(0))
            .WaitAsync(TimeSpan.FromMilliseconds(500));
        Assert.True(playback.FromCache);
        Assert.False(fixture.Engine.IsCompleted(1));
        Assert.False(fixture.Engine.IsCompleted(2));
        await queue.StopAsync();
    }

    [Fact]
    public async Task AdoptedPrefetchHonorsPlaybackCancellationImmediately()
    {
        using var fixture = new Fixture();
        using var queue = new TtsPlaybackQueue(fixture.Engine, fixture.Cache);
        queue.Prefetch([fixture.Item(0)]);
        await fixture.Engine.WaitForCalls(0, 1);
        using var cancel = new CancellationTokenSource();
        var adopted = queue.GetOrCreateForPlaybackAsync(fixture.Item(0), cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adopted.WaitAsync(TimeSpan.FromMilliseconds(500)));
        await queue.StopAsync();
    }

    [Fact]
    public async Task LateLookAheadIsPreparedDuringPlaybackAndClearedOnPause()
    {
        using var fixture = new Fixture();
        await fixture.Start(2);
        fixture.Engine.Complete(0);
        fixture.Engine.Complete(1);
        await fixture.Player.WaitForPlay(1);
        fixture.Player.Release();
        await fixture.Player.WaitForPlay(2);
        await fixture.Engine.WaitForCalls(2, 1);
        fixture.Engine.Complete(2);
        await Wait(() => fixture.Player.Prepared.Contains(2));
        await fixture.Engine.WaitForCalls(3, 1);
        fixture.Service.PauseOrResume();
        Assert.True(fixture.Player.Clears > 0);
        await Wait(() => fixture.Engine.Cancelled > 0);
        fixture.Service.PauseOrResume();
        await fixture.Engine.WaitForCalls(3, 2);
    }

    [Fact]
    public async Task VoiceChangeWhilePausedResumesWithANewStartupWindow()
    {
        using var fixture = new Fixture();
        await fixture.Start(2);
        fixture.Engine.Complete(0);
        fixture.Engine.Complete(1);
        await fixture.Player.WaitForPlay(1);
        fixture.Service.PauseOrResume();
        fixture.Service.UpdateSettings(new TtsSettings
        {
            Voice = "new-voice", AutoAdvance = false, PrefetchCount = 2
        });
        fixture.Service.PauseOrResume();
        await fixture.Engine.WaitForCalls(0, 2);
        await fixture.Engine.WaitForCalls(1, 2);
        fixture.Engine.Complete(0);
        fixture.Engine.Complete(1);
        await fixture.Player.WaitForPlay(2);
        Assert.Equal([0, 0], fixture.Player.Played.ToArray());
        Assert.Equal(TtsPlaybackState.Playing, fixture.Service.State);
    }

    [Fact]
    public async Task FailedPrefetchBacksOffWithoutHoldingPlaybackOfCachedAudio()
    {
        using var fixture = new Fixture();
        using var queue = new TtsPlaybackQueue(fixture.Engine, fixture.Cache);
        var cached = queue.GetOrCreateAsync(fixture.Item(0));
        await fixture.Engine.WaitForCalls(0, 1);
        fixture.Engine.Complete(0);
        await cached;
        queue.Prefetch([fixture.Item(1)]);
        await fixture.Engine.WaitForCalls(1, 1);
        fixture.Engine.Fail(1);
        await Wait(() => queue.GetPendingTask(fixture.Item(1)) is null);
        for (var i = 0; i < 10; i++) queue.Prefetch([fixture.Item(1)]);
        await Task.Delay(80);
        Assert.Equal(1, fixture.Engine.Calls(1));
        Assert.True((await queue.GetOrCreateForPlaybackAsync(fixture.Item(0))).FromCache);
        var promoted = queue.GetOrCreateForPlaybackAsync(fixture.Item(1));
        await fixture.Engine.WaitForCalls(1, 2);
        fixture.Engine.Complete(1);
        Assert.True((await promoted).IsSuccess);
    }

    [Fact]
    public async Task ManualChapterChangeDiscardsOldLookAheadBeforeNewPlayback()
    {
        using var fixture = new Fixture();
        var current = new ReaderTtsDocument("one",
            string.Concat(Enumerable.Range(0, 4).Select(Fixture.Sentence)), 0,
            (_, _) => Task.CompletedTask, () => { });
        using var service = new TtsService(fixture.Engine, fixture.Cache, fixture.Player, () => current);
        await service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = 2 });
        await fixture.Engine.WaitForCalls(0, 1);
        await fixture.Engine.WaitForCalls(1, 1);
        fixture.Engine.Complete(0);
        fixture.Engine.Complete(1);
        await fixture.Player.WaitForPlay(1);
        await fixture.Engine.WaitForCalls(2, 1);
        service.NotifyManualNavigation();
        current = new ReaderTtsDocument("two",
            string.Concat(Enumerable.Range(5, 4).Select(Fixture.Sentence)), 0,
            (_, _) => Task.CompletedTask, () => { });
        fixture.Player.Release();
        await fixture.Engine.WaitForCalls(5, 1);
        await fixture.Engine.WaitForCalls(6, 1);
        fixture.Engine.Complete(5);
        fixture.Engine.Complete(6);
        await fixture.Player.WaitForPlay(2);
        Assert.Equal([0, 5], fixture.Player.Played.ToArray());
        Assert.True(fixture.Engine.Cancelled > 0);
        await service.StopAsync();
    }

    [Fact]
    public async Task PausedLateChapterLookupCannotRepopulateTheNewWindow()
    {
        using var fixture = new Fixture();
        var nextLookup = new TaskCompletionSource<ReaderTtsDocument?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = new ReaderTtsDocument("one", Fixture.Sentence(0), 0,
            (_, _) => Task.CompletedTask, () => { });
        using var service = new TtsService(fixture.Engine, fixture.Cache, fixture.Player, () => current,
            prefetchDocumentAccessor: _ => { lookupStarted.TrySetResult(); return nextLookup.Task; });
        await service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = 2 });
        await fixture.Engine.WaitForCalls(0, 1);
        fixture.Engine.Complete(0);
        await fixture.Player.WaitForPlay(1);
        await lookupStarted.Task;
        service.PauseOrResume();
        nextLookup.SetResult(new ReaderTtsDocument("two", Fixture.Sentence(1), 0,
            (_, _) => Task.CompletedTask, () => { }));
        await Task.Delay(100);
        Assert.Equal(0, fixture.Engine.Calls(1));
        await service.StopAsync();
    }

    private static async Task Wait(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!predicate()) await Task.Delay(10, timeout.Token);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = TestHelpers.CreateTempDirectory();
        public static string Sentence(int i) => $"{i:D2}" + new string((char)('甲' + i), 178) + "。";
        public ControlledEngine Engine { get; } = new();
        public ControlledPlayer Player { get; } = new();
        public TtsCacheManager Cache { get; }
        public TtsService Service { get; }
        public Fixture(Func<int, string>? sentence = null)
        {
            Cache = new TtsCacheManager(_root);
            var document = new ReaderTtsDocument("fixture", string.Concat(Enumerable.Range(0, 10).Select(sentence ?? Sentence)),
                0, (_, _) => Task.CompletedTask, () => { });
            Service = new TtsService(Engine, Cache, Player, () => document);
        }
        public TtsQueueItem Item(int i) => new("fixture", "fixture",
            new(0, Sentence(i).Length, Sentence(i)), new TtsOptions { Provider = FishAudioTtsEngine.ProviderId });
        public async Task Start(int depth)
        {
            await Service.StartAsync(new TtsSettings { AutoAdvance = false, PrefetchCount = depth });
            await Engine.WaitForCalls(0, 1);
        }
        public void Dispose()
        {
            Service.StopAsync().GetAwaiter().GetResult();
            Service.Dispose();
            TestHelpers.TryDelete(_root);
        }
    }

    private sealed class ControlledEngine : ITtsEngine
    {
        private readonly ConcurrentDictionary<int, ConcurrentQueue<(TaskCompletionSource<bool> Done, string Voice)>> _pending = new();
        private readonly ConcurrentDictionary<int, int> _calls = new();
        private readonly ConcurrentDictionary<int, bool> _completed = new();
        private int _cancelled;
        public int Cancelled => Volatile.Read(ref _cancelled);
        public int TotalCalls => _calls.Values.Sum();
        public IEnumerable<string> PendingVoices => _pending.Values.SelectMany(queue => queue)
            .Where(entry => !entry.Done.Task.IsCompleted).Select(entry => entry.Voice);
        public string Id => FishAudioTtsEngine.ProviderId;
        public bool IsAvailable => true;
        public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new TtsAvailability(true, "ready"));
        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([]);
        public async Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        {
            var i = int.Parse(text[..2]);
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending.GetOrAdd(i, _ => new()).Enqueue((completion, options.Voice));
            _calls.AddOrUpdate(i, 1, (_, count) => count + 1);
            using var registration = cancellationToken.Register(() =>
            {
                if (completion.TrySetCanceled(cancellationToken)) Interlocked.Increment(ref _cancelled);
            });
            if (!await completion.Task) return TtsResult.Failure("simulated failure");
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".mp3");
            await File.WriteAllTextAsync(path, i.ToString(), cancellationToken);
            _completed[i] = true;
            return TtsResult.Success(path);
        }
        public int Calls(int i) => _calls.GetValueOrDefault(i);
        public bool HasPending(int i) => _pending.TryGetValue(i, out var entries)
            && entries.Any(entry => !entry.Done.Task.IsCompleted);
        public bool IsCompleted(int i) => _completed.GetValueOrDefault(i);
        public Task WaitForCalls(int i, int count) => Wait(() => Calls(i) >= count);
        public void Complete(int i) => Finish(i, true);
        public void Fail(int i) => Finish(i, false);
        private void Finish(int i, bool success)
        {
            while (_pending[i].TryDequeue(out var entry))
                if (entry.Done.TrySetResult(success)) return;
            throw new InvalidOperationException("No pending request");
        }
        public void Dispose() { }
    }

    private sealed class ControlledPlayer : ITtsAudioPlayer, ITtsAudioPreloader
    {
        private readonly ConcurrentQueue<TaskCompletionSource> _playing = new();
        public ConcurrentQueue<int> Played { get; } = new();
        public ConcurrentQueue<int> Prepared { get; } = new();
        public int Clears { get; private set; }
        public bool IsAvailable => true;
        public bool IsPaused { get; private set; }
        public string? UnavailableReason => null;
        public async Task PlayAsync(string audioPath, CancellationToken cancellationToken = default)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _playing.Enqueue(done);
            Played.Enqueue(int.Parse(await File.ReadAllTextAsync(audioPath, cancellationToken)));
            await done.Task.WaitAsync(cancellationToken);
        }
        public Task WaitForPlay(int count) => Wait(() => Played.Count >= count);
        public void Release() { if (_playing.TryDequeue(out var done)) done.TrySetResult(); }
        public void Pause() => IsPaused = true;
        public void Resume() => IsPaused = false;
        public void Stop() { while (_playing.TryDequeue(out var done)) done.TrySetCanceled(); }
        public void PrepareNextAudio(string path) => Prepared.Enqueue(int.Parse(File.ReadAllText(path)));
        public void ClearPreparedAudio() => Clears++;
        public void Dispose() => Stop();
    }
}
