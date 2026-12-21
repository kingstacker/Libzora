using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.ApplicationServices;

/// <summary>Compare in memory only. Never persist credentials in a timer or queue.</summary>
public static class SyncScheduleTarget
{
    public static bool Same(S3SyncStoredSettings left, S3SyncStoredSettings right)
    {
        var a = left.Settings;
        var b = right.Settings;
        return left.DeviceId == right.DeviceId && a.AccountRegion == b.AccountRegion
            && a.AccountUserId == b.AccountUserId && a.AccountServerUrl == b.AccountServerUrl
            && a.Provider == b.Provider && a.EffectiveProviderId == b.EffectiveProviderId
            && a.Prefix == b.Prefix && a.EncryptionKey == b.EncryptionKey
            && a.Provider switch
            {
                SyncProvider.S3 => a.Endpoint == b.Endpoint && a.Bucket == b.Bucket
                    && a.Region == b.Region && a.AccessKey == b.AccessKey && a.SecretKey == b.SecretKey,
                SyncProvider.WebDav => a.WebDavEndpoint == b.WebDavEndpoint && a.WebDavUsername == b.WebDavUsername
                    && a.WebDavPassword == b.WebDavPassword,
                SyncProvider.ICloud => a.ICloudAccountIdentity == b.ICloudAccountIdentity,
                SyncProvider.OfficialCloud => a.OfficialCloudGeneration == b.OfficialCloudGeneration
                    && EqualOptions(a.ProviderOptions, b.ProviderOptions),
                SyncProvider.Custom => EqualOptions(a.ProviderOptions, b.ProviderOptions),
                _ => false
            };
    }

    private static bool EqualOptions(IReadOnlyDictionary<string, string>? a, IReadOnlyDictionary<string, string>? b) =>
        (a?.Count ?? 0) == (b?.Count ?? 0) && (a is null ||
            a.All(pair => b is not null && b.TryGetValue(pair.Key, out var value) && value == pair.Value));
}
