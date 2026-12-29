using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.ApplicationServices;

public sealed class SyncModule
{
    internal SyncModule(ApplicationModuleOptions options, AccountService accounts, AccountRegion dataRegion, IDeviceFeatureAccess features)
    {
        var providers = options.SyncProviders ?? SyncProviderRegistry.CreateDefault();
        if (dataRegion == AccountRegion.International)
        {
            if (options.OfficialCloudQaCacheRoot is { } legacyCache)
                providers.Register(new OfficialCloudQaProviderFactory(accounts, legacyCache));
            else if (options.OfficialCloudCacheRoot is { } cache)
                providers.Register(new OfficialCloudProviderFactory(accounts, cache, options.OfficialCloudBackgroundUploader));
        }
        Service = options.SyncService ?? new S3SyncService(
            options.Paths,
            options.SecretProtector,
            accounts,
            dataRegion,
            features,
            providers) { LocalFileChangeStamps = options.LocalFileChangeStamps };
    }

    public ISyncService Service { get; }
}
