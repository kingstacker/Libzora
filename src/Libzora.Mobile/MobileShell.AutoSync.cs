using Avalonia.Threading;
using Libzora.ApplicationServices;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile.Views;

namespace Libzora.Mobile;

/// <summary>Coalesces durable local writes without dropping changes made during a transfer.</summary>
public partial class MobileShell
{
    private static readonly TimeSpan LocalLibrarySyncDebounce = TimeSpan.FromMilliseconds(250);
    private readonly object _automaticRequestsLock = new();
    private CancellationTokenSource _automaticAccountStop = new();
    private (Guid? User, AccountRegion Region, string Server, long Generation, bool Restart)? _automaticAccount;
    private bool _automaticWorkRunning;
    private bool _automaticRequestPending;
    private bool _automaticChangesOnly;
    private bool _automaticAllowPowerSaving;
    private bool _automaticRemotePush;
    private TimeSpan _automaticMinimumGap;
    private DateTimeOffset _automaticDueAt;
    private long _automaticNotificationVersion;
    private OfficialCloudChangeListener? _officialCloudChangeListener;
    private OfficialCloudChangeListener? _accountProfileListener;
    private int _remoteAccountProfileRefreshRunning;
    private int _remoteAccountProfileRefreshPending;
    private volatile bool _realtimeForeground;
    private long _realtimeConfigRevision;

    /// <summary>The native host retains progress/background lifetime, but must use RunAutomaticAsync.</summary>
    public Func<S3SyncStoredSettings, MobileSync.AutomaticRequest, CancellationToken,
        MobileDataCoordinator.OperationLease, Task<(bool Started, S3SyncResult? Result)>>? NativeAutomaticSync { get; set; }

    private void OnLocalSyncDataChanged(object? sender, LocalDataChangedEventArgs change)
    {
        if (change.Kind is LocalDataChangeKind.Settings or LocalDataChangeKind.ReadingLayout) return;
        Sync.MarkReaderChanged();
        // Page-turn progress and reading stats only mark dirty during active reading
        // and flush on reader exit / app background; annotations, bookmarks, and library
        // edits still sync immediately after a 1-second debounce.
        if (change.Kind is LocalDataChangeKind.ReadingProgress or LocalDataChangeKind.ReadingStats)
            return;
        RequestAutoSync(TimeSpan.Zero, changesOnly: true, debounceDelay: LocalLibrarySyncDebounce);
    }

    private void OnAutomaticSyncAccountChanged(object? sender, AccountStatus status)
    {
        CancellationTokenSource? previous = null;
        var scope = (status.User?.Id, status.Region, status.ServerUrl, status.SessionGeneration, status.RequiresDataRestart);
        lock (_automaticRequestsLock)
        {
            if (_automaticAccount is { } old && old != scope)
            {
                previous = _automaticAccountStop;
                _automaticAccountStop = new();
                _automaticRequestPending = false;
                Sync.ResetAutomaticRequests();
            }
            _automaticAccount = scope;
        }
        // Notifications may run under the account gate. Never invoke provider
        // cancellation callbacks synchronously while that gate is held.
        if (previous is not null) _ = previous.CancelAsync();
        RefreshRealtimeSyncListener();
    }

    public void SetRealtimeSyncForeground(bool foreground)
    {
        _realtimeForeground = foreground;
        if (!foreground)
        {
            Interlocked.Increment(ref _realtimeConfigRevision);
            _accountProfileListener?.Configure(false, null, null);
            _officialCloudChangeListener?.Configure(false, null, null);
            return;
        }
        RefreshRealtimeSyncListener();
    }

    public void RefreshRealtimeSyncListener()
    {
        var revision = Interlocked.Increment(ref _realtimeConfigRevision);
        if (!_realtimeForeground || _modules.IsDisposed || !CanRunAutomaticServices || _backupBlocked)
        {
            _accountProfileListener?.Configure(false, null, null);
            _officialCloudChangeListener?.Configure(false, null, null);
            return;
        }
        _ = RefreshRealtimeSyncListenerCoreAsync(revision);
    }

