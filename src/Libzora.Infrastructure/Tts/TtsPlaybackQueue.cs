using System.Collections.Concurrent;
using System.Diagnostics;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed record TtsRetryPolicy(
    int MaxAttempts = 3,
    TimeSpan InitialDelay = default)
{
    public static TtsRetryPolicy Default { get; } = new(3, TimeSpan.FromMilliseconds(400));

    public TimeSpan EffectiveInitialDelay => InitialDelay <= TimeSpan.Zero
        ? TimeSpan.FromMilliseconds(400)
        : InitialDelay;
}

/// <summary>
/// Generates at most two audio files at once, deduplicates concurrent requests
/// with identical cache keys, respects offline state and transient retry
/// backoff, and isolates speculative prefetch failures from playback.
/// </summary>
public sealed class TtsPlaybackQueue : IDisposable
{
    private static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(2);
    // A single task can serve the offline job and playback. Preserve the latter's
    // failure-result contract without forwarding native paths or SQLite messages.
    private static readonly TtsResult OfflineStorageFailure = TtsResult.Failure("部分缓存音频不可用。");
    private readonly ITtsEngine _engine;
    private readonly TtsCacheManager _cache;
    private readonly ITtsNetworkMonitor? _networkMonitor;
    private readonly TtsRetryPolicy _retryPolicy;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly int _maxConcurrentGenerations;
    private SemaphoreSlim _generationSlots;
    private readonly ConcurrentDictionary<
        string,
        Lazy<Task<TtsResult>>> _inflight = new(StringComparer.Ordinal);
    private readonly HashSet<Task<TtsResult>> _activeTasks = [];
    private readonly HashSet<Lazy<Task<TtsResult>>> _speculative = [];
    private readonly Dictionary<Lazy<Task<TtsResult>>, OfflineRequest> _offline = [];
    private readonly Dictionary<string, long> _prefetchRetryAfter = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private CancellationTokenSource _sessionCancellation = new();
    private CancellationTokenSource _prefetchCancellation = new();
    private bool _disposed;

    // An explicit download can outlive a playback session. Only real playback
    // (not speculative look-ahead) keeps it alive when the user cancels the job.
    private sealed class OfflineRequest
    {
        public readonly CancellationTokenSource Cancellation = new();
        public int Consumers;
    }

    private enum RequestOrigin { New, Shared, Download }

    public TtsPlaybackQueue(
        ITtsEngine engine,
        TtsCacheManager cache,
        int maxConcurrentGenerations = 2,
        ITtsNetworkMonitor? networkMonitor = null,
        TtsRetryPolicy? retryPolicy = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _networkMonitor = networkMonitor;
        _retryPolicy = retryPolicy ?? TtsRetryPolicy.Default;
        _delay = delay ?? Task.Delay;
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
        var task = GetOrCreateCore(item, cancellationToken, out var origin);
        try
        {
            var result = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            // Downloads already use the full retry budget, unlike prefetch.
            if (origin != RequestOrigin.Shared || result.IsSuccess) return result;
        }
        catch (OperationCanceledException) when (origin != RequestOrigin.New && !cancellationToken.IsCancellationRequested)
        {
            // The previous owner canceled before the player adopted it.
        }

        cancellationToken.ThrowIfCancellationRequested();
        PrioritizeMissingPlayback(item);
        return await GetOrCreateCore(item, cancellationToken, out _).ConfigureAwait(false);
    }

    private void PrioritizeMissingPlayback(TtsQueueItem item)
    {
        if (!TtsEngineAdapter.IsNetworkEngine(_engine) || TryGetCachedPath(item) is not null)
            return;

        var key = _cache.GetCachePath(item.BookKey, item.ChapterKey, item.Segment.Text,
            TtsOptions.Normalize(item.Options));
        bool shouldCancel;
        lock (_gate)
        {
            shouldCancel = !_disposed
                && (!_inflight.TryGetValue(key, out var pending)
                    || (pending.IsValueCreated && pending.Value.IsCompleted))
                && TryGetCachedPath(item) is null
                && _speculative.Count > 0;
        }
        if (shouldCancel) CancelPrefetch();
    }

