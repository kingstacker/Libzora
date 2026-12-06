using System.Collections.Concurrent;
using System.Diagnostics;
using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>
/// Generates at most two audio files at once and de-duplicates requests for
/// the same chapter/text/options tuple. Prefetch failures are deliberately
/// isolated; the item is retried if it later becomes the current item.
/// </summary>
public sealed class TtsPlaybackQueue : IDisposable
{
    private static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(2);
    private readonly ITtsEngine _engine;
    private readonly TtsCacheManager _cache;
    private readonly int _maxConcurrentGenerations;
    private SemaphoreSlim _generationSlots;
    private readonly ConcurrentDictionary<
        string,
        Lazy<Task<TtsResult>>> _inflight = new(StringComparer.Ordinal);
    private readonly HashSet<Task<TtsResult>> _activeTasks = [];
    private readonly HashSet<Lazy<Task<TtsResult>>> _speculative = [];
    private readonly Dictionary<string, long> _prefetchRetryAfter = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private CancellationTokenSource _sessionCancellation = new();
    private CancellationTokenSource _prefetchCancellation = new();
    private bool _disposed;

    public TtsPlaybackQueue(
        ITtsEngine engine,
        TtsCacheManager cache,
        int maxConcurrentGenerations = 2)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _maxConcurrentGenerations = Math.Clamp(maxConcurrentGenerations, 1, 2);
        _generationSlots = new SemaphoreSlim(_maxConcurrentGenerations);
    }

    public CancellationToken SessionToken
    {
        get
        {
            lock (_gate) return _sessionCancellation.Token;
        }
    }

    /// <summary>
    /// Cancels all pending work from the previous run and starts a fresh
    /// session. Completed cache files are never removed.
    /// </summary>
    public Task<CancellationToken> BeginSessionAsync(
        CancellationToken cancellationToken = default)
        => BeginSessionAsync(DefaultStopTimeout, cancellationToken);

    public async Task<CancellationToken> BeginSessionAsync(
        TimeSpan stopTimeout,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await StopAsync(stopTimeout).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _sessionCancellation = new CancellationTokenSource();
            return _sessionCancellation.Token;
        }
    }

    public Task<TtsResult> GetOrCreateAsync(
        TtsQueueItem item,
        CancellationToken cancellationToken = default)
        => GetOrCreateCore(item, cancellationToken, out _);

    /// <summary>Adopt pending speculative work, retrying if that work failed or was canceled.</summary>
    public async Task<TtsResult> GetOrCreateForPlaybackAsync(
        TtsQueueItem item,
        CancellationToken cancellationToken = default)
    {
        PrioritizeMissingPlayback(item);
        var task = GetOrCreateCore(item, cancellationToken, out var shared);
        try
        {
            var result = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!shared || result.IsSuccess) return result;
        }
        catch (OperationCanceledException) when (shared && !cancellationToken.IsCancellationRequested)
        {
            // The speculative request was canceled before the player adopted it.
        }

        cancellationToken.ThrowIfCancellationRequested();
        PrioritizeMissingPlayback(item);
        return await GetOrCreateCore(item, cancellationToken, out _).ConfigureAwait(false);
    }

    private void PrioritizeMissingPlayback(TtsQueueItem item)
    {
        if (_engine.Id != FishAudioTtsEngine.ProviderId || TryGetCachedPath(item) is not null) return;
        var key = _cache.GetCachePath(item.BookKey, item.ChapterKey, item.Segment.Text,
            TtsOptions.Normalize(item.Options));
        bool shouldCancel;
        lock (_gate)
        {
            shouldCancel = !_disposed
                && (!_inflight.TryGetValue(key, out var pending)
                    || pending.IsValueCreated && pending.Value.IsCompleted)
                && TryGetCachedPath(item) is null
                && _speculative.Count > 0;
        }
        // An absent/failed current item must not wait behind the long window.
        // Ready files survive and the playback loop refills after the current
        // request enters the queue. Normal adoption never cancels look-ahead.
        if (shouldCancel) CancelPrefetch();
    }

    private Task<TtsResult> GetOrCreateCore(
        TtsQueueItem item, CancellationToken cancellationToken, out bool shared,
        bool speculative = false)
    {
        ArgumentNullException.ThrowIfNull(item);
        var options = TtsOptions.Normalize(item.Options);
        var cachePath = _cache.GetCachePath(
            item.BookKey,
            item.ChapterKey,
            item.Segment.Text,
            options);
        var token = cancellationToken == default
            ? SessionToken
            : cancellationToken;
        var lazy = new Lazy<Task<TtsResult>>(
            () => GenerateAsync(item with { Options = options }, token, speculative),
            LazyThreadSafetyMode.ExecutionAndPublication);
        Lazy<Task<TtsResult>> actual;
        Task<TtsResult> task;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // A caller can resume before the asynchronous cleanup continuation.
            // Only pending generations may be shared; completed requests must
            // check the cache again instead of returning the original result.
            if (_inflight.TryGetValue(cachePath, out var previous)
                && previous.IsValueCreated && previous.Value.IsCompleted)
            {
                RemoveIfCurrent(cachePath, previous);
            }
            actual = _inflight.GetOrAdd(cachePath, lazy);
            shared = !ReferenceEquals(actual, lazy);
            if (!shared && speculative) _speculative.Add(actual);
            task = actual.Value;
            _activeTasks.Add(task);
        }
        _ = RemoveWhenCompleteAsync(cachePath, actual, task);
        return task;
    }

    /// <summary>
    /// Starts later requests without making the caller wait. Exceptions and
    /// cancellations are observed so prefetch never becomes an unhandled task.
    /// </summary>
    public void Prefetch(
        IEnumerable<TtsQueueItem> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        CancellationToken prefetchToken;
        lock (_gate)
        {
            if (_disposed) return;
            prefetchToken = _prefetchCancellation.Token;
        }
        foreach (var item in items)
            _ = ObservePrefetchAsync(item, cancellationToken, prefetchToken);
    }

    private async Task ObservePrefetchAsync(TtsQueueItem item, CancellationToken sessionToken, CancellationToken prefetchToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, prefetchToken);
        var key = _cache.GetCachePath(item.BookKey, item.ChapterKey,
            item.Segment.Text, TtsOptions.Normalize(item.Options));
        try
        {
            Task<TtsResult> task;
            lock (_gate)
            {
                if (_disposed || linked.IsCancellationRequested
                    || prefetchToken != _prefetchCancellation.Token) return;
                if (_prefetchRetryAfter.TryGetValue(key, out var retryAfter)
                    && Stopwatch.GetTimestamp() < retryAfter) return;
                task = GetOrCreateCore(item, linked.Token, out _, speculative: true);
            }
            var result = await task.ConfigureAwait(false);
            lock (_gate)
            {
                if (_disposed || linked.IsCancellationRequested) return;
                if (result.IsSuccess) _prefetchRetryAfter.Remove(key);
                else if (_engine.Id == FishAudioTtsEngine.ProviderId)
                    _prefetchRetryAfter[key] = Stopwatch.GetTimestamp() + 2 * Stopwatch.Frequency;
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Cancel speculative work without interrupting the current playback session.</summary>
    public void CancelPrefetch()
    {
        CancellationTokenSource previous;
        lock (_gate)
        {
            if (_disposed) return;
            previous = _prefetchCancellation;
            _prefetchCancellation = new CancellationTokenSource();
            // A rapid resume must start fresh requests instead of adopting
            // speculative tasks that are still unwinding cancellation.
            foreach (var pair in _inflight)
                if (_speculative.Contains(pair.Value)) RemoveIfCurrent(pair.Key, pair.Value);
            _speculative.Clear();
            _prefetchRetryAfter.Clear();
        }
        previous.Cancel();
        previous.Dispose();
    }

    /// <summary>Token for speculative work, including asynchronous chapter lookup.</summary>
    public CancellationToken PrefetchToken
    {
        get { lock (_gate) return _prefetchCancellation.Token; }
    }

    /// <summary>Observe existing work without starting or retrying synthesis.</summary>
    public Task<TtsResult>? GetPendingTask(TtsQueueItem item)
    {
        var key = _cache.GetCachePath(item.BookKey, item.ChapterKey,
            item.Segment.Text, TtsOptions.Normalize(item.Options));
        lock (_gate)
            return !_disposed && _inflight.TryGetValue(key, out var pending)
                && pending.IsValueCreated ? pending.Value : null;
    }

    /// <summary>Returns the cached file path if already persisted and non-empty.</summary>
    public string? TryGetCachedPath(TtsQueueItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var options = TtsOptions.Normalize(item.Options);
        var cachePath = _cache.GetCachePath(
            item.BookKey,
            item.ChapterKey,
            item.Segment.Text,
            options);
        try
        {
            var info = new FileInfo(cachePath);
            return info.Exists && info.Length > 0 ? cachePath : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Cheap probe for a remote engine's look-ahead buffer: true when the
    /// segment is already in the cache or a request for it is pending.
    /// </summary>
    public bool IsBufferedOrPending(TtsQueueItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var options = TtsOptions.Normalize(item.Options);
        var cachePath = _cache.GetCachePath(
            item.BookKey,
            item.ChapterKey,
            item.Segment.Text,
            options);
        lock (_gate)
        {
            if (_disposed) return false;
            if (_inflight.ContainsKey(cachePath)) return true;
        }
        try
        {
            var info = new FileInfo(cachePath);
            return info.Exists && info.Length > 0;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<TtsResult> GenerateAsync(
        TtsQueueItem item,
        CancellationToken cancellationToken,
        bool speculative)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, SessionToken);
        cancellationToken = linked.Token;
        var generationSlots = Volatile.Read(ref _generationSlots);
        var acquired = false;
        string? temporaryPath = null;
        try
        {
            // Ready audio must not wait behind synthesis/backoff occupying both
            // slots. Recheck after acquiring in case another request filled it.
            if (await ReadCachedAsync(item, cancellationToken).ConfigureAwait(false) is { } cached)
                return cached;
            // Fish owns its HTTP concurrency limit and releases that slot while
            // backing off. Do not add a second slot around the whole retry loop,
            // which would prevent later ready requests from using the network.
            if (_engine is not FishAudioTtsEngine || _maxConcurrentGenerations < 2)
            {
                await generationSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired = true;
            }
            if (await ReadCachedAsync(item, cancellationToken).ConfigureAwait(false) is { } filled)
                return filled;

            var generated = await (speculative && _engine is FishAudioTtsEngine fish
                    ? fish.SynthesizePrefetchAsync(item.Segment.Text, item.Options, cancellationToken)
                    : _engine.SynthesizeAsync(item.Segment.Text, item.Options, cancellationToken))
                .ConfigureAwait(false);
            temporaryPath = generated.AudioPath;
            if (!generated.IsSuccess)
            {
                return generated;
            }

            if (string.IsNullOrWhiteSpace(generated.AudioPath))
                return TtsResult.Failure("TTS 引擎没有返回音频文件。");

            var cachedPath = await _cache.WriteAsync(
                    item.BookKey,
                    item.ChapterKey,
                    item.Segment.Text,
                    item.Options,
                    generated.AudioPath,
                    cancellationToken)
                .ConfigureAwait(false);
            await _cache.WriteTimingAsync(
                    cachedPath,
                    generated.AudioPath,
                    generated.TimingMarkers,
                    generated.WordTimingMarkers,
                    cancellationToken)
                .ConfigureAwait(false);
            return TtsResult.Success(
                cachedPath,
                string.IsNullOrWhiteSpace(generated.Format)
                    ? "mp3"
                    : generated.Format,
                fromCache: false) with
            {
                TimingMarkers = generated.TimingMarkers,
                WordTimingMarkers = generated.WordTimingMarkers
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return TtsResult.Failure($"TTS 音频生成失败：{exception.Message}");
        }
        finally
        {
            _cache.DeleteTemporaryFile(temporaryPath);
            if (acquired)
            {
                try { generationSlots.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task<TtsResult?> ReadCachedAsync(TtsQueueItem item, CancellationToken token)
    {
        var path = await _cache.FindAsync(item.BookKey, item.ChapterKey,
            item.Segment.Text, item.Options, token).ConfigureAwait(false);
        if (path is null) return null;
        var timing = await _cache.ReadTimingDataAsync(path, token).ConfigureAwait(false);
        return TtsResult.Success(path, item.Options.AudioFormat, fromCache: true) with
        {
            TimingMarkers = timing.SentenceMarkers,
            WordTimingMarkers = timing.WordMarkers
        };
    }

    public Task StopAsync() => StopAsync(DefaultStopTimeout);

    public async Task StopAsync(TimeSpan timeout)
    {
        ValidateTimeout(timeout);
        var startedAt = Stopwatch.GetTimestamp();
        CancellationTokenSource cancellation;
        KeyValuePair<string, Lazy<Task<TtsResult>>>[] pending;
        lock (_gate)
        {
            cancellation = _sessionCancellation;
            pending = _inflight
                .ToArray();
        }
        try { cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
        CancelPrefetch();

        var tasks = pending
            .Select(pair => pair.Value.Value)
            .ToArray();

        var tasksCompleted = true;
        if (tasks.Length > 0)
        {
            try
            {
                var remaining = RemainingTimeout(timeout, startedAt);
                if (remaining <= TimeSpan.Zero)
                {
                    tasksCompleted = false;
                }
                else
                {
                    await Task.WhenAll(tasks)
                        .WaitAsync(remaining)
                        .ConfigureAwait(false);
                }
            }
            catch (TimeoutException)
            {
                tasksCompleted = false;
            }
            catch (OperationCanceledException) { }
            catch
            {
                // Individual generation errors are returned as TtsResult. This
                // catch only covers a provider/task that violated that contract.
            }
        }

        // Detach this session even if a provider ignores cancellation. New
        // sessions must not inherit a permanently pending cache entry.
        foreach (var pair in pending)
            RemoveIfCurrent(pair.Key, pair.Value);

        if (!tasksCompleted)
        {
            // A provider that ignores cancellation may keep its old generation
            // slot forever. Give the next session a fresh pair of slots while
            // the abandoned task is allowed to unwind on its own.
            lock (_gate)
            {
                if (!_disposed)
                {
                    Volatile.Write(
                        ref _generationSlots,
                        new SemaphoreSlim(_maxConcurrentGenerations));
                }
            }
            // In-flight providers still hold this semaphore until they return.
            // Let it become collectible with those tasks instead of disposing
            // a synchronization primitive they may release later.
        }
    }

    private async Task RemoveWhenCompleteAsync(
        string key,
        Lazy<Task<TtsResult>> lazy,
        Task<TtsResult> task)
    {
        try
        {
            await ObserveAsync(task).ConfigureAwait(false);
        }
        finally
        {
            RemoveIfCurrent(key, lazy);
            lock (_gate)
            {
                _activeTasks.Remove(task);
                _speculative.Remove(lazy);
            }
        }
    }

    private bool RemoveIfCurrent(string key, Lazy<Task<TtsResult>> lazy)
        => ((ICollection<KeyValuePair<string, Lazy<Task<TtsResult>>>>)_inflight)
            .Remove(new KeyValuePair<string, Lazy<Task<TtsResult>>>(key, lazy));

    private static async Task ObserveAsync(Task<TtsResult> task)
    {
        try { await task.ConfigureAwait(false); }
        catch
        {
        }
    }

    /// <summary>
    /// Observes every generation that was active when the queue was disposed.
    /// A provider that ignores cancellation may delay this indefinitely; in
    /// that case its owner must remain alive rather than being disposed under it.
    /// </summary>
    public async Task WaitForIdleAsync()
    {
        Task<TtsResult>[] tasks;
        lock (_gate) tasks = _activeTasks.ToArray();
        if (tasks.Length == 0) return;

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static TimeSpan RemainingTimeout(
        TimeSpan timeout,
        long startedAt)
    {
        if (timeout == Timeout.InfiniteTimeSpan)
            return Timeout.InfiniteTimeSpan;

        var remaining = timeout - Stopwatch.GetElapsedTime(startedAt);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private static void ValidateTimeout(TimeSpan timeout)
    {
        if (timeout != Timeout.InfiniteTimeSpan && timeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    public void Dispose()
    {
        CancellationTokenSource cancellation;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            cancellation = _sessionCancellation;
        }

        try { cancellation.Cancel(); }
        catch (ObjectDisposedException) { }

        // Semaphores and cancellation tokens remain alive until active
        // generations have observed the cancellation. They are managed objects
        // and can be reclaimed with the queue if a provider never returns.
    }
}
