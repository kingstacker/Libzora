using System.Runtime.CompilerServices;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class DeviceMembershipService
{
    private sealed record CloudFeatures(AccountChangeScope Owner, DateTimeOffset SessionEnd,
        DateTimeOffset CloudEnd, DateTimeOffset? TrialEnd);
    private static readonly ConditionalWeakTable<DeviceFeatureStatus, CloudFeatures> CloudProofs = new();

    // Only an authenticated device response from the compiled Full Beta account service
    // can certify this new source. A copied DTO, raw StoreKit reply, historical Pro or
    // manual storage grant never acquires the process-local proof.
    private void CheckCloudSubscription(AccountStatus scope, DeviceFeatureStatus status)
    {
        var now = accounts.Clock.GetUtcNow();
        if (!AccountServerEndpoints.IsFullBetaBuild || !accounts.OfficialCloudUsesSandbox
            || !accounts.IsOfficialCloudProductAccount(scope) || scope.User is not { } user
            || scope.ExpiresAt is not { } sessionEnd || sessionEnd <= now || !status.IsCurrentDeviceActive
            || status.Membership is not { Region: AccountRegion.International, Tier: "pro",
                HasLifetimeFeatures: true, ProExpiresAt: null, AppleStoreKitLifetime: false,
                ManualLifetime: false, CloudProExpiresAt: { } cloudEnd, EntitlementExpiresAt: { } end } member
            || member.AccountId != user.Id || cloudEnd <= now) return;

        DateTimeOffset? independent = null;
        if (member.IndependentTrialProExpiresAt is { } trialEnd)
        {
            if (!member.TrialClaimed || member.TrialClaimedAt is not { } start || start > now
                || member.TrialExpiresAt is not { } original || member.TrialDays is not (>= 1 and <= 30)
                || original - start != TimeSpan.FromDays(member.TrialDays.Value)
                || trialEnd <= now || trialEnd > original) return;
            independent = trialEnd;
        }
        if (end != (independent > cloudEnd ? independent : cloudEnd)) return;
        CloudProofs.Add(status, new(new(user.Id, scope.Region, scope.ServerUrl, scope.SessionGeneration),
            sessionEnd, cloudEnd, independent));
    }

    public static bool VerifiedCloudSubscription(DeviceFeatureStatus status, DateTimeOffset now,
        AccountStatus? scope = null) => CloudProofs.TryGetValue(status, out var proof)
        && now < proof.SessionEnd && (now < proof.CloudEnd || now < proof.TrialEnd)
        && (scope is null || (!scope.RequiresDataRestart && scope.ExpiresAt > now
            && scope.User?.Id == proof.Owner.AccountId && scope.Region == proof.Owner.Region
            && scope.ServerUrl == proof.Owner.ServerUrl && scope.SessionGeneration == proof.Owner.SessionGeneration));
}
