using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>A per-operation guard, never persisted or reused as a grant.</summary>
public sealed class SyncBuyoutSession : IDisposable
{
    private readonly AccountService _accounts;
    private readonly DeviceMembershipService _membership;
    private readonly AccountStatus _initial;
    private readonly DeviceFeature _feature;
    private readonly CancellationTokenSource _stop;
    private readonly ITimer _expiry;
    private ITimer? _invitationExpiry;
    private bool _verifiedCloud;

    private SyncBuyoutSession(AccountService accounts, DeviceMembershipService membership,
        AccountStatus initial, DeviceFeature feature, CancellationToken token)
    {
        _accounts = accounts;
        _membership = membership;
        _initial = initial;
        _feature = feature;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _expiry = CreateExpiryTimer();
        LimitTo(initial.ExpiresAt);
        accounts.StatusChanged += AccountChanged;
        accounts.MembershipChecked += MembershipChecked;
        // A verified refund is effective even if the next device refresh goes offline.
        accounts.StoreKitMembershipVerified += EntitlementChecked;
    }

    public CancellationToken Token => _stop.Token;
    public OfficialCloudStorageStatus? VerifiedOfficialCloud { get; private set; }
    // As with MemberEntitlements, the mobile presentation boundary localizes these source messages.
    public const string Requirement = "本地阅读和备份免费。试用期内与永久买断享有相同的多端同步功能。";
    public const string Unavailable = "此区域的账号同步功能尚未开放，本地阅读不受影响。";
    public const string WrongAccount = "请登录保存此连接的原 Libzora 账号。";
    public const string Unbound = "同步已暂停。请确认并保存设置，将此连接绑定至当前账号。";
    public const string SignIn = "请先登录当前区域的 Libzora 账号以验证同步权益。";
    public const string OfficialCloudRequirement = "官方云同步需要有效的云订阅或云试用。";

    internal static async Task<SyncBuyoutSession> OpenAsync(AccountService accounts,
        DeviceMembershipService membership, DeviceFeature feature, CancellationToken token)
    {
        var initial = await accounts.GetStatusAsync(cancellationToken: token);
        if (!AccountAvailability.IsAccountAvailable(initial.Region))
            throw new DeviceFeatureRequiredException(Unavailable);
        var trustedOrigin = feature == DeviceFeature.OfficialR2Sync || AccountServerEndpoints.IsFullBetaBuild
            ? accounts.IsOfficialCloudProductAccount(initial)
            : string.Equals(initial.ServerUrl, AccountServerEndpoints.Resolve(initial.Region, environmentOverride: null), StringComparison.Ordinal);
        if (initial.RequiresDataRestart || !initial.IsLoggedIn || !trustedOrigin)
            throw new DeviceFeatureRequiredException(SignIn);
        var session = new SyncBuyoutSession(accounts, membership, initial, feature, token);
        try
        {
            // Close the gap between capturing the identity and installing event handlers.
            var current = await accounts.GetStatusAsync(cancellationToken: token);
            if (!session.Matches(current)) throw new DeviceFeatureRequiredException(Requirement);
            session.Token.ThrowIfCancellationRequested();
            return session;
        }
        catch { session.Dispose(); throw; }
    }

    public void RequireScope(AccountChangeScope expected)
    {
        Token.ThrowIfCancellationRequested();
        if (expected.AccountId != _initial.User!.Id || expected.ServerUrl != _initial.ServerUrl
            || expected.Region != _initial.Region || expected.SessionGeneration != _initial.SessionGeneration)
            throw new DeviceFeatureRequiredException(SignIn);
    }

    public void RequireOwner(S3SyncSettings settings) => Bind(settings, allowUnbound: true);

