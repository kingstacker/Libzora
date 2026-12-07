using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class TtsAudioCacheSystemTests
{
    [Fact]
    public void CacheKeyReflectsServerParametersLanguageAndFormatButIgnoresLocalSpeed()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"libzora-cache-key-{Guid.NewGuid():N}");
        var cache = new TtsCacheManager(dir);

        var baseline = new TtsOptions
        {
            Provider = "fish-audio",
            Model = "s3-pro-free",
            Voice = "voice-a",
            Language = "zh-CN",
            AudioFormat = "mp3",
            SampleRate = 24000,
            RatePercent = 25,
            PitchHz = 5,
            VolumePercent = 0,
            SpeedHandledLocally = false,
            LocalPlaybackSpeed = 1.0,
        };

        var baselineKey = cache.GetCacheKey("Hello world.", baseline);

        // Changing text, provider, model, voice, language, server voice params, or format MUST change key
        Assert.NotEqual(baselineKey, cache.GetCacheKey("Hello world!", baseline));
        Assert.NotEqual(baselineKey, cache.GetCacheKey("Hello world.", baseline with { Provider = "edge-tts" }));
        Assert.NotEqual(baselineKey, cache.GetCacheKey("Hello world.", baseline with { Model = "s3-pro" }));
        // Removed or unknown historical values normalize to the explicit
        // original model, so they intentionally share its cache entry.
        Assert.Equal(baselineKey, cache.GetCacheKey("Hello world.", baseline with { Model = "s1" }));
        Assert.Equal(baselineKey, cache.GetCacheKey("Hello world.", baseline with { Model = "s2-pro" }));
        Assert.Equal(baselineKey, cache.GetCacheKey("Hello world.", baseline with { Model = "not-a-model" }));
        Assert.NotEqual(baselineKey, cache.GetCacheKey("Hello world.", baseline with { Voice = "voice-b" }));
        Assert.NotEqual(baselineKey, cache.GetCacheKey("Hello world.", baseline with { Language = "en-US" }));
        Assert.NotEqual(baselineKey, cache.GetCacheKey("Hello world.", baseline with { PitchHz = 10 }));
        Assert.NotEqual(baselineKey, cache.GetCacheKey("Hello world.", baseline with { VolumePercent = 20 }));
        Assert.NotEqual(baselineKey, cache.GetCacheKey("Hello world.", baseline with { AudioFormat = "wav" }));
        Assert.NotEqual(baselineKey, cache.GetCacheKey("Hello world.", baseline with { RatePercent = 50 }));

        // When speed is handled at playback layer, changing RatePercent / LocalPlaybackSpeed must hit same cache key
        var localSlow = baseline with { SpeedHandledLocally = true, RatePercent = -20, LocalPlaybackSpeed = 0.8 };
        var localFast = baseline with { SpeedHandledLocally = true, RatePercent = 75, LocalPlaybackSpeed = 1.75 };
        Assert.Equal(cache.GetCacheKey("Hello world.", localSlow), cache.GetCacheKey("Hello world.", localFast));
    }

    [Fact]
    public async Task MetadataIsPersistedSeparatelyInSqliteAndAtomicWriteRejectsFailures()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"libzora-cache-meta-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var cache = new TtsCacheManager(dir);
            var options = new TtsOptions { Provider = "edge-tts", Model = "m1", Voice = "en-US-AriaNeural", Language = "en-US", AudioFormat = "mp3" };
            var tempSource = Path.Combine(dir, "src.mp3");
            await File.WriteAllBytesAsync(tempSource, new byte[256]);

            var cachedPath = await cache.WriteAsync("bookA", "chap1", "Hello world.", options, tempSource);
            Assert.True(File.Exists(cachedPath));
            Assert.True(File.Exists(cache.MetadataDatabasePath));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp-*", SearchOption.AllDirectories));

            var meta = await cache.TryGetMetadataAsync("bookA", "chap1", "Hello world.", options);
            Assert.NotNull(meta);
            Assert.Equal("bookA", meta.BookKey);
            Assert.Equal("chap1", meta.ChapterKey);
            Assert.Equal(12, meta.TextLength);
            Assert.Equal(256, meta.FileSize);
            Assert.Equal(TtsCacheEntryStatus.Ready, meta.Status);
            Assert.Equal("en-US", meta.Language);
            Assert.False(string.IsNullOrWhiteSpace(meta.RelativePath));

            // Empty file cannot become valid cache
            var emptySource = Path.Combine(dir, "empty.mp3");
            await File.WriteAllBytesAsync(emptySource, []);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                cache.WriteAsync("bookA", "chap1", "Empty.", options, emptySource));
            Assert.Null(await cache.FindAsync("bookA", "chap1", "Empty.", options));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp-*", SearchOption.AllDirectories));

            // External file deletion cleans stale cache hit
            File.Delete(cachedPath);
            Assert.Null(await cache.FindAsync("bookA", "chap1", "Hello world.", options));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SmartChunkingRespectsLanguageBudgetsProviderCapParagraphsAndDeterminism()
    {
        var cjkParagraphs = string.Join("\n", Enumerable.Range(0, 12)
            .Select(i => new string('汉', 95) + $"{i}。"));
        var cjkChunks = TtsTextSegmenter.SplitSmartChunks(cjkParagraphs, "zh-CN", providerMaxCharacters: 1000);
        Assert.True(cjkChunks.Count >= 2);
        Assert.All(cjkChunks, chunk => Assert.InRange(chunk.Text.Length, 90, 600));
        // Deterministic repeat call
        Assert.Equal(cjkChunks, TtsTextSegmenter.SplitSmartChunks(cjkParagraphs, "zh-CN", providerMaxCharacters: 1000));

        var english = string.Join(" ", Enumerable.Range(0, 40)
            .Select(i => $"Sentence number {i} contains enough characters for a realistic English narrative."));
        var enChunks = TtsTextSegmenter.SplitSmartChunks(english, "en-US", providerMaxCharacters: 1200);
        Assert.True(enChunks.Count >= 3);
        Assert.All(enChunks.Take(enChunks.Count - 1), chunk => Assert.InRange(chunk.Text.Length, 500, 1000));
        Assert.InRange(enChunks[^1].Text.Length, 1, 1000);

        // Provider ceiling lower than 500 dynamically tightens English chunks
        var cappedChunks = TtsTextSegmenter.SplitSmartChunks(english, "en-US", providerMaxCharacters: 300);
        Assert.All(cappedChunks, chunk => Assert.True(chunk.Text.Length <= 300));
    }

    [Fact]
    public async Task CapacityDefaultsTo2GbAndLruSkipsPinnedPlayingAudioAndCleansBook()
    {
        Assert.Equal(2L * 1024 * 1024 * 1024, TtsCacheManager.DefaultMaximumBytes);

        var dir = Path.Combine(Path.GetTempPath(), $"libzora-cache-lru-{Guid.NewGuid():N}");
        var srcDir = Path.Combine(dir, "src");
        var cacheDir = Path.Combine(dir, "cache");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(cacheDir);
        try
        {
            var cache = new TtsCacheManager(cacheDir, maximumBytes: 250);
            var options = new TtsOptions();

            async Task<string> Put(string book, string text, int size)
            {
                var tmp = Path.Combine(srcDir, Guid.NewGuid().ToString("N") + ".mp3");
                await File.WriteAllBytesAsync(tmp, new byte[size]);
                return await cache.WriteAsync(book, "ch", text, options, tmp);
            }

            var path1 = await Put("book1", "seg1", 100);
            var path2 = await Put("book1", "seg2", 100);

            // Pin seg1 (oldest) so it is protected as active playing audio
            using (cache.PinFile(path1))
            {
                // Touch seg2 then add seg3 (100 bytes -> total 300 > 250): must evict seg2, NEVER pinned seg1
                await cache.FindAsync("book1", "ch", "seg2", options);
                var path3 = await Put("book2", "seg3", 100);

                Assert.True(File.Exists(path1));
                Assert.False(File.Exists(path2));
                Assert.True(File.Exists(path3));
            }

            // Book cleanup removes only book1, preserves book2
            await cache.DeleteBookAsync("book1");
            Assert.False(File.Exists(path1));
            Assert.NotNull(await cache.FindAsync("book2", "ch", "seg3", options));

            // Checkpoint survives ClearAllAsync
            await cache.SavePlaybackCheckpointAsync(new TtsPlaybackCheckpoint("book2", "ch", 42, 3, DateTimeOffset.UtcNow));
            await cache.ClearAllAsync();
            Assert.Equal(0, (await cache.GetStatisticsAsync()).TotalBytes);
            var checkpoint = await cache.GetPlaybackCheckpointAsync("book2");
            Assert.NotNull(checkpoint);
            Assert.Equal(42, checkpoint.TextOffset);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task QueueDeduplicatesLimitsConcurrencyRetriesTransientFailuresAndPersistsMetrics()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"libzora-cache-queue-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var cache = new TtsCacheManager(dir);
            var network = new FakeNetworkMonitor { IsOnline = true };
            var delays = new List<TimeSpan>();
            var engine = new DiagnosticEngine();
            using var queue = new TtsPlaybackQueue(
                engine,
                cache,
                maxConcurrentGenerations: 2,
                networkMonitor: network,
                retryPolicy: new TtsRetryPolicy(MaxAttempts: 3, InitialDelay: TimeSpan.FromMilliseconds(10)),
                delay: (d, _) => { delays.Add(d); return Task.CompletedTask; });

            var options = new TtsOptions { Language = "en-US" };
            TtsQueueItem Item(string text) => new("book", "ch1", new TtsTextSegment(0, text.Length, text), options);

            // 1. Concurrent identical cache key requests are deduplicated into 1 synthesis call + 1 request metric
            var req1 = queue.GetOrCreateForPlaybackAsync(Item("Same text."));
            var req2 = queue.GetOrCreateForPlaybackAsync(Item("Same text."));
            var results = await Task.WhenAll(req1, req2);
            Assert.True(results[0].IsSuccess);
            Assert.True(results[1].IsSuccess);
            Assert.Equal(1, engine.CountCalls("Same text."));

            // 2. Subsequent call hits local cache with 0 engine calls
            var hit = await queue.GetOrCreateForPlaybackAsync(Item("Same text."));
            Assert.True(hit.FromCache);
            Assert.Equal(1, engine.CountCalls("Same text."));

            // 3. Concurrency never exceeds 2 across slow generations
            engine.GateDelay = TimeSpan.FromMilliseconds(60);
            await Task.WhenAll(
                queue.GetOrCreateAsync(Item("Concur 1")),
                queue.GetOrCreateAsync(Item("Concur 2")),
                queue.GetOrCreateAsync(Item("Concur 3")),
                queue.GetOrCreateAsync(Item("Concur 4")));
            Assert.InRange(engine.MaxObservedConcurrency, 1, 2);
            engine.GateDelay = TimeSpan.Zero;

            // 4. Transient retry with exponential backoff (10ms, 20ms) then success
            engine.TransientFailuresRemaining["Flaky."] = 2;
            var recovered = await queue.GetOrCreateForPlaybackAsync(Item("Flaky."));
            Assert.True(recovered.IsSuccess);
            Assert.Equal([TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20)], delays);

            // 5. Permanent failure fails immediately without backoff retries and records DownloadFailures
            delays.Clear();
            engine.PermanentFailures.Add("Broken.");
            var failed = await queue.GetOrCreateForPlaybackAsync(Item("Broken."));
            Assert.False(failed.IsSuccess);
            Assert.Empty(delays);

            // 6. Fast-forward CancelPrefetch(countAsUserSeek: true) increments CancelledBySeek
            engine.BlockPrefetch.Add("Prefetch block.");
            queue.Prefetch([Item("Prefetch block.")]);
            await engine.PrefetchEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var cancelledCount = queue.CancelPrefetch(countAsUserSeek: true);
            Assert.True(cancelledCount >= 1);
            await queue.StopAsync();

            // 7. Offline blocks uncached remote requests while still serving local cache
            await queue.BeginSessionAsync();
            network.IsOnline = false;
            var cachedWhileOffline = await queue.GetOrCreateForPlaybackAsync(Item("Same text."));
            Assert.True(cachedWhileOffline.IsSuccess);
            var blockedOffline = await queue.GetOrCreateForPlaybackAsync(Item("Uncached offline."));
            Assert.False(blockedOffline.IsSuccess);
            Assert.True(blockedOffline.IsTransientFailure);
            Assert.Equal(0, engine.CountCalls("Uncached offline."));

            // 8. Re-instantiating TtsCacheManager preserves all persisted SQLite metrics
            var reloadedCache = new TtsCacheManager(dir);
            var metrics = await reloadedCache.GetMetricsAsync();
            Assert.True(metrics.TotalRequests >= 4);
            Assert.True(metrics.CacheHits >= 2);
            Assert.True(metrics.CacheHitRate > 0);
            Assert.True(metrics.TotalGeneratedCharacters > 0);
            Assert.True(metrics.CacheTotalBytes > 0);
            Assert.True(metrics.CacheFileCount > 0);
            Assert.True(metrics.DownloadFailures >= 1);
            Assert.True(metrics.CancelledBySeek >= 1);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class FakeNetworkMonitor : ITtsNetworkMonitor
    {
        private bool _isOnline = true;
        public bool IsOnline
        {
            get => _isOnline;
            set
            {
                _isOnline = value;
                NetworkAvailabilityChanged?.Invoke(value);
            }
        }
        public event Action<bool>? NetworkAvailabilityChanged;
    }

    private sealed class DiagnosticEngine : ITtsEngine, ITtsEngineCapabilities
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, int> _calls = new(StringComparer.Ordinal);
        private int _active;
        public int MaxObservedConcurrency { get; private set; }
        public TimeSpan GateDelay { get; set; }
        public Dictionary<string, int> TransientFailuresRemaining { get; } = new(StringComparer.Ordinal);
        public HashSet<string> PermanentFailures { get; } = new(StringComparer.Ordinal);
        public HashSet<string> BlockPrefetch { get; } = new(StringComparer.Ordinal);
        public TaskCompletionSource PrefetchEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Id => "diag-online";
        public bool IsAvailable => true;
        public bool SupportsSsml => false;
        public int MaxCharactersPerRequest => 800;
        public bool IsNetworkEngine => true;
        public TtsEnginePausePolicy PausePolicy => TtsEnginePausePolicy.None;

        public int CountCalls(string text)
        {
            lock (_gate) return _calls.GetValueOrDefault(text);
        }

        public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new TtsAvailability(true, "OK"));
        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([]);

        public async Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        {
            var current = Interlocked.Increment(ref _active);
            lock (_gate)
            {
                _calls[text] = _calls.GetValueOrDefault(text) + 1;
                if (current > MaxObservedConcurrency) MaxObservedConcurrency = current;
            }
            try
            {
                if (BlockPrefetch.Contains(text))
                {
                    PrefetchEntered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                if (GateDelay > TimeSpan.Zero)
                    await Task.Delay(GateDelay, cancellationToken);

                lock (_gate)
                {
                    if (TransientFailuresRemaining.TryGetValue(text, out var rem) && rem > 0)
                    {
                        TransientFailuresRemaining[text] = rem - 1;
                        return TtsResult.TransientFailure("Temporary 503");
                    }
                    if (PermanentFailures.Contains(text))
                        return TtsResult.Failure("Permanent 400");
                }

                var path = Path.Combine(Path.GetTempPath(), $"libzora-diag-{Guid.NewGuid():N}.mp3");
                await File.WriteAllBytesAsync(path, new byte[64], cancellationToken);
                return TtsResult.Success(path, "mp3");
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public void Dispose() { }
    }
}