    private async Task RefreshRealtimeSyncListenerCoreAsync(long revision)
    {
        try
        {
            var token = _services.NetworkPermit;
            if (token.IsCancellationRequested || _modules.IsDisposed) return;
            var account = await _modules.Accounts.Service.GetStatusAsync(validateSession: false, cancellationToken: token);
            if (revision != Interlocked.Read(ref _realtimeConfigRevision) || !_realtimeForeground || _modules.IsDisposed)
                return;
            if (account is not { IsLoggedIn: true, Region: AccountRegion.International, RequiresDataRestart: false, User: { } user }
                || account.ExpiresAt <= DateTimeOffset.UtcNow
                || _modules.DataRegion != AccountRegion.International)
            {
                _accountProfileListener?.Configure(false, null, null);
                _officialCloudChangeListener?.Configure(false, null, null);
                return;
            }
            // Profile streaming follows the account and foreground network consent, not
            // a library provider, storage quota, entitlement, or automatic-sync preference.
            var scope = new AccountChangeScope(user.Id, account.Region, account.ServerUrl, account.SessionGeneration);
            if (user.CompanionNames is not null)
            {
                var profiles = _accountProfileListener ??= new OfficialCloudChangeListener(_modules.Accounts.Service, signal =>
                {
                    if (signal.Reason is "avatar" or "profile-ready") _ = RefreshRemoteAccountProfileAsync();
                });
                profiles.Configure(true, scope, null, profileOnly: true);
            }
            else _accountProfileListener?.Configure(false, null, null);
            var service = _modules.Sync.Service;
            var target = _services.RequireSyncBuyout && service is S3SyncService nativeService
                ? await nativeService.LoadLocalConnectionProfileAsync(token)
                : await service.LoadSettingsAsync(token);
            if (revision != Interlocked.Read(ref _realtimeConfigRevision) || !_realtimeForeground || _modules.IsDisposed)
                return;
            var active = OfficialCloudChangeListener.IsAvailable(_modules.Accounts.Service) && !target.Suspended
                && target.Settings is { Provider: SyncProvider.OfficialCloud, Enabled: true, AutomaticSyncEnabled: true, IsConfigured: true };
            if (!active)
            {
                _officialCloudChangeListener?.Configure(false, null, null);
                return;
            }
            var listener = _officialCloudChangeListener ??= new OfficialCloudChangeListener(
                _modules.Accounts.Service,
                OnOfficialCloudRemoteChange,
                onReconnected: () => OnOfficialCloudRemoteChange(new OfficialCloudChangeSignal(0, 0, null, "reconnect")));
            listener.Configure(true, scope, target.DeviceId);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
        }
    }

    private void OnOfficialCloudRemoteChange(OfficialCloudChangeSignal signal)
    {
        if (signal.Reason == "avatar")
        {
            if (_accountProfileListener?.IsConnected != true) _ = RefreshRemoteAccountProfileAsync();
            return;
        }
        if (signal.Reason == "reconnect" && _accountProfileListener?.IsConnected != true)
            _ = RefreshRemoteAccountProfileAsync();
        RequestAutoSync(TimeSpan.Zero, changesOnly: false, debounceDelay: TimeSpan.Zero, remotePush: true);
    }

