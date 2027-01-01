using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

public partial class MainWindow
{
    private CancellationTokenSource? _officialSyncRequest;
    private OfficialCloudStorageStatus? _officialSyncOffer;
    private AccountChangeScope? _officialSyncOfferScope;
    private bool _officialSyncActiveDevice;
    // Presentation only. Every save or transfer obtains its own live authorization.
    private (AccountChangeScope Scope, BetaAccess Access)? _betaSyncAccess;
    private OfficialCloudChangeListener? _officialCloudChangeListener;
    private int _remoteAccountProfileRefreshRunning;
    private int _remoteAccountProfileRefreshPending;
    private long _lastAccountProfileRefreshTicks;
    private static readonly TimeSpan AccountProfileRefreshCooldown = TimeSpan.FromSeconds(30);
    private bool _pendingRemoteSyncAfterReader;
    private bool _pendingRemoteSyncAfterCurrentSync;
    private bool _s3SyncProviderSelectedByUser;
    private bool _wasOfficialSyncSelected;

    private static bool IsFreshSyncProfile(S3SyncSettings settings) =>
        settings == new S3SyncSettings { EncryptionKey = settings.EncryptionKey, AccountRegion = settings.AccountRegion };

    private static AccountChangeScope? OfficialSyncScope(AccountStatus? status) =>
        status is { Region: AccountRegion.International, RequiresDataRestart: false, User: { } user }
        && status.ExpiresAt > DateTimeOffset.UtcNow
            ? new(user.Id, status.Region, status.ServerUrl, status.SessionGeneration) : null;

    private bool RequiresInternalBetaForCloudSync => _modules.Accounts.Service.RequireInternalBetaForCloudSync;

    private bool IsDesktopCloudSyncAllowed(SyncProvider provider) =>
        !RequiresInternalBetaForCloudSync || provider is not (SyncProvider.ICloud or SyncProvider.OfficialCloud)
        || _betaSyncAccess is { } beta && beta.Scope == OfficialSyncScope(_syncAccountStatus)
            && beta.Access.MaySync(_modules.Accounts.Service.Clock.GetUtcNow());

    private bool IsSelectedDesktopCloudSyncRestricted => !IsDesktopCloudSyncAllowed(SelectedSyncProvider);

    // Eligible Beta accounts can see the option before obtaining quota.
    private bool ShouldShowOfficialSync =>
        IsDesktopCloudSyncAllowed(SyncProvider.OfficialCloud)
        && _modules.DataRegion == AccountRegion.International && _syncAccountStatus?.Region != AccountRegion.China
        && (_modules.Accounts.Service.OfficialCloudUsesSandbox
            || _officialSyncOffer?.SyncOffered == true
            || _s3SyncStoredSettings.Settings.Provider == SyncProvider.OfficialCloud);

    private bool CanUseSelectedOfficialCloud =>
        IsDesktopCloudSyncAllowed(SyncProvider.OfficialCloud) && _officialSyncActiveDevice
        && _officialSyncOffer is { SyncAvailable: true } offer
        && (offer.NeverExpires || offer.ExpiresAt > DateTimeOffset.UtcNow)
        && _officialSyncOfferScope is { } scope && scope == OfficialSyncScope(_syncAccountStatus);

    private void ResetOfficialSyncOffer()
    {
        var previous = _officialSyncRequest;
        _officialSyncRequest = null;
        previous?.Cancel();
        _officialSyncOfferScope = null;
        _officialSyncOffer = null;
        _officialSyncActiveDevice = false;
        _betaSyncAccess = null;
        _s3SyncProviderSelectedByUser = false;
        UpdateCloudSyncAvailability();
        UpdateOfficialCloudChangeListener();
    }

