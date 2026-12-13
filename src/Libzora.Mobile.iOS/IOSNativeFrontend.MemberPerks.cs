#if LIBZORA_SWIFT_UI
using System.Globalization;
using System.Text;
using Foundation;
using Avalonia.Threading;
using Libzora.Core;
using Libzora.Infrastructure;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

/// <summary>Device-verified, session-bound access. Never grants sync or activates purchases.</summary>
internal static class IOSMemberPerks
{
    private static long _expirationTicks;
    internal static bool IsUnlocked => Volatile.Read(ref _expirationTicks) > DateTime.UtcNow.Ticks;
    internal static void SetDeadline(DateTimeOffset? expiry) =>
        Volatile.Write(ref _expirationTicks, expiry?.UtcTicks ?? 0);

    internal static DateTimeOffset? Deadline(AccountStatus scope, DeviceFeatureStatus? state, DateTimeOffset now)
    {
        if (!CanVerify(scope, now) || state is null || !state.IsCurrentDeviceActive
            || state.Membership.AccountId != scope.User?.Id || state.Membership.Region != scope.Region
            || !SyncBuyoutSession.IncludesSync(state.Membership, now)) return null;
        var sessionEnd = scope.ExpiresAt!.Value;
        return state.Membership.EntitlementExpiresAt is { } trial && trial < sessionEnd ? trial : sessionEnd;
    }

    internal static bool CanVerify(AccountStatus scope, DateTimeOffset now) =>
        scope.Region == AccountRegion.International && scope.IsLoggedIn && !scope.RequiresDataRestart
        && scope.ExpiresAt > now && string.Equals(scope.ServerUrl,
            AccountServerEndpoints.Resolve(scope.Region, environmentOverride: null), StringComparison.Ordinal);
}

internal sealed partial class IOSNativeFrontend
{
    private AccountStatus? _perkScope;
    private DeviceFeatureStatus? _perkStatus;
    private DateTimeOffset? _perkDeadline;
    private bool _hasLoadedPerkCache;
    private DateTimeOffset? _offlineDeadline;
    private DateTimeOffset? _verifiedAt;
    private const string OfflinePerksKey = "libzora.member.perks.protected.v1";

    private static AccountChangeScope PerkScope(AccountStatus current) =>
        new(current.User!.Id, current.Region, current.ServerUrl, current.SessionGeneration);

