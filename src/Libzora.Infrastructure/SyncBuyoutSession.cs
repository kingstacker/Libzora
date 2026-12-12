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

    private SyncBuyoutSession(AccountService accounts, DeviceMembershipService membership,
        AccountStatus initial, DeviceFeature feature, CancellationToken token)
    {
        _accounts = accounts;
        _membership = membership;
        _initial = initial;
        _feature = feature;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        accounts.StatusChanged += AccountChanged;
        accounts.MembershipChecked += MembershipChecked;
        // A verified refund is effective even if the next device refresh goes offline.
        accounts.StoreKitMembershipVerified += EntitlementChecked;
    }

    public CancellationToken Token => _stop.Token;
    // As with MemberEntitlements, the mobile presentation boundary localizes these source messages.
    public const string Requirement = "此同步方式需买断 Libzora 同步功能，存储空间自备。请在账号页购买或恢复购买。本地阅读不受影响。";
    public const string Unavailable = "此区域的账号同步功能尚未开放，本地阅读不受影响。";
    public const string SignIn = "请先登录当前区域的 Libzora 账号以验证同步权益。";

    internal static async Task<SyncBuyoutSession> OpenAsync(AccountService accounts,
        DeviceMembershipService membership, DeviceFeature feature, CancellationToken token)
    {
        var initial = await accounts.GetStatusAsync(cancellationToken: token);
        if (!AccountAvailability.IsAccountAvailable(initial.Region))
            throw new DeviceFeatureRequiredException(Unavailable);
        if (initial.RequiresDataRestart || !initial.IsLoggedIn ||
            !string.Equals(initial.ServerUrl, AccountRegions.DefaultServerUrl(initial.Region), StringComparison.Ordinal))
            throw new DeviceFeatureRequiredException(SignIn);
        var session = new SyncBuyoutSession(accounts, membership, initial, feature, token);
        try
        {
            // Close the gap between capturing the identity and installing event handlers.
            var current = await accounts.GetStatusAsync(cancellationToken: token);
            if (!session.Matches(current)) throw new DeviceFeatureRequiredException(Requirement);
            session.LimitTo(current.ExpiresAt);
            session.Token.ThrowIfCancellationRequested();
            return session;
        }
        catch { session.Dispose(); throw; }
    }

    // Executed after the engine gate: a queued request never spends a grant
    // obtained before a refund, expiry or account change.
    internal async Task AuthorizeAsync()
    {
        var status = await _membership.RefreshAsync(Token);
        if (!status.CanUseFeatures || !Allows(status.Membership)) throw new DeviceFeatureRequiredException(Requirement);
        Token.ThrowIfCancellationRequested();
    }

    private void LimitTo(DateTimeOffset? expiry)
    {
        if (expiry is null) return;
        var remaining = expiry.Value - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) { Stop(); return; }
        // A single operation should never outlast the platform timer range.
        try { _stop.CancelAfter(remaining > TimeSpan.FromDays(48) ? TimeSpan.FromDays(48) : remaining); }
        catch (ObjectDisposedException) { }
    }

    private bool Matches(AccountStatus current) =>
        current.SessionGeneration == _initial.SessionGeneration && current.User?.Id == _initial.User?.Id
        && current.Region == _initial.Region && current.ServerUrl == _initial.ServerUrl && !current.RequiresDataRestart;

    private bool Allows(AccountMembership member)
    {
        if (member.AccountId != _initial.User?.Id || member.Region != _initial.Region || !member.HasLifetimeFeatures)
            return false;
        var tier = MemberEntitlements.EffectiveTier(member, DateTimeOffset.UtcNow);
        return _feature switch
        {
            DeviceFeature.CustomS3 or DeviceFeature.CustomWebDav => tier is "lifetime" or "trial",
            DeviceFeature.ICloud => tier == "lifetime",
            _ => false
        };
    }

    private void AccountChanged(object? sender, AccountStatus current)
    {
        if (!Matches(current)) Stop();
    }

    private void MembershipChecked(AccountStatus scope, DeviceFeatureStatus status)
    {
        if (!Matches(scope)) return;
        if (!status.IsCurrentDeviceActive) { Stop(); return; }
        EntitlementChecked(scope, status.Membership);
    }

    // An observed entitlement may stop a transfer, never start one or grant access.
    private void EntitlementChecked(AccountStatus scope, AccountMembership member)
    {
        if (!Matches(scope)) return;
        if (!Allows(member)) { Stop(); return; }
        var expiry = scope.ExpiresAt;
        if (member.Tier != "lifetime" && member.FeatureExpiresAt is { } until
            && (expiry is null || until < expiry))
            expiry = until;
        LimitTo(expiry);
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
        _stop.Dispose();
    }
}
