using System.Text.Json.Serialization;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.iOSHead;

// Stored only inside a device-only Keychain item. Never a sync credential,
// receipt or general membership. Failing to verify only hides local extras.
internal sealed record IOSLocalEntitlement(string Channel, string Origin, Guid Account, Guid Device,
    DateTimeOffset SessionEnd, string? SessionBinding, string Kind, DateTimeOffset CheckedAt,
    DateTimeOffset? Until, long UptimeMs, bool Detached = false,
    DateTimeOffset? SeenAt = null, long SeenUptimeMs = 0, bool CloudVerified = false)
{
    internal const int LifetimeOfflineDays = 30;

    internal static IOSLocalEntitlement? FromVerifiedDevice(string channel, AccountStatus scope,
        DeviceFeatureStatus status, Guid device, string binding, DateTimeOffset now, long uptimeMs,
        DateTimeOffset? serverDate, OfficialCloudStorageStatus? cloud = null)
    {
        if (!Trusted(channel, scope) || scope.User is not { } user || user.Id == Guid.Empty
            || scope.ExpiresAt is not { } session || session <= now || string.IsNullOrEmpty(binding)
            || !status.IsCurrentDeviceActive || device == Guid.Empty || device != status.CurrentDeviceId
            || status.Membership.AccountId != user.Id || status.Membership.Region != scope.Region) return null;
        var member = status.Membership;
        var selfHosted = SyncBuyoutSession.IncludesVerifiedSync(status, now, scope);
        var lifetime = selfHosted && HasVerifiedLifetime(member);

        // The date comes from this exact online response. The old unbounded
        // lifetime record had neither a server-derived deadline nor an elapsed anchor
        // and cannot be promoted to a fresh offline window on upgrade.
        if (serverDate is not { } server || (now - server).Duration() > TimeSpan.FromMinutes(2)
            || uptimeMs <= 0) return null;
        // Storage and functional rights are independent. Manual quota, a retention
        // window or a subscriptionSource string alone cannot grant local extras.
        var paid = DeviceMembershipService.VerifiedCloudSubscription(status, now, scope)
            && member.CloudProExpiresAt > server;
        if (!lifetime && !paid && (!selfHosted || member.Tier != "trial")) return null;
        var kind = lifetime ? "lifetime" : paid ? "cloud" : "trial";
        var end = lifetime ? server.AddDays(LifetimeOfflineDays) : member.EntitlementExpiresAt!.Value;
        var max = now.AddDays(OfflineDays(kind));
        // Server date has one-second resolution. Never use positive clock skew to gain time.
        var positiveSkew = server > now ? server - now : TimeSpan.Zero;
        var adjusted = end - positiveSkew;
        var until = adjusted < max ? adjusted : max;
        if (!lifetime && session < until) until = session;
        return now < until ? new(channel, scope.ServerUrl, user.Id, device, session, binding,
            kind, now, until, uptimeMs,
            SeenAt: lifetime ? now : null, SeenUptimeMs: lifetime ? uptimeMs : 0, CloudVerified: paid) : null;
    }

    internal static bool HasVerifiedLifetime(AccountMembership member) =>
        member.Tier == "lifetime" && (member.AppleStoreKitLifetime || member.ManualLifetime);

    private static int OfflineDays(string kind) => kind switch
    {
        "lifetime" => LifetimeOfflineDays,
        "cloud" => 7,
        "trial" => 1,
        _ => 0
    };

    private static bool Trusted(string channel, AccountStatus scope) =>
        !scope.RequiresDataRestart && scope.Region == AccountRegion.International && (channel switch
        {
            "production" => scope.ServerUrl == AccountServerEndpoints.InternationalDefaultServerUrl,
            "full-beta" => scope.ServerUrl == AccountServerEndpoints.AppleStoreKitSandboxServerUrl,
            _ => false
        });

    // Natural expiry only removes the token. The local proof retains its original
    // account, device, channel, deadline and clock anchors. Do not detach on an
    // explicit logout or on server rejection, or when the session fingerprint differs.
    internal IOSLocalEntitlement? Detach(AccountStatus? expired, string? binding, DateTimeOffset now, long uptimeMs) =>
        Kind == "lifetime" && !Detached && expired?.User?.Id == Account && expired.ExpiresAt == SessionEnd
        && SessionEnd <= now && Trusted(Channel, expired) && expired.ServerUrl == Origin
        && !string.IsNullOrEmpty(binding) && binding == SessionBinding && ValidWindow(now, uptimeMs)
            ? this with { Detached = true } : null;

    internal DateTimeOffset? Resolve(string channel, AccountStatus current, Guid device, string? binding,
        DateTimeOffset now, long uptimeMs)
    {
        if (Channel != channel || !Trusted(channel, current) || current.ServerUrl != Origin || Account == Guid.Empty
            || device != Device || Device == Guid.Empty || CheckedAt >= SessionEnd || !ValidWindow(now, uptimeMs)) return null;
        if (Detached)
            return Kind == "lifetime" && current.User is null && current.ExpiresAt is null
                && SessionEnd <= now && !string.IsNullOrEmpty(SessionBinding) ? Until : null;
        return current.User?.Id == Account && current.ExpiresAt == SessionEnd && SessionEnd > now
            && !string.IsNullOrEmpty(binding) && binding == SessionBinding ? Until : null;
    }

    private bool ValidWindow(DateTimeOffset now, long uptimeMs) =>
        OfflineDays(Kind) > 0 && (Kind != "cloud" || CloudVerified)
        && Until is { } end && (Kind == "lifetime" || end <= SessionEnd)
        && end - CheckedAt <= TimeSpan.FromDays(OfflineDays(Kind)) && ClockValid(now, uptimeMs);

    internal bool ClockValid(DateTimeOffset now, long uptimeMs)
    {
        if (UptimeMs <= 0 || uptimeMs < UptimeMs || now < CheckedAt || Until is not { } end) return false;
        var elapsed = uptimeMs - UptimeMs;
        if (elapsed >= (end - CheckedAt).TotalMilliseconds
            || elapsed > (now - CheckedAt).TotalMilliseconds + 1000 || now >= end) return false;
        return Kind != "lifetime" || SeenAt is { } seen && seen >= CheckedAt && seen <= now && seen < end
            && SeenUptimeMs >= UptimeMs && SeenUptimeMs <= uptimeMs
            && uptimeMs - SeenUptimeMs <= (now - seen).TotalMilliseconds + 1000;
    }

    // An offline observation advances the anti-rollback floor, not CheckedAt,
    // Until or the original monotonic anchor. Throttle Keychain writes.
    internal IOSLocalEntitlement Observe(DateTimeOffset now, long uptimeMs) =>
        Kind == "lifetime" && ClockValid(now, uptimeMs) && SeenAt is { } seen
            && now - seen >= TimeSpan.FromMinutes(1)
            ? this with { SeenAt = now, SeenUptimeMs = uptimeMs } : this;
}

[JsonSerializable(typeof(IOSLocalEntitlement))]
internal sealed partial class IOSLocalGrantContext : JsonSerializerContext;
