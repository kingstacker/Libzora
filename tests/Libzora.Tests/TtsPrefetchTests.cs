using System.Collections.Concurrent;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class TtsPrefetchTests
{
    [Fact]
    public async Task PrefetchRunsAheadAndPlaybackReusesCachedAudio()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            using var engine = new ControlledEngine();
            using var queue = new TtsPlaybackQueue(engine, new TtsCacheManager(root));
            var first = Item("第一句。");
            var next = Item("第二句。");
            var current = queue.GetOrCreateForPlaybackAsync(first);
            await engine.Started("第一句。");
            queue.Prefetch([next]);
            await engine.Started("第二句。");
            engine.Complete("第二句。");
            var prefetched = await queue.GetOrCreateForPlaybackAsync(next);
            engine.Complete("第一句。");
            Assert.True((await current).IsSuccess);
            Assert.True(prefetched.IsSuccess);
            Assert.True((await queue.GetOrCreateForPlaybackAsync(next)).FromCache);
            Assert.Equal(1, engine.Calls("第二句。"));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task CancelPrefetchDoesNotCancelCurrentAndLaterPlaybackRetries()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            using var engine = new ControlledEngine();
            using var queue = new TtsPlaybackQueue(engine, new TtsCacheManager(root));
            var current = queue.GetOrCreateForPlaybackAsync(Item("当前"));
            await engine.Started("当前");
            queue.Prefetch([Item("后续")]);
            await engine.Started("后续");
            var adopted = queue.GetOrCreateForPlaybackAsync(Item("后续"));
            queue.CancelPrefetch();
            await engine.WaitForCalls("后续", 2);
            engine.Complete("后续");
            engine.Complete("当前");
            Assert.True((await current).IsSuccess);
            Assert.True((await adopted).IsSuccess);
            Assert.Equal(2, engine.Calls("后续"));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task FailedPrefetchIsRetriedWhenPlaybackAlreadyAdoptedIt()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            using var engine = new ControlledEngine();
            using var queue = new TtsPlaybackQueue(engine, new TtsCacheManager(root));
            queue.Prefetch([Item("后续")]);
            await engine.Started("后续");
            var adopted = queue.GetOrCreateForPlaybackAsync(Item("后续"));
            engine.Fail("后续");
            await engine.WaitForCalls("后续", 2);
            engine.Complete("后续");
            Assert.True((await adopted).IsSuccess);
            Assert.Equal(2, engine.Calls("后续"));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task PlaybackDoesNotResubmitAnAdoptedDownloadAfterPermanentFailure()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            using var engine = new ControlledEngine();
            using var queue = new TtsPlaybackQueue(engine, new TtsCacheManager(root));
            var item = Item("下载失败。");
            var download = queue.GetOrCreateForOfflineAsync(item, CancellationToken.None);
            await engine.Started(item.Segment.Text);
            var playback = queue.GetOrCreateForPlaybackAsync(item);
            engine.Fail(item.Segment.Text);
            Assert.False((await download.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
            Assert.False((await playback.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
            Assert.Equal(1, engine.Calls(item.Segment.Text));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadReportsStorageFailureWithoutLeakingPathsToSharedPlayback(bool blockDatabase)
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            using var engine = new ControlledEngine();
            var cache = new TtsCacheManager(root);
            using var queue = new TtsPlaybackQueue(engine, cache);
            var item = Item("测试。");
            var path = cache.GetCachePath(item.BookKey, item.ChapterKey, item.Segment.Text, item.Options);
            if (blockDatabase) Directory.CreateDirectory(cache.MetadataDatabasePath);
            else File.WriteAllText(Path.GetDirectoryName(Path.GetDirectoryName(path))!, "not a directory");

            var download = queue.GetOrCreateForOfflineAsync(item, CancellationToken.None);
            await engine.Started(item.Segment.Text);
            var playback = queue.GetOrCreateForPlaybackAsync(item);
            engine.Complete(item.Segment.Text);

            var error = await Assert.ThrowsAsync<IOException>(() => download.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.DoesNotContain(root, error.Message);
            Assert.Null(error.InnerException);
            var result = await playback.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(result.IsSuccess);
            Assert.DoesNotContain(root, result.ErrorMessage ?? "");
            Assert.Equal(1, engine.Calls(item.Segment.Text));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitCancellationOrQueueDisposalDrainsAnUnsharedDownload(bool dispose)
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            using var engine = new ControlledEngine();
            using var queue = new TtsPlaybackQueue(engine, new TtsCacheManager(root));
            using var job = new CancellationTokenSource();
            var item = Item("取消下载。");
            var download = queue.GetOrCreateForOfflineAsync(item, job.Token);
            await engine.Started(item.Segment.Text);
            if (dispose) queue.Dispose(); else job.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Null(queue.TryGetCachedPath(item));
            Assert.Equal(1, engine.Calls(item.Segment.Text));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    private static TtsQueueItem Item(string text) => new("book", "chapter", new TtsTextSegment(0, text.Length, text), new TtsOptions { Provider = FishAudioTtsEngine.ProviderId });

    private sealed class ControlledEngine : ITtsEngine
    {
        private readonly ConcurrentDictionary<string, ConcurrentQueue<TaskCompletionSource<bool>>> _pending = new();
        private readonly ConcurrentDictionary<string, int> _calls = new();
        public string Id => FishAudioTtsEngine.ProviderId;
        public bool IsAvailable => true;
        public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default) => Task.FromResult(new TtsAvailability(true, "ready"));
        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([]);
        public async Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending.GetOrAdd(text, _ => new()).Enqueue(completion);
            _calls.AddOrUpdate(text, 1, (_, count) => count + 1);
            using var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
            if (!await completion.Task) return TtsResult.Failure("simulated failure");
            var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".mp3");
            await File.WriteAllBytesAsync(file, [1, 2, 3], cancellationToken);
            return TtsResult.Success(file);
        }
        public int Calls(string text) => _calls.GetValueOrDefault(text);
        public Task Started(string text) => WaitForCalls(text, 1);
        public async Task WaitForCalls(string text, int count)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (Calls(text) < count) await Task.Delay(10, timeout.Token);
        }
        public void Complete(string text) => Finish(text, true);
        public void Fail(string text) => Finish(text, false);
        private void Finish(string text, bool success)
        {
            while (_pending[text].TryDequeue(out var completion))
                if (completion.TrySetResult(success)) return;
            throw new InvalidOperationException("No pending request");
        }
        public void Dispose() { }
    }
}
