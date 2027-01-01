namespace Libzora.Mobile;

/// <summary>A bounded, single-worker import prewarm queue. Foreground reading always takes priority.</summary>
public sealed class MobileReaderCacheWarmup(Func<Guid, CancellationToken, Task> warmBook, int maximumPending = 128) : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly LinkedList<Guid> _pending = new();
    private readonly HashSet<Guid> _known = [];
    private CancellationTokenSource? _runCancellation;
    private Task? _worker;
    private bool _paused;
    private bool _enabled = true;
    private bool _disposed;
    public int PendingCount { get { lock (_gate) return _pending.Count; } }

    public void Enqueue(IEnumerable<Guid> books, bool replacePending = false)
    {
        lock (_gate)
        {
            if (_disposed || !_enabled) return;
            if (replacePending)
            {
                // Preserve the running item's deduplication until it drains.
                foreach (var id in _pending) _known.Remove(id);
                _pending.Clear();
            }
            foreach (var id in books)
            {
                if (_pending.Count >= maximumPending) break;
                if (id != Guid.Empty && _known.Add(id)) _pending.AddLast(id);
            }
            StartLocked();
        }
    }

    /// <summary>
    /// Requests cancellation of any active warmup without blocking the caller
    /// (for example, so a foreground book open can begin immediately).
    /// </summary>
    public void RequestPause()
    {
        lock (_gate)
        {
            _paused = true;
            _runCancellation?.Cancel();
        }
    }

    public async Task PauseAsync(Guid? waitOnlyForBook = null)
    {
        Task? worker;
        lock (_gate)
        {
            _paused = true;
            _runCancellation?.Cancel();
            // The worker removes its current item from pending and keeps it
            // in known until it has finished touching that book's resources.
            if (waitOnlyForBook is { } id && (!_known.Contains(id) || _pending.Contains(id))) return;
            worker = _worker;
        }
        if (worker is not null) await worker.ConfigureAwait(false);
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _paused = false;
            StartLocked();
        }
    }

    public async Task SetEnabledAsync(bool enabled)
    {
        Task? worker = null;
        lock (_gate)
        {
            _enabled = enabled;
            if (!enabled)
            {
                _pending.Clear();
                _known.Clear();
                _runCancellation?.Cancel();
                worker = _worker;
            }
            else StartLocked();
        }
        if (worker is not null) await worker.ConfigureAwait(false);
    }

    public async Task WaitForIdleAsync()
    {
        while (true)
        {
            Task? worker;
            lock (_gate) worker = _worker;
            if (worker is null) return;
            await worker.ConfigureAwait(false);
        }
    }

    private void StartLocked()
    {
        if (_disposed || _paused || !_enabled || _worker is not null || _pending.Count == 0) return;
        var cancellation = new CancellationTokenSource();
        _runCancellation = cancellation;
        _worker = Task.Run(() => RunAsync(cancellation));
    }

    private async Task RunAsync(CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                Guid id;
                lock (_gate)
                {
                    if (_disposed || _paused || !_enabled || _pending.First is null) return;
                    id = _pending.First.Value;
                    _pending.RemoveFirst();
                }
                var retry = false;
                try { await warmBook(id, token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { retry = true; }
                catch { /* Failed prewarming falls back to the ordinary reader's preparation. */ }
                lock (_gate)
                {
                    if (retry && !_disposed && _enabled && _pending.Count < maximumPending)
                        _pending.AddFirst(id);
                    else _known.Remove(id);
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                _worker = null;
                _runCancellation = null;
                cancellation.Dispose();
                StartLocked();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            _pending.Clear();
            _known.Clear();
        }
        await PauseAsync().ConfigureAwait(false);
    }
}
