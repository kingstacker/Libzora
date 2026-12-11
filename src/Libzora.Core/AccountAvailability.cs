namespace Libzora.Core;

/// <summary>
/// Product switches for the public account service. Regional availability keeps
/// International accounts open while China accounts remain unlaunched; local
/// features and sync with the user's own S3 / WebDAV storage remain free.
/// </summary>
public static class AccountAvailability
{
    /// <summary>Legacy global switch kept off for surfaces that have not adopted regional gating yet.</summary>
    public static bool RegistrationAvailable => false;

    /// <summary>Whether account sign-in and registration are launched for <paramref name="region"/>.</summary>
    public static bool IsAccountAvailable(AccountRegion region) => region switch
    {
        AccountRegion.International => true,
        AccountRegion.China => false,
        _ => throw new ArgumentOutOfRangeException(nameof(region))
    };

    /// <summary>Whether registration is available for <paramref name="region"/> in distributed builds.</summary>
    public static bool IsRegistrationAvailable(AccountRegion region) => IsAccountAvailable(region);

    /// <summary>Debug-only preview override; release builds ignore the environment.</summary>
    public static bool RegistrationAvailableForDevelopment
    {
        get
        {
#if DEBUG
            return RegistrationAvailable || string.Equals(Environment.GetEnvironmentVariable("LIBZORA_ENABLE_REGISTRATION"), "1", StringComparison.Ordinal);
#else
            return RegistrationAvailable;
#endif
        }
    }

    /// <summary>Sync entitlement checks only apply once the account service is online.</summary>
    public static bool EnforceSyncEntitlements => false;
}

/// <summary>Keeps sync usable while account entitlements are not enforced.</summary>
public sealed class AllowAllDeviceFeatureAccess : IDeviceFeatureAccess
{
    public static AllowAllDeviceFeatureAccess Instance { get; } = new();

    private AllowAllDeviceFeatureAccess() { }

    public Task EnsureFeatureAsync(DeviceFeature feature, CancellationToken cancellationToken = default) =>
        feature == DeviceFeature.AccountCloudSync
            ? Task.FromException(new DeviceFeatureRequiredException(MemberEntitlements.AccountCloudRequirement))
            : Task.CompletedTask;
}
