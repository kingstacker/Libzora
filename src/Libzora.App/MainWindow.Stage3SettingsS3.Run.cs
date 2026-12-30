using System.Diagnostics;
using Avalonia;
using Avalonia.Threading;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

/// <summary>
/// Sync run and post-sync refresh.
/// </summary>
public partial class MainWindow
{
    private long _promptedCloudRestoreEpoch;

    private async Task<bool> RunS3SyncAsync(bool silent, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!silent && (_s3SettingsDirty || _s3SettingsSaving))
        {
            OpenSettingsExpander("Data", SettingsS3Expander);
            SetS3SyncStatus(() => T("请先保存或放弃 同步配置修改，再执行同步。"), silent: false);
            return false;
        }
        if (!silent && !await FlushAppSettingsAsync()) return false;
        if (_readingDataResetBusy)
        {
            if (!silent) SetS3SyncStatus(() => T("阅读数据正在重置，请完成后再执行云端同步。"), silent: false);
            return false;
        }
        if (_backupBusy)
        {
            if (!silent) SetS3SyncStatus(() => T("备份任务正在进行，请完成后再执行 云端同步。"), silent: false);
            return false;
        }
        if (_s3SyncBusy)
        {
            if (_s3SyncCompletion is { } completion)
            {
                await WaitForS3SyncAsync(cancellationToken);
                return await completion.Task;
            }
            return false;
        }
        if (!_appSettings.NetworkEnabled)
        {
            if (!silent)
            {
                Func<string> statusFactory = () => T("请先开启“允许网络功能”。");
                SetS3SyncStatus(statusFactory, silent: false);
                UpdateS3SyncIndicator(S3SyncIndicatorState.Failed, statusFactory);
            }
            return false;
        }
        if (_bookOpenInProgress > 0 || _readerCloseInProgress != 0)
        {
            if (!silent) SetS3SyncStatus(() => T("请先返回书库，再执行同步。"), silent: false);
            return false;
        }
        if (!silent && (_readerDocument is not null || _readerIsPdf))
        {
            SetS3SyncStatus(() => T("请先返回书库，再执行同步。"), silent: false);
            return false;
        }

