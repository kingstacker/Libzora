#if LIBZORA_SWIFT_UI
using System.Globalization;
using Avalonia.Threading;
using Libzora.Core;
using Libzora.Infrastructure;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

/// <summary>Device-verified, session-bound access. Never grants sync or activates purchases.</summary>
internal static class IOSMemberPerks
{
    private sealed record LocalAccess(DateTimeOffset End, IOSLocalEntitlement? Proof);
    private static LocalAccess? _access;
    internal static bool IsUnlocked
    {
        get
        {
            var active = Volatile.Read(ref _access);
            var now = DateTimeOffset.UtcNow;
            if (active is null) return false;
            if (active.End > now && (active.Proof is null || active.Proof.ClockValid(now, IOSLocalGrantStore.Elapsed)))
                return true;
            Interlocked.CompareExchange(ref _access, null, active);
            return false;
        }
    }
    internal static void SetDeadline(DateTimeOffset? expiry, IOSLocalEntitlement? proof = null) =>
        Volatile.Write(ref _access, expiry is { } end ? new LocalAccess(end, proof) : null);

    internal static DateTimeOffset? Deadline(AccountStatus scope, DeviceFeatureStatus? state, DateTimeOffset now)
    {
        if (!CanVerify(scope, now) || state is null || !state.IsCurrentDeviceActive
            || state.Membership.AccountId != scope.User?.Id || state.Membership.Region != scope.Region
            || !SyncBuyoutSession.IncludesVerifiedSync(state, now, scope)) return null;
        var sessionEnd = scope.ExpiresAt!.Value;
        return state.Membership.EntitlementExpiresAt is { } trial && trial < sessionEnd ? trial : sessionEnd;
    }

    internal static bool CanVerify(AccountStatus scope, DateTimeOffset now) =>
        scope.Region == AccountRegion.International && scope.IsLoggedIn && !scope.RequiresDataRestart
        && scope.ExpiresAt > now && string.Equals(scope.ServerUrl,
            IOSNativeRequestPolicy.InternationalAccountEndpoint, StringComparison.Ordinal);
}

internal sealed partial class IOSNativeFrontend
{
    private AccountStatus? _perkScope;
    private DeviceFeatureStatus? _perkStatus;
    private DateTimeOffset? _perkDeadline;
    private static AccountChangeScope PerkScope(AccountStatus current) =>
        new(current.User!.Id, current.Region, current.ServerUrl, current.SessionGeneration);

    private readonly object _grantGate = new();
    private long _grantVersion;
    private IOSLocalEntitlement? _localGrant;
    private DateTimeOffset? _verifiedAt;

    // This callback can run under the account lock. Never call the service
    // here. Only a bound Pro proof may outlast a naturally expired session.
    private void EndLocalGrant(AccountStatus? naturalExpiry, string? binding)
    {
        lock (_grantGate)
        {
            _grantVersion++;
            IOSMemberPerks.SetDeadline(null);
            var retained = naturalExpiry is null ? null : IOSLocalGrantStore.Read()?.Detach(naturalExpiry, binding,
                DateTimeOffset.UtcNow, IOSLocalGrantStore.Elapsed);
            IOSLocalGrantStore.Replace(retained);
            _localGrant = null;
        }
    }

