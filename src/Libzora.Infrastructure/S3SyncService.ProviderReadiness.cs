using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    public async Task<SyncProviderReadiness> CheckProviderReadinessAsync(S3SyncSettings settings,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = S3SyncSettings.Normalize(settings);
        if (!_providers.TryGet(normalized, out var factory))
            return new(SyncProviderReadinessState.Unsupported, UiText.Get("当前平台不支持此同步方式。"));
        using var session = _features is DeviceMembershipService { RequireSyncBuyout: true } membership
            ? await membership.TrackSyncAsync(normalized.Provider, cancellationToken) : null;
        if (session is not null)
        {
            session.Bind(normalized, allowUnbound: true);
            await session.AuthorizeAsync();
        }
        return factory is ISyncProviderReadiness readiness
            ? await readiness.CheckReadinessAsync(normalized, session?.Token ?? cancellationToken)
            : new(SyncProviderReadinessState.Ready);
    }
}
