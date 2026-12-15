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
    private AccountStatus? _syncAccountStatus;
    private AccountMembership? _accountNavigationMembership;
    private int _accountSummaryRevision;

    private AppleCredentialIdentifierStore AppleCredentials =>
        _appleCredentialStore ??= new AppleCredentialIdentifierStore(_modules.Accounts.Service.InstallationPaths, _secretProtector);

    private async void AccountNavigationButton_Click(object? sender, RoutedEventArgs e)
    {
        if (BlockNavigationWhileTransferring()) return;
        if (_accountCenterView is null)
        {
            _accountCenterView = new AccountCenterView(_modules.Accounts.Service, _modules.Accounts.Membership,
                appleSignIn: _appleSignInProvider, showNoticeDialog: ShowAccountNoticeAsync, appleCredentials: AppleCredentials);
            _accountCenterView.AccountStateChanged += (_, state) => PresentAccountSummary(state.Account, state.Membership);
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
        _modules.Accounts.Service.DeviceInvalidated += OnDeviceInvalidated;
        _modules.Accounts.Monitor.MembershipExpired += OnMembershipExpired;
        _modules.Accounts.Monitor.MembershipExpiring += OnMembershipExpiring;
        _modules.Accounts.Monitor.Start();
        if (_appleSignInProvider is IAppleCredentialRevocationProvider revocation)
        {
            revocation.CredentialRevoked += OnAppleCredentialRevoked;
            Closed += (_, _) => revocation.CredentialRevoked -= OnAppleCredentialRevoked;
            Activated += OnMainWindowActivatedForAppleCheck;
            _ = CheckAppleCredentialRevocationAsync();
        }
    }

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
            await ShowMessageAsync(UiText.Get("试用订阅已到期"), e.Message);
        });

    private void OnMembershipExpiring(object? sender, Libzora.Infrastructure.AccountMembershipExpiringEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            if (_lifetimeCancellation.IsCancellationRequested) return;
            await RefreshAccountSummaryAsync();
            await ShowMessageAsync(UiText.Get("试用订阅即将到期"), e.Message);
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
        try
        {
            var status = await _modules.Accounts.Service.GetStatusAsync(cancellationToken: _lifetimeCancellation.Token);
            if (revision != _accountSummaryRevision || _lifetimeCancellation.IsCancellationRequested) return;
            PresentAccountSummary(status, null);
            revision = _accountSummaryRevision;
            if (status.IsLoggedIn)
            {
                try
                {
                    var membership = await _modules.Accounts.Membership.RefreshAsync(_lifetimeCancellation.Token);
                    if (revision == _accountSummaryRevision && !_lifetimeCancellation.IsCancellationRequested)
                        PresentAccountSummary(status, membership.Membership);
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

    private void PresentAccountSummary(AccountStatus status, AccountMembership? membership)
    {
        ++_accountSummaryRevision;
        if (_syncAccountStatus?.User?.Id != status.User?.Id || _syncAccountStatus?.Region != status.Region || !status.IsLoggedIn)
            _accountNavigationMembership = null;
        if (membership is not null && membership.AccountId == status.User?.Id && membership.Region == status.Region)
            _accountNavigationMembership = membership;
        var previousOfficialScope = OfficialSyncScope(_syncAccountStatus);
        _syncAccountStatus = status;
        if (previousOfficialScope != OfficialSyncScope(status))
        {
            ResetOfficialSyncOffer();
            if (SettingsS3Expander.IsExpanded && SettingsS3Expander.IsEffectivelyVisible)
                _ = RefreshOfficialSyncOfferAsync();
        }
        RefreshAccountNavigationText();
        UpdateAccountSyncPresentation();
        UpdateS3SettingsDraftState();
    }

    private void RefreshAccountNavigationText()
    {
        if (_syncAccountStatus is not { } status) return;
        var tier = AccountVisuals.Tier(_accountNavigationMembership);
        AccountNavigationText.Text = UiText.Get(status.IsLoggedIn ? "已登录" : "登录");
        AccountNavigationIcon.Data = AccountVisuals.MembershipIcon(tier, status.IsLoggedIn);
        AccountVisuals.SetTier(AccountNavigationIcon, tier);
        var region = UiText.Get(AccountRegions.DisplayName(status.Region));
        var tooltip = status.IsLoggedIn ? status.User!.Username + "\n" + region
            + (_accountNavigationMembership is null ? "" : " · " + UiText.Get(MemberEntitlements.TierName(tier))) : region;
        AccountNavigationButton.SetValue(Avalonia.Controls.ToolTip.TipProperty, tooltip);
    }

    private void UpdateAccountSyncPresentation()
    {
        SyncProviderBox.SetValue(Avalonia.Controls.ToolTip.TipProperty,
            SelectedOfficialSync ? ReadS3SyncSettingsFromControls().ProviderName
                : _s3SyncService.AvailableProviders.Any(provider => provider.Provider == SyncProvider.ICloud)
                ? "iCloud / S3 / WebDAV"
                : "S3 / WebDAV");
        if (!AccountAvailability.EnforceSyncEntitlements || SelectedOfficialSync)
        {
            SyncMembershipNoticeText.Text = "";
            SyncMembershipNoticeText.IsVisible = false;
            return;
        }
        string? notice = null;
        var status = _syncAccountStatus;
        if (status is { RequiresDataRestart: true } || status is not null && status.Region != _modules.DataRegion)
        {
            _ = StopMcpAfterRegionChangeAsync();
            notice = UiText.Get("区域已切换，请重新打开应用后同步。");
        }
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
