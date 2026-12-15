using Avalonia.Controls;
using Avalonia.Threading;
using Libzora.Core;

namespace Libzora;

public partial class AccountCenterView
{
    private bool _officialCloudActive;
    private AccountChangeScope? _officialCloudScope;
    private CancellationTokenSource? _officialCloudLoad;
    private OfficialCloudStorageStatus? _officialCloudStorage;
    private DispatcherTimer? _officialCloudExpiry;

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
        var previous = _officialCloudLoad;
        _officialCloudLoad = null;
        previous?.Cancel();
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
        if (scope is null) return;
        _officialCloudScope = scope;
        PresentOfficialCloudStorage();
        _ = ReadOfficialCloudStorageAsync(_accounts, scope);
    }

    private async Task ReadOfficialCloudStorageAsync(Libzora.Infrastructure.AccountService accounts, AccountChangeScope scope)
    {
        using var load = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _officialCloudLoad = load;
        try
        {
            var result = await accounts.GetOfficialCloudStorageAsync(scope, load.Token);
            if (load.IsCancellationRequested || _officialCloudScope != scope) return;
            _officialCloudStorage = result;
            PresentOfficialCloudStorage();
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_officialCloudLoad, load)) _officialCloudLoad = null;
        }
    }

    private async void OnCloudSampleClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_officialCloudScope is not { } scope || _accounts is null) return;
        CloudSampleOptIn.IsEnabled = false;
        try
        {
            await _accounts.SetCloudMetricsAsync(scope, CloudSampleOptIn.IsChecked == true, CancellationToken.None);
        }
        finally
        {
            CloudSampleOptIn.IsEnabled = true;
            if (_officialCloudScope == scope) CloudSampleOptIn.IsChecked = _accounts.CloudMetricsEnabled(scope);
        }
    }

    private void PresentOfficialCloudStorage()
    {
        _officialCloudExpiry?.Stop();
        var now = DateTimeOffset.UtcNow;
        var state = _officialCloudStorage?.State;
        if (state == OfficialCloudStorageState.Available && _officialCloudStorage?.ExpiresAt <= now)
            state = OfficialCloudStorageState.Expired;

        var visible = _officialCloudActive && _officialCloudScope is not null && _status?.ExpiresAt > now
            && state != OfficialCloudStorageState.NotApplicable;
        OfficialCloudStorageCard.IsVisible = visible;
        CloudSamplePermission.IsVisible = visible && _officialCloudScope is { } active
            && Libzora.Infrastructure.AccountService.SupportsCloudMetrics(active);
        // Never show a blank consent control if this locale's catalog predates the feature.
        CloudSampleOptIn.Content = Avalonia.Application.Current?.FindResource("Ui.Account.CloudSampleOptIn")?.ToString()
            ?? "Share Libzora Cloud performance data";
        CloudSampleConsent.Text = Avalonia.Application.Current?.FindResource("Ui.Account.CloudSampleConsent")?.ToString()
            ?? "This session only. To improve the service, signed-in requests to Libzora include the operation, response time range and result category, never book contents. Turning this off clears pending samples.";
        CloudSampleOptIn.IsChecked = _officialCloudScope is { } scope && _accounts?.CloudMetricsEnabled(scope) == true;
        var showCapacity = visible && state == OfficialCloudStorageState.Available;
        var showTrial = showCapacity && _officialCloudStorage?.Plan == "trial";
        OfficialCloudCapacityText.IsVisible = showCapacity;
        OfficialCloudCapacityText.Text = showCapacity && _officialCloudStorage is { } storage
            ? UiText.Get("总容量 {0} · 剩余 {1}", FormatCloudBytes(storage.QuotaBytes), FormatCloudBytes(storage.RemainingBytes)) : "";
        OfficialCloudStateText.IsVisible = visible && (!showCapacity || showTrial);
        OfficialCloudStateText.Text = showTrial ? UiText.Get("7 天免费试用，不自动续费。此处仅统计官方云空间。")
            : !visible || showCapacity ? "" : UiText.Get(state switch
            {
                OfficialCloudStorageState.NotEnrolled => "未开通官方云会员",
                OfficialCloudStorageState.Expired => "官方云会员已失效",
                OfficialCloudStorageState.Disabled => "官方云暂未开放",
                OfficialCloudStorageState.Unavailable => "暂时无法读取官方云空间",
                _ => "正在读取官方云空间…"
            });

        if (visible && _status?.ExpiresAt is { } sessionExpiry)
        {
            var next = state == OfficialCloudStorageState.Available && _officialCloudStorage?.ExpiresAt is { } planExpiry && planExpiry < sessionExpiry
                ? planExpiry : sessionExpiry;
            // Recheck after system clock changes and keep native timer intervals bounded.
            _officialCloudExpiry ??= new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background,
                (_, _) => PresentOfficialCloudStorage());
            _officialCloudExpiry.Interval = TimeSpan.FromMilliseconds(Math.Clamp((next - now).TotalMilliseconds, 50, 60_000));
            _officialCloudExpiry.Start();
        }
    }

    private static string FormatCloudBytes(long bytes)
    {
        var culture = UiText.CurrentCulture;
        return bytes switch
        {
            >= 1_000_000_000 => (bytes / 1_000_000_000m).ToString("0.##", culture) + " GB",
            >= 1_000_000 => (bytes / 1_000_000m).ToString("0.##", culture) + " MB",
            >= 1_000 => (bytes / 1_000m).ToString("0.##", culture) + " kB",
            _ => bytes.ToString(culture) + " B"
        };
    }
}