    // Only a recent, device-verified membership can enable local-only perks
    // during an offline cold launch, and only for the exact same login session.
    // Neither the widget nor the service uses this proof for cloud sync.
    private async Task<DateTimeOffset?> LoadOfflinePerksAsync(AccountStatus current)
    {
        try
        {
            if (!IOSMemberPerks.CanVerify(current, DateTimeOffset.UtcNow)) return null;
            var record = NSUserDefaults.StandardUserDefaults.DataForKey(OfflinePerksKey);
            if (record is null) return null;
            var fields = Encoding.UTF8.GetString(_shell.Services.SecretProtector.Unprotect(record.ToArray())).Split('|');
            if (fields.Length != 2 || !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)) return null;
            var expected = await _shell.Modules.Accounts.Service.GetLocalPerksSessionBindingAsync(PerkScope(current));
            if (expected is null || !string.Equals(fields[0], expected, StringComparison.Ordinal)) return null;
            var deadline = new DateTimeOffset(ticks, TimeSpan.Zero);
            var now = DateTimeOffset.UtcNow;
            return deadline > now && deadline <= now.AddHours(24) && deadline <= current.ExpiresAt ? deadline : null;
        }
        catch (Exception) { return null; }
    }

    private void SaveOfflinePerks(string? binding, DateTimeOffset? deadline)
    {
        var defaults = NSUserDefaults.StandardUserDefaults;
        if (binding is null || deadline is null)
        {
            defaults.RemoveObject(OfflinePerksKey);
            return;
        }
        try
        {
            var bytes = Encoding.UTF8.GetBytes(binding + "|" + deadline.Value.UtcTicks.ToString(CultureInfo.InvariantCulture));
            using var record = NSData.FromArray(_shell.Services.SecretProtector.Protect(bytes));
            using var key = new NSString(OfflinePerksKey);
            defaults.SetValueForKey(record, key);
        }
        catch (Exception) { defaults.RemoveObject(OfflinePerksKey); }
    }
    private CancellationTokenSource? _perkTimer;
    private bool _perkRefreshInFlight;
    private DateTimeOffset _lastPerkRefresh;
    private Task _speechPerkTransition = Task.CompletedTask;

    private static bool HasPreviewMemberPerks()
    {
#if DEBUG
        return Foundation.NSBundle.MainBundle.BundleIdentifier is ("com.kingstacker.libzora.nativepreview"
            or "com.kingstacker.libzora.fishmodelpreview")
            && Foundation.NSProcessInfo.ProcessInfo.Arguments.Contains("--native-member-entitlement-fixture=lifetime");
#else
        return false;
#endif
    }

    private void InitializeMemberPerks()
    {
        if (HasPreviewMemberPerks())
        {
            SetMemberPerks(DateTimeOffset.UtcNow.AddHours(1));
            return;
        }
        var service = _shell.Modules.Accounts.Service;
        service.StatusChanged += (_, current) =>
        {
            var previous = Volatile.Read(ref _perkScope);
            if (previous is not null && (!SameMemberScope(previous, current)
                || !IOSMemberPerks.CanVerify(current, DateTimeOffset.UtcNow)))
            {
                IOSMemberPerks.SetDeadline(null);
                NSUserDefaults.StandardUserDefaults.RemoveObject(OfflinePerksKey);
            }
            Dispatcher.UIThread.Post(() => _ = RefreshMemberPerksAsync(force: false));
        };
        service.MembershipChecked += (scope, status) =>
            Dispatcher.UIThread.Post(() => _ = AcceptMemberPerksAsync(scope, status));
        service.StoreKitMembershipVerified += (scope, membership) =>
        {
            if (SameMemberScope(Volatile.Read(ref _perkScope), scope)
                && !SyncBuyoutSession.IncludesSync(membership, DateTimeOffset.UtcNow))
                IOSMemberPerks.SetDeadline(null);
            Dispatcher.UIThread.Post(() => _ = HandleStoreKitPerksAsync(scope, membership));
        };
        WriteCompanionPermission(null);
        _ = RefreshMemberPerksAsync(force: true);
    }

    private static bool SameMemberScope(AccountStatus? a, AccountStatus? b) =>
        a is not null && b is not null && a.User?.Id == b.User?.Id && a.Region == b.Region
        && a.ServerUrl == b.ServerUrl && a.SessionGeneration == b.SessionGeneration
        && a.RequiresDataRestart == b.RequiresDataRestart;

    private async Task RefreshMemberPerksAsync(bool force)
    {
        if (HasPreviewMemberPerks()) return;
        try
        {
            var current = await _shell.Modules.Accounts.Service.GetStatusAsync();
            if (!SameMemberScope(_perkScope, current))
            {
                _perkScope = current;
                _perkStatus = null;
                _offlineDeadline = null;
                _verifiedAt = null;
                _lastPerkRefresh = DateTimeOffset.MinValue;
            }
            if (!_hasLoadedPerkCache)
            {
                _hasLoadedPerkCache = true;
                var restored = await LoadOfflinePerksAsync(current);
                if (SameMemberScope(_perkScope, current) && _perkStatus is null) _offlineDeadline = restored;
            }
            if (!SameMemberScope(_perkScope, current)) return;
            var now = DateTimeOffset.UtcNow;
            var liveDeadline = BoundedPerkDeadline(current, _perkStatus, _verifiedAt, now);
            var offline = IOSMemberPerks.CanVerify(current, now) && _offlineDeadline > now
                && _offlineDeadline <= current.ExpiresAt ? _offlineDeadline : null;
            SetMemberPerks(liveDeadline ?? offline);
            if (!_shell.Preferences.Current.OnboardingAccepted || _shell.Services.NetworkPermit.IsCancellationRequested
                || !IOSMemberPerks.CanVerify(current, DateTimeOffset.UtcNow) || _perkRefreshInFlight
                || (!force && DateTimeOffset.UtcNow - _lastPerkRefresh < TimeSpan.FromMinutes(1))) return;
            _perkRefreshInFlight = true;
            _lastPerkRefresh = DateTimeOffset.UtcNow;
            try { await _shell.Modules.Accounts.Membership.RefreshAsync(); }
            finally { _perkRefreshInFlight = false; }
        }
        catch (Exception) { /* Offline keeps this session's proof only until its verified deadline. */ }
    }

    private async Task AcceptMemberPerksAsync(AccountStatus scope, DeviceFeatureStatus status)
    {
        try
        {
            var current = await _shell.Modules.Accounts.Service.GetStatusAsync();
            if (!SameMemberScope(scope, current)) return;
            var now = DateTimeOffset.UtcNow;
            var deadline = BoundedPerkDeadline(current, status, now, now);
            var binding = deadline is null ? null
                : await _shell.Modules.Accounts.Service.GetLocalPerksSessionBindingAsync(PerkScope(current));
            if (deadline is not null && (binding is null || !SameMemberScope(_perkScope, current))) return;
            var previous = SameMemberScope(_perkScope, current)
                ? BoundedPerkDeadline(current, _perkStatus, _verifiedAt, now) : null;
            _perkScope = current;
            _perkStatus = status;
            _offlineDeadline = null;
            _verifiedAt = now;
            _lastPerkRefresh = now;
            SetMemberPerks(deadline);
            SaveOfflinePerks(binding, deadline);
            if ((previous is null) != (deadline is null))
                Publish(Data(("type", "syncAccessChanged")));
        }
        catch (Exception) { SetMemberPerks(null); }
    }

    private static DateTimeOffset? BoundedPerkDeadline(AccountStatus current, DeviceFeatureStatus? state,
        DateTimeOffset? checkedAt, DateTimeOffset now)
    {
        if (checkedAt is not { } verified || verified.AddHours(24) <= now
            || IOSMemberPerks.Deadline(current, state, now) is not { } deadline) return null;
        var cacheLimit = verified.AddHours(24);
        return deadline < cacheLimit ? deadline : cacheLimit;
    }

    private async Task HandleStoreKitPerksAsync(AccountStatus scope, AccountMembership member)
    {
        var current = await _shell.Modules.Accounts.Service.GetStatusAsync();
        if (!SameMemberScope(scope, current)) return;
        if (!SyncBuyoutSession.IncludesSync(member, DateTimeOffset.UtcNow))
        {
            _perkStatus = null;
            _offlineDeadline = null;
            Publish(Data(("type", "syncAccessChanged")));
            SaveOfflinePerks(null, null);
            SetMemberPerks(null);
        }
        await RefreshMemberPerksAsync(force: true);
    }

    private void SetMemberPerks(DateTimeOffset? deadline)
    {
        if (_perkDeadline == deadline && IOSMemberPerks.IsUnlocked == (deadline is not null)) return;
        var wasPaid = _perkDeadline is not null;
        var paid = deadline is not null;
        _perkDeadline = deadline;
        IOSMemberPerks.SetDeadline(deadline);
        _perkTimer?.Cancel();
        _perkTimer = deadline is not null ? new CancellationTokenSource() : null;
        if (_perkTimer is { } timer) _ = ExpireMemberPerksAsync(deadline!.Value, timer);
        WriteCompanionPermission(deadline);
        _widgetSnapshots.Schedule();
        Publish(Data(("type", "memberPerks"), ("enabled", paid)));
        if (paid != wasPaid) CancelSpeechPreview();
        if (paid != wasPaid && IOSFishAudioSettings.Selected)
        {
            _reader?.NativeCancelSpeechCache();
            _speechPerkTransition = ReloadSpeechForPerksAsync(_reader, _speechPerkTransition);
        }
    }

    private static async Task ReloadSpeechForPerksAsync(Libzora.Mobile.Views.ReaderPage? reader, Task previous)
    {
        try
        {
            await previous;
            if (reader is not null) await reader.NativeReloadSpeechSettingsAsync(recreateEngine: true);
        }
        catch (OperationCanceledException) { }
    }

    private async Task ExpireMemberPerksAsync(DateTimeOffset deadline, CancellationTokenSource timer)
    {
        try
        {
            while (!timer.IsCancellationRequested && deadline > DateTimeOffset.UtcNow)
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp((deadline - DateTimeOffset.UtcNow).TotalSeconds, .01, 86400)), timer.Token);
            if (ReferenceEquals(_perkTimer, timer)) SetMemberPerks(null);
        }
        catch (OperationCanceledException) { }
        finally { timer.Dispose(); }
    }

    private void WriteCompanionPermission(DateTimeOffset? deadline)
    {
        var path = Path.Combine(IOSWidgetPaths.Resolve(_shell.Modules.Paths), "companion-perks.txt");
        var temporary = path + ".pending";
        try
        {
            if (deadline is null) File.Delete(path);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(temporary, deadline.Value.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
                File.Move(temporary, path, overwrite: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(path); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
        finally { ReloadWidgets(); }
    }

    private static void RequireMemberPerks()
    {
        if (!IOSMemberPerks.IsUnlocked)
            throw new InvalidOperationException(UiText.Get("需要 7 天试用会员或永久会员。"));
    }
}
#endif