        var scheduledFor = _s3SyncStoredSettings;
        var localChangeVersionAtStart = _localSyncChanges.BeginPass();
        var succeeded = false;
        var refreshAfterFailure = false;
        string? syncFinalLogMessage = null;
        var syncFinalLogIsError = false;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token, cancellationToken);
        var token = cancellation.Token;
        // Claim the sync slot before the first await. Saving/loading settings
        // can yield to the dispatcher; without claiming it here, a manual
        // click and an automatic tick could both start an S3 operation.
        _s3SyncBusy = true;
        _crossProcessDataRefreshTimer?.Stop();
        _s3TestConnectionCancellation?.Cancel();
        _s3SyncCancellation = cancellation;
        if (!silent) _s3SyncCancelledByUser = false;
        _s3SyncCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        SetS3SyncControlsBusy(true);
        long? cloudRestoreRequiredEpoch = null;
        try
        {
            if (_s3SettingsSaveTask is { IsCompleted: false } saving && !await saving) return false;
            var current = await _s3SyncService.LoadSettingsAsync(token);
            if (silent && (current.Suspended || !SyncScheduleTarget.Same(scheduledFor, current)
                || !current.Settings.Enabled || !current.Settings.AutomaticSyncEnabled
                || !_appSettings.NetworkEnabled)) return false;
            if (!SyncScheduleTarget.Same(_s3SyncStoredSettings, current))
            {
                _localSyncChanges.SwitchTarget();
                _lastS3SyncAt = null;
                ClearS3SyncHistory();
            }
            _s3SyncStoredSettings = current;
            if (!IsDesktopCloudSyncAllowed(current.Settings.Provider))
            {
                if (!silent) SetS3SyncStatus(() => T(AccountService.InternalBetaSyncRequirement), silent: false);
                return false;
            }
            if (silent) _localSyncChanges.AutomaticStarted(DateTimeOffset.UtcNow);
            if (_s3SyncStoredSettings.Settings.Provider == SyncProvider.ICloud)
            {
                var readiness = await _s3SyncService.CheckProviderReadinessAsync(_s3SyncStoredSettings.Settings, token);
                _iCloudReadiness = readiness;
                if (!readiness.CanSync)
                {
                    if (!silent) SetS3SyncStatus(() => UiText.Localize(readiness.Message ?? readiness.Title), silent: false);
                    return false;
                }
            }

            var settings = _s3SyncStoredSettings.Settings;
            if (!settings.HasChosenCustomProvider)
            {
                Func<string> confirmationStatusFactory =
                    () => T("请确认自备 S3 / WebDAV 连接信息并保存后再同步。");
                SetS3SyncStatus(confirmationStatusFactory, silent);
                UpdateS3SyncIndicator(S3SyncIndicatorState.NotConfigured, confirmationStatusFactory);
                return false;
            }
            var validation = settings.Validate();
            if (validation is not null)
            {
                Func<string> validationStatusFactory = () => UiText.Localize(validation);
                SetS3SyncStatus(validationStatusFactory, silent);
                if (!silent)
                {
                    UpdateS3SyncIndicator(S3SyncIndicatorState.Failed, validationStatusFactory);
                }
                else
                {
                    UpdateS3SyncIndicator(S3SyncIndicatorState.NotConfigured, validationStatusFactory);
                }
                return false;
            }

            UpdateS3SyncIndicator(S3SyncIndicatorState.Syncing);
            SetS3SyncStatus(() => T("正在同步到 {0}…", settings.ProviderName), silent);
            BeginS3SyncLiveTracking(settings.ProviderName);
            Guid? earlyRefreshedReaderBookFileId = null;
            var progress = new DesktopSyncProgress(
                message =>
                {
                    if (!ReferenceEquals(_s3SyncCancellation, cancellation) || token.IsCancellationRequested)
                        return;

                    void ApplyProgressOnUiThread()
                    {
                        if (ReferenceEquals(_s3SyncCancellation, cancellation) && !token.IsCancellationRequested)
                        {
                            SetS3SyncStatus(() => UiText.Localize(message), silent);
                            UpdateS3SyncLiveMessage(message);
                        }
                    }

                    // S3 progress can be reported by an SDK worker thread. Both
                    // localization (it resolves Avalonia resources) and the
                    // status controls must therefore run on the UI thread.
                    if (Dispatcher.UIThread.CheckAccess())
                        ApplyProgressOnUiThread();
                    else
                        Dispatcher.UIThread.Post(ApplyProgressOnUiThread);
                },
                fileProgress =>
                {
                    if (!ReferenceEquals(_s3SyncCancellation, cancellation) || token.IsCancellationRequested)
                        return;
                    void ApplyBookProgress()
                    {
                        if (!ReferenceEquals(_s3SyncCancellation, cancellation) || token.IsCancellationRequested)
                            return;
                        UpdateS3SyncLiveFileProgress(fileProgress);
                        ApplyBookSyncProgress(fileProgress);
                    }
                    if (Dispatcher.UIThread.CheckAccess())
                        ApplyBookProgress();
                    else
                        Dispatcher.UIThread.Post(ApplyBookProgress);
                },
                remoteApplied =>
                {
                    if (!remoteApplied.Changed
                        || !ReferenceEquals(_s3SyncCancellation, cancellation)
                        || token.IsCancellationRequested)
                        return;
                    void ApplyEarlyReaderRefresh()
                    {
                        if (!ReferenceEquals(_s3SyncCancellation, cancellation) || token.IsCancellationRequested)
                            return;
                        if (_bookOpenInProgress > 0)
                        {
                            _pendingOpenReaderRefreshAfterS3Sync = true;
                        }
                        else if (ReaderRoot.IsVisible && _readerBookFile is { } openFile)
                        {
                            earlyRefreshedReaderBookFileId = openFile.Id;
                            _ = RefreshOpenReaderAfterS3SyncAsync();
                        }
                    }
                    if (Dispatcher.UIThread.CheckAccess())
                        ApplyEarlyReaderRefresh();
                    else
                        Dispatcher.UIThread.Post(ApplyEarlyReaderRefresh);
                });
            refreshAfterFailure = true;
            var deferredProgressBookFileId = !UseDeltaReadingSync && !_s3SyncExitInProgress && ReaderRoot.IsVisible
                ? _readerBookFile?.Id
                : null;
            var result = await SyncDeletionCoordinator.RunAsync(
                (options, syncToken) => _s3SyncService.SyncAsync(
                    _s3SyncStoredSettings.DeviceId,
                    settings,
                    progress,
                    syncToken,
                    deferredProgressBookFileId is { } deferredId
                        ? (options ?? new S3SyncOptions()) with { DeferredProgressBookFileId = deferredId }
                        : options),
                async (exception, syncToken) =>
                {
                    _s3DeletionConfirmationPending = true;
                    _s3LocalChangeSyncTimer.Stop();
                    var errorMessage = exception.Message;
                    Func<string> errorFactory = () => UiText.Localize(errorMessage);
                    SetS3SyncStatus(
                        () => errorFactory() + " " + T("请点击“立即同步”审核并确认删除。"),
                        silent);
                    UpdateS3SyncIndicator(S3SyncIndicatorState.ConfirmationRequired, errorFactory);
                    var message = errorFactory();
                    if (silent || _s3SyncExitInProgress || !await ConfirmAsync(
                            T("确认同步删除"), message + "\n\n" + T("继续后，这些删除会同步到其他设备。"),
                            T("同步这些删除"), syncToken))
                        return false;
                    _s3DeletionConfirmationPending = false;
                    UpdateS3SyncIndicator(S3SyncIndicatorState.Syncing);
                    return true;
                }, token);
            if (result is null) return false;
            await RefreshAfterS3SyncAsync(result, token, earlyRefreshedReaderBookFileId);
            refreshAfterFailure = false;
            var warningMessage = result.Warning;
            var isPartial = result.IsPartial;
            var changed = result.Changed;
            var booksAdded = result.BooksAdded;
            var filesDownloaded = result.FilesDownloaded;
            var annotationsApplied = result.AnnotationsApplied;
            string BuildStatus()
            {
                var status = isPartial
                    ? T("同步未完成：新增 {0} 本书，下载 {1} 个文件；部分数据未能同步，请重试。", booksAdded, filesDownloaded)
                    : changed
                    ? T("同步完成：新增 {0} 本书，下载 {1} 个文件，应用 {2} 条批注；正文将在打开时按需下载。", booksAdded, filesDownloaded, annotationsApplied)
                    : T("同步完成，当前已是最新。 ");
                if (!string.IsNullOrWhiteSpace(warningMessage)) status += " " + UiText.Localize(warningMessage);
                return status;
            }
            SetS3SyncStatus(BuildStatus, silent);
            syncFinalLogMessage = BuildStatus().Trim();
            syncFinalLogIsError = isPartial;
            succeeded = !isPartial;
            if (succeeded)
                _localSyncChanges.MarkSynced(localChangeVersionAtStart);
            // A write that landed while the network operation was running is
            // deliberately left pending and is shown as such. This avoids a
            // misleading green check between the two sync passes.
            UpdateS3SyncIndicator(
                isPartial || !string.IsNullOrWhiteSpace(warningMessage)
                    ? S3SyncIndicatorState.Warning
                    : HasPendingS3LocalChanges
                    ? S3SyncIndicatorState.Pending
                    : S3SyncIndicatorState.Succeeded,
                isPartial || !string.IsNullOrWhiteSpace(warningMessage) ? BuildStatus : null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Func<string> statusFactory = () => T("云端同步已取消。");
            syncFinalLogMessage = statusFactory();
            SetS3SyncStatus(statusFactory, silent);
            UpdateS3SyncIndicator(S3SyncIndicatorState.Warning, statusFactory);
        }
        catch (Exception exception)
        {
            if (exception is CloudRestoreRequiredException restoreRequired)
                cloudRestoreRequiredEpoch = restoreRequired.CloudEpoch;
            if (exception is SyncRateLimitedException { RetryAfter: { } delay })
                _localSyncChanges.Throttle(DateTimeOffset.UtcNow, delay);
            else if (exception is AccountApiException { RetryAfterSeconds: int seconds })
                _localSyncChanges.Throttle(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(seconds));
            SoftwareLog.ErrorWithoutMessage("sync.run", exception, ("silent", silent));
            var errorMessage = exception.Message;
            Func<string> errorFactory = () => UiText.Localize(errorMessage);
            syncFinalLogMessage = cloudRestoreRequiredEpoch is not null
                ? errorFactory()
                : T("云端同步失败：{0}", errorFactory());
            syncFinalLogIsError = true;
            SetS3SyncStatus(
                () => cloudRestoreRequiredEpoch is not null
                    ? errorFactory()
                    : T("云端同步失败：{0}", errorFactory()),
                silent);
            UpdateS3SyncIndicator(
                cloudRestoreRequiredEpoch is not null
                    ? S3SyncIndicatorState.ConfirmationRequired
                    : S3SyncIndicatorState.Failed,
                errorFactory);
        }
        finally
        {
            // A failure after the merge (for example an upload cancellation)
            // must not leave the library displaying rows already changed on disk.
            if (refreshAfterFailure && !_lifetimeCancellation.IsCancellationRequested)
            {
                try
                {
                    if (_s3RemoteSettingsChanged)
                        await RefreshSettingsAfterS3SyncAsync(_lifetimeCancellation.Token);
                    await RefreshLibraryAfterS3SyncAsync(_lifetimeCancellation.Token);
                    await RefreshS3AffectedViewsAsync();
                }
                catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
                catch (Exception exception) { Debug.WriteLine($"S3 library refresh failed: {exception.Message}"); }
            }
            // Cover delayed WAL/checkpoint notifications from our own sync.
            // Real service DataChanged events still advance the pending version.
            _lastInProcessDataChangeUtc = DateTime.UtcNow;
            ClearAllBookSyncTransferProgress();
            _s3SyncBusy = false;
            _s3SyncCancellation = null;
            EndS3SyncLiveTracking(syncFinalLogMessage, syncFinalLogIsError);
            _s3SyncCompletion?.TrySetResult(succeeded);
            _s3SyncCompletion = null;
            SetS3SyncControlsBusy(false);
            // A write or remote SSE signal that landed while the network
            // operation was running needs one follow-up pass. Never acknowledge
            // a newer version on partial success.
            if (cloudRestoreRequiredEpoch is not null)
            {
                _pendingRemoteSyncAfterCurrentSync = false;
                _s3LocalChangeSyncTimer.Stop();
            }
            else if (_pendingRemoteSyncAfterCurrentSync && !_lifetimeCancellation.IsCancellationRequested && IsAutomaticS3SyncReady())
            {
                if (_bookOpenInProgress > 0 || _readerCloseInProgress != 0)
                {
                    _pendingRemoteSyncAfterCurrentSync = false;
                    _pendingRemoteSyncAfterReader = true;
                }
                else
                {
                    var remoteDelay = _localSyncChanges.RemotePushDelay(DateTimeOffset.UtcNow);
                    if (remoteDelay == TimeSpan.Zero)
                    {
                        _pendingRemoteSyncAfterCurrentSync = false;
                        Dispatcher.UIThread.Post(() => _ = RunRemotePushS3SyncAsync());
                    }
                    else
                    {
                        ScheduleS3LocalChangeSync(remoteDelay);
                    }
                }
            }
            else
            {
                ScheduleS3LocalChangeSync(S3LocalChangeSyncDebounce);
            }
        }

        if (cloudRestoreRequiredEpoch is { } restoreEpoch
            && !_s3SyncExitInProgress
            && !_lifetimeCancellation.IsCancellationRequested
            && (!silent || _promptedCloudRestoreEpoch != restoreEpoch))
        {
            _promptedCloudRestoreEpoch = restoreEpoch;
            await ShowMessageAsync(
                T("云端书库已恢复"),
                T("其他设备已将云端书库回退到历史快照。为避免覆盖已恢复的数据，当前设备的同步已暂停。请打开历史快照应用云端版本。"),
                secondaryActionText: T("历史快照"),
                secondaryAction: () => CloudHistory_Click(null, new Avalonia.Interactivity.RoutedEventArgs()));
        }

        return succeeded;
    }

    private async Task RefreshAfterS3SyncAsync(S3SyncResult result, CancellationToken token,
        Guid? earlyRefreshedReaderBookFileId = null)
    {
        _s3DeletionConfirmationPending = false;
        _lastS3SyncAt = DateTimeOffset.UtcNow;
        _lastS3SyncResult = result;

        // Refresh the active reader before heavier library-wide work unless
        // the early remote merge has already updated it.
        var skipOpenReader = earlyRefreshedReaderBookFileId is { } refreshedFileId
            && _readerBookFile?.Id == refreshedFileId;
        if (!skipOpenReader)
        {
            if (_bookOpenInProgress > 0)
                _pendingOpenReaderRefreshAfterS3Sync = true;
            else if (ReaderRoot.IsVisible)
                await RefreshOpenReaderAfterS3SyncAsync();
        }

        if (result.SettingsApplied > 0 || _s3RemoteSettingsChanged)
            await RefreshSettingsAfterS3SyncAsync(token);

        if (result.Changed)
            await RefreshLibraryAfterS3SyncAsync(token);
        else
            // A local book can become synced without changing any SQLite rows.
            await RefreshBookSyncStatusesAsync(token);

        // Remote writes bypass the ReaderDataService change event.
        await RefreshS3AffectedViewsAsync(skipOpenReader: true);
    }

    private async Task RefreshLibraryAfterS3SyncAsync(CancellationToken cancellationToken)
    {
        await RefreshLibraryDataAsync(cancellationToken);
        SetupFilterControls();
        await RefreshCollectionsAsync();
        UpdateLibraryUi();
    }

    private async Task RefreshS3AffectedViewsAsync(bool skipOpenReader = false)
    {
        // S3 merges write the reader database directly, so ReaderDataService
        // does not emit its local change event. Keep every reader-facing view
        // and the open reader itself in sync even when already visible.
        if (!skipOpenReader)
        {
            if (_bookOpenInProgress > 0)
                _pendingOpenReaderRefreshAfterS3Sync = true;
            else if (ReaderRoot.IsVisible)
                await RefreshOpenReaderAfterS3SyncAsync();
        }
        MarkReadingMaterialsDirty();
        if (ReadingDashboardPage.IsVisible)
            await RefreshReadingDashboardAsync();
        if (ReadingMaterialsPage.IsVisible)
            await RefreshReadingMaterialsAsync();
        if (LibraryDetailPane.IsVisible && _selectedCard is not null)
            await RefreshBookReflectionDetailsAsync(_selectedCard.Book.Id);
        if (SettingsTrashExpander.IsExpanded)
            await RefreshTrashItemsAsync();
    }

    private async Task RefreshSettingsAfterS3SyncAsync(CancellationToken cancellationToken)
    {
        if (!await FlushAppSettingsAsync()) return;
        var editVersion = _appSettingsEditVersion;
        var previousEmail = _kindleEmailSettings;
        var refreshedSettings = await _appSettingsStore.LoadAsync(cancellationToken);
        var refreshedEmail = await _kindleEmailSettingsStore.LoadAsync(cancellationToken);
        var refreshedAi = await _aiSettingsStore.LoadAsync(cancellationToken);
        var preserveEmail = !KindleEmailSettingsEqual(ReadKindleEmailDraft(), previousEmail);
        if (_appSettingsEditVersion != editVersion)
        {
            if (!await FlushAppSettingsAsync()) return;
        }
        else _appSettings = refreshedSettings;
        _kindleEmailSettings = refreshedEmail;
        _readerAiSettings = refreshedAi;
        if (Application.Current is App app) app.ApplyLanguage(_appSettings.UiLanguage);
        PopulateSettingsControlsCore(_s3SettingsDirty, preserveEmail);
        ApplyReaderAiSettingsToControls();
        _s3RemoteSettingsChanged = false;
    }

    internal void ApplyBookSyncProgress(S3SyncFileProgress progress)
    {
        if (progress.BookId is not { } bookId) return;
        if (progress.BookUploadRatio is { } upload)
            UpdateBookSyncTransferProgress(bookId, upload, isDownload: false);
        else if (progress.TotalBytes > 0 && progress.Stage is S3SyncFileStage.Downloading or S3SyncFileStage.Downloaded)
        {
            var ratio = Math.Clamp((double)progress.CompletedBytes / progress.TotalBytes, 0d, 1d);
            UpdateBookSyncTransferProgress(bookId, ratio, isDownload: true);
        }
    }

    private void UpdateBookSyncTransferProgress(Guid bookId, double? progress, bool isDownload)
    {
        foreach (var card in ViewModel.Books)
            if (card.Book.Id == bookId) card.SetSyncTransferProgress(progress, isDownload);
        foreach (var shelfItem in ViewModel.ShelfBooks)
        {
            if (shelfItem.Book.Id == bookId)
                shelfItem.SetSyncTransferProgress(progress, isDownload);
            else if (shelfItem.IsSeriesStack && shelfItem.SeriesMembers.Any(m => m.Book.Id == bookId))
                shelfItem.NotifySeriesTransferProgressChanged();
        }
    }

    private void ClearAllBookSyncTransferProgress()
    {
        foreach (var card in ViewModel.Books)
            if (card.HasSyncTransferProgress) card.SetSyncTransferProgress(null);
        foreach (var shelfItem in ViewModel.ShelfBooks)
            if (shelfItem.HasSyncTransferProgress) shelfItem.SetSyncTransferProgress(null);
    }

    private sealed class DesktopSyncProgress(
        Action<string> onMessage,
        Action<S3SyncFileProgress> onFile,
        Action<S3SyncRemoteApplied>? onRemoteApplied = null)
        : IProgress<string>, IProgress<S3SyncFileProgress>, IProgress<S3SyncRemoteApplied>
    {
        public void Report(string value) => onMessage(value);
        public void Report(S3SyncFileProgress value) => onFile(value);
        public void Report(S3SyncRemoteApplied value) => onRemoteApplied?.Invoke(value);
    }

    // Basic settings auto-save (WinUI reference MainWindow.Productivity.cs):
    // any toggle/combo/number/text change schedules a 600 ms debounced save so
    // the user never needs the save button for the basic options.
}