    private async Task RefreshOfficialSyncOfferAsync()
    {
        var hasOfficialProvider = _s3SyncService.AvailableProviders.Any(p => p.Provider == SyncProvider.OfficialCloud);
        if (_officialSyncRequest is not null || !_appSettings.NetworkEnabled
            || (!hasOfficialProvider && !RequiresInternalBetaForCloudSync)
            || OfficialSyncScope(_syncAccountStatus) is not { } scope)
            return;
        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token, GetAccountNetworkPermit());
        _officialSyncRequest = refresh;
        UpdateOfficialSyncNotice();
        try
        {
            var accounts = _modules.Accounts.Service;
            BetaAccess? access = null;
            if (RequiresInternalBetaForCloudSync)
            {
                try { access = await accounts.GetBetaCloudSyncAccessAsync(scope, refresh.Token); }
                catch (OperationCanceledException) when (!refresh.IsCancellationRequested) { }
                catch (Exception error) when (error is InvalidOperationException or IOException or InvalidDataException
                    or HttpRequestException or System.Text.Json.JsonException) { }
            }

            if (refresh.IsCancellationRequested || scope != OfficialSyncScope(_syncAccountStatus)) return;
            _betaSyncAccess = access is null ? null : (scope, access);
            if (!IsDesktopCloudSyncAllowed(SyncProvider.OfficialCloud) || !hasOfficialProvider)
            {
                _officialSyncOffer = null;
                _officialSyncOfferScope = null;
                _officialSyncActiveDevice = false;
                UpdateCloudSyncAvailability();
                return;
            }

            async Task<bool> ReadActiveDeviceAsync()
            {
                try
                {
                    var device = await _modules.Accounts.Membership.RefreshAsync(refresh.Token, scope);
                    return device.Membership.AccountId == scope.AccountId
                        && device.Membership.Region == scope.Region && device.IsCurrentDeviceActive;
                }
                catch (Exception error) when (error is InvalidOperationException or IOException or HttpRequestException) { return false; }
            }
            var offerTask = accounts.GetOfficialCloudStorageAsync(scope, refresh.Token);
            var activeTask = ReadActiveDeviceAsync();
            await Task.WhenAll(offerTask, activeTask);
            var offer = await offerTask;
            var active = offer.SyncAvailable && await activeTask;

            if (refresh.IsCancellationRequested || scope != OfficialSyncScope(_syncAccountStatus)) return;
            _officialSyncOfferScope = scope;
            _officialSyncOffer = offer;
            _officialSyncActiveDevice = active;
            UpdateCloudSyncAvailability();
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_officialSyncRequest, refresh)) _officialSyncRequest = null;
            if (!_lifetimeCancellation.IsCancellationRequested) UpdateOfficialSyncNotice();
        }
    }

    private void UpdateCloudSyncAvailability()
    {
        var previous = SelectedProviderDescriptor;
        EnsureSyncProviderItems();
        var saved = S3SyncSettings.Normalize(_s3SyncStoredSettings.Settings);
        if ((previous is not null && !IsDesktopCloudSyncAllowed(previous.Provider))
            || (previous?.Provider == SyncProvider.OfficialCloud && !ShouldShowOfficialSync)
            || (!_s3SyncProviderSelectedByUser && !_s3SettingsDirty && IsFreshSyncProfile(saved)))
            PopulateS3SyncControls();
        else
        {
            UpdateSyncProviderControls();
            UpdateS3SettingsDraftState();
        }

        if (!IsDesktopCloudSyncAllowed(_s3SyncStoredSettings.Settings.Provider))
        {
            _s3LocalChangeSyncTimer.Stop();
            _s3SyncCancellation?.Cancel();
        }
        else if (RequiresInternalBetaForCloudSync && IsAutomaticS3SyncReady())
        {
            if (_lastS3SyncAt is null) _ = RunLifecycleS3SyncAsync();
            else ScheduleS3LocalChangeSync(S3LocalChangeSyncDebounce);
        }
        UpdateOfficialCloudChangeListener();
    }

    private void UpdateOfficialCloudChangeListener()
    {
        if (_lifetimeCancellation.IsCancellationRequested)
        {
            _officialCloudChangeListener?.Configure(false, null, null);
            return;
        }
        var settings = _s3SyncStoredSettings.Settings;
        var scope = OfficialSyncScope(_syncAccountStatus);
        var active = IsAutomaticS3SyncReady()
            && settings.Provider == SyncProvider.OfficialCloud
            && scope is not null
            && OfficialCloudChangeListener.IsAvailable(_modules.Accounts.Service);
        if (!active)
        {
            _officialCloudChangeListener?.Configure(false, null, null);
            return;
        }
        if (_officialCloudChangeListener is null)
        {
            var listener = new OfficialCloudChangeListener(
                _modules.Accounts.Service,
                OnOfficialCloudRemoteChange,
                onReconnected: () => OnOfficialCloudRemoteChange(new OfficialCloudChangeSignal(0, 0, null, "reconnect")));
            _officialCloudChangeListener = listener;
            _lifetimeCancellation.Token.Register(listener.Dispose);
        }
        _officialCloudChangeListener.Configure(true, scope, _s3SyncStoredSettings.DeviceId);
    }

    private void OnOfficialCloudRemoteChange(OfficialCloudChangeSignal signal)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_lifetimeCancellation.IsCancellationRequested) return;
            if (string.Equals(signal.Reason, "avatar", StringComparison.Ordinal))
            {
                _ = RefreshRemoteAccountProfileAsync();
                return;
            }
            if (string.Equals(signal.Reason, "reconnect", StringComparison.Ordinal))
                _ = RefreshRemoteAccountProfileAsync();
            if (!IsAutomaticS3SyncReady()) return;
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
            _pendingRemoteSyncAfterReader = false;
            _pendingRemoteSyncAfterCurrentSync = false;
            _ = RunRemotePushS3SyncAsync();
        });
    }

    private void ResetAccountProfileRefreshCooldown() =>
        Interlocked.Exchange(ref _lastAccountProfileRefreshTicks, 0);

    private void RequestAccountProfileRefresh(bool force = false)
    {
        if (_lifetimeCancellation.IsCancellationRequested || !_appSettings.NetworkEnabled) return;
        if (!force && _officialCloudChangeListener?.IsConnected == true) return;
        var lastTicks = Interlocked.Read(ref _lastAccountProfileRefreshTicks);
        if (Volatile.Read(ref _remoteAccountProfileRefreshRunning) != 0) return;
        if (lastTicks != 0
            && DateTimeOffset.UtcNow.UtcTicks - lastTicks < AccountProfileRefreshCooldown.Ticks)
            return;
        _ = RefreshRemoteAccountProfileAsync();
    }

    private async Task RefreshRemoteAccountProfileAsync()
    {
        if (_lifetimeCancellation.IsCancellationRequested || !_appSettings.NetworkEnabled) return;
        Interlocked.Exchange(ref _remoteAccountProfileRefreshPending, 1);
        if (Interlocked.CompareExchange(ref _remoteAccountProfileRefreshRunning, 1, 0) != 0) return;
        Interlocked.Exchange(ref _remoteAccountProfileRefreshPending, 0);
        try
        {
            var permit = GetAccountNetworkPermit();
            if (permit.IsCancellationRequested) return;
            var current = await _modules.Accounts.Service.GetStatusAsync(validateSession: false, cancellationToken: permit);
            if (!current.IsLoggedIn || current.RequiresDataRestart || !AccountAvailability.IsAccountAvailable(current.Region))
                return;
            await _modules.Accounts.Service.GetStatusAsync(validateSession: true, cancellationToken: permit);
            Interlocked.Exchange(ref _lastAccountProfileRefreshTicks, DateTimeOffset.UtcNow.UtcTicks);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException) { }
        finally
        {
            Interlocked.Exchange(ref _remoteAccountProfileRefreshRunning, 0);
            if (Volatile.Read(ref _remoteAccountProfileRefreshPending) != 0)
                _ = RefreshRemoteAccountProfileAsync();
        }
    }

    private async void OfficialSyncRecheckButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (SelectedSyncProvider == SyncProvider.OfficialCloud)
            await RefreshOfficialSyncOfferAsync();
    }

    private void UpdateOfficialSyncNotice()
    {
        var visible = SelectedSyncProvider == SyncProvider.OfficialCloud
            && ShouldShowOfficialSync
            && !CanUseSelectedOfficialCloud;
        OfficialSyncStatusPanel.IsVisible = visible;
        OfficialSyncNoticeText.IsVisible = visible;
        OfficialSyncRecheckButton.IsVisible = visible;
        OfficialSyncRecheckButton.IsEnabled = _appSettings.NetworkEnabled && _officialSyncRequest is null && !_s3SyncBusy && !_s3SettingsSaving;
        OfficialSyncNoticeText.Text = !visible ? ""
            : OfficialSyncScope(_syncAccountStatus) is null ? UiText.Get("请先登录。")
            : !_appSettings.NetworkEnabled ? UiText.Get("请先开启“允许网络功能”。")
            : _officialSyncRequest is not null ? UiText.Get("正在读取官方云空间…")
            : UiText.Get(_officialSyncOffer?.State switch
            {
                OfficialCloudStorageState.NotEnrolled => "未开通官方云会员",
                OfficialCloudStorageState.Expired => "官方云会员已失效",
                _ => "官方云同步暂不可用，请稍后重试。"
            });
    }
}
