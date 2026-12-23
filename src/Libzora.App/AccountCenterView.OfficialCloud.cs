using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

public partial class AccountCenterView
{
    private bool _officialCloudActive;
    private AccountChangeScope? _officialCloudScope;
    private CancellationTokenSource? _officialCloudLoad;
    private OfficialCloudStorageStatus? _officialCloudStorage;
    private BetaAccess? _betaAccess;
    private bool _officialCloudActionBusy;
    private DispatcherTimer? _officialCloudExpiry;

    internal bool? ForceBetaUiForTest { get; set; }
    internal Func<AccountChangeScope, CancellationToken, Task<BetaAccess>>? BetaAccessLoaderForTest { get; set; }

    private bool IsFullBetaUi =>
        ForceBetaUiForTest ?? (AccountServerEndpoints.IsFullBetaBuild && _accounts?.OfficialCloudUsesSandbox == true);

    private static AccountChangeScope? OfficialCloudScopeFor(AccountStatus status) =>
        status.Region == AccountRegion.International && !status.RequiresDataRestart
        && status.User is { } user && status.ExpiresAt > DateTimeOffset.UtcNow
            ? new(user.Id, status.Region, status.ServerUrl, status.SessionGeneration) : null;

    private void OnOfficialCloudAccountChanged(object? sender, AccountStatus status)
    {
        // The service raises StatusChanged under its lock. Never read account state in this callback.
        Dispatcher.UIThread.Post(() =>
        {
            if (_officialCloudScope is { } current && status.SessionGeneration >= current.SessionGeneration
                && current != OfficialCloudScopeFor(status))
                ClearOfficialCloudStorage();
        });
    }

    private void ClearOfficialCloudStorage()
    {
        _officialCloudExpiry?.Stop();
        _officialCloudScope = null;
        _officialCloudStorage = null;
        _betaAccess = null;
        var previous = _officialCloudLoad;
        _officialCloudLoad = null;
        previous?.Cancel();
        if (_memberStatus is not null) PresentHeaderMembership();
        PresentOfficialCloudStorage();
    }

    private void RefreshOfficialCloudStorage(AccountStatus status)
    {
        if (!_officialCloudActive || _accounts is null || _lifetime.IsCancellationRequested) return;
        var scope = OfficialCloudScopeFor(status);
        if (scope == _officialCloudScope)
        {
            PresentOfficialCloudStorage();
            return;
        }

        ClearOfficialCloudStorage();
        if (scope is null || !IsNetworkEnabled) return;
        _officialCloudScope = scope;
        PresentOfficialCloudStorage();
        _ = ReadOfficialCloudStorageAsync(_accounts, scope);
    }

