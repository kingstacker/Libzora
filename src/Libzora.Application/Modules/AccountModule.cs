using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.ApplicationServices;

public sealed class AccountModule
{
    internal AccountModule(ApplicationModuleOptions options, AccountRegion dataRegion, AppSettings startupSettings)
    {
        var legacyQa = options.OfficialCloudQaCacheRoot is not null;
        var product = !legacyQa && dataRegion == AccountRegion.International && options.OfficialCloudCacheRoot is not null;
        var sandbox = product && options.UseOfficialCloudSandbox;
        Service = new AccountService(options.Paths, options.SecretProtector, dataRegion: dataRegion,
            defaultServerUrl: legacyQa || sandbox ? region => region == AccountRegion.International
                ? OfficialCloudQaProviderFactory.SandboxEndpoint : AccountRegions.DefaultServerUrl(region) : null,
            officialCloudSandboxQa: legacyQa, officialCloudProduct: product, officialCloudProductSandbox: sandbox,
            requireInternalBetaForCloudSync: options.RequireInternalBetaForCloudSync);
        Service.TryConfigureProxy(startupSettings.Translation.GoogleProxyAddress);
        Membership = new DeviceMembershipService(Service) { RequireSyncBuyout = options.RequireSyncBuyout };
        Monitor = new AccountDeviceMonitor(Service, options.Paths);
    }

    public AccountService Service { get; }
    public DeviceMembershipService Membership { get; }
    public AccountDeviceMonitor Monitor { get; }
}
