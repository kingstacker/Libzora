using Libzora.Core;

namespace Libzora.ApplicationServices;

/// <summary>One window's change clock. All automatic entry points consult the same deadlines.</summary>
public sealed class LocalSyncChanges
{
    public static readonly TimeSpan DeltaReadingInterval = TimeSpan.FromSeconds(45);
    private long _version;
    private long _syncedVersion;
    private long _lastDataVersion;
    private long _lastImmediateDataVersion;
    private DateTimeOffset _dataDue;
    private DateTimeOffset _firstPreference;
    private DateTimeOffset _lastPreference;
    private DateTimeOffset _firstAfterCapture;
    private long _capturedVersion = -1;
    private DateTimeOffset _ordinaryNotBefore;
    private DateTimeOffset _retryNotBefore;
    private DateTimeOffset _serverNotBefore;
    private int _retryAttempt;

    public bool HasPendingChanges => _version != _syncedVersion;
    public bool HasImmediateDataChanges => _lastImmediateDataVersion > _syncedVersion;
    public long CaptureVersion() => _version;
    public long BeginPass()
    {
        _firstAfterCapture = default;
        return _capturedVersion = _version;
    }

    public void MarkChanged() => MarkChanged(LocalDataChangeKind.Library, DateTimeOffset.UtcNow);

    public void MarkChanged(LocalDataChangeKind kind, DateTimeOffset now, bool deltaReading = false)
    {
        if (kind is LocalDataChangeKind.Settings or LocalDataChangeKind.ReadingLayout)
        {
            if (!HasPendingChanges || _firstPreference == default) _firstPreference = now;
            if (_capturedVersion >= 0 && _firstAfterCapture == default) _firstAfterCapture = now;
            _lastPreference = now;
            _version++;
        }
        else
        {
            var waiting = _lastDataVersion > Math.Max(_syncedVersion, _capturedVersion);
            _lastDataVersion = ++_version;
            var isReadingOnly = kind is LocalDataChangeKind.ReadingProgress or LocalDataChangeKind.ReadingStats;
            if (!isReadingOnly)
                _lastImmediateDataVersion = _lastDataVersion;
            if (isReadingOnly && deltaReading)
            {
                // Use a fixed window: continuous page turns must not postpone
                // the first deadline or delay an already queued annotation.
                if (!waiting) _dataDue = now + DeltaReadingInterval;
            }
            else _dataDue = isReadingOnly ? now.AddSeconds(3) : now.AddMilliseconds(250);
        }
    }

    public void MarkSynced(long version)
    {
        if (version <= _syncedVersion) return;
        _syncedVersion = Math.Min(_version, version);
        if (!HasPendingChanges) _firstPreference = default;
        else if (version == _capturedVersion) _firstPreference = _firstAfterCapture;
        _capturedVersion = -1;
        ResetRetry();
    }

    public void AutomaticStarted(DateTimeOffset now) => _ordinaryNotBefore = now.AddMinutes(2);

    public void SwitchTarget()
    {
        // Retire the old queue without reusing its version numbers. The new target
        // gets an explicit initial reconciliation, not the old target's deadline.
        _syncedVersion = ++_version;
        _capturedVersion = -1;
        _ordinaryNotBefore = _serverNotBefore = _firstPreference = default;
        ResetRetry();
    }

    public void Throttle(DateTimeOffset now, TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero) return;
        var until = delay >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay;
        if (until > _serverNotBefore) _serverNotBefore = until;
    }

    public bool CanFlushAtExit(DateTimeOffset now) => HasPendingChanges && now >= _serverNotBefore;

    /// <summary>Clears local data debounce (e.g. when exiting a book) while still respecting server throttles.</summary>
    public void FlushDataDebounce(DateTimeOffset now)
    {
        if (_lastDataVersion > _syncedVersion && _dataDue > now)
            _dataDue = now;
    }

    /// <summary>
    /// Delay before honoring a server SSE remote-change notification. Respects
    /// explicit server rate-limit backoff while bypassing the routine 2-minute
    /// automatic-sync cooldown so cross-device edits arrive promptly.
    /// </summary>
    public TimeSpan RemotePushDelay(DateTimeOffset now) =>
        _serverNotBefore > now ? _serverNotBefore - now : TimeSpan.Zero;

    public TimeSpan Delay(DateTimeOffset now)
    {
        // Real library/reader changes keep their existing fast lane and can
        // carry preferences. A settings write never delays an earlier data pass.
        var due = _ordinaryNotBefore;
        if (_lastDataVersion > _syncedVersion) due = _dataDue;
        else if (HasPendingChanges)
        {
            var quiet = _lastPreference.AddMinutes(1);
            var cap = _firstPreference.AddMinutes(5);
            var next = quiet < cap ? quiet : cap;
            if (next > due) due = next;
        }

        if (_retryNotBefore > due) due = _retryNotBefore;
        if (_serverNotBefore > due) due = _serverNotBefore;
        return due > now ? due - now : TimeSpan.Zero;
    }

    public void ResetRetry()
    {
        _retryAttempt = 0;
        _retryNotBefore = default;
    }

    public void RetryLater(DateTimeOffset now) => _retryNotBefore = now + NextRetryDelay();

    public TimeSpan NextRetryDelay()
    {
        var delay = _retryAttempt switch
        {
            0 => TimeSpan.FromSeconds(15),
            1 => TimeSpan.FromSeconds(30),
            2 => TimeSpan.FromMinutes(1),
            3 => TimeSpan.FromMinutes(2),
            _ => TimeSpan.FromMinutes(5)
        };
        _retryAttempt = Math.Min(_retryAttempt + 1, 4);
        return delay;
    }
}