    /// <summary>Drain playback and look-ahead first. Admit just one download
    /// at a time, leaving the second Fish request slot for new playback.</summary>
    public async Task<TtsResult> GetOrCreateForOfflineAsync(TtsQueueItem item, CancellationToken cancellationToken)
    {
        var key = _cache.GetCachePath(item.BookKey, item.ChapterKey, item.Segment.Text,
            TtsOptions.Normalize(item.Options));
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task<TtsResult>? work = null;
            Task? wait = null;
            bool borrowed = false;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                if (_inflight.TryGetValue(key, out var same) && !same.Value.IsCompleted)
                {
                    // A seek or pause may cancel this request. Never propagate
                    // the download's cancellation into playback or prefetch.
                    borrowed = true;
                    work = same.Value.WaitAsync(cancellationToken);
                }
                else
                {
                    var busy = _activeTasks.Where(t => !t.IsCompleted).ToArray();
                    if (busy.Length > 0) wait = Task.WhenAny(busy);
                    else work = GetOrCreateCore(item, cancellationToken, out _, offline: true);
                }
            }
            if (wait is not null)
            {
                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }
            try
            {
                var result = await work!.ConfigureAwait(false);
                if (ReferenceEquals(result, OfflineStorageFailure))
                    throw new IOException(result.ErrorMessage);
                return result;
            }
            catch (OperationCanceledException) when (borrowed && !cancellationToken.IsCancellationRequested) { }
        }
    }

    private async Task<TtsResult> ConsumeOfflineAsync(OfflineRequest request, Task<TtsResult> task, CancellationToken token)
    {
        // Called under _gate; a canceled consumer detaches without interrupting
        // the other one. The last consumer drains the underlying file write.
        request.Consumers++;
        try { return await task.WaitAsync(token).ConfigureAwait(false); }
        finally
        {
            bool cancel;
            lock (_gate) cancel = --request.Consumers == 0 && !task.IsCompleted;
            if (cancel)
            {
                try { request.Cancellation.Cancel(); } catch (ObjectDisposedException) { }
                await ObserveAsync(task).ConfigureAwait(false);
            }
        }
    }

    private Task<TtsResult> GetOrCreateCore(
        TtsQueueItem item,
        CancellationToken cancellationToken,
        out RequestOrigin origin,
        bool speculative = false,
        bool offline = false)
    {
        ArgumentNullException.ThrowIfNull(item);
        var options = TtsOptions.Normalize(item.Options);
        var cachePath = _cache.GetCachePath(
            item.BookKey,
            item.ChapterKey,
            item.Segment.Text,
            options);
        var token = !offline && cancellationToken == default ? SessionToken : cancellationToken;
        var download = offline ? new OfflineRequest() : null;
        var lazy = new Lazy<Task<TtsResult>>(
            () => GenerateAsync(item with { Options = options }, download?.Cancellation.Token ?? token, speculative, offline),
            LazyThreadSafetyMode.ExecutionAndPublication);
        Lazy<Task<TtsResult>> actual;
        Task<TtsResult> task;
        Task<TtsResult> consumer;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_inflight.TryGetValue(cachePath, out var previous)
                && previous.IsValueCreated && previous.Value.IsCompleted)
            {
                RemoveIfCurrent(cachePath, previous);
            }
            actual = _inflight.GetOrAdd(cachePath, lazy);
            origin = ReferenceEquals(actual, lazy) ? RequestOrigin.New : RequestOrigin.Shared;
            if (origin == RequestOrigin.New && speculative) _speculative.Add(actual);
            if (origin == RequestOrigin.New && download is not null) _offline.Add(actual, download);
            task = actual.Value;
            _activeTasks.Add(task);
            consumer = task;
            if (!speculative && _offline.TryGetValue(actual, out var request))
            {
                if (origin == RequestOrigin.Shared) origin = RequestOrigin.Download;
                consumer = ConsumeOfflineAsync(request, task, token);
            }
        }
        if (origin == RequestOrigin.New) _ = RemoveWhenCompleteAsync(cachePath, actual, task);
        return consumer;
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
        if (TtsEngineAdapter.IsNetworkEngine(_engine) && _networkMonitor?.IsOnline == false)
            return;

        CancellationToken prefetchToken;
        lock (_gate)
        {
            if (_disposed) return;
            prefetchToken = _prefetchCancellation.Token;
        }
        foreach (var item in items)
        {
            if (TryGetCachedPath(item) is not null) continue;
            _ = ObservePrefetchAsync(item, cancellationToken, prefetchToken);
        }
    }

    private async Task ObservePrefetchAsync(
        TtsQueueItem item,
        CancellationToken sessionToken,
        CancellationToken prefetchToken)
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
                else if (TtsEngineAdapter.IsNetworkEngine(_engine))
                    _prefetchRetryAfter[key] = Stopwatch.GetTimestamp() + 2 * Stopwatch.Frequency;
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Cancel speculative work without interrupting the current playback session.</summary>
    public int CancelPrefetch(bool countAsUserSeek = false)
    {
        CancellationTokenSource previous;
        var cancelledCount = 0;
        lock (_gate)
        {
            if (_disposed) return 0;
            previous = _prefetchCancellation;
            _prefetchCancellation = new CancellationTokenSource();
            foreach (var pair in _inflight)
            {
                if (!_speculative.Contains(pair.Value)) continue;
                if (RemoveIfCurrent(pair.Key, pair.Value))
                {
                    if (!pair.Value.IsValueCreated || !pair.Value.Value.IsCompleted)
                        cancelledCount++;
                }
            }
            _speculative.Clear();
            _prefetchRetryAfter.Clear();
        }
        previous.Cancel();
        previous.Dispose();
        if (countAsUserSeek && cancelledCount > 0)
            _ = RecordCancelledBySeekBestEffortAsync(cancelledCount);
        return cancelledCount;
    }

    private async Task RecordCancelledBySeekBestEffortAsync(int count)
    {
        try { await _cache.RecordCancelledBySeekAsync(count).ConfigureAwait(false); }
        catch { }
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
        bool speculative,
        bool offline)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,
            offline ? CancellationToken.None : SessionToken);
        cancellationToken = linked.Token;
        var generationSlots = Volatile.Read(ref _generationSlots);
        var acquired = false;
        string? temporaryPath = null;
        var markedGenerating = false;
        Task? markGeneratingTask = null;
        try
        {
            if (await ReadCachedAsync(item, recordMetricHit: true, cancellationToken).ConfigureAwait(false) is { } cached)
                return cached;

            if (_engine is not FishAudioTtsEngine || _maxConcurrentGenerations < 2)
            {
                await generationSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired = true;
            }

            if (await ReadCachedAsync(item, recordMetricHit: true, cancellationToken).ConfigureAwait(false) is { } filled)
                return filled;

            if (TtsEngineAdapter.IsNetworkEngine(_engine) && _networkMonitor?.IsOnline == false)
                return TtsResult.TransientFailure("当前处于离线状态，无法请求在线语音，请检查网络连接。");

            var maxAttempts = speculative ? 1 : Math.Clamp(_retryPolicy.MaxAttempts, 1, 5);
            TtsResult generated = TtsResult.Failure("TTS 引擎没有返回音频文件。");

            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                if (attempt > 0)
                {
                    if (TtsEngineAdapter.IsNetworkEngine(_engine) && _networkMonitor?.IsOnline == false)
                    {
                        generated = TtsResult.TransientFailure("当前处于离线状态，无法请求在线语音，请检查网络连接。");
                        break;
                    }

                    ReleaseSlot(generationSlots, ref acquired);

                    var backoff = TimeSpan.FromMilliseconds(
                        _retryPolicy.EffectiveInitialDelay.TotalMilliseconds * Math.Pow(2, attempt - 1));
                    await _delay(backoff, cancellationToken).ConfigureAwait(false);

                    if (_engine is not FishAudioTtsEngine || _maxConcurrentGenerations < 2)
                    {
                        await generationSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
                        acquired = true;
                    }

                    if (await ReadCachedAsync(item, recordMetricHit: true, cancellationToken).ConfigureAwait(false) is { } raced)
                        return raced;
                }

                // Invoke engine synchronously before any SQLite metadata write so
                // queued synthesis slots are never starved by database I/O.
                var synthesisTask = SynthesizeSingleAttemptAsync(item, speculative, cancellationToken);
                if (attempt == 0 && !synthesisTask.IsCompleted && markGeneratingTask is null)
                {
                    markedGenerating = true;
                    markGeneratingTask = TryMarkGeneratingAsync(item, CancellationToken.None);
                }

                generated = await synthesisTask.ConfigureAwait(false);
                temporaryPath = generated.AudioPath;
                if (generated.IsSuccess) break;

                _cache.DeleteTemporaryFile(temporaryPath);
                temporaryPath = null;

                if (!generated.IsTransientFailure || attempt + 1 >= maxAttempts)
                    break;
            }

            // Free the synthesis slot before committing SQLite metadata/metrics.
            ReleaseSlot(generationSlots, ref acquired);

            if (markGeneratingTask is not null)
                await markGeneratingTask.ConfigureAwait(false);

            if (!generated.IsSuccess)
            {
                await TryRecordFailureResultAsync(item, CancellationToken.None).ConfigureAwait(false);
                return generated;
            }

            if (string.IsNullOrWhiteSpace(generated.AudioPath))
            {
                await TryRecordFailureResultAsync(item, CancellationToken.None).ConfigureAwait(false);
                return TtsResult.Failure("TTS 引擎没有返回音频文件。");
            }

            var cachedPath = await _cache.WriteAsync(
                    item.BookKey,
                    item.ChapterKey,
                    item.Segment.Text,
                    item.Options,
                    generated.AudioPath,
                    recordSynthesisAsPrefetch: speculative,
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
            ReleaseSlot(generationSlots, ref acquired);
            if (markGeneratingTask is not null)
                await markGeneratingTask.ConfigureAwait(false);
            if (markedGenerating)
                await TryMarkFailedAsync(item, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            ReleaseSlot(generationSlots, ref acquired);
            if (markGeneratingTask is not null)
                await markGeneratingTask.ConfigureAwait(false);
            await TryRecordFailureResultAsync(item, CancellationToken.None).ConfigureAwait(false);
            if (offline)
                return exception is IOException or UnauthorizedAccessException or System.Data.Common.DbException
                    ? OfflineStorageFailure
                    : TtsResult.Failure("TTS 引擎没有返回音频文件。");
            return TtsResult.Failure($"TTS 音频生成失败：{exception.Message}");
        }
        finally
        {
            _cache.DeleteTemporaryFile(temporaryPath);
            ReleaseSlot(generationSlots, ref acquired);
        }
    }

    private Task<TtsResult> SynthesizeSingleAttemptAsync(
        TtsQueueItem item,
        bool speculative,
        CancellationToken cancellationToken)
    {
        if (speculative && _engine is FishAudioTtsEngine fish)
            return fish.SynthesizePrefetchAsync(item.Segment.Text, item.Options, cancellationToken);
        return TtsEngineAdapter.SynthesizeAsync(
            _engine,
            item.Segment.Text,
            item.Options,
            TtsPauseMode.Standard,
            cancellationToken);
    }

    /// <summary>Playback of a prepared chapter must never request synthesis for an evicted file.</summary>
    public async Task<TtsResult> ReadPreparedAudioAsync(TtsQueueItem item, CancellationToken cancellationToken)
        => await ReadCachedAsync(item, recordMetricHit: true, cancellationToken).ConfigureAwait(false)
            ?? TtsResult.Failure("部分缓存音频不可用。");

    private async Task<TtsResult?> ReadCachedAsync(TtsQueueItem item, bool recordMetricHit, CancellationToken token)
    {
        var path = await _cache.FindAsync(item.BookKey, item.ChapterKey,
            item.Segment.Text, item.Options, recordMetricHit, token).ConfigureAwait(false);
        if (path is null) return null;
        var timing = await _cache.ReadTimingDataAsync(path, token).ConfigureAwait(false);
        return TtsResult.Success(path, item.Options.AudioFormat, fromCache: true) with
        {
            TimingMarkers = timing.SentenceMarkers,
            WordTimingMarkers = timing.WordMarkers
        };
    }

    private async Task TryMarkGeneratingAsync(TtsQueueItem item, CancellationToken token)
    {
        try { await _cache.MarkGeneratingAsync(item.BookKey, item.ChapterKey, item.Segment.Text, item.Options, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { }
    }

    private async Task TryMarkFailedAsync(TtsQueueItem item, CancellationToken token)
    {
        try { await _cache.MarkFailedAsync(item.BookKey, item.ChapterKey, item.Segment.Text, item.Options, token).ConfigureAwait(false); }
        catch { }
    }

    private async Task TryRecordFailureResultAsync(TtsQueueItem item, CancellationToken token)
    {
        try { await _cache.RecordFailureResultAsync(item.BookKey, item.ChapterKey, item.Segment.Text, item.Options, token).ConfigureAwait(false); }
        catch { }
    }

    private static void ReleaseSlot(SemaphoreSlim slots, ref bool acquired)
    {
        if (!acquired) return;
        acquired = false;
        try { slots.Release(); }
        catch (ObjectDisposedException) { }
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
            pending = _inflight.Where(pair => !_offline.ContainsKey(pair.Value)).ToArray();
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
            }
        }

        foreach (var pair in pending)
            RemoveIfCurrent(pair.Key, pair.Value);

        if (!tasksCompleted)
        {
            lock (_gate)
            {
                if (!_disposed)
                {
                    Volatile.Write(
                        ref _generationSlots,
                        new SemaphoreSlim(_maxConcurrentGenerations));
                }
            }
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
                if (_offline.Remove(lazy, out var request)) request.Cancellation.Dispose();
            }
        }
    }

    private bool RemoveIfCurrent(string key, Lazy<Task<TtsResult>> lazy)
        => ((ICollection<KeyValuePair<string, Lazy<Task<TtsResult>>>>)_inflight)
            .Remove(new KeyValuePair<string, Lazy<Task<TtsResult>>>(key, lazy));

    private static async Task ObserveAsync(Task<TtsResult> task)
    {
        try { await task.ConfigureAwait(false); }
        catch { }
    }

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
        OfflineRequest[] downloads;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            cancellation = _sessionCancellation;
            downloads = _offline.Values.ToArray();
        }

        foreach (var request in downloads)
        {
            try { request.Cancellation.Cancel(); } catch (ObjectDisposedException) { }
        }
        try { cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
