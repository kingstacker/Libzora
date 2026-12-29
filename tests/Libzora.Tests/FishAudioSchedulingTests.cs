using System.Net;
using System.Text;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class FishAudioSchedulingTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LongLookAheadRespectsFishConcurrencyLimit(int limit)
    {
        var root = TestHelpers.CreateTempDirectory();
        var firstRequestsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        using var client = new HttpClient(new Handler(async _ =>
        {
            if (Interlocked.Increment(ref started) == limit) firstRequestsStarted.TrySetResult();
            await release.Task;
            return AudioResponse();
        }));
        using var engine = new FishAudioTtsEngine(() => "test-only-placeholder", client);
        using var queue = new TtsPlaybackQueue(engine, new TtsCacheManager(root), limit);
        try
        {
            queue.Prefetch(Enumerable.Range(0, 5).Select(i => Item($"第{i}段。")));
            await firstRequestsStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(100);
            Assert.Equal(limit, Volatile.Read(ref started));
            release.TrySetResult();
            await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(5, Volatile.Read(ref started));
        }
        finally
        {
            release.TrySetResult();
            await queue.StopAsync();
            TestHelpers.TryDelete(root);
        }
    }

    [Fact]
    public async Task RateLimitedPrefetchReleasesSlotsForLaterAudioInsteadOfSleepingInTheQueue()
    {
        var root = TestHelpers.CreateTempDirectory();
        var laterStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delays = 0;
        using var client = new HttpClient(new Handler(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            if (body.RootElement.GetProperty("text").GetString() != "后续段。")
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            laterStarted.TrySetResult();
            return AudioResponse();
        }));
        using var engine = new FishAudioTtsEngine(() => "test-only-placeholder", client,
            delay: async (_, token) =>
            {
                Interlocked.Increment(ref delays);
                await Task.Delay(Timeout.Infinite, token);
            });
        using var queue = new TtsPlaybackQueue(engine, new TtsCacheManager(root));
        try
        {
            queue.Prefetch([Item("第一段。"), Item("第二段。"), Item("后续段。")]);
            await laterStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, Volatile.Read(ref delays));
            var result = await queue.GetOrCreateForPlaybackAsync(Item("后续段。"));
            Assert.True(result.IsSuccess);
        }
        finally
        {
            await queue.StopAsync();
            TestHelpers.TryDelete(root);
        }
    }

    [Fact]
    public async Task ForegroundRateLimitBackoffDoesNotHoldHttpSlots()
    {
        var laterStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sleeping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delays = 0;
        using var cancellation = new CancellationTokenSource();
        using var client = new HttpClient(new Handler(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            if (body.RootElement.GetProperty("text").GetString() != "已就绪段。")
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            laterStarted.TrySetResult();
            return AudioResponse();
        }));
        using var engine = new FishAudioTtsEngine(() => "test-only-placeholder", client,
            delay: async (_, token) =>
            {
                if (Interlocked.Increment(ref delays) == 2) sleeping.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            });
        var root = TestHelpers.CreateTempDirectory();
        using var queue = new TtsPlaybackQueue(engine, new TtsCacheManager(root));
        var first = queue.GetOrCreateForPlaybackAsync(Item("第一段。"), cancellation.Token);
        var second = queue.GetOrCreateForPlaybackAsync(Item("第二段。"), cancellation.Token);
        try
        {
            await sleeping.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var later = queue.GetOrCreateForPlaybackAsync(Item("已就绪段。"), cancellation.Token);
            await laterStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var result = await later;
            Assert.True(result.IsSuccess);
        }
        finally
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
            await queue.StopAsync();
            TestHelpers.TryDelete(root);
        }
    }

    [Fact]
    public async Task DownloadYieldsToPlaybackAndSharesWorkAcrossPlaybackSessions()
    {
        var root = TestHelpers.CreateTempDirectory();
        var foreground = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var background = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var downloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        using var client = new HttpClient(new Handler(async _ =>
        {
            var gate = Interlocked.Increment(ref requests) == 1 ? foreground : background;
            if (gate == background) downloadStarted.TrySetResult();
            await gate.Task;
            return AudioResponse();
        }));
        using var engine = new FishAudioTtsEngine(() => "test-only-placeholder", client);
        using var queue = new TtsPlaybackQueue(engine, new TtsCacheManager(root));
        using var cancelJob = new CancellationTokenSource();
        try
        {
            var current = queue.GetOrCreateForPlaybackAsync(Item("正在播放。"));
            var next = Item("缓存中的章节。");
            var download = queue.GetOrCreateForOfflineAsync(next, cancelJob.Token);
            Assert.Null(queue.GetPendingTask(next));
            foreground.SetResult();
            Assert.True((await current.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
            await downloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, Volatile.Read(ref requests));

            // A new session must neither drain nor cancel the download. The
            // foreground adopts it, so canceling the job must not resend text.
            await queue.BeginSessionAsync().WaitAsync(TimeSpan.FromSeconds(1));
            var playback = queue.GetOrCreateForPlaybackAsync(next);
            cancelJob.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(playback.IsCompleted);
            background.SetResult();
            Assert.True((await playback.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
            Assert.Equal(2, Volatile.Read(ref requests));
        }
        finally
        {
            foreground.TrySetResult();
            background.TrySetResult();
            cancelJob.Cancel();
            await queue.StopAsync();
            TestHelpers.TryDelete(root);
        }
    }

    [Fact]
    public async Task CancelingDownloadWaitingOnPrefetchDoesNotCancelOrDuplicateIt()
    {
        var root = TestHelpers.CreateTempDirectory();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        using var client = new HttpClient(new Handler(async _ =>
        {
            Interlocked.Increment(ref requests);
            await release.Task;
            return AudioResponse();
        }));
        using var engine = new FishAudioTtsEngine(() => "test-only-placeholder", client);
        using var queue = new TtsPlaybackQueue(engine, new TtsCacheManager(root));
        using var cancelJob = new CancellationTokenSource();
        try
        {
            var item = Item("同一段预读和缓存。");
            queue.Prefetch([item]);
            var pending = queue.GetPendingTask(item);
            Assert.NotNull(pending);
            var download = queue.GetOrCreateForOfflineAsync(item, cancelJob.Token);
            cancelJob.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(2)));
            release.SetResult();
            Assert.True((await pending.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
            Assert.Equal(1, Volatile.Read(ref requests));
        }
        finally
        {
            release.TrySetResult();
            await queue.StopAsync();
            TestHelpers.TryDelete(root);
        }
    }

    private static TtsQueueItem Item(string text) => new("book", "chapter",
        new TtsTextSegment(0, text.Length, text), new TtsOptions { Provider = FishAudioTtsEngine.ProviderId });

    private static HttpResponseMessage AudioResponse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("data: {\"audio_base64\":\"AQID\"}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
    };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request);
    }
}