    public async Task RefreshRemoteAccountProfileAsync()
    {
        if (_modules.IsDisposed || !CanRunAutomaticServices || _backupBlocked) return;
        var token = _services.NetworkPermit;
        if (token.IsCancellationRequested) return;
        Interlocked.Exchange(ref _remoteAccountProfileRefreshPending, 1);
        if (Interlocked.CompareExchange(ref _remoteAccountProfileRefreshRunning, 1, 0) != 0) return;
        Interlocked.Exchange(ref _remoteAccountProfileRefreshPending, 0);
        try
        {
            var current = await _modules.Accounts.Service.GetStatusAsync(validateSession: false, cancellationToken: token);
            if (!current.IsLoggedIn || current.RequiresDataRestart || !AccountAvailability.IsAccountAvailable(current.Region))
                return;
            await _modules.Accounts.Service.GetStatusAsync(validateSession: true, cancellationToken: token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException) { }
        finally
        {
            Interlocked.Exchange(ref _remoteAccountProfileRefreshRunning, 0);
            if (Volatile.Read(ref _remoteAccountProfileRefreshPending) != 0)
                _ = RefreshRemoteAccountProfileAsync();
        }
    }

    /// <summary>Lifecycle requests stay quiet; local changes bypass only that routine interval.</summary>
    public void RequestAutoSync(TimeSpan minimumGap) => RequestAutoSync(minimumGap, changesOnly: false, debounceDelay: TimeSpan.Zero);

    public void RequestReaderExitSync() => RequestAutoSync(AutoSyncGap.AfterReading, changesOnly: true, debounceDelay: TimeSpan.Zero);

    /// <summary>Flushes already-durable local changes immediately when the app moves to background.</summary>
    public void RequestBackgroundPendingSync() =>
        RequestAutoSync(TimeSpan.Zero, changesOnly: true, debounceDelay: TimeSpan.Zero, allowWhilePowerSaving: true);

    private void RequestAutoSync(
        TimeSpan minimumGap,
        bool changesOnly,
        TimeSpan debounceDelay,
        bool allowWhilePowerSaving = false,
        bool remotePush = false)
    {
        if (_modules.IsDisposed || !CanRunAutomaticServices || _backupBlocked) return;
        if (!remotePush && changesOnly && !Sync.HasPendingChanges) return;
        if (!remotePush && !Sync.HasPendingChanges && DateTimeOffset.UtcNow - Sync.LastRunAt < minimumGap) return;
        // Keep the dirty version while deferring radio work in the reader. The
        // reader's exit/background/resume notification will flush it after saving completes.
        if (!allowWhilePowerSaving && VisibleReaderPage is { IsPowerSavingActive: true }) return;
        MobileDataCoordinator.OperationLease? operation;
        CancellationToken accountToken;
        long notificationVersion;
        lock (_automaticRequestsLock)
        {
            notificationVersion = ++_automaticNotificationVersion;
            _automaticMinimumGap = _automaticRequestPending
                ? TimeSpan.FromTicks(Math.Min(_automaticMinimumGap.Ticks, minimumGap.Ticks)) : minimumGap;
            _automaticChangesOnly = !_automaticRequestPending ? changesOnly : _automaticChangesOnly && changesOnly;
            _automaticAllowPowerSaving = _automaticAllowPowerSaving || allowWhilePowerSaving;
            _automaticRemotePush = _automaticRemotePush || remotePush;
            _automaticRequestPending = true;
            _automaticDueAt = debounceDelay > TimeSpan.Zero ? DateTimeOffset.UtcNow + debounceDelay : DateTimeOffset.UtcNow;
            if (_automaticWorkRunning) return;
            operation = MobileDataCoordinator.TryBeginOperation();
            if (operation is null)
            {
                _automaticRequestPending = false;
                _automaticAllowPowerSaving = false;
                _automaticRemotePush = false;
                return;
            }
            _automaticWorkRunning = true;
            accountToken = _automaticAccountStop.Token;
        }
        _ = RunAutomaticRequestsAsync(operation, accountToken, _services.NetworkPermit, notificationVersion);
    }

    private async Task RunAutomaticRequestsAsync(MobileDataCoordinator.OperationLease operation,
        CancellationToken accountToken, CancellationToken permit, long notificationVersion)
    {
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(accountToken, permit);
        var token = stopped.Token;
        try
        {
            // Capture the saved target before the debounce. A new provider or
            // login must never inherit a queued notification from the old one.
            var account = await _modules.Accounts.Service.GetStatusAsync(validateSession: false, cancellationToken: token);
            OnAutomaticSyncAccountChanged(null, account);
            token.ThrowIfCancellationRequested();
            var service = _modules.Sync.Service;
            var target = _services.RequireSyncBuyout && service is S3SyncService nativeService
                ? await nativeService.LoadLocalConnectionProfileAsync(token)
                : await service.LoadSettingsAsync(token);
            if (target.Suspended || target.Settings is not { Enabled: true, AutomaticSyncEnabled: true, IsConfigured: true }) return;
            await _modules.Library.Books.InitializeAsync(token);
            await EnsureReaderDataAsync();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                bool allowPowerSaving;
                TimeSpan delay;
                lock (_automaticRequestsLock)
                {
                    allowPowerSaving = _automaticAllowPowerSaving;
                    delay = _automaticDueAt - DateTimeOffset.UtcNow;
                }
                if (_modules.IsDisposed || !CanRunAutomaticServices || _backupBlocked
                    || (!allowPowerSaving && VisibleReaderPage is { IsPowerSavingActive: true })) return;
                if (delay > TimeSpan.Zero) { await Task.Delay(delay, token); continue; }
                MobileSync.AutomaticRequest? request;
                lock (_automaticRequestsLock)
                {
                    if (!_automaticRequestPending) return;
                    request = Sync.CaptureRequest(_automaticMinimumGap, _automaticChangesOnly, _automaticRemotePush);
                    _automaticRequestPending = false;
                    _automaticAllowPowerSaving = false;
                    _automaticRemotePush = false;
                }
                if (request is null) continue;
                var current = _services.RequireSyncBuyout && service is S3SyncService native
                    ? await native.LoadLocalConnectionProfileAsync(token)
                    : await service.LoadSettingsAsync(token);
                if (current.Suspended || current.Settings is not { Enabled: true, AutomaticSyncEnabled: true, IsConfigured: true }
                    || !SyncScheduleTarget.Same(target, current)) return;
                var (started, result) = NativeAutomaticSync is { } nativeRun
                    ? await nativeRun(current, request.Value, token, operation)
                    : await Sync.RunAutomaticAsync(current, request.Value, token, operation);
                token.ThrowIfCancellationRequested();
                if (started)
                {
                    await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        if (token.IsCancellationRequested || _modules.IsDisposed) return;
                        // Native completion feedback is emitted by the shared
                        // host callback; background work never confirms deletions.
                        if (result is null && NativeAutomaticSync is null)
                            ShowToast("同步发现待确认的删除，请到 S3 同步页处理");
                        if (result is not null)
                        {
                            if (NativeSyncApplied is { } onSyncApplied)
                                onSyncApplied(result);
                            else if (result.Changed || Preferences.Current.ShowBookSyncStatus)
                                NativeLibraryChanged?.Invoke();
                        }
                        if (result is { Changed: true } && CurrentPage is LibraryPage library)
                            await library.ReloadAsync();
                        if (result is { Changed: true } && VisibleReaderPage is { } activeReader && NativeSyncApplied is null)
                            await activeReader.ApplySyncedRemoteUpdateAsync();
                    });
                }
                // DataChanged during the awaited transfer sets pending again.
                // Its version was not acknowledged by that pass, so the next
                // iteration uploads it even just after a successful sync.
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Keep the dirty version on outages/partial results. A future local
            // write, foreground entry or explicit pull retries durable imports.
        }
        finally
        {
            bool pending;
            bool changesOnly;
            bool allowPowerSaving;
            bool remotePush;
            TimeSpan gap;
            bool newNotification;
            lock (_automaticRequestsLock)
            {
                newNotification = notificationVersion != _automaticNotificationVersion;
                _automaticWorkRunning = false;
                pending = _automaticRequestPending;
                changesOnly = _automaticChangesOnly;
                allowPowerSaving = _automaticAllowPowerSaving;
                remotePush = _automaticRemotePush;
                gap = _automaticMinimumGap;
                _automaticRequestPending = false;
                _automaticAllowPowerSaving = false;
                _automaticRemotePush = false;
            }
            operation.Dispose();
            // Retry only a genuinely newer notification, including imports
            // during a failed pass. Never spin on unavailable saved settings or
            // replay an old notification into a newly permitted account.
            if (pending && newNotification)
                RequestAutoSync(gap, changesOnly,
                    debounceDelay: (allowPowerSaving || remotePush) ? TimeSpan.Zero : LocalLibrarySyncDebounce,
                    allowWhilePowerSaving: allowPowerSaving,
                    remotePush: remotePush);
        }
    }
}
