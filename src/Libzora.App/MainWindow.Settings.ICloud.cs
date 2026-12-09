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
        if (SelectedSyncProvider != SyncProvider.ICloud || _lifetimeCancellation.IsCancellationRequested) return;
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
                _iCloudReadiness = new(SyncProviderReadinessState.Unavailable,
                    UiText.Get("当前应用无法访问 iCloud 云盘，请检查 iCloud 设置和应用权限。"));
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
        SetLocalizedStatusText(ICloudReadinessDetailText, () => UiText.Localize(_iCloudReadiness.Message
            ?? "iCloud 同步使用系统 Apple 账户，无需登录 Libzora 账号。"));
        var interactive = !_s3SyncBusy && !_s3SettingsSaving;
        ICloudRecheckButton.IsEnabled = interactive;
        S3SyncEnabledCheck.IsEnabled = interactive
            && (S3SyncEnabledCheck.IsChecked == true || _iCloudReadiness.CanSaveEnabled);
        S3AutomaticSyncCheck.IsEnabled = interactive
            && (S3AutomaticSyncCheck.IsChecked == true || _iCloudReadiness.CanSaveEnabled);
        S3TestConnectionButton.IsEnabled &= _iCloudReadiness.CanSync;
        S3SyncNowButton.IsEnabled &= _iCloudReadiness.CanSync;
        S3SaveSettingsButton.IsEnabled = interactive
            && (_s3SettingsDirty || _iCloudReadiness.State == SyncProviderReadinessState.AccountChanged
                || (_s3SyncStoredSettings.Settings.IsConfigured && !_s3SyncStoredSettings.Settings.HasChosenCustomProvider))
            && (S3SyncEnabledCheck.IsChecked != true || _iCloudReadiness.CanSaveEnabled);
    }

    private async void ICloudRecheckButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        await RefreshICloudReadinessAsync();
}
