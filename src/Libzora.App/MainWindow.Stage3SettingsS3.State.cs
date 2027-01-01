using Avalonia.Threading;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

/// <summary>
/// Local change tracking and sync lifecycle.
/// </summary>
public partial class MainWindow
{
    private void LocalLibraryDataChanged(object? sender, LocalDataChangedEventArgs e) =>
        HandleLocalDataChanged(e.Kind);

    private void LocalReaderDataChanged(object? sender, LocalDataChangedEventArgs e) =>
        HandleLocalDataChanged(e.Kind);

    private void LocalSyncedPreferencesChanged(object? sender, EventArgs args) =>
        HandleLocalDataChanged(LocalDataChangeKind.Settings);

    private void HandleLocalDataChanged(LocalDataChangeKind kind)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => HandleLocalDataChanged(kind));
            return;
        }

        if (_lifetimeCancellation.IsCancellationRequested) return;
        _widgetSnapshots?.Schedule();
        if (kind != LocalDataChangeKind.Settings) _lastInProcessDataChangeUtc = DateTime.UtcNow;
        _localSyncChanges.MarkChanged(kind, DateTimeOffset.UtcNow, IsReaderOpenForSync && UseDeltaReadingSync);
        _s3DeletionConfirmationPending = false;
        _s3SyncCancelledByUser = false;
        if (kind == LocalDataChangeKind.Library) BroadcastLibraryChanged();
        else BroadcastReadingChanged(kind);
        if (kind is LocalDataChangeKind.Library or LocalDataChangeKind.BookReflection)
        {
            MarkReadingMaterialsDirty();
            if (kind == LocalDataChangeKind.BookReflection
                && LibraryDetailPane.IsVisible
                && _selectedCard is not null)
                _ = RefreshBookReflectionDetailsAsync(_selectedCard.Book.Id);
        }
        if (kind == LocalDataChangeKind.Library)
        {            _ = RefreshBookSyncStatusesAsync(_lifetimeCancellation.Token);
        }
        if (kind is not (LocalDataChangeKind.Settings or LocalDataChangeKind.ReadingLayout)
            && ReadingDashboardPage.IsVisible
            && !ReaderRoot.IsVisible)
        {
            ScheduleReadingDashboardRefresh();
        }
        if (!_s3SyncBusy && _s3SyncStoredSettings.Settings is { Enabled: true, IsConfigured: true, HasChosenCustomProvider: true })
            UpdateS3SyncIndicator(S3SyncIndicatorState.Pending);
        if (!IsAutomaticS3SyncReady())
        {
            _s3LocalChangeSyncTimer.Stop();
            return;
        }

        ScheduleS3LocalChangeSync(TimeSpan.FromMilliseconds(1));
    }

    private bool HasPendingS3LocalChanges =>
        _localSyncChanges.HasPendingChanges;

    private bool IsReaderOpenForSync =>
        _readerDocument is not null || _readerIsPdf;

    private bool UseDeltaReadingSync =>
        _s3SyncStoredSettings.Settings.Provider == SyncProvider.OfficialCloud;

    private bool ShouldAutoSyncLocalChangesNow =>
        HasPendingS3LocalChanges && (!IsReaderOpenForSync || _localSyncChanges.HasImmediateDataChanges || UseDeltaReadingSync);

    private bool IsAutomaticS3SyncReady()
    {
        return !_s3SyncStoredSettings.Suspended && IsDesktopCloudSyncAllowed(_s3SyncStoredSettings.Settings.Provider)
            && _s3SyncStoredSettings.Settings.HasChosenCustomProvider
            && AutomaticSyncCoordinator.IsReady(_s3SyncStoredSettings.Settings,
            _stage3Ready, _appSettings.NetworkEnabled,
            _backupBusy || _readingDataResetBusy || _s3SyncExitInProgress,
            _s3DeletionConfirmationPending, _s3SyncCancelledByUser);
    }

    private void ScheduleS3LocalChangeSync(TimeSpan minimumDelay)
    {
        _s3LocalChangeSyncTimer.Stop();
        if ((!ShouldAutoSyncLocalChangesNow && !_pendingRemoteSyncAfterCurrentSync) || !IsAutomaticS3SyncReady() || _s3SyncBusy) return;
        var now = DateTimeOffset.UtcNow;
        var delay = ShouldAutoSyncLocalChangesNow
            ? _localSyncChanges.Delay(now)
            : _localSyncChanges.RemotePushDelay(now);
        if (_pendingRemoteSyncAfterCurrentSync)
        {
            var remoteDelay = _localSyncChanges.RemotePushDelay(now);
            if (remoteDelay < delay) delay = remoteDelay;
        }
        // Bound each wake, not the actual deadline (e.g. a long Retry-After).
        _s3LocalChangeSyncTimer.Interval = delay > TimeSpan.FromMinutes(5)
            ? TimeSpan.FromMinutes(5) : delay > minimumDelay ? delay : minimumDelay;
        _s3LocalChangeSyncTimer.Start();
    }

    private async Task RunPendingS3LocalChangeSyncAsync()
    {
        _s3LocalChangeSyncTimer.Stop();
        if (!IsAutomaticS3SyncReady() || _s3SyncBusy) return;
        var now = DateTimeOffset.UtcNow;
        if (_pendingRemoteSyncAfterCurrentSync && _localSyncChanges.RemotePushDelay(now) == TimeSpan.Zero)
        {
            _pendingRemoteSyncAfterCurrentSync = false;
            await RunRemotePushS3SyncAsync();
            return;
        }
        if (!ShouldAutoSyncLocalChangesNow)
        {
            if (_pendingRemoteSyncAfterCurrentSync)
                ScheduleS3LocalChangeSync(TimeSpan.FromMilliseconds(1));
            return;
        }
        if (_localSyncChanges.Delay(now) > TimeSpan.Zero)
        {
            ScheduleS3LocalChangeSync(TimeSpan.FromMilliseconds(1));
            return;
        }
        if (await RunS3SyncAsync(silent: true) || !ShouldAutoSyncLocalChangesNow || !IsAutomaticS3SyncReady()) return;
        _localSyncChanges.RetryLater(DateTimeOffset.UtcNow);
        ScheduleS3LocalChangeSync(S3LocalChangeSyncDebounce);
    }

    private async Task RunRemotePushS3SyncAsync(CancellationToken cancellationToken = default)
    {
        if (!_stage3Ready)
            return;

        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token, cancellationToken);
        var token = linkedCancellation.Token;
        try
        {
            if (!_appSettings.NetworkEnabled) return;
            if (_bookOpenInProgress > 0 || _readerCloseInProgress != 0)
            {
                _pendingRemoteSyncAfterReader = true;
                return;
            }
            if (_s3SyncBusy)
            {
                _pendingRemoteSyncAfterCurrentSync = true;
                return;
            }
            if (!IsAutomaticS3SyncReady()) return;

            var remoteDelay = _localSyncChanges.RemotePushDelay(DateTimeOffset.UtcNow);
            if (remoteDelay > TimeSpan.Zero)
            {
                _pendingRemoteSyncAfterCurrentSync = true;
                ScheduleS3LocalChangeSync(remoteDelay);
                return;
            }

            var current = await _s3SyncService.LoadSettingsAsync(token);
            if (!SyncScheduleTarget.Same(_s3SyncStoredSettings, current)) return;
            _s3SyncStoredSettings = current;
            var settings = current.Settings;
            if (current.Suspended || !settings.Enabled || !settings.AutomaticSyncEnabled || !settings.IsConfigured
                || _s3DeletionConfirmationPending || _s3SyncCancelledByUser)
                return;

            if (_bookOpenInProgress > 0 || _readerCloseInProgress != 0)
            {
                _pendingRemoteSyncAfterReader = true;
                return;
            }
            if (_s3SyncBusy)
            {
                _pendingRemoteSyncAfterCurrentSync = true;
                return;
            }

            await RunS3SyncAsync(silent: true, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            SoftwareLog.ErrorWithoutMessage("sync.auto.remote", exception);
            var errorMessage = exception.Message;
            Func<string> errorFactory = () => UiText.Localize(errorMessage);
            SetLocalizedStatusText(S3SyncStatusText,
                () => T("自动 云端同步失败：{0}", errorFactory()));
            UpdateS3SyncIndicator(S3SyncIndicatorState.Failed, errorFactory);
        }
    }

    private async Task RunLifecycleS3SyncAsync(bool waitForExistingSync = false, CancellationToken cancellationToken = default)
    {
        if (!_stage3Ready)
            return;

        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token, cancellationToken);
        var token = linkedCancellation.Token;
        try
        {
            if (!_appSettings.NetworkEnabled)
            {
                if (waitForExistingSync) await WaitForS3SyncAsync(token);
                return;
            }

            var current = await _s3SyncService.LoadSettingsAsync(token);
            if (!SyncScheduleTarget.Same(_s3SyncStoredSettings, current))
            {
                if (waitForExistingSync) await WaitForS3SyncAsync(token);
                return;
            }
            _s3SyncStoredSettings = current;
            var settings = current.Settings;
            if (current.Suspended || !settings.Enabled || !settings.AutomaticSyncEnabled || !settings.IsConfigured
                || _s3DeletionConfirmationPending || _s3SyncCancelledByUser)
            {
                if (waitForExistingSync) await WaitForS3SyncAsync(token);
                return;
            }

            if (waitForExistingSync)
            {
                // Exit is a single best-effort flush after durable local saves.
                // The next startup always reconciles disk against the last
                // published per-target baseline, including after a failed exit.
                await WaitForS3SyncAsync(token);
                if (!_localSyncChanges.CanFlushAtExit(DateTimeOffset.UtcNow)
                    || _s3DeletionConfirmationPending || _s3SyncCancelledByUser) return;
                await RunS3SyncAsync(silent: true, token);
                return;
            }

            if (_s3SyncBusy || !IsAutomaticS3SyncReady()) return;
            if (HasPendingS3LocalChanges)
            {
                await RunPendingS3LocalChangeSyncAsync();
                return;
            }
            if (_localSyncChanges.Delay(DateTimeOffset.UtcNow) == TimeSpan.Zero)
                await RunS3SyncAsync(silent: true, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            SoftwareLog.ErrorWithoutMessage("sync.auto", exception);
            var errorMessage = exception.Message;
            Func<string> errorFactory = () => UiText.Localize(errorMessage);
            SetLocalizedStatusText(S3SyncStatusText,
                () => T("自动 云端同步失败：{0}", errorFactory()));
            UpdateS3SyncIndicator(S3SyncIndicatorState.Failed, errorFactory);
        }
    }

    private async Task WaitForS3SyncAsync(CancellationToken cancellationToken = default)
    {
        if (_s3SyncCompletion is { } completion)
        {
            using var registration = cancellationToken.Register(() =>
                Dispatcher.UIThread.Post(() => _s3SyncCancellation?.Cancel()));
            await completion.Task.WaitAsync(cancellationToken);
        }
    }

    private async Task CompleteWindowCloseAfterS3SyncAsync()
    {
        try
        {
            _s3LocalChangeSyncTimer.Stop();
            if (!await PrepareSettingsForExitAsync()) return;
            SettingsPage.IsEnabled = false;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
            cancellation.CancelAfter(TimeSpan.FromSeconds(30));
            _s3SyncExitCancellation = cancellation;
            try
            {
                if (!_skipS3SyncOnExit)
                {
                    if (_s3SyncBusy || (HasPendingS3LocalChanges && _s3SyncStoredSettings.Settings is { Enabled: true, AutomaticSyncEnabled: true }))
                        SetS3SyncStatus(() => T("正在退出前同步…"), silent: false);
                    await RunLifecycleS3SyncAsync(waitForExistingSync: true, cancellation.Token).WaitAsync(cancellation.Token);
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                _s3SyncCancellation?.Cancel();
            }
            // The close flag is set only after all pending and in-flight
            // settings writes have completed successfully.
            if (!await FlushAppSettingsAsync()) return;
            await StopMcpRuntimeAsync();
            _allowWindowCloseForS3Sync = true;
            Close();
        }
        catch (Exception exception)
        {
            ShowSettingsCapsule(T("退出前保存失败：{0}", UiText.Localize(exception.Message)), 4000);
        }
        finally
        {
            _s3SyncExitCancellation = null;
            if (!_allowWindowCloseForS3Sync)
            {
                SettingsPage.IsEnabled = true;
                _s3SyncExitInProgress = false;
                if (IsAutomaticS3SyncReady()) ScheduleS3LocalChangeSync(S3LocalChangeSyncDebounce);
            }
        }
    }

    private async Task RunAutomaticS3SyncIfDueAsync()
    {
        if (_s3SyncBusy || !IsAutomaticS3SyncReady()) return;
        try
        {
            var settings = _s3SyncStoredSettings.Settings;
            if (!settings.Enabled || !settings.AutomaticSyncEnabled) return;
            if (ShouldAutoSyncLocalChangesNow)
            {
                await RunPendingS3LocalChangeSyncAsync();
                return;
            }
            if (IsReaderOpenForSync) return;
            var now = DateTimeOffset.UtcNow;
            var sseLive = settings.Provider == SyncProvider.OfficialCloud
                && _officialCloudChangeListener?.IsConnected == true;
            var effectiveIntervalMinutes = settings.Provider == SyncProvider.OfficialCloud
                ? (sseLive ? Math.Max(settings.IntervalMinutes, 30) : Math.Min(settings.IntervalMinutes, 5))
                : settings.IntervalMinutes;
            if (_localSyncChanges.Delay(now) > TimeSpan.Zero ||
                !AutomaticSyncCoordinator.IsDue(false, _lastS3SyncAt, now, effectiveIntervalMinutes))
                return;
            await RunS3SyncAsync(silent: true);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            SoftwareLog.ErrorWithoutMessage("sync.auto", exception);
            var errorMessage = exception.Message;
            Func<string> errorFactory = () => UiText.Localize(errorMessage);
            SetLocalizedStatusText(S3SyncStatusText,
                () => T("自动 云端同步失败：{0}", errorFactory()));
            UpdateS3SyncIndicator(S3SyncIndicatorState.Failed, errorFactory);
        }
    }
}
