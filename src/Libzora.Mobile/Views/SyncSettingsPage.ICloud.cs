using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Mobile.Views;

public partial class SyncSettingsPage
{
    private SyncProviderReadiness _iCloudReadiness = new(SyncProviderReadinessState.Checking);
    private CancellationTokenSource? _readinessCancellation;
    private int _readinessVersion;
    private Window? _readinessWindow;

    internal async Task RefreshICloudReadinessAsync()
    {
        _readinessCancellation?.Cancel();
        var revision = ++_readinessVersion;
        if (_provider != SyncProvider.ICloud || _modules is null || _stored is null || _lifetime.IsCancellationRequested) return;
        _iCloudReadiness = new(SyncProviderReadinessState.Checking);
        UpdateICloudReadinessControls();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _readinessCancellation = cancellation;
        try
        {
            var checkedStatus = await _modules.Sync.Service.CheckProviderReadinessAsync(ReadSettings(), cancellation.Token);
            if (cancellation.IsCancellationRequested || _provider != SyncProvider.ICloud || revision != _readinessVersion) return;
            _iCloudReadiness = checkedStatus;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!cancellation.IsCancellationRequested && revision == _readinessVersion)
                _iCloudReadiness = new(SyncProviderReadinessState.Unavailable,
                    UiText.Get("当前应用无法访问 iCloud 云盘，请检查 iCloud 设置和应用权限。"));
        }
        finally
        {
            if (ReferenceEquals(_readinessCancellation, cancellation)) _readinessCancellation = null;
            if (revision == _readinessVersion && !_lifetime.IsCancellationRequested) SetBusy(_busy);
        }
    }

    private void UpdateICloudReadinessControls()
    {
        if (_provider != SyncProvider.ICloud) return;
        ICloudReadinessTitleText.Text = _iCloudReadiness.Title;
        ICloudReadinessDetailText.Text = UiText.Localize(_iCloudReadiness.Message
            ?? "iCloud 同步使用系统 Apple 账户，无需登录 Libzora 账号。");
        ICloudAccountHintText.Text = UiText.Get("iCloud 同步使用系统 Apple 账户，无需登录 Libzora 账号。");
        ICloudRecheckButton.Content = UiText.Get("重新检查");
        ICloudRecheckButton.IsEnabled = !_busy;
        SyncNowButton.IsEnabled = !_busy && _iCloudReadiness.CanSync;
        TestButton.IsEnabled = !_busy && _iCloudReadiness.CanSync;
        SaveButton.IsEnabled = !_busy && (EnabledSwitch.IsChecked != true || _iCloudReadiness.CanSaveEnabled);
        EnabledSwitch.IsEnabled = !_busy && (EnabledSwitch.IsChecked == true || _iCloudReadiness.CanSaveEnabled);
        AutomaticSwitch.IsEnabled = !_busy && (AutomaticSwitch.IsChecked == true || _iCloudReadiness.CanSaveEnabled);
    }

    private bool BlockUnavailableICloud()
    {
        if (_provider != SyncProvider.ICloud || _iCloudReadiness.CanSync) return false;
        ShowStatus(UiText.Localize(_iCloudReadiness.Message ?? _iCloudReadiness.Title));
        return true;
    }

    private async void OnICloudRecheckClick(object? sender, RoutedEventArgs e) => await RefreshICloudReadinessAsync();
    private async void OnICloudWindowActivated(object? sender, EventArgs e) => await RefreshICloudReadinessAsync();
}