    private async Task RestoreLocalGrantAsync(AccountStatus current)
    {
        var service = _shell.Modules.Accounts.Service;
        IOSLocalEntitlement? proof;
        long version;
        lock (_grantGate)
        {
            version = _grantVersion;
            proof = _localGrant ?? IOSLocalGrantStore.Read();
        }
        if (proof is null) { SetMemberPerks(null); return; }
        var device = await service.GetDeviceAsync();
        var binding = current.IsLoggedIn ? await service.GetLocalPerksSessionBindingAsync(PerkScope(current)) : null;
        var now = DateTimeOffset.UtcNow;
        var elapsed = IOSLocalGrantStore.Elapsed;
        var deadline = proof.Resolve(IOSLocalGrantStore.Channel, current, device.DeviceId, binding, now, elapsed);
        lock (_grantGate)
        {
            if (version != _grantVersion || !SameMemberScope(_perkScope, current)) return;
            _localGrant = deadline is null ? null : proof.Observe(now, elapsed);
            if (_localGrant != proof) IOSLocalGrantStore.Replace(_localGrant);
            SetMemberPerks(deadline);
        }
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
        service.LocalGrantEnding += EndLocalGrant;
        service.OfficialCloudChecked += (scope, cloud) =>
        {
            var observed = Volatile.Read(ref _grantVersion);
            if (cloud.Retention?.NoticeId is not null)
                Dispatcher.UIThread.Post(() =>
                {
                    if (observed == Volatile.Read(ref _grantVersion)) ShowCloudNotice(scope, cloud);
                });
            if (cloud.Plan is "cloud" or "cloud_plus" && cloud.State == OfficialCloudStorageState.Available) return;
            lock (_grantGate)
            {
                if (_localGrant?.Kind != "cloud" || _perkScope is not { IsLoggedIn: true } active
                    || PerkScope(active) != scope) return;
                IOSMemberPerks.SetDeadline(null);
                IOSLocalGrantStore.Replace(null);
                _localGrant = null;
            }
            Dispatcher.UIThread.Post(() => _ = RefreshMemberPerksAsync(force: false));
        };
        service.StatusChanged += (_, current) =>
        {
            if (!SameMemberScope(Volatile.Read(ref _perkScope), current)) IOSMemberPerks.SetDeadline(null);
            Dispatcher.UIThread.Post(() => _ = RefreshMemberPerksAsync(force: false));
        };
        service.MembershipChecked += (scope, status) =>
        {
            long version;
            lock (_grantGate)
            {
                version = ++_grantVersion;
                if (SameMemberScope(_perkScope, scope) && (!status.IsCurrentDeviceActive
                    || _localGrant?.Kind is "lifetime" or "trial"
                        && (_localGrant.Kind != status.Membership.Tier
                            || !SyncBuyoutSession.IncludesVerifiedSync(status, DateTimeOffset.UtcNow, scope)
                            || _localGrant.Kind == "lifetime" && !status.Membership.AppleStoreKitLifetime
                                && !status.Membership.ManualLifetime)))
                {
                    IOSMemberPerks.SetDeadline(null);
                    _localGrant = null;
                    IOSLocalGrantStore.Replace(null);
                }
            }
            Dispatcher.UIThread.Post(() => _ = AcceptMemberPerksAsync(scope, status, version));
        };
        service.StoreKitMembershipVerified += (scope, membership) =>
        {
            if (membership.Tier != "lifetime" || !SyncBuyoutSession.IncludesSync(membership, DateTimeOffset.UtcNow))
                EndLocalGrant(null, null);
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
                _verifiedAt = null;
                _lastPerkRefresh = DateTimeOffset.MinValue;
            }
            await RestoreLocalGrantAsync(current);
            if (!SameMemberScope(_perkScope, current)) return;
            if (!_shell.Preferences.Current.OnboardingAccepted || _shell.Services.NetworkPermit.IsCancellationRequested
                || !IOSMemberPerks.CanVerify(current, DateTimeOffset.UtcNow) || _perkRefreshInFlight
                || (!force && DateTimeOffset.UtcNow >= _lastPerkRefresh
                    && DateTimeOffset.UtcNow - _lastPerkRefresh < TimeSpan.FromMinutes(5))) return;
            _perkRefreshInFlight = true;
            _lastPerkRefresh = DateTimeOffset.UtcNow;
            try { await _shell.Modules.Accounts.Membership.RefreshAsync(); }
            finally { _perkRefreshInFlight = false; }
        }
        catch (Exception) { /* Offline keeps this session's proof only until its verified deadline. */ }
    }

    private async Task AcceptMemberPerksAsync(AccountStatus scope, DeviceFeatureStatus status, long version)
    {
        try
        {
            var service = _shell.Modules.Accounts.Service;
            var current = await service.GetStatusAsync();
            var now = DateTimeOffset.UtcNow;
            if (!SameMemberScope(scope, current) || !IOSMemberPerks.CanVerify(current, now)) return;
            var binding = await service.GetLocalPerksSessionBindingAsync(PerkScope(current));
            var device = await service.GetDeviceAsync();
            if (binding is null || !SameMemberScope(_perkScope, current)) return;
            var previous = BoundedPerkDeadline(current, _perkStatus, _verifiedAt, now);
            var deadline = BoundedPerkDeadline(current, status, now, now);
            var uptime = IOSLocalGrantStore.Elapsed;
            var proof = IOSLocalEntitlement.FromVerifiedDevice(IOSLocalGrantStore.Channel, current,
                status, device.DeviceId, binding, now, uptime, DeviceMembershipService.ServerDate(status));
            if (proof is null && status.IsCurrentDeviceActive && IOSLocalEntitlement.HasVerifiedLifetime(status.Membership)
                && SyncBuyoutSession.IncludesVerifiedSync(status, now, current))
            {
                // A good device reply without reliable server timing cannot reissue
                // a Pro window. It need not shorten an existing, still-valid window.
                lock (_grantGate)
                {
                    if (_localGrant?.Kind == "lifetime") proof = _localGrant;
                }
            }
            if (proof is null && status.IsCurrentDeviceActive
                && !_shell.Services.NetworkPermit.IsCancellationRequested && _shell.Preferences.Current.OnboardingAccepted)
            {
                var cloud = await service.GetOfficialCloudStorageAsync(PerkScope(current), _shell.Services.NetworkPermit);
                if (cloud.State is OfficialCloudStorageState.Unavailable or OfficialCloudStorageState.Disabled
                    && _localGrant?.Kind == "cloud")
                    proof = _localGrant;
                else if (cloud.Plan is "cloud" or "cloud_plus")
                    proof = IOSLocalEntitlement.FromVerifiedDevice(IOSLocalGrantStore.Channel, current, status,
                        device.DeviceId, binding, now, uptime, DeviceMembershipService.ServerDate(status), cloud);
            }
            lock (_grantGate)
            {
                if (version != _grantVersion || !SameMemberScope(_perkScope, current)) return;
                _perkStatus = status;
                _verifiedAt = now;
                _lastPerkRefresh = now;
                var until = proof?.Resolve(IOSLocalGrantStore.Channel, current, device.DeviceId,
                    binding, DateTimeOffset.UtcNow, IOSLocalGrantStore.Elapsed);
                _localGrant = until is null ? null : proof;
                IOSLocalGrantStore.Replace(_localGrant);
                SetMemberPerks(until);
            }
            if ((previous is null) != (deadline is null))
                Publish(Data(("type", "syncAccessChanged")));
        }
        catch (Exception) { /* A transient error cannot extend the existing local grant. */ }
    }

    private static DateTimeOffset? BoundedPerkDeadline(AccountStatus current, DeviceFeatureStatus? state,
        DateTimeOffset? checkedAt, DateTimeOffset now)
    {
        if (checkedAt is not { } verified || verified > now || verified.AddHours(24) <= now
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
            Publish(Data(("type", "syncAccessChanged")));
            SetMemberPerks(null);
        }
        await RefreshMemberPerksAsync(force: true);
    }

    private void SetMemberPerks(DateTimeOffset? deadline)
    {
        if (_perkDeadline == deadline && IOSMemberPerks.IsUnlocked == (deadline is not null))
        {
            IOSMemberPerks.SetDeadline(deadline, _localGrant);
            return;
        }
        var wasPaid = _perkDeadline is not null;
        var paid = deadline is not null;
        _perkDeadline = deadline;
        IOSMemberPerks.SetDeadline(deadline, _localGrant);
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
            while (!timer.IsCancellationRequested && deadline > DateTimeOffset.UtcNow && IOSMemberPerks.IsUnlocked)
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
                // The widget gets the very same deadline. Opening offline does not renew it.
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
            throw new InvalidOperationException(UiText.Get("需要试用会员或永久会员。"));
    }
}
#endif
