#if LIBZORA_SWIFT_UI
using Libzora.ApplicationServices;
using Libzora.Core;
using Libzora.Infrastructure;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    // This command only starts a run. No client-supplied config, provider ID, account
    // or encryption key can change the selected connection or enable sync.
    private async Task<object> SyncFromShelfAsync(CancellationToken token)
    {
        using var operation = BeginOperation();
        var modules = _shell.Modules;
        if (modules.Sync.Service is not S3SyncService service) return Data(("message", ""));

        var account = await modules.Accounts.Service.GetStatusAsync(validateSession: false, cancellationToken: token);
        if (account.User is not { } user || account.RequiresDataRestart || account.Region != modules.DataRegion)
            return Data(("message", ""));
        var current = await service.LoadLocalConnectionProfileAsync(token);
        if (!IOSNativeRequestPolicy.MayPullSavedSync(current.Settings, account))
            return Data(("message", ""));

        // The refresh is a new explicit manual run, independent of auto-sync.
        // Bind to the account observed when the refresh started, even if access or
        // the chosen profile changes while waiting for a queued transfer.
        using var scope = await modules.Accounts.Membership.TrackSyncAsync(current.Settings.Provider, token);
        scope.RequireScope(new AccountChangeScope(user.Id, account.Region, account.ServerUrl, account.SessionGeneration));
        token = scope.Token;
        var active = await service.LoadSettingsAsync(token);
        if (!SyncScheduleTarget.Same(current, active) ||
            !IOSNativeRequestPolicy.MayPullSavedSync(active.Settings, account))
            return Data(("message", ""));
        scope.RequireOwner(active.Settings);

        var runId = Guid.NewGuid().ToString();
        var paused = false;
        var message = "";
        try
        {
            var outcome = await RunNativeSyncAsync(active, runId, token, operation);
            // A completed transfer from the old session must not refresh or report
            // success into a new account's page after navigation/login changes.
            token.ThrowIfCancellationRequested();
            if (outcome is IReadOnlyDictionary<string, object?> fields && fields.TryGetValue("paused", out var value) && value is true)
            {
                paused = true;
                message = fields.TryGetValue("message", out var text) ? text as string ?? "" : "";
            }
            return outcome;
        }
        finally
        {
            // Pull's helper owns the single outcome capsule after local refresh.
            Publish(Data(("type", "syncRun"), ("sessionId", runId), ("providerId", active.Settings.EffectiveProviderId),
                ("account", account), ("busy", false), ("status", paused ? "paused" : "skipped"), ("message", message)));
        }
    }
}
#endif
