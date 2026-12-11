using Libzora.Core;

namespace Libzora.Tests;

public sealed class AccountAvailabilityTests
{
    [Fact]
    public void RegistrationAndSyncEntitlementsStayOffUntilTheServiceShips()
    {
        Assert.False(AccountAvailability.RegistrationAvailable);
        Assert.False(AccountAvailability.EnforceSyncEntitlements);
    }

    [Fact]
    public void RegistrationPreviewOverrideNeverChangesThePublicDefault()
    {
        var previous = Environment.GetEnvironmentVariable("LIBZORA_ENABLE_REGISTRATION");
        try
        {
            Environment.SetEnvironmentVariable("LIBZORA_ENABLE_REGISTRATION", "1");
            Assert.False(AccountAvailability.RegistrationAvailable);
#if DEBUG
            Assert.True(AccountAvailability.RegistrationAvailableForDevelopment);
#else
            Assert.False(AccountAvailability.RegistrationAvailableForDevelopment);
#endif
        }
        finally { Environment.SetEnvironmentVariable("LIBZORA_ENABLE_REGISTRATION", previous); }
    }

    [Fact]
    public void AccountAndRegistrationAvailabilityFollowServerRegion()
    {
        Assert.True(AccountAvailability.IsAccountAvailable(AccountRegion.International));
        Assert.True(AccountAvailability.IsRegistrationAvailable(AccountRegion.International));
        Assert.False(AccountAvailability.IsAccountAvailable(AccountRegion.China));
        Assert.False(AccountAvailability.IsRegistrationAvailable(AccountRegion.China));
        Assert.Throws<ArgumentOutOfRangeException>(() => AccountAvailability.IsAccountAvailable((AccountRegion)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => AccountAvailability.IsRegistrationAvailable((AccountRegion)99));
    }

    [Fact]
    public async Task FreeSyncAccessAllowsUserProvidedStorageOnly()
    {
        await AllowAllDeviceFeatureAccess.Instance.EnsureFeatureAsync(DeviceFeature.CustomS3);
        await AllowAllDeviceFeatureAccess.Instance.EnsureFeatureAsync(DeviceFeature.CustomWebDav);
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() =>
            AllowAllDeviceFeatureAccess.Instance.EnsureFeatureAsync(DeviceFeature.AccountCloudSync));
    }
}
