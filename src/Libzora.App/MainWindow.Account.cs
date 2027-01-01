using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

public partial class MainWindow
{
    private readonly IAppleSignInProvider? _appleSignInProvider;
    private AppleCredentialIdentifierStore? _appleCredentialStore;
    private int _appleRevocationCheckGeneration;
    private AccountCenterView? _accountCenterView;
    private bool _deviceChecksStarted;
    private CancellationTokenSource? _accountNetworkPermit;
    private AccountStatus? _syncAccountStatus;
    private AccountMembership? _accountNavigationMembership;
    private DeviceFeatureStatus? _accountNavigationDeviceStatus;
    private OfficialCloudStorageStatus? _accountNavigationCloudStatus;
    private int _accountSummaryRevision;

    private AppleCredentialIdentifierStore AppleCredentials =>
        _appleCredentialStore ??= new AppleCredentialIdentifierStore(_modules.Accounts.Service.InstallationPaths, _secretProtector);

    private CancellationToken GetAccountNetworkPermit()
    {
        if (!_appSettings.NetworkEnabled) return new CancellationToken(canceled: true);
        return (_accountNetworkPermit ??= CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token)).Token;
    }

    private void RefreshAccountNetworkPermit()
    {
        if (!_appSettings.NetworkEnabled)
        {
            var previous = Interlocked.Exchange(ref _accountNetworkPermit, null);
            if (previous is not null)
            {
                try { previous.Cancel(); }
                catch (ObjectDisposedException) { }
                previous.Dispose();
            }
            return;
        }
        if (_accountNetworkPermit is null || _accountNetworkPermit.IsCancellationRequested)
            _accountNetworkPermit = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
        if (_modules.Accounts.Service.InMaintenance)
            _ = _modules.Accounts.Service.WatchAvailabilityAsync(GetAccountNetworkPermit());
    }

    private void RestartApplicationForAccountRegionChange()
    {
        AppRestartRequest.Request();
        RequestApplicationQuit();
    }

    private Task<AppBackupExportResult> ExportOfficialCloudBackupAsync(
        AccountChangeScope scope,
        string destination,
        CancellationToken token) =>
        _s3SyncService is S3SyncService sync
            ? sync.ExportReadOnlyCloudAsync(scope, destination, token)
            : Task.FromException<AppBackupExportResult>(new InvalidOperationException(UiText.Get("官方云暂未开放")));

    private async void AccountNavigationButton_Click(object? sender, RoutedEventArgs e)
    {
        if (BlockNavigationWhileTransferring()) return;
        _modules.Accounts.Service.TryConfigureProxy(_appSettings.Translation.GoogleProxyAddress);
        if (_accountCenterView is null)
        {
            _accountCenterView = new AccountCenterView(
                _modules.Accounts.Service,
                _modules.Accounts.Membership,
                appleSignIn: _appleSignInProvider,
                showNoticeDialog: ShowAccountNoticeAsync,
                appleCredentials: AppleCredentials,
                isNetworkEnabled: () => _appSettings.NetworkEnabled,
                restartApplication: RestartApplicationForAccountRegionChange,
                exportBetaCloud: ExportOfficialCloudBackupAsync,
                showCapsule: (message, success) => ShowSettingsCapsule(message, success ? 2200 : 3200, success));
            _accountCenterView.LocalReadingRequested += ShowLibraryPage;
            _accountCenterView.AccountStateChanged += (_, state) =>
                PresentAccountSummary(state.Account, state.Membership, state.DeviceStatus, state.OfficialCloud);
            // Signing in changes account/feature state, never the user's storage provider.
            AccountCenterHost.Content = _accountCenterView;
        }
        ShowStage3Page(AccountCenterHost, AccountNavigationButton);
        await _accountCenterView.RefreshAsync();
        _accountCenterView.NotifyUnavailableAccountEntry();
    }

    internal Task ShowAccountNoticeAsync(string title, string message) => ShowMessageAsync(title, message);

    private void StartDeviceChecks()
    {
        if (_deviceChecksStarted) return;
        _deviceChecksStarted = true;
        _modules.Accounts.Service.TryConfigureProxy(_appSettings.Translation.GoogleProxyAddress);
        RefreshAccountNetworkPermit();
        Closed += (_, _) =>
        {
            var permit = Interlocked.Exchange(ref _accountNetworkPermit, null);
            if (permit is not null)
            {
                try { permit.Cancel(); }
                catch (ObjectDisposedException) { }
                permit.Dispose();
            }
        };
        _modules.Accounts.Service.DeviceInvalidated += OnDeviceInvalidated;
        _modules.Accounts.Service.MaintenanceChanged += OnMaintenanceChanged;
        Closed += (_, _) => _modules.Accounts.Service.MaintenanceChanged -= OnMaintenanceChanged;
        _modules.Accounts.Monitor.MembershipExpired += OnMembershipExpired;
        _modules.Accounts.Monitor.MembershipExpiring += OnMembershipExpiring;
        _modules.Accounts.Monitor.Start(GetAccountNetworkPermit);
        if (_appleSignInProvider is IAppleCredentialRevocationProvider revocation)
        {
            revocation.CredentialRevoked += OnAppleCredentialRevoked;
            Closed += (_, _) => revocation.CredentialRevoked -= OnAppleCredentialRevoked;
            Activated += OnMainWindowActivatedForAppleCheck;
            _ = CheckAppleCredentialRevocationAsync();
        }
    }

    private void OnMaintenanceChanged(bool paused) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        if (_lifetimeCancellation.IsCancellationRequested || paused != _modules.Accounts.Service.InMaintenance) return;
        var message = paused ? AccountService.MaintenanceMessage : AccountService.AvailableMessage;
        SetS3SyncStatus(() => UiText.Get(message), silent: false);
        ShowSettingsCapsule(UiText.Get(message), paused ? 8000 : 4000);
        if (paused)
        {
            _ = _modules.Accounts.Service.WatchAvailabilityAsync(GetAccountNetworkPermit());
            return;
        }
        if (!_appSettings.NetworkEnabled) return;
        _ = RefreshAccountSummaryAsync();
        OnOfficialCloudRemoteChange(new OfficialCloudChangeSignal(0, 0, null, "reconnect"));
    });

    private void OnAppleCredentialRevoked(object? sender, EventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = CheckAppleCredentialRevocationAsync());

    private void OnMainWindowActivatedForAppleCheck(object? sender, EventArgs e) =>
        _ = CheckAppleCredentialRevocationAsync();

    internal async Task CheckAppleCredentialRevocationAsync()
    {
        if (_lifetimeCancellation.IsCancellationRequested || _appleSignInProvider is not IAppleCredentialRevocationProvider revocation)
            return;
        var generation = ++_appleRevocationCheckGeneration;
        try
        {
            var status = await _modules.Accounts.Service.GetStatusAsync(cancellationToken: _lifetimeCancellation.Token);
            if (generation != _appleRevocationCheckGeneration || _lifetimeCancellation.IsCancellationRequested) return;
            if (status is not { IsLoggedIn: true, User: { AppleLinked: true, HasPassword: false } user })
            {
                return;
            }
            var scope = new AccountChangeScope(user.Id, status.Region, status.ServerUrl, status.SessionGeneration);
            var identifier = await AppleCredentials.TryReadAsync(scope, _lifetimeCancellation.Token);
            if (generation != _appleRevocationCheckGeneration || _lifetimeCancellation.IsCancellationRequested) return;
            if (identifier is null) return;
            var state = await revocation.GetCredentialStateAsync(identifier, _lifetimeCancellation.Token);
            if (generation != _appleRevocationCheckGeneration || _lifetimeCancellation.IsCancellationRequested) return;
            if (state is AppleCredentialState.Revoked or AppleCredentialState.NotFound)
            {
                await _modules.Accounts.Service.InvalidateAppleCredentialAsync(
                    user.Id, status.Region, _lifetimeCancellation.Token, scope);
            }
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException) { }
    }

    private void OnMembershipExpired(object? sender, Libzora.Infrastructure.AccountMembershipExpiredEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            if (_lifetimeCancellation.IsCancellationRequested) return;
            await RefreshAccountSummaryAsync();
            await ShowMessageAsync(UiText.Get("试用已到期"), e.Message);
        });

    private void OnMembershipExpiring(object? sender, Libzora.Infrastructure.AccountMembershipExpiringEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            if (_lifetimeCancellation.IsCancellationRequested) return;
            await RefreshAccountSummaryAsync();
            await ShowMessageAsync(UiText.Get("试用即将到期"), e.Message);
        });

    private void OnDeviceInvalidated(object? sender, Libzora.Infrastructure.AccountDeviceInvalidatedEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            if (_lifetimeCancellation.IsCancellationRequested) return;
            await RefreshAccountSummaryAsync();
            await ShowMessageAsync(UiText.Get("设备已失效"), UiText.Localize(e.Message));
        });

    private async Task RefreshAccountSummaryAsync()
    {
        var revision = ++_accountSummaryRevision;
        _modules.Accounts.Service.TryConfigureProxy(_appSettings.Translation.GoogleProxyAddress);
        try
        {
            var status = await _modules.Accounts.Service.GetStatusAsync(cancellationToken: _lifetimeCancellation.Token);
            if (revision != _accountSummaryRevision || _lifetimeCancellation.IsCancellationRequested) return;
            PresentAccountSummary(status, null);
            revision = _accountSummaryRevision;
            if (status.IsLoggedIn && _appSettings.NetworkEnabled)
            {
                RequestAccountProfileRefresh(force: status.User?.CompanionNames is null);
                try
                {
                    var permit = GetAccountNetworkPermit();
                    var membership = await _modules.Accounts.Membership.RefreshAsync(permit);
                    if (revision == _accountSummaryRevision && !permit.IsCancellationRequested)
                        PresentAccountSummary(status, membership.Membership, membership, _accountNavigationCloudStatus);
                }
                catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // A failed membership refresh keeps the known account
                    // label; login state and feature authorization are separate.
                }
            }
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (_syncAccountStatus is { } known) PresentAccountSummary(known, null);
        }
    }

    private void PresentAccountSummary(AccountStatus status, AccountMembership? membership) =>
        PresentAccountSummary(status, membership, null, null);

    private void PresentAccountSummary(
        AccountStatus status,
        AccountMembership? membership,
        DeviceFeatureStatus? deviceStatus,
        OfficialCloudStorageStatus? officialCloud)
    {
        ++_accountSummaryRevision;
        if (_syncAccountStatus?.User?.Id != status.User?.Id || _syncAccountStatus?.Region != status.Region
            || _syncAccountStatus?.SessionGeneration != status.SessionGeneration || !status.IsLoggedIn)
        {
            _accountNavigationMembership = null;
            _accountNavigationDeviceStatus = null;
            _accountNavigationCloudStatus = null;
        }
        if (membership is not null && membership.AccountId == status.User?.Id && membership.Region == status.Region)
            _accountNavigationMembership = membership;
        if (deviceStatus is not null && deviceStatus.Membership.AccountId == status.User?.Id && deviceStatus.Membership.Region == status.Region)
            _accountNavigationDeviceStatus = deviceStatus;
        if (officialCloud is not null)
            _accountNavigationCloudStatus = officialCloud;
        var previousOfficialScope = OfficialSyncScope(_syncAccountStatus);
        _syncAccountStatus = status;
        UpdateReaderFontCatalogVisibility();
        if (previousOfficialScope != OfficialSyncScope(status))
        {
            ResetOfficialSyncOffer();
            if (RequiresInternalBetaForCloudSync || SettingsS3Expander.IsExpanded && SettingsS3Expander.IsEffectivelyVisible)
                _ = RefreshOfficialSyncOfferAsync();
        }
        RefreshAccountNavigationText();
        UpdateAccountSyncPresentation();
        UpdateS3SettingsDraftState();
        SyncMacCompanionPerks();
    }

    private void RefreshAccountNavigationText()
    {
        if (_syncAccountStatus is not { } status) return;
        var isCloudSubscription = _accountNavigationMembership is { Tier: "pro", ProExpiresAt: null, CloudProExpiresAt: { } cloudEnd }
            && cloudEnd > DateTimeOffset.UtcNow;
        var tier = isCloudSubscription ? "lifetime" : AccountVisuals.Tier(_accountNavigationMembership);
        AccountNavigationText.Text = UiText.Get(status.IsLoggedIn ? "已登录" : "登录");
        AccountNavigationIcon.Data = AccountVisuals.MembershipIcon(tier, status.IsLoggedIn);
        AccountVisuals.SetTier(AccountNavigationIcon, tier);
        var region = UiText.Get(AccountRegions.DisplayName(status.Region));
        var tierLabel = isCloudSubscription ? UiText.Get("官方云会员") : UiText.Get(MemberEntitlements.TierName(tier));
        var tooltip = status.IsLoggedIn ? status.User!.Username + "\n" + region
            + (_accountNavigationMembership is null ? "" : " · " + tierLabel) : region;
        AccountNavigationButton.SetValue(Avalonia.Controls.ToolTip.TipProperty, tooltip);
    }

    private void UpdateAccountSyncPresentation()
    {
        SyncProviderBox.SetValue(Avalonia.Controls.ToolTip.TipProperty,
            string.Join(" / ", SyncProviderBox.Items.OfType<ComboBoxItem>().Select(item => item.Content)));
        var status = _syncAccountStatus;
        var regionChanged = status is { RequiresDataRestart: true } || status is not null && status.Region != _modules.DataRegion;
        if (regionChanged)
            _ = StopMcpAfterRegionChangeAsync();
        if (!AccountAvailability.EnforceSyncEntitlements || SelectedOfficialSync)
        {
            SyncMembershipNoticeText.Text = "";
            SyncMembershipNoticeText.IsVisible = false;
            return;
        }
        string? notice = null;
        if (regionChanged)
            notice = UiText.Get("区域已切换，请重新打开应用后同步。");
        else if (status is not { IsLoggedIn: true })
            notice = UiText.Get("登录后领取试用订阅或购买买断订阅，即可使用自备 S3 / WebDAV 多端同步。");
        else if (_accountNavigationMembership is { } membership
            && MemberEntitlements.EffectiveTier(membership, DateTimeOffset.UtcNow) == "free")
            notice = membership.FeatureExpiresAt is { } expiry && expiry <= DateTimeOffset.UtcNow
                ? MemberEntitlements.TrialExpiryMessage(expiry, DateTimeOffset.UtcNow)
                : UiText.Get(MemberEntitlements.SyncRequirement);
        SyncMembershipNoticeText.Text = notice;
        SyncMembershipNoticeText.IsVisible = notice is not null;
    }

    private Task<S3SyncSettings> BindSyncRegionAsync(S3SyncSettings settings, CancellationToken token) =>
        settings.Provider == SyncProvider.AccountServer
            ? Task.FromException<S3SyncSettings>(new InvalidOperationException(MemberEntitlements.AccountCloudRequirement))
            : Task.FromResult(settings with { AccountRegion = _modules.DataRegion });
}