    // Only a verified explicit save may attach legacy settings to a Libzora account.
    // The local owner binding is not proof of an entitlement.
    internal S3SyncSettings Bind(S3SyncSettings settings, bool allowUnbound)
    {
        Token.ThrowIfCancellationRequested();
        if (settings.AccountRegion != _initial.Region)
            throw new DeviceFeatureRequiredException(WrongAccount);
        if (settings.AccountUserId == Guid.Empty && settings.AccountServerUrl.Length == 0)
        {
            if (!allowUnbound) throw new DeviceFeatureRequiredException(Unbound);
            return settings with { AccountUserId = _initial.User!.Id, AccountServerUrl = _initial.ServerUrl };
        }
        if (settings.AccountUserId != _initial.User!.Id || settings.AccountServerUrl != _initial.ServerUrl)
            throw new DeviceFeatureRequiredException(WrongAccount);
        return settings;
    }

    // Transfer callers authorize after the queue, never from cached UI state.
    internal AccountChangeScope? RetainedReadScope { get; private set; }
    public Task<DateTimeOffset?> AuthorizeAsync() => AuthorizeCoreAsync(allowRetainedRead: false, officialCloudGeneration: null, excludeReadDeviceId: null);
    internal Task<DateTimeOffset?> AuthorizeAsync(long? officialCloudGeneration, string? excludeReadDeviceId) =>
        AuthorizeCoreAsync(allowRetainedRead: false, officialCloudGeneration, excludeReadDeviceId);
    internal Task<DateTimeOffset?> AuthorizeDownloadAsync() => AuthorizeCoreAsync(allowRetainedRead: true, officialCloudGeneration: null, excludeReadDeviceId: null);

    private async Task<DateTimeOffset?> AuthorizeCoreAsync(bool allowRetainedRead, long? officialCloudGeneration, string? excludeReadDeviceId)
    {
        var scope = new AccountChangeScope(_initial.User!.Id, _initial.Region, _initial.ServerUrl, _initial.SessionGeneration);
        var checkBeta = _accounts.RequireInternalBetaForCloudSync && _feature is (DeviceFeature.ICloud or DeviceFeature.OfficialR2Sync);
        VerifiedOfficialCloud = null;
        var personal = _feature is DeviceFeature.ICloud or DeviceFeature.CustomS3 or DeviceFeature.CustomWebDav;
        if (personal && !checkBeta)
        {
            // The desktop Beta gate and R2 always require live checks, even with a personal grant.
            if (await _accounts.ReadPersonalSyncAsync(scope, Token) is { } cached) return UsePersonalGrant(cached);
            try
            {
                var live = await _membership.RefreshAsync(Token, scope);
                if (!Allows(live.Membership, live)) throw new DeviceFeatureRequiredException(Requirement);
                Token.ThrowIfCancellationRequested();
                return live.Membership.EntitlementExpiresAt;
            }
            catch (InvalidOperationException e) when (e.InnerException is AccountService.TemporaryAccountOutage)
            {
                if (await _accounts.ReadPersonalSyncAsync(scope, Token) is { } grace) return UsePersonalGrant(grace);
                throw;
            }
        }
        // Run live server preflight checks concurrently to avoid serial RTT latency while
        // preserving identical fail-closed authorization order and error messages.
        var betaTask = checkBeta ? _accounts.GetBetaCloudSyncAccessAsync(scope, Token) : null;
        var deviceTask = _membership.RefreshAsync(Token, scope);
        var cloudTask = _feature == DeviceFeature.OfficialR2Sync
            ? _accounts.GetOfficialCloudStorageAsync(scope, Token,
                includeDeviceSnapshots: !allowRetainedRead && excludeReadDeviceId is not null,
                syncGeneration: officialCloudGeneration,
                excludeReadDeviceId: excludeReadDeviceId)
            : null;
        DateTimeOffset? invitationEnd = null;
        if (betaTask is not null)
        {
            try
            {
                var beta = await betaTask ?? throw new DeviceFeatureRequiredException(AccountService.BetaSyncRequirement);
                invitationEnd = beta.BetaExpiresAt;
            }
            catch
            {
                ObserveFaults(deviceTask, cloudTask);
                throw;
            }
        }
        if (cloudTask is not null) await Task.WhenAll(deviceTask, cloudTask);
        var status = await deviceTask;
        if (!status.IsCurrentDeviceActive || !Allows(status.Membership, status))
            throw new DeviceFeatureRequiredException(Requirement);
        // A longer cloud grant or a later device refresh must never extend an invitation.
        if (invitationEnd is { } invitationDeadline)
        {
            if (invitationDeadline <= _accounts.Clock.GetUtcNow())
                throw new DeviceFeatureRequiredException(AccountService.BetaSyncRequirement);
            LimitTo(invitationDeadline, _invitationExpiry ??= CreateExpiryTimer());
        }
        DateTimeOffset? CapByInvitation(DateTimeOffset? expiry) =>
            expiry is null || invitationEnd < expiry ? invitationEnd : expiry;

        Token.ThrowIfCancellationRequested();
        if (_feature != DeviceFeature.OfficialR2Sync) return CapByInvitation(status.Membership.EntitlementExpiresAt);
        var grant = await cloudTask!;
        if (allowRetainedRead && grant.Retention is { } retained && retained.MayRead(_accounts.Clock.GetUtcNow()))
        {
            RetainedReadScope = scope;
            var end = retained.RetentionExpiresAt;
            LimitTo(_initial.ExpiresAt is { } deadline && deadline < end ? deadline : end);
            Token.ThrowIfCancellationRequested();
            return CapByInvitation(end);
        }
        var grantExpiry = grant.NeverExpires ? _initial.ExpiresAt : grant.ExpiresAt;
        if (!grant.SyncAvailable || grantExpiry is not { } expiry || expiry <= _accounts.Clock.GetUtcNow())
            throw new DeviceFeatureRequiredException(OfficialCloudRequirement);
        LimitTo(_initial.ExpiresAt is { } sessionExpiry && sessionExpiry < expiry ? sessionExpiry : expiry);
        VerifiedOfficialCloud = grant;
        Token.ThrowIfCancellationRequested();
        return CapByInvitation(expiry);
    }

