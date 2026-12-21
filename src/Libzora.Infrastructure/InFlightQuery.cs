namespace Libzora.Infrastructure;

/// <summary>Shares only currently running reads. No completed result or authorization is cached.</summary>
internal sealed class InFlightQuery<TKey, TValue> where TKey : notnull
{
    private sealed class Entry
    {
        internal readonly CancellationTokenSource Stop = new();
        internal readonly TaskCompletionSource<TValue> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Readers;
    }

    private readonly object _gate = new();
    private readonly Dictionary<TKey, Entry> _running = [];

    internal async Task<TValue> RunAsync(TKey key, Func<CancellationToken, Task<TValue>> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Entry entry;
        bool start;
        lock (_gate)
        {
            start = !_running.TryGetValue(key, out entry!);
            if (start) _running.Add(key, entry = new());
            entry.Readers++;
        }
        if (start) _ = ReadAsync(key, entry, read);
        try { return await entry.Result.Task.WaitAsync(token).ConfigureAwait(false); }
        finally
        {
            lock (_gate)
            {
                if (--entry.Readers == 0 && !entry.Result.Task.IsCompleted)
                {
                    if (_running.TryGetValue(key, out var current) && ReferenceEquals(current, entry)) _running.Remove(key);
                    // Never execute network/account cancellation callbacks under this lock.
                    _ = entry.Stop.CancelAsync();
                }
            }
        }
    }

    private async Task ReadAsync(TKey key, Entry entry, Func<CancellationToken, Task<TValue>> read)
    {
        TValue value = default!;
        Exception? failure = null;
        try { value = await read(entry.Stop.Token).ConfigureAwait(false); }
        catch (Exception error) { failure = error; }
        lock (_gate)
        {
            if (_running.TryGetValue(key, out var current) && ReferenceEquals(current, entry)) _running.Remove(key);
            if (failure is OperationCanceledException) entry.Result.TrySetCanceled();
            else if (failure is not null) entry.Result.TrySetException(failure);
            else entry.Result.TrySetResult(value);
        }
        // Observe faults even when every caller has cancelled their own wait.
        _ = entry.Result.Task.Exception;
        entry.Stop.Dispose();
    }
}
