using System.Runtime.InteropServices;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

/// <summary>
/// Keeps the shared WidgetKit snapshot and Reading Companion state in step with
/// the macOS desktop library and verified membership perks. The widget extension
/// reads plain JSON, companion files, and JPEG thumbnails from the App Group
/// container; it has no database access of its own.
/// </summary>
public partial class MainWindow
{
    private WidgetSnapshotCoordinator? _widgetSnapshots;
    private DateTimeOffset? _macCompanionPerksDeadline;

    internal string? WidgetSharedRootOverrideForTest { get; set; }
    internal bool? ForceReadingCompanionSupportForTest { get; set; }
    internal Action? OnWidgetsReloadedForTest { get; set; }

    private bool IsReadingCompanionSupported => ForceReadingCompanionSupportForTest ?? true;

    private void InitializeWidgetSnapshots()
    {
        if (_widgetSnapshots is not null || !OperatingSystem.IsMacOS()) return;
        var sharedRoot = WidgetSharedRoot();
        if (sharedRoot is null) return;
        _widgetSnapshots = new WidgetSnapshotCoordinator(
            token => WidgetSnapshotPublisher.PublishAsync(
                _paths,
                _library,
                _readerData,
                false,
                0,
                sharedRoot,
                token,
                uiFont: (int)_appSettings.MainUiFont),
            published: ReloadMacWidgets);
        _widgetSnapshots.Schedule();
    }

    private string? WidgetSharedRoot()
    {
        if (!string.IsNullOrWhiteSpace(WidgetSharedRootOverrideForTest))
            return WidgetSharedRootOverrideForTest;
        if (!OperatingSystem.IsMacOS())
            return Path.Combine(_paths.Data, "reading-companion");
        // FileManager.containerURL needs a signed app group; the non-sandboxed
        // desktop app can still create and write the standard container path.
        // A sandboxed widget extension resolves the same directory through its
        // com.apple.security.application-groups entitlement.
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home)) return null;
        var appGroup = WidgetSnapshotPublisher.ResolveMacAppGroupIdentifier(AppContext.BaseDirectory);
        var folder = WidgetSnapshotPublisher.ResolveFolderName(AccountServerEndpoints.IsFullBetaBuild);
        return Path.Combine(home, "Library", "Group Containers", appGroup, folder);
    }

    internal static DateTimeOffset? ComputeMacCompanionPerksDeadline(
        AccountStatus? account,
        DeviceFeatureStatus? deviceStatus,
        AccountMembership? membership,
        OfficialCloudStorageStatus? cloudStatus,
        DateTimeOffset now)
    {
        if (account is not { IsLoggedIn: true, Region: AccountRegion.International, RequiresDataRestart: false, ExpiresAt: { } sessionEnd }
            || sessionEnd <= now)
            return null;

        if (deviceStatus is { IsCurrentDeviceActive: true } verified
            && verified.Membership.AccountId == account.User?.Id
            && verified.Membership.Region == account.Region)
        {
            if (SyncBuyoutSession.IncludesVerifiedSync(verified, now, account)
                || DeviceMembershipService.VerifiedCloudSubscription(verified, now, account))
            {
                var limit = verified.Membership.Tier == "lifetime"
                    ? sessionEnd
                    : verified.Membership.FeatureExpiresAt is { } featureEnd && featureEnd > now && featureEnd < sessionEnd
                        ? featureEnd
                        : verified.Membership.CloudProExpiresAt is { } cloudEnd && cloudEnd > now && cloudEnd < sessionEnd
                            ? cloudEnd
                            : sessionEnd;
                return limit;
            }
        }

        if (cloudStatus is { State: OfficialCloudStorageState.Available, Plan: "cloud" or "cloud_plus" }
            && (cloudStatus.NeverExpires || cloudStatus.ExpiresAt is { } cloudUntil && cloudUntil > now))
        {
            return cloudStatus.NeverExpires || cloudStatus.ExpiresAt is not { } until || until >= sessionEnd
                ? sessionEnd
                : until;
        }

        if (membership is { HasLifetimeFeatures: true } activeMember
            && activeMember.AccountId == account.User?.Id
            && activeMember.Region == account.Region)
        {
            var effectiveTier = MemberEntitlements.EffectiveTier(activeMember, now);
            if (effectiveTier == "lifetime") return sessionEnd;
            if (effectiveTier == "trial" && activeMember.FeatureExpiresAt is { } trialEnd && trialEnd > now)
                return trialEnd < sessionEnd ? trialEnd : sessionEnd;
            if (activeMember.Tier == "pro" && activeMember.ProExpiresAt is null
                && activeMember.CloudProExpiresAt is { } cloudProEnd && cloudProEnd > now)
                return cloudProEnd < sessionEnd ? cloudProEnd : sessionEnd;
        }

        return null;
    }

    private void SyncMacCompanionPerks()
    {
        var now = DateTimeOffset.UtcNow;
        var deadline = ComputeMacCompanionPerksDeadline(
            _syncAccountStatus,
            _accountNavigationDeviceStatus,
            _accountNavigationMembership,
            _accountNavigationCloudStatus,
            now);
        _macCompanionPerksDeadline = deadline;

        if (IsReadingCompanionSupported)
        {
            var sharedRoot = WidgetSharedRoot();
            if (WidgetSnapshotPublisher.WriteCompanionPerksDeadline(sharedRoot, deadline))
                ReloadMacWidgets();
        }
        RefreshReadingCompanionSettingsUi();
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReloadWidgetsDelegate();

    private static ReloadWidgetsDelegate? _reloadWidgets;

    private void ReloadMacWidgets()
    {
        if (OnWidgetsReloadedForTest is { } callback)
        {
            callback();
            return;
        }
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            if (_reloadWidgets is null)
            {
                // Load by explicit path: the dylib sits next to the apphost in
                // both single-architecture and universal payloads.
                var library = NativeLibrary.Load(
                    Path.Combine(AppContext.BaseDirectory, "libLibzoraWidgetBridge.dylib"));
                _reloadWidgets = Marshal.GetDelegateForFunctionPointer<ReloadWidgetsDelegate>(
                    NativeLibrary.GetExport(library, "lz_macos_reload_widgets"));
            }
            _reloadWidgets();
        }
        catch (Exception)
        {
            // The bridge ships only in release bundles. Development builds
            // fall back to WidgetKit's scheduled refresh.
        }
    }
}
