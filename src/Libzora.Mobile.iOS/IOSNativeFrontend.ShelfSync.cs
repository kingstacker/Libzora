#if LIBZORA_SWIFT_UI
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
        if (modules.Sync.Service is not S3SyncService service) return Data();

        var account = await modules.Accounts.Service.GetStatusAsync(validateSession: false, cancellationToken: token);
        if (account.User is not { } user || account.RequiresDataRestart || account.Region != modules.DataRegion)
            return Data();
        var current = await service.LoadLocalConnectionProfileAsync(token);
        if (!IOSNativeRequestPolicy.MayPullSavedSync(current.Settings, account))
            return Data();

        // The refresh is a new explicit manual run, independent of auto-sync.
        // Bind to the account observed when the refresh started, even if access or
        // the chosen profile changes while waiting for a queued transfer.
        using var scope = await modules.Accounts.Membership.TrackSyncAsync(current.Settings.Provider, token);
        scope.RequireScope(new AccountChangeScope(user.Id, account.Region, account.ServerUrl, account.SessionGeneration));
        token = scope.Token;
        var active = await service.LoadSettingsAsync(token);
        if (active.Settings.EffectiveProviderId != current.Settings.EffectiveProviderId ||
            !IOSNativeRequestPolicy.MayPullSavedSync(active.Settings, account))
            return Data();
        scope.RequireOwner(active.Settings);

        return await RunNativeSyncAsync(active, null, token, operation);
    }
}
#endif
