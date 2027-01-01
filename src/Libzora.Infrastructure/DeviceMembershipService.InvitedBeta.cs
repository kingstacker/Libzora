using System.Runtime.CompilerServices;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class DeviceMembershipService
{
    // Attach the proof to the exact validated device reply, not a DTO field a
    // server, old cache, record copy or StoreKit receipt could populate. A new
    // operation always refreshes the device and obtains its own scoped proof.
    private sealed record Invitation(AccountChangeScope Owner, DateTimeOffset SessionEnd, DateTimeOffset End);
    private static readonly ConditionalWeakTable<DeviceFeatureStatus, Invitation> Invitations = new();

    private async Task CheckInvitationAsync(AccountStatus scope, DeviceFeatureStatus status, CancellationToken token)
    {
        if (!status.IsCurrentDeviceActive || scope.Region != AccountRegion.International || scope.RequiresDataRestart
            || scope.ExpiresAt is not { } sessionEnd || scope.User is not { } user
            || status.Membership is not { Region: AccountRegion.International, HasLifetimeFeatures: true,
                Tier: "trial", TrialAvailable: false, TrialClaimed: true, ProExpiresAt: null,
                AppleStoreKitLifetime: false, ManualLifetime: false, TrialClaimedAt: { } start,
                TrialExpiresAt: { } end, EntitlementExpiresAt: { } deadline }
            || status.Membership.TrialDays is not (>= 1 and <= 30)
            || end - start != TimeSpan.FromDays(status.Membership.TrialDays.Value)
            || deadline != end || user.Id != status.Membership.AccountId)
            return;

        var owner = new AccountChangeScope(user.Id, scope.Region, scope.ServerUrl, scope.SessionGeneration);
        if (AccountServerEndpoints.IsFullBetaBuild)
        {
            if (!accounts.OfficialCloudUsesSandbox || !accounts.IsOfficialCloudProductAccount(scope)) return;
            var access = await accounts.GetBetaAccessAsync(owner, token);
            var valid = access.BetaState switch
            {
                "active" => access.BetaExpiresAt == end && access.BetaExportUntil - end == TimeSpan.FromDays(7)
                    && (access.TrialExpiresAt is null || access.TrialExpiresAt == end),
                "internal" => access.TrialExpiresAt == end,
                _ => false
            };
            if (!valid || access.TrialDays != status.Membership.TrialDays) return;
        }
        else if (!AccountServerEndpoints.IsProductionBuild || scope.ServerUrl != AccountServerEndpoints.InternationalDefaultServerUrl)
            return;
        var now = accounts.Clock.GetUtcNow();
        if (start <= now && now < end && now < sessionEnd)
            Invitations.Add(status, new(owner, sessionEnd, end));
    }

    internal static bool VerifiedInvitation(DeviceFeatureStatus status, DateTimeOffset now, AccountStatus? scope) =>
        Invitations.TryGetValue(status, out var proof)
        && now >= status.Membership.TrialClaimedAt && now < proof.End && now < proof.SessionEnd
        && (scope is null || (!scope.RequiresDataRestart && scope.ExpiresAt > now
            && scope.User?.Id == proof.Owner.AccountId && scope.Region == proof.Owner.Region
            && scope.ServerUrl == proof.Owner.ServerUrl && scope.SessionGeneration == proof.Owner.SessionGeneration));
}
