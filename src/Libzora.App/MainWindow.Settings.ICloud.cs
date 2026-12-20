using Avalonia.Controls;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

public partial class MainWindow
{
    private SyncProviderReadiness _iCloudReadiness = new(SyncProviderReadinessState.Checking);
    private CancellationTokenSource? _iCloudReadinessCancellation;
    private int _iCloudReadinessVersion;

    private async Task RefreshICloudReadinessAsync()
    {
        _iCloudReadinessCancellation?.Cancel();
        var version = ++_iCloudReadinessVersion;
        if (SelectedSyncProvider != SyncProvider.ICloud || IsSelectedDesktopCloudSyncRestricted
            || _lifetimeCancellation.IsCancellationRequested) return;
        _iCloudReadiness = new(SyncProviderReadinessState.Checking);
        UpdateS3SettingsActions();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
        _iCloudReadinessCancellation = cancellation;
        try
        {
            var snapshot = ReadS3SyncSettingsFromControls();
            var checkedStatus = await _s3SyncService.CheckProviderReadinessAsync(snapshot, cancellation.Token);
            if (cancellation.IsCancellationRequested || version != _iCloudReadinessVersion
                || SelectedSyncProvider != SyncProvider.ICloud) return;
            _iCloudReadiness = checkedStatus;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (version == _iCloudReadinessVersion && !cancellation.IsCancellationRequested)
                _iCloudReadiness = new(SyncProviderReadinessState.Unavailable, exception is DeviceFeatureRequiredException
                    ? exception.Message == SyncBuyoutSession.Requirement
                        ? UiText.Get("当前账号暂无 iCloud 同步权益。")
                        : UiText.Localize(exception.Message)
                    : null);
        }
        finally
        {
            if (ReferenceEquals(_iCloudReadinessCancellation, cancellation)) _iCloudReadinessCancellation = null;
            if (version == _iCloudReadinessVersion && !_lifetimeCancellation.IsCancellationRequested)
                UpdateS3SettingsActions();
        }
    }

    private void UpdateICloudReadinessControls()
    {
        if (SelectedSyncProvider != SyncProvider.ICloud || ICloudReadinessTitleText is null) return;
        SetLocalizedStatusText(ICloudReadinessTitleText, () => _iCloudReadiness.Title);
        SetLocalizedStatusText(ICloudReadinessDetailText,
            () => _iCloudReadiness.Message is { } message ? UiText.Localize(message) : string.Empty);
        ICloudReadinessDetailText.IsVisible = !string.IsNullOrWhiteSpace(_iCloudReadiness.Message);
        ICloudHelpText.IsVisible = _iCloudReadiness.CanSync;
        var interactive = !_s3SyncBusy && !_s3SettingsSaving;
        var enabled = S3SyncEnabledCheck.IsChecked == true;
        ICloudRecheckButton.IsVisible = !_iCloudReadiness.CanSync && _iCloudReadiness.State != SyncProviderReadinessState.Checking;
        ICloudRecheckButton.IsEnabled = interactive;
        S3SyncEnabledCheck.IsEnabled = interactive && (enabled || _iCloudReadiness.CanSync);
        S3AutomaticSyncCheck.IsEnabled = S3DownloadBookFilesCheck.IsEnabled = interactive && enabled && _iCloudReadiness.CanSync;
        S3TestConnectionButton.IsEnabled = false;
        S3SyncNowButton.IsEnabled &= enabled && _iCloudReadiness.CanSync;
        // Key edits still need a confirmation; ordinary iCloud switches save themselves.
        S3SaveSettingsButton.IsEnabled = interactive && S3SaveSettingsButton.IsVisible
            && (!enabled || _iCloudReadiness.CanSync);
    }

    private S3SyncSettings ReadICloudSettingsFromControls()
    {
        var saved = _s3SyncStoredSettings.Settings;
        var enabled = S3SyncEnabledCheck.IsChecked == true;
        return S3SyncSettings.Normalize(saved with
        {
            Provider = SyncProvider.ICloud,
            AccountRegion = _modules.DataRegion,
            Enabled = enabled,
            AutomaticSyncEnabled = S3AutomaticSyncCheck.IsChecked == true,
            DownloadBookFilesOnSync = S3DownloadBookFilesCheck.IsChecked == true,
            EncryptionKey = S3EncryptionKeyBox.Text ?? string.Empty,
            Prefix = !enabled && saved.Provider == SyncProvider.ICloud ? saved.Prefix : "libzora"
        });
    }

    private async Task PersistICloudToggleAsync(ToggleSwitch toggle)
    {
        var saved = _s3SyncStoredSettings.Settings;
        var enabling = toggle == S3SyncEnabledCheck && toggle.IsChecked == true;
        var version = _s3SettingsEditVersion;
        try
        {
            if (toggle != S3SyncEnabledCheck && (!saved.Enabled || saved.Provider != SyncProvider.ICloud)) return;
            if (S3SyncEnabledCheck.IsChecked == true && !_iCloudReadiness.CanSync) return;
            if (!await SaveS3SyncSettingsFromControlsAsync()) return;
            if (enabling && SelectedSyncProvider == SyncProvider.ICloud && !_s3SettingsDirty
                && _s3SyncStoredSettings.Settings is { Provider: SyncProvider.ICloud, Enabled: true })
                await RunS3SyncAsync(silent: false);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SetLocalizedStatusText(S3SyncStatusText, () => UiText.Localize(exception.Message));
        }
        finally
        {
            // A failed verification or cancelled confirmation must not leave a
            // switch showing a value which never reached the settings store.
            if (version == _s3SettingsEditVersion && SelectedSyncProvider == SyncProvider.ICloud)
            {
                var current = _s3SyncStoredSettings.Settings;
                _suppressS3SettingsDraftTracking = true;
                try
                {
                    if (toggle == S3SyncEnabledCheck) toggle.IsChecked = current.Provider == SyncProvider.ICloud && current.Enabled;
                    else if (toggle == S3AutomaticSyncCheck) toggle.IsChecked = current.AutomaticSyncEnabled;
                    else toggle.IsChecked = current.DownloadBookFilesOnSync;
                }
                finally { _suppressS3SettingsDraftTracking = false; }
                UpdateS3SettingsDraftState();
            }
        }
    }

    private async void ICloudRecheckButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        await RefreshICloudReadinessAsync();
}
