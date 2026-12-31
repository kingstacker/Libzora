#if LIBZORA_SWIFT_UI
using System.Text.Json;
using Foundation;
using UIKit;
using Libzora.Core;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    // The server issues reminder IDs for the current episode. No push,
    // background timer, local deletion or second reminder scheduler here.
    private void ShowCloudNotice(AccountChangeScope scope, OfficialCloudStorageStatus cloud)
    {
        if (cloud.Retention is not { NoticeId: { } id } window || !window.MayRead(DateTimeOffset.UtcNow)
            || UIApplication.SharedApplication.ApplicationState != UIApplicationState.Active
            || _perkScope is not { IsLoggedIn: true } current || PerkScope(current) != scope
            || !IOSMemberPerks.CanVerify(current, DateTimeOffset.UtcNow)) return;
        var defaults = NSUserDefaults.StandardUserDefaults;
        var key = $"libzora.retention.{IOSLocalGrantStore.Channel}.{id:N}";
        if (defaults.BoolForKey(key)) return;
        var end = window.RetentionExpiresAt.ToLocalTime().ToString("g");
        Publish(Data(("type", "toast"), ("message", UiText.Get("官方云已只读，请在 {0} 前下载书籍或导出备份。", end))));
        defaults.SetBool(true, key);
    }

    private static bool MatchesInternationalMembershipScope(AccountStatus current, AccountChangeScope scope) =>
        current.IsLoggedIn && !current.RequiresDataRestart && current.Region == AccountRegion.International
        && AccountAvailability.IsAccountAvailable(current.Region)
        && current.User?.Id == scope.AccountId && current.Region == scope.Region
        && current.SessionGeneration == scope.SessionGeneration
        && current.ExpiresAt > DateTimeOffset.UtcNow
        && string.Equals(current.ServerUrl, scope.ServerUrl, StringComparison.Ordinal);

    // A paid offer is a presentation of the authenticated Beta role, not an R2 capacity grant.
    private async Task<object> ReadBetaMembershipAccessAsync(JsonElement args, CancellationToken token)
    {
        static object Unscoped() => Data(("internalAccount", false));
        if (!AccountServerEndpoints.IsFullBetaBuild) return Unscoped();
        var expected = ExpectedAccountScope(args);
        var accounts = _shell.Modules.Accounts.Service;
        var current = await accounts.GetStatusAsync(cancellationToken: token);
        if (!MatchesInternationalMembershipScope(current, expected)) return Unscoped();
        var access = await accounts.GetBetaAccessAsync(expected, token);
        current = await accounts.GetStatusAsync(cancellationToken: token);
        if (!MatchesInternationalMembershipScope(current, expected) || access.BetaState != "internal") return Unscoped();
        return Data(("internalAccount", true),
            ("sessionExpiresAtMs", current.ExpiresAt?.ToUnixTimeMilliseconds()));
    }

    private async Task<object> ReadOfficialCloudStorageAsync(JsonElement args, CancellationToken token, bool forSync = false)
    {
        var expected = ExpectedAccountScope(args);
        var accounts = _shell.Modules.Accounts.Service;
        static object Unscoped() => Data(("state", "notApplicable"), ("quotaBytes", 0L), ("remainingBytes", 0L));
        var initial = await accounts.GetStatusAsync(cancellationToken: token);
        if (!MatchesInternationalMembershipScope(initial, expected)) return Unscoped();
        if (forSync && (_shell.Modules.Sync.Service is not Libzora.Infrastructure.S3SyncService sync
            || !HasOfficialCloudProvider(sync)
            || !IOSNativeRequestPolicy.MayCheckOfficialCloud(initial, _shell.Modules.DataRegion, DateTimeOffset.UtcNow)))
            return Unscoped();

        Libzora.Infrastructure.BetaAccess? beta = null;
        OfficialCloudStorageStatus storage;
        DateTimeOffset? syncUntil = null;
        if (forSync)
        {
            using var scope = await _shell.Modules.Accounts.Membership.TrackSyncAsync(SyncProvider.OfficialCloud, token);
            scope.RequireScope(expected);
            var profile = await ((Libzora.Infrastructure.S3SyncService)_shell.Modules.Sync.Service)
                .LoadLocalConnectionProfileAsync(scope.Token);
            scope.RequireOwner(profile.Settings with { AccountRegion = _shell.Modules.DataRegion });
            var storageTask = accounts.GetOfficialCloudStorageAsync(expected, scope.Token);
            var deviceTask = _shell.Modules.Accounts.Membership.RefreshAsync(scope.Token, expected);
            try
            {
                try { await Task.WhenAll(storageTask, deviceTask); }
                catch when (storageTask.IsCompletedSuccessfully && !storageTask.Result.SyncAvailable && !scope.Token.IsCancellationRequested) { }
                storage = await storageTask;
                if (storage.SyncOffered && storage.SyncAvailable
                    && (storage.NeverExpires ? initial.ExpiresAt : storage.ExpiresAt) is { } until)
                {
                    var device = await deviceTask;
                    scope.Token.ThrowIfCancellationRequested();
                    if (device.IsCurrentDeviceActive && device.Membership.AccountId == expected.AccountId
                        && device.Membership.Region == expected.Region) syncUntil = until;
                }
            }
            finally { ObserveFaultedTask(storageTask); ObserveFaultedTask(deviceTask); }
        }
        else if (AccountServerEndpoints.IsFullBetaBuild)
        {
            var betaTask = accounts.GetBetaAccessAsync(expected, token);
            var storageTask = accounts.GetOfficialCloudStorageAsync(expected, token);
            try
            {
                beta = await betaTask;
                storage = beta.BetaState == "expired"
                    ? new OfficialCloudStorageStatus(OfficialCloudStorageState.Expired)
                    : await storageTask;
            }
            finally
            {
                ObserveFaultedTask(betaTask);
                ObserveFaultedTask(storageTask);
            }
        }
        else
        {
            storage = await accounts.GetOfficialCloudStorageAsync(expected, token);
        }
        var current = await accounts.GetStatusAsync(cancellationToken: token);
        if (!MatchesInternationalMembershipScope(current, expected)) return Unscoped();
        var state = storage.State switch
        {
            OfficialCloudStorageState.Available => "available",
            OfficialCloudStorageState.NotEnrolled => "notEnrolled",
            OfficialCloudStorageState.Expired => "expired",
            OfficialCloudStorageState.Disabled => "disabled",
            OfficialCloudStorageState.NotApplicable => "notApplicable",
            _ => "unavailable"
        };
        var available = storage.State == OfficialCloudStorageState.Available;
        var usage = !forSync && available && storage.Usage is { } measured ? Data(
            ("periodStartMs", measured.PeriodStart.ToUnixTimeMilliseconds()),
            ("periodEndMs", measured.PeriodEnd?.ToUnixTimeMilliseconds()),
            ("measuredSinceMs", measured.MeasuredSince.ToUnixTimeMilliseconds()),
            ("putRequests", measured.PutRequests), ("getRequests", measured.GetRequests),
            ("headRequests", measured.HeadRequests), ("listRequests", measured.ListRequests),
            ("deleteRequests", measured.DeleteRequests), ("downloadBytes", measured.DownloadBytes),
            ("downloadUnlimited", measured.DownloadUnlimited), ("incompleteDownloads", measured.IncompleteDownloads)) : null;
        var hasUsage = available || storage.Retention is not null;
        return Data(("state", state), ("usage", usage), ("quotaBytes", available ? storage.QuotaBytes : 0L),
            ("remainingBytes", available ? storage.RemainingBytes : 0L),
            ("usedBytes", hasUsage ? storage.UsedBytes : (long?)null),
            ("pendingBytes", available ? storage.PendingBytes : (long?)null),
            ("neverExpires", available && storage.NeverExpires),
            ("subscriptionSource", available ? storage.SubscriptionSource : null),
            ("subscriptionAutoRenew", available && storage.SubscriptionSource is not null ? storage.SubscriptionAutoRenew : null),
            ("subscriptionInGracePeriod", available && storage.SubscriptionSource is not null && storage.SubscriptionInGracePeriod ? true : (bool?)null),
            ("subscriptionInBillingRetry", !available && storage.SubscriptionInBillingRetry ? true : (bool?)null),
            ("pendingUpgradeExpiresAtMs", !forSync && available && AccountServerEndpoints.IsFullBetaBuild
                && storage.Retention is (null or { CloudDataStatus: "active" })
                ? storage.PendingUpgradeExpiresAt?.ToUnixTimeMilliseconds() : null),
            ("betaState", beta?.BetaState), ("trialDays", beta?.TrialDays),
            ("betaExpiresAtMs", beta?.BetaExpiresAt?.ToUnixTimeMilliseconds()),
            ("betaExportUntilMs", beta?.BetaExportUntil?.ToUnixTimeMilliseconds()),
            ("trialOfferQuotaBytes", storage.TrialOfferQuotaBytes),
            ("paidPlanQuotas", storage.PaidPlanQuotas),
            ("plan", available ? storage.Plan : null), ("trialEnabled", storage.TrialEnabled),
            ("syncOffered", forSync && storage.SyncOffered),
            ("syncUntil", syncUntil?.ToUnixTimeMilliseconds()),
            ("expiresAtMs", available ? storage.ExpiresAt?.ToUnixTimeMilliseconds() : null),
            ("cloudDataStatus", storage.Retention?.CloudDataStatus),
            ("membershipExpiresAtMs", storage.Retention?.MembershipExpiresAt.ToUnixTimeMilliseconds()),
            ("retentionExpiresAtMs", storage.Retention?.RetentionExpiresAt.ToUnixTimeMilliseconds()),
            ("sessionExpiresAtMs", current.ExpiresAt?.ToUnixTimeMilliseconds()));
    }

    private static void ObserveFaultedTask(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }
        _ = task.ContinueWith(static completed => _ = completed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
#endif