    private async Task ReadOfficialCloudStorageAsync(AccountService accounts, AccountChangeScope scope)
    {
        if (!IsNetworkEnabled) return;
        using var load = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _officialCloudLoad = load;
        try
        {
            async Task<BetaAccess?> ReadBetaAsync()
            {
                if (!IsFullBetaUi) return null;
                try { return BetaAccessLoaderForTest is not null
                    ? await BetaAccessLoaderForTest(scope, load.Token) : await accounts.GetBetaAccessAsync(scope, load.Token); }
                catch (OperationCanceledException) when (load.IsCancellationRequested) { return null; }
                catch (Exception error) when (error is not OutOfMemoryException) { return null; }
            }
            var betaTask = ReadBetaAsync();
            var storageTask = accounts.GetOfficialCloudStorageAsync(scope, load.Token);
            await Task.WhenAll(betaTask, storageTask);
            var result = await storageTask;
            if (load.IsCancellationRequested || _officialCloudScope != scope) return;
            _officialCloudStorage = result;
            _betaAccess = await betaTask;
            PresentHeaderMembership();
            PresentOfficialCloudStorage();
            PublishAccountState();
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_officialCloudLoad, load)) _officialCloudLoad = null;
        }
    }

    private void OnOfficialCloudRetryClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _officialCloudActionBusy || _accounts is null || _status is not { } status) return;
        if (!EnsureNetworkEnabledForAction()) return;
        ClearOfficialCloudStorage();
        RefreshOfficialCloudStorage(status);
    }

    private void PresentOfficialCloudStorage()
    {
        if (OfficialCloudStorageCard is null) return;
        _officialCloudExpiry?.Stop();
        var now = DateTimeOffset.UtcNow;
        var state = _officialCloudStorage?.State;
        if (state == OfficialCloudStorageState.Available
            && _officialCloudStorage is { NeverExpires: false, ExpiresAt: { } planExpiryCheck }
            && planExpiryCheck <= now)
            state = OfficialCloudStorageState.Expired;

        var visible = _officialCloudActive && _officialCloudScope is not null && _status?.ExpiresAt > now
            && state != OfficialCloudStorageState.NotApplicable;
        var showCapacity = visible && state == OfficialCloudStorageState.Available && _officialCloudStorage is { QuotaBytes: > 0 };
        var retention = visible && !showCapacity ? _officialCloudStorage?.Retention : null;
        var showRetention = retention is not null;

        var effectiveBetaState = ResolveEffectiveBetaState(_betaAccess, now);
        var betaStatusText = "";
        if (visible && !showRetention && IsFullBetaUi && _betaAccess is { } beta)
        {
            if (effectiveBetaState == "read_only" && beta.BetaExportUntil is { } exportUntil && exportUntil > now)
                betaStatusText = UiText.Get("公测云空间已只读，请于 {0:yyyy/MM/dd} 前导出加密备份。", exportUntil.LocalDateTime);
            else if (effectiveBetaState == "expired")
                betaStatusText = UiText.Get("公测已结束，本地书库仍可使用。");
        }

        int? claimableBetaTrialDays = visible && IsFullBetaUi && _membership is not null
            && _officialCloudStorage is { TrialEnabled: true, TrialOfferQuotaBytes: > 0 }
            && effectiveBetaState is "unclaimed" or "internal"
            && _betaAccess is { TrialDays: { } offerDays and >= 1 and <= 30 }
            && _memberStatus?.Membership is { TrialAvailable: true, TrialClaimed: false, TrialDays: { } memberTrialDays }
            && memberTrialDays == offerDays
                ? offerDays
                : null;
        var retentionCanExport = retention?.MayRead(now) == true;
        var canExportCloud = visible && _exportBetaCloud is not null
            && ((IsFullBetaUi && _betaAccess?.MayExport(now) == true) || retentionCanExport);

        OfficialCloudStorageCard.IsVisible = visible;
        OfficialCloudQuotaPanel.IsVisible = showCapacity;
        if (showCapacity && _officialCloudStorage is { } storage)
        {
            var quota = storage.QuotaBytes;
            var used = Math.Max(0, storage.UsedBytes);
            var pending = Math.Max(0, storage.PendingBytes);
            var overQuota = used > quota;
            var usedFraction = quota > 0 ? Math.Clamp(used / (double)quota, 0d, 1d) : 0d;
            var reservedFraction = quota > 0 && !overQuota
                ? Math.Clamp(pending / (double)quota, 0d, Math.Max(0d, 1d - usedFraction))
                : 0d;
            var freeFraction = Math.Max(0d, 1d - usedFraction - reservedFraction);
            var metricBrushKey = overQuota ? "WarningBrush" : "InkBrush";
            var metricBrush = AppAppearanceResources.GetBrush(metricBrushKey);

            OfficialCloudUsedText.Text = ByteSizeFormat.Format(used);
            OfficialCloudUsedText.Foreground = metricBrush;
            OfficialCloudRemainingText.Text = overQuota
                ? UiText.Get("已超出配额（{0}）", ByteSizeFormat.Format(quota))
                : ByteSizeFormat.Format(storage.RemainingBytes);
            OfficialCloudRemainingText.Foreground = metricBrush;

            OfficialCloudQuotaBarGrid.ColumnDefinitions = new ColumnDefinitions
            {
                new ColumnDefinition(usedFraction, GridUnitType.Star),
                new ColumnDefinition(reservedFraction, GridUnitType.Star),
                new ColumnDefinition(freeFraction > 0 || (usedFraction <= 0 && reservedFraction <= 0) ? Math.Max(freeFraction, 0.0001) : 0, GridUnitType.Star)
            };
            OfficialCloudUsedBar.IsVisible = usedFraction > 0;
            OfficialCloudUsedBar.Background = metricBrush;
            OfficialCloudReservedBar.IsVisible = reservedFraction > 0;

            if (storage.Usage is { } usage)
            {
                OfficialCloudUsagePanel.IsVisible = true;
                OfficialCloudUsageUnavailableText.IsVisible = false;
                OfficialCloudIncompleteDownloadsText.IsVisible = usage.IncompleteDownloads > 0;
                OfficialCloudDownloadBytesText.Text = ByteSizeFormat.Format(usage.DownloadBytes);
                decimal totalRequests = (decimal)usage.PutRequests + usage.GetRequests + usage.HeadRequests
                    + usage.ListRequests + usage.DeleteRequests;
                OfficialCloudTotalRequestsText.Text = totalRequests.ToString("N0", UiText.CurrentCulture);
                var startText = usage.PeriodStart.LocalDateTime.ToString("yyyy/MM/dd", UiText.CurrentCulture);
                OfficialCloudUsagePeriodText.Text = usage.PeriodEnd is { } periodEnd
                    ? UiText.Get("本期：{0} 至 {1}", startText, periodEnd.LocalDateTime.ToString("yyyy/MM/dd", UiText.CurrentCulture))
                    : UiText.Get("本期：{0} 起 · 长期有效", startText);
            }
            else
            {
                OfficialCloudUsagePanel.IsVisible = false;
                OfficialCloudUsageUnavailableText.IsVisible = true;
                OfficialCloudIncompleteDownloadsText.IsVisible = false;
                OfficialCloudDownloadBytesText.Text = "";
                OfficialCloudTotalRequestsText.Text = "";
                OfficialCloudUsagePeriodText.Text = "";
            }
        }
        else
        {
            OfficialCloudUsedText.Text = "";
            OfficialCloudRemainingText.Text = "";
            OfficialCloudUsagePanel.IsVisible = false;
            OfficialCloudUsageUnavailableText.IsVisible = false;
            OfficialCloudDownloadBytesText.Text = "";
            OfficialCloudTotalRequestsText.Text = "";
            OfficialCloudUsagePeriodText.Text = "";
        }

        OfficialCloudRetentionPanel.IsVisible = showRetention;
        if (showRetention && retention is not null && _officialCloudStorage is { } retainedStorage)
        {
            OfficialCloudRetainedUsedRow.IsVisible = retainedStorage.UsedBytes >= 0;
            OfficialCloudRetainedUsedText.Text = ByteSizeFormat.Format(Math.Max(0, retainedStorage.UsedBytes));
            if (retention.CloudDataStatus == "deleted")
            {
                OfficialCloudRetentionText.Text = UiText.Get("原官方云数据已删除，续订不能恢复。本地书库不受影响。");
                OfficialCloudRetentionDeadlineText.IsVisible = false;
                OfficialCloudRetentionDeadlineText.Text = "";
            }
            else if (retention.MayRead(now))
            {
                OfficialCloudRetentionText.Text = UiText.Get("官方云同步已暂停。保留期内可下载书籍或导出备份，续订后恢复同步。");
                OfficialCloudRetentionDeadlineText.Text = UiText.Get("云端备份导出截止 {0:yyyy/MM/dd HH:mm}",
                    retention.RetentionExpiresAt.LocalDateTime);
                OfficialCloudRetentionDeadlineText.IsVisible = true;
            }
            else
            {
                OfficialCloudRetentionText.Text = UiText.Get("官方云保留期已结束，下载和导出已关闭。本地书库不受影响。");
                OfficialCloudRetentionDeadlineText.IsVisible = false;
                OfficialCloudRetentionDeadlineText.Text = "";
            }
        }
        else
        {
            OfficialCloudRetainedUsedText.Text = "";
            OfficialCloudRetentionText.Text = "";
            OfficialCloudRetentionDeadlineText.IsVisible = false;
            OfficialCloudRetentionDeadlineText.Text = "";
        }

        var showStateRow = visible && !showCapacity && !showRetention;
        OfficialCloudStateRow.IsVisible = showStateRow;
        OfficialCloudStateText.Text = !showStateRow ? "" : UiText.Get(state switch
        {
            OfficialCloudStorageState.NotEnrolled => "当前账号尚未开通官方云空间。",
            OfficialCloudStorageState.Expired => "官方云空间权益已失效。",
            OfficialCloudStorageState.Disabled => "官方云暂未开放",
            OfficialCloudStorageState.Unavailable => "暂时无法读取官方云空间",
            _ => "正在读取官方云空间…"
        });
        var showRetry = showStateRow && state == OfficialCloudStorageState.Unavailable;
        OfficialCloudRetryButton.IsVisible = showRetry;
        OfficialCloudRetryButton.IsEnabled = showRetry && !_busy && !_officialCloudActionBusy;

        OfficialCloudBetaStatusText.IsVisible = !string.IsNullOrEmpty(betaStatusText);
        OfficialCloudBetaStatusText.Text = betaStatusText;

        var showTrialButton = claimableBetaTrialDays is not null;
        OfficialCloudBetaTrialButton.IsVisible = showTrialButton;
        if (claimableBetaTrialDays is { } claimDays)
        {
            var label = UiText.Get("领取 {0} 天免费试用", claimDays);
            OfficialCloudBetaTrialButton.Content = label;
            AutomationProperties.SetName(OfficialCloudBetaTrialButton, label);
        }
        OfficialCloudBetaTrialButton.IsEnabled = showTrialButton && !_busy && !_membershipLoading && !_officialCloudActionBusy;

        OfficialCloudBetaExportButton.IsVisible = canExportCloud;
        if (canExportCloud)
        {
            var exportLabel = UiText.Get(retentionCanExport ? "导出官方云备份" : "导出云端加密备份");
            OfficialCloudBetaExportButton.Content = exportLabel;
            AutomationProperties.SetName(OfficialCloudBetaExportButton, exportLabel);
        }
        OfficialCloudBetaExportButton.IsEnabled = canExportCloud && !_busy && !_officialCloudActionBusy;
        OfficialCloudActionsPanel.IsVisible = showTrialButton || canExportCloud;

        if (visible && _status?.ExpiresAt is { } sessionExpiry)
        {
            var next = state == OfficialCloudStorageState.Available && _officialCloudStorage?.ExpiresAt is { } planExpiry && planExpiry < sessionExpiry
                ? planExpiry : sessionExpiry;
            if (retention is { RetentionExpiresAt: var retentionEnd } && retentionEnd > now && retentionEnd < next)
                next = retentionEnd;
            if (IsFullBetaUi && _betaAccess is { } currentBeta)
            {
                if (currentBeta.BetaExpiresAt is { } betaExpires && betaExpires > now && betaExpires < next)
                    next = betaExpires;
                if (currentBeta.BetaExportUntil is { } betaExportUntil && betaExportUntil > now && betaExportUntil < next)
                    next = betaExportUntil;
            }
            // Recheck after system clock changes and keep native timer intervals bounded.
            _officialCloudExpiry ??= new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background,
                (_, _) => { PresentHeaderMembership(); PresentOfficialCloudStorage(); });
            _officialCloudExpiry.Interval = TimeSpan.FromMilliseconds(Math.Clamp((next - now).TotalMilliseconds, 50, 60_000));
            _officialCloudExpiry.Start();
        }
    }

    private static string? ResolveEffectiveBetaState(BetaAccess? access, DateTimeOffset now)
    {
        if (access is null) return null;
        if (access.BetaState is "expired" or "internal" or "unclaimed") return access.BetaState;
        if (access.BetaState is "active" or "read_only"
            && access.BetaExpiresAt is { } expires && access.BetaExportUntil is { } exportUntil && exportUntil > expires)
        {
            if (now >= exportUntil) return "expired";
            if (now >= expires || access.BetaState == "read_only") return "read_only";
            return "active";
        }
        return null;
    }

    private async void OnBetaTrialClaimClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _membershipLoading || _officialCloudActionBusy || _membership is null || _accounts is null) return;
        if (!EnsureNetworkEnabledForAction()) return;
        if (CurrentAccountScope() is not { } scope
            || _officialCloudStorage is not { TrialEnabled: true, TrialOfferQuotaBytes: > 0 }
            || ResolveEffectiveBetaState(_betaAccess, DateTimeOffset.UtcNow) is not ("unclaimed" or "internal")
            || _betaAccess is not { TrialDays: { } displayedDays and >= 1 and <= 30 }
            || _memberStatus?.Membership is not { TrialAvailable: true, TrialClaimed: false, TrialDays: { } memberTrialDays }
            || memberTrialDays != displayedDays)
            return;
        _officialCloudActionBusy = true;
        PresentOfficialCloudStorage();
        SetAccountStatus(UiText.Get("正在领取免费试用…"));
        try
        {
            await _membership.ClaimTrialAsync(_lifetime.Token, scope, displayedDays);
            if (CurrentAccountScope() != scope || _lifetime.IsCancellationRequested) return;
            SetAccountStatus(UiText.Get("免费试用已领取。"));
            ClearOfficialCloudStorage();
            if (_status is { } current) RefreshOfficialCloudStorage(current);
            await LoadMembershipAsync(sectionOnly: true);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (CurrentAccountScope() == scope && !_lifetime.IsCancellationRequested)
                SetAccountStatus(UiText.Localize(error.Message), isError: true);
        }
        finally
        {
            _officialCloudActionBusy = false;
            PresentOfficialCloudStorage();
        }
    }

    private async void OnBetaCloudExportClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _officialCloudActionBusy || _exportBetaCloud is null) return;
        if (!EnsureNetworkEnabledForAction()) return;
        if (CurrentAccountScope() is not { } scope) return;
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;
        _officialCloudActionBusy = true;
        PresentOfficialCloudStorage();
        try
        {
            var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = UiText.Get("导出云端加密备份"),
                SuggestedFileName = $"Libzora-CloudBackup-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.libzora",
                FileTypeChoices =
                [
                    new FilePickerFileType(UiText.Get("Libzora 加密备份")) { Patterns = ["*.libzora"] }
                ]
            });
            var path = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path) || CurrentAccountScope() != scope || _lifetime.IsCancellationRequested) return;
            if (!EnsureNetworkEnabledForAction()) return;
            SetAccountStatus(UiText.Get("正在导出云端加密备份…"));
            await _exportBetaCloud(scope, path, _lifetime.Token);
            if (CurrentAccountScope() != scope || _lifetime.IsCancellationRequested) return;
            SetAccountStatus(UiText.Get("云端加密备份已导出。"));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (CurrentAccountScope() == scope && !_lifetime.IsCancellationRequested)
                SetAccountStatus(UiText.Localize(error.Message), isError: true);
        }
        finally
        {
            _officialCloudActionBusy = false;
            PresentOfficialCloudStorage();
        }
    }
}
