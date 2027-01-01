using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class DeviceMembershipService(AccountService accounts) : IDeviceFeatureAccess
{
    public bool RequireSyncBuyout { get; init; }

    // Bind server time to the exact device reply, never a persisted DTO.
    private sealed record CheckTime(DateTimeOffset Value);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DeviceFeatureStatus, CheckTime> Times = new();
    public static DateTimeOffset? ServerDate(DeviceFeatureStatus status) =>
        Times.TryGetValue(status, out var check) ? check.Value : null;

    public async Task<DeviceFeatureStatus> RefreshAsync(CancellationToken token = default, AccountChangeScope? expectedScope = null)
    {
        var initial = await accounts.GetStatusAsync(cancellationToken: token);
        if (!initial.IsLoggedIn) throw new DeviceFeatureRequiredException("请先登录当前区域的会员账号后使用多端同步。");
        var scope = new AccountChangeScope(initial.User?.Id ?? Guid.Empty, initial.Region, initial.ServerUrl, initial.SessionGeneration);
        if (expectedScope is not null && (expectedScope.AccountId != scope.AccountId || expectedScope.Region != scope.Region
            || expectedScope.ServerUrl != scope.ServerUrl || expectedScope.SessionGeneration is { } generation && generation != scope.SessionGeneration))
            throw new InvalidOperationException(UiText.Get("请求已取消。"));
        var result = await accounts.DeviceReads.RunAsync(scope, ct => RefreshCoreAsync(scope, ct), token);
        var current = await accounts.GetStatusAsync(cancellationToken: token);
        if (!current.IsLoggedIn || current.User?.Id != scope.AccountId || current.Region != scope.Region
            || current.ServerUrl != scope.ServerUrl || current.SessionGeneration != scope.SessionGeneration)
            throw new DeviceFeatureRequiredException("此设备已退出登录或账号已失效，请重新登录。");
        // Publish after the caller's final scope check. Observers may cancel this
        // caller on a verified downgrade; it must still receive that decision.
        accounts.NotifyMembershipChecked(initial, result);
        return result;
    }

    private async Task<DeviceFeatureStatus> RefreshCoreAsync(AccountChangeScope expectedScope, CancellationToken token)
    {
        var device = await accounts.GetDeviceAsync(token);
        var version = accounts.PersonalSyncVersion;
        var receivedDevice = false;
        try
        {
            var reply = await accounts.MemberRequestAsync(HttpMethod.Get, "devices/" + device.DeviceId,
                AccountJsonContext.Default.DeviceFeatureStatus, null, token, expectedScope: expectedScope);
            receivedDevice = true;
            Validate(reply.Value, reply.Scope, device.DeviceId);
            await CheckInvitationAsync(reply.Scope, reply.Value, token);
            CheckCloudSubscription(reply.Scope, reply.Value);
            if (reply.ServerDate is { } date) Times.Add(reply.Value, new(date));
            await accounts.ObservePersonalSyncAsync(expectedScope, version, reply.Value, reply.ServerDate, token);
            return reply.Value;
        }
        catch (InvalidOperationException e) when (!receivedDevice && e.InnerException is AccountService.TemporaryAccountOutage outage)
        {
            // An explicit refresh still fails. Only personal transfers can use the fallback.
            await accounts.ReadPersonalSyncAsync(expectedScope, token, outage.RetryAfter);
            throw;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await accounts.ForgetPersonalSyncAsync(expectedScope);
            throw;
        }
    }

    // Display-only: server authenticated and bound to this precise login.
    // Not a device entitlement and never used to authorize an operation.
    public async Task<AccountMembership> ReadSummaryAsync(AccountChangeScope scope, CancellationToken token = default)
    {
        var reply = await accounts.MemberRequestAsync(HttpMethod.Get, "membership",
            AccountJsonContext.Default.AccountMembership, null, token, expectedScope: scope);
        var member = reply.Value;
        if (member.AccountId != scope.AccountId || member.Region != scope.Region
            || member.Tier is not ("free" or "trial" or "lifetime" or "pro")
            || member.TrialDays is < 1 or > 30
            || member.TrialAvailable && (member.TrialClaimed || member.ProExpiresAt is not null))
            throw new InvalidOperationException(UiText.Get("账号服务返回了无效的会员或设备状态。"));
        if (member.Tier == "free" || !member.HasLifetimeFeatures)
            await accounts.ForgetPersonalSyncAsync(scope);
        return member;
    }

    public async Task EnsureFeatureAsync(DeviceFeature feature, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(feature)) throw new ArgumentOutOfRangeException(nameof(feature));
        if (feature == DeviceFeature.AccountCloudSync)
            throw new DeviceFeatureRequiredException(MemberEntitlements.AccountCloudRequirement);
        if (RequireSyncBuyout || feature == DeviceFeature.OfficialR2Sync)
        {
            using var scope = await SyncBuyoutSession.OpenAsync(accounts, this, feature, cancellationToken);
            await scope.AuthorizeAsync();
            return;
        }
        var device = await accounts.GetDeviceAsync(cancellationToken);
        var reply = await accounts.MemberRequestAsync(HttpMethod.Post,
            "devices/" + device.DeviceId + "/features",
            AccountJsonContext.Default.DeviceFeatureStatus, null, cancellationToken);
        Validate(reply.Value, reply.Scope, device.DeviceId);
        if (reply.Scope.RequiresDataRestart) throw new DeviceFeatureRequiredException("区域已切换，请重新打开应用后使用该区域的账号和功能权益。");
        if (!reply.Value.CanUseFeatures)
            throw new DeviceFeatureRequiredException(MemberEntitlements.SyncRequirement);
    }

    public Task<SyncBuyoutSession> TrackSyncAsync(SyncProvider provider, CancellationToken token) =>
        SyncBuyoutSession.OpenAsync(accounts, this, MemberEntitlements.SyncFeature(provider), token);

    public async Task KickAsync(Guid device, CancellationToken token = default, AccountChangeScope? expectedScope = null)
    {
        await accounts.KickDeviceAsync(device, token, expectedScope);
    }

    // Source-compatible retirement stubs: no catalog, orders or payment request reaches the activation server.
    public Task<MembershipProduct[]> ProductsAsync(CancellationToken token = default) => Task.FromResult<MembershipProduct[]>([]);
    public Task<PurchaseOrder[]> OrdersAsync(CancellationToken token = default) => Task.FromResult<PurchaseOrder[]>([]);
    public Task<PurchaseOrder> PurchaseAsync(string productId, Guid requestId, CancellationToken token = default) =>
        Task.FromException<PurchaseOrder>(new InvalidOperationException(UiText.Get("账号服务仅用于功能激活与验证，不处理购买订单。")));
    public Task CancelOrderAsync(Guid order, CancellationToken token = default) =>
        Task.FromException(new InvalidOperationException(UiText.Get("账号服务仅用于功能激活与验证，不处理购买订单。")));

    /// <summary>Claims the one-time free trial after an explicit user action.</summary>
    public async Task<AccountMembership> ClaimTrialAsync(CancellationToken token = default,
        AccountChangeScope? expectedScope = null, int? displayedTrialDays = null)
    {
        if (AccountServerEndpoints.IsFullBetaBuild && (displayedTrialDays is null || expectedScope is null))
            throw new InvalidOperationException(UiText.Get("当前暂未开放试用领取。"));
        var reply = await accounts.MemberRequestAsync(HttpMethod.Post, "trial",
            AccountJsonContext.Default.AccountMembership, null, token,
            UiText.Get("请先登录当前区域的账号后领取免费试用。"), expectedScope, displayedTrialDays);
        if (reply.Value.AccountId != reply.Scope.User?.Id || reply.Value.Region != reply.Scope.Region
            || !reply.Value.TrialClaimed || reply.Value.TrialClaimedAt is null || reply.Value.TrialExpiresAt is null
            || reply.Value.TrialDays is < 1 or > 30
            || (displayedTrialDays is not null && (reply.Value.TrialDays ??
                (AccountServerEndpoints.IsFullBetaBuild ? 0 : MemberEntitlements.TrialDays)) != displayedTrialDays)
            || (displayedTrialDays is { } days
                && reply.Value.TrialExpiresAt - reply.Value.TrialClaimedAt != TimeSpan.FromDays(days)))
            throw new InvalidOperationException("账号服务返回了无效的试用状态。");
        return reply.Value;
    }

    private static void Validate(DeviceFeatureStatus status, AccountStatus scope, Guid device)
    {
        if (status.Membership is null || status.Devices is null || status.Membership.AccountId != scope.User?.Id
            || status.Membership.Region != scope.Region || status.CurrentDeviceId != device
            || status.Membership.DeviceLimit != MemberEntitlements.DeviceLimit || status.Membership.Tier is not ("free" or "trial" or "lifetime" or "pro")
            || status.Membership.LoggedInDeviceCount is < 0 or > MemberEntitlements.DeviceLimit
            || status.Membership.TrialDays is < 1 or > 30
            || status.Membership.PendingPlusDays < 0
            || status.Devices.Length > 100 || status.Devices.Any(item => item.DeviceId == Guid.Empty)
            || status.Devices.Select(item => item.DeviceId).Distinct().Count() != status.Devices.Length
            || status.Devices.Any(item => item.State is not ("active" or "signed_out" or "blocked" or "expired"))
            || status.Devices.Count(item => item.State == "active") != status.Membership.LoggedInDeviceCount
            || status.Membership.ActivatedDeviceCount != (status.Membership.HasLifetimeFeatures ? status.Membership.LoggedInDeviceCount : 0)
            || (status.Membership.TrialAvailable && (status.Membership.TrialClaimed || status.Membership.ProExpiresAt is not null))
            || status.Membership.TrialClaimed != (status.Membership.TrialClaimedAt is not null)
            || (status.Membership.TrialExpiresAt is not null && !status.Membership.TrialClaimed)
            || (status.Membership.TrialExpiresAt is { } trialExpiry && status.Membership.TrialClaimedAt is { } trialClaimed
                && trialExpiry <= trialClaimed))
            throw new InvalidOperationException("账号服务返回了无效的会员或设备状态。");
    }
}

internal sealed class DeniedDeviceFeatureAccess : IDeviceFeatureAccess
{
    internal static DeniedDeviceFeatureAccess Instance { get; } = new();
    public Task EnsureFeatureAsync(DeviceFeature feature, CancellationToken cancellationToken = default) =>
        Task.FromException(new DeviceFeatureRequiredException(feature == DeviceFeature.AccountCloudSync
            ? MemberEntitlements.AccountCloudRequirement : MemberEntitlements.SyncRequirement));
}
