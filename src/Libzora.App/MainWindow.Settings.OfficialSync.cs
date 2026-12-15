using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

public partial class MainWindow
{
    private CancellationTokenSource? _officialSyncRequest;
    private OfficialCloudStorageStatus? _officialSyncOffer;
    private AccountChangeScope? _officialSyncOfferScope;
    private bool _officialSyncActiveDevice;

    private static AccountChangeScope? OfficialSyncScope(AccountStatus? status) =>
        status is { Region: AccountRegion.International, RequiresDataRestart: false, User: { } user }
        && status.ExpiresAt > DateTimeOffset.UtcNow
            ? new(user.Id, status.Region, status.ServerUrl, status.SessionGeneration) : null;

    // A published-but-disabled service is not an advertised new option. An
    // already saved international choice is shown paused so it can be disabled.
    private bool ShouldShowOfficialSync =>
        _modules.DataRegion == AccountRegion.International && _syncAccountStatus?.Region != AccountRegion.China
        && (_officialSyncOffer?.SyncOffered == true
            || _s3SyncStoredSettings.Settings.Provider == SyncProvider.OfficialCloud);

    private bool CanUseSelectedOfficialCloud =>
        _officialSyncActiveDevice && _officialSyncOffer is { SyncAvailable: true, ExpiresAt: { } expiry }
        && expiry > DateTimeOffset.UtcNow
        && _officialSyncOfferScope is { } scope && scope == OfficialSyncScope(_syncAccountStatus);

    private void ResetOfficialSyncOffer()
    {
        var previous = _officialSyncRequest;
        _officialSyncRequest = null;
        previous?.Cancel();
        _officialSyncOfferScope = null;
        _officialSyncOffer = null;
        _officialSyncActiveDevice = false;
        EnsureSyncProviderItems();
        UpdateOfficialSyncNotice();
    }

    private async Task RefreshOfficialSyncOfferAsync()
    {
        if (_officialSyncRequest is not null || !_appSettings.NetworkEnabled
            || !_s3SyncService.AvailableProviders.Any(p => p.Provider == SyncProvider.OfficialCloud)
            || OfficialSyncScope(_syncAccountStatus) is not { } scope)
            return;
        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
        _officialSyncRequest = refresh;
        try
        {
            var offer = await _modules.Accounts.Service.GetOfficialCloudStorageAsync(scope, refresh.Token);
            var active = false;
            if (offer.SyncAvailable)
            {
                try
                {
                    var device = await _modules.Accounts.Membership.RefreshAsync(refresh.Token);
                    active = device.Membership.AccountId == scope.AccountId
                        && device.Membership.Region == scope.Region && device.IsCurrentDeviceActive;
                }
                catch (Exception error) when (error is InvalidOperationException or IOException or HttpRequestException) { }
            }

            if (refresh.IsCancellationRequested || scope != OfficialSyncScope(_syncAccountStatus)) return;
            _officialSyncOfferScope = scope;
            _officialSyncOffer = offer;
            _officialSyncActiveDevice = active;
            EnsureSyncProviderItems();
            UpdateSyncProviderControls();
            UpdateS3SettingsDraftState();
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested) { }
        finally { if (ReferenceEquals(_officialSyncRequest, refresh)) _officialSyncRequest = null; }
    }

    private void UpdateOfficialSyncNotice()
    {
        var visible = SelectedSyncProvider == SyncProvider.OfficialCloud && ShouldShowOfficialSync;
        OfficialSyncNoticeText.IsVisible = visible;
        OfficialSyncNoticeText.Text = !visible ? "" : CanUseSelectedOfficialCloud && _officialSyncOffer is { } quota
            ? UiText.Get("总容量 {0} · 剩余 {1}", FormatOfficialSyncBytes(quota.QuotaBytes), FormatOfficialSyncBytes(quota.RemainingBytes))
            : UiText.Get(_officialSyncOffer?.State switch
            {
                OfficialCloudStorageState.NotEnrolled => "未开通官方云会员",
                OfficialCloudStorageState.Expired => "官方云会员已失效",
                _ => "官方云同步暂不可用，请稍后重试。"
            });
    }

    private static string FormatOfficialSyncBytes(long bytes) => bytes >= 1_000_000_000
        ? (bytes / 1_000_000_000m).ToString("0.##", UiText.CurrentCulture) + " GB"
        : (bytes / 1_000_000m).ToString("0.##", UiText.CurrentCulture) + " MB";
}
