using System.Security.Cryptography;
using System.Text;
using Libzora.Core;

namespace Libzora.Infrastructure;

// Immutable distribution policy. No setting, server-provided URL, or fallback
// can switch environments. QA and production share the R2 account, not buckets.
internal static class OfficialCloudEndpoints
{
    // Pin the actual R2 hostname without publishing the R2 account identifier.
    private const string R2HostSha256 = "3B350AD052C674E94A394A1844C64925CA473D6B3822E8C7C9A07C7E2F71EA70";
    // Production links must still name exactly the configured physical bucket
    // without putting its private identifier in distributable source.
    private const string ProductionR2BucketSha256 = "95BA8248C21CD154DDCDCA7E270A2737D563579D87C56E9DB5E048C06602557A";
    internal const string OfflineFixtureR2Host = "r2-download.fixture.invalid";
    internal const string OfflineFixtureProductionBucket = "fixture-r2-production";

    internal static bool AllowsReadHost(string host, bool offlineFixture) =>
        offlineFixture ? host == OfflineFixtureR2Host
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(host))) == R2HostSha256;

    // Beta matches the server's FullBetaProfile/Worker templates. Production remains
    // independently pinned and is not enabled by selecting the Beta endpoint.
    internal static string Control(bool sandbox) => sandbox
        ? AccountServerEndpoints.AppleStoreKitSandboxServerUrl : AccountServerEndpoints.InternationalDefaultServerUrl;
    internal static string Worker(bool sandbox) => sandbox ? "uploads-beta.libzora.org" : "uploads.libzora.org";
    private const string BetaR2BucketSha256 = "91FAB9C0D2EA23EDE832789790026185D471D94F09342E1773B3BC25DC18859A";
    internal const string OfflineFixtureBetaBucket = "example-r2-direct-beta";

    // The caller compares OriginalString to the parsed URI before applying this
    // exact segment check, so equivalent percent-escaped or routed paths are not accepted.
    internal static bool AllowsReadPath(string path, bool sandbox, bool offlineFixture)
    {
        const string objectRoot = "/official/v3/international/";
        if (path.Length < 2 || path[0] != '/') return false;
        var separator = path.IndexOf('/', 1);
        if (separator is < 4 or > 64 || !path.AsSpan(separator).StartsWith(objectRoot, StringComparison.Ordinal))
            return false;

        var bucket = path[1..separator];
        if (bucket[0] == '-' || bucket[^1] == '-' || bucket.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
            return false;
        var expectedBucket = offlineFixture
            ? bucket == (sandbox ? OfflineFixtureBetaBucket : OfflineFixtureProductionBucket)
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bucket))) ==
                (sandbox ? BetaR2BucketSha256 : ProductionR2BucketSha256);
        var objectKey = path[(separator + objectRoot.Length)..];
        return expectedBucket && objectKey.Length == 32
            && objectKey.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');
    }

    internal static bool SupportsWorker(bool? enabled, string? transport, string? host, long? ceiling, bool sandbox) =>
        enabled == true && transport == "worker" && host == Worker(sandbox)
        && ceiling is > 0 and <= OfficialCloudWorkerUpload.MaxObjectBytes;
}
