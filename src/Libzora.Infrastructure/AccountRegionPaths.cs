using System.Text.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>Local libraries and sync credentials cannot travel between regions.</summary>
public static class AccountRegionPaths
{
    public static AppPaths ForRegion(AppPaths installation, AccountRegion region) => region switch
    {
        // Preserve the existing installation's library as the China library.
        AccountRegion.China => installation,
        AccountRegion.International => new(
            Path.Combine(installation.Root, "regions", "international"),
            installation.InstallationRoot),
        _ => throw new ArgumentOutOfRangeException(nameof(region))
    };

    internal const string LegacySessionFile = "account-session.json";
    internal const string ProductionSessionFile = "account-session-production.json";
    internal const string FullBetaSessionFile = "account-session-full-beta.json";
    internal const string AppleSandboxSessionFile = "account-session-apple-sandbox.json";

    public static AccountRegion ReadActiveRegion(AppPaths installation) =>
        ReadActiveRegion(installation, AccountServerEndpoints.IsProductionBuild, AccountServerEndpoints.IsAppleStoreKitSandboxBuild, AccountServerEndpoints.IsFullBetaBuild);

    internal static AccountRegion ReadActiveRegion(AppPaths installation, bool production, bool appleSandbox = false, bool fullBeta = false)
    {
        var path = Path.Combine(installation.Data, production ? ProductionSessionFile
            : fullBeta ? FullBetaSessionFile : appleSandbox ? AppleSandboxSessionFile : LegacySessionFile);
        // The previous file can contribute only the selected local library,
        // never a credential. It stays byte-for-byte untouched.
        if ((production || appleSandbox || fullBeta) && !File.Exists(path)) path = Path.Combine(installation.Data, LegacySessionFile);
        if (!File.Exists(path)) return ReadUnselectedRegion(installation);
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var document = JsonDocument.Parse(input);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("activeRegion", out var property)
                && property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var region) && Enum.IsDefined((AccountRegion)region))
                return (AccountRegion)region;
        }
        catch (JsonException) { }
        return ReadUnselectedRegion(installation);
    }

    private static AccountRegion ReadUnselectedRegion(AppPaths installation)
    {
        // Before the International default, an installation without account
        // settings used the root (China) library. Preserve that initial local
        // selection instead of silently opening a new empty regional library.
        // Explicit selections above always win; no records or keys move.
        return InstallationDataCompatibility.HasPersistedData(installation.Root)
            ? AccountRegion.China : AccountRegion.International;
    }
}
