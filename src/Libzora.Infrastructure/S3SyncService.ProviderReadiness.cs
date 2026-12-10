using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    public Task<SyncProviderReadiness> CheckProviderReadinessAsync(S3SyncSettings settings,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = S3SyncSettings.Normalize(settings);
        if (!_providers.TryGet(normalized, out var factory))
            return Task.FromResult(new SyncProviderReadiness(SyncProviderReadinessState.Unsupported,
                UiText.Get("当前平台不支持此同步方式。")));
        return factory is ISyncProviderReadiness readiness
            ? readiness.CheckReadinessAsync(normalized, cancellationToken)
            : Task.FromResult(new SyncProviderReadiness(SyncProviderReadinessState.Ready));
    }
}