    private DateTimeOffset? UsePersonalGrant(PersonalSyncGrant proof)
    {
        _verifiedCloud = proof.Tier == "pro";
        var until = _initial.ExpiresAt is { } end && end < proof.Until ? end : proof.Until;
        LimitTo(until);
        Token.ThrowIfCancellationRequested();
        return until;
    }

    private ITimer CreateExpiryTimer() => _accounts.Clock.CreateTimer(static state => ((SyncBuyoutSession)state!).Stop(),
        this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    private void LimitTo(DateTimeOffset? expiry, ITimer? timer = null)
    {
        if (expiry is null) return;
        var remaining = expiry.Value - _accounts.Clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) { Stop(); return; }
        try
        {
            (timer ?? _expiry).Change(remaining > TimeSpan.FromDays(48) ? TimeSpan.FromDays(48) : remaining,
                Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException) { }
    }

    private bool Matches(AccountStatus current) =>
        current.SessionGeneration == _initial.SessionGeneration && current.User?.Id == _initial.User?.Id
        && current.Region == _initial.Region && current.ServerUrl == _initial.ServerUrl && !current.RequiresDataRestart;

    // The service also labels legacy timed plans "trial". Only the explicit
    // seven-day claim qualifies. Never extend the server's feature deadline
    // using historical trial dates or a client-calculated grace period.
    public static bool IncludesSync(AccountMembership member, DateTimeOffset now)
    {
        if (!member.HasLifetimeFeatures || member.TrialAvailable || member.ProExpiresAt is not null) return false;
        if (member.Tier == "lifetime") return member.EntitlementExpiresAt is null;
        return member is { Tier: "trial", TrialClaimed: true, AppleStoreKitLifetime: false, ManualLifetime: false,
                   TrialClaimedAt: { } start, TrialExpiresAt: { } end, EntitlementExpiresAt: { } deadline }
            && member.TrialDays is null // Legacy seven-day contract only; newer replies require a verified device.
            && end - start == TimeSpan.FromDays(MemberEntitlements.TrialDays)
            && start <= now && now < deadline && deadline <= end;
    }

    // Keep raw membership/StoreKit replies on the original seven-day or
    // lifetime rule. Configurable trials must come from an authenticated device check.
    public static bool IncludesVerifiedSync(DeviceFeatureStatus status, DateTimeOffset now, AccountStatus? scope = null) =>
        status.IsCurrentDeviceActive && (IncludesSync(status.Membership, now)
            || DeviceMembershipService.VerifiedInvitation(status, now, scope)
            || DeviceMembershipService.VerifiedCloudSubscription(status, now, scope));

    private bool Allows(AccountMembership member, DeviceFeatureStatus? verified) =>
        member.AccountId == _initial.User?.Id && member.Region == _initial.Region
        && (_feature == DeviceFeature.OfficialR2Sync
            ? member.Region == AccountRegion.International // The separate cloud capability authorizes storage.
            : (verified is null ? IncludesSync(member, _accounts.Clock.GetUtcNow())
                : IncludesVerifiedSync(verified, _accounts.Clock.GetUtcNow(), _initial))
              && _feature is DeviceFeature.CustomS3 or DeviceFeature.CustomWebDav or DeviceFeature.ICloud);

    private void AccountChanged(object? sender, AccountStatus current)
    {
        if (!Matches(current)) Stop();
    }

    private void MembershipChecked(AccountStatus scope, DeviceFeatureStatus status)
    {
        if (!Matches(scope)) return;
        if (!status.IsCurrentDeviceActive) { Stop(); return; }
        CheckDeadline(scope, status.Membership, status);
    }

    // An observed entitlement may stop a transfer, never start one or grant access.
    private void EntitlementChecked(AccountStatus scope, AccountMembership member)
    {
        // A raw StoreKit response cannot disprove a fresh device-certified Cloud
        // feature source. Cloud revocation has its own device check/timer; an
        // unrelated purchase/refund delivery must not cancel it.
        if (_verifiedCloud) return;
        CheckDeadline(scope, member, null);
    }

    private void CheckDeadline(AccountStatus scope, AccountMembership member, DeviceFeatureStatus? verified)
    {
        if (!Matches(scope)) return;
        if (verified is not null)
            _verifiedCloud = DeviceMembershipService.VerifiedCloudSubscription(verified,
                _accounts.Clock.GetUtcNow(), scope);
        if (!Allows(member, verified)) { Stop(); return; }
        // This endpoint describes the separate self-storage feature grant. Never
        // extend the official storage deadline from it.
        if (_feature == DeviceFeature.OfficialR2Sync) return;
        // Neither a session renewal nor another device check may move a
        // trial beyond its server deadline. An actual purchase removes it.
        LimitTo(member.EntitlementExpiresAt is { } trial && (scope.ExpiresAt is null || trial < scope.ExpiresAt)
            ? trial : scope.ExpiresAt);
    }

    private static void ObserveFaults(params Task?[] tasks)
    {
        foreach (var task in tasks)
        {
            if (task is not null)
                _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
        }
    }

    private void Stop()
    {
        // Account notifications can run under the account gate. Do not run
        // provider or UI cancellation callbacks while that gate is held.
        try { _ = _stop.CancelAsync(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        _accounts.StatusChanged -= AccountChanged;
        _accounts.MembershipChecked -= MembershipChecked;
        _accounts.StoreKitMembershipVerified -= EntitlementChecked;
        _invitationExpiry?.Dispose();
        _expiry.Dispose();
        _stop.Dispose();
    }
}
