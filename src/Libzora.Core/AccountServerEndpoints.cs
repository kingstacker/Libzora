namespace Libzora.Core;

/// <summary>
/// Compiled account origin for each distributed channel. Local development
/// may use explicit process overrides; a production artifact never reads them.
/// </summary>
public static class AccountServerEndpoints
{
    public const string ChinaDefaultServerUrl = "http://127.0.0.1:5088";
    public const string InternationalDefaultServerUrl = "https://api.libzora.org";
    public const string AppleStoreKitSandboxServerUrl = "https://accounts.beta.example.invalid";

    public const string ChinaEnvironmentVariable = "LIBZORA_ACCOUNT_SERVER_CHINA";
    public const string InternationalEnvironmentVariable = "LIBZORA_ACCOUNT_SERVER_INTERNATIONAL";

    // A solution build shares a single Core across launchers. Read the
    // desktop head's compile-time marker once, before any session can load.
#if !LIBZORA_FULL_BETA && !LIBZORA_APPLE_STOREKIT_SANDBOX
    private static readonly string? DesktopMode = System.Reflection.Assembly.GetEntryAssembly()?
        .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
        .Cast<System.Reflection.AssemblyMetadataAttribute>()
        .SingleOrDefault(attribute => attribute.Key == "Libzora.Desktop.Accounts")?.Value;
#else
    private const string? DesktopMode = null;
#endif

    public static bool IsDesktopFixture =>
#if DEBUG
        DesktopMode == "local-fixture";
#else
        false;
#endif

    public static void VerifyDesktopChannel()
    {
        if (IsAppleStoreKitSandboxBuild || (DesktopMode switch
            {
                "full-beta" => !IsFullBetaBuild || IsProductionBuild,
                "production" => !IsProductionBuild || IsFullBetaBuild,
#if DEBUG
                "local-fixture" => IsProductionBuild || IsFullBetaBuild,
#endif
                _ => true
            }))
            throw new InvalidOperationException("Missing or inconsistent desktop account channel.");
    }

    public static bool IsProductionHost(Uri endpoint) =>
        endpoint.IsAbsoluteUri && endpoint.IdnHost.TrimEnd('.').Equals(new Uri(InternationalDefaultServerUrl).IdnHost,
            StringComparison.OrdinalIgnoreCase);

    private static string DesktopFixtureServer(AccountRegion region)
    {
        var endpoint = Resolve(region, Environment.GetEnvironmentVariable(EnvironmentVariable(region)) ?? LocalDevelopmentServerUrl(region));
        if (IsProductionHost(new Uri(endpoint)))
            throw new InvalidOperationException("Desktop fixtures cannot use production.");
        return endpoint;
    }

    public static bool IsFullBetaBuild =>
#if LIBZORA_FULL_BETA
        true;
#else
        !IsProductionBuild && DesktopMode == "full-beta";
#endif

    public static bool IsProductionBuild =>
#if LIBZORA_PRODUCTION_ACCOUNTS
        true;
#else
        false;
#endif

    public static bool IsAppleStoreKitSandboxBuild =>
#if LIBZORA_APPLE_STOREKIT_SANDBOX
        true;
#else
        false;
#endif

    public static string DefaultServerUrl(AccountRegion region) =>
        IsDesktopFixture ? DesktopFixtureServer(region)
        : (IsAppleStoreKitSandboxBuild || IsFullBetaBuild) && region == AccountRegion.International ? AppleStoreKitSandboxServerUrl
        : Resolve(region, IsProductionBuild || IsAppleStoreKitSandboxBuild || IsFullBetaBuild ? null : Environment.GetEnvironmentVariable(EnvironmentVariable(region)));

    public static bool IsProductionOrigin(AccountRegion region, Uri endpoint) =>
        region == AccountRegion.International && endpoint.IsAbsoluteUri
        && endpoint.AbsoluteUri == InternationalDefaultServerUrl + "/";

    /// <summary>Pure resolver, also used to test overrides without changing process-wide environment.</summary>
    public static string Resolve(AccountRegion region, string? environmentOverride)
    {
        var variable = EnvironmentVariable(region);
        var configured = region == AccountRegion.China ? ChinaDefaultServerUrl : InternationalDefaultServerUrl;
        // Only a missing override uses the compiled default. An empty or invalid
        // supplied value must not silently connect to a different server.
        try { return AccountValidation.ServerUri(environmentOverride ?? configured).AbsoluteUri.TrimEnd('/'); }
        catch (ArgumentException)
        {
            // Do not echo a malformed value, which could accidentally contain credentials.
            throw new InvalidOperationException($"账号服务器地址配置无效，请检查 {variable} 或 AccountServerEndpoints 中的对应默认值。公网地址必须使用 HTTPS，且不能含凭据、查询参数或片段。");
        }
    }

    public static string EnvironmentVariable(AccountRegion region) => region switch
    {
        AccountRegion.China => ChinaEnvironmentVariable,
        AccountRegion.International => InternationalEnvironmentVariable,
        _ => throw new ArgumentOutOfRangeException(nameof(region))
    };

    // These are protocol-fixture listening addresses, not deployment defaults.
    // Keep them fixed when changing the client defaults to real HTTPS domains.
    public static string LocalDevelopmentServerUrl(AccountRegion region) => region switch
    {
        AccountRegion.China => "http://127.0.0.1:5088",
        AccountRegion.International => "http://127.0.0.1:5089",
        _ => throw new ArgumentOutOfRangeException(nameof(region))
    };

    /// <summary>Recognises only the old, unmarked local defaults; custom HTTPS endpoints stay pinned.</summary>
    public static bool IsLegacyDevelopmentDefault(AccountRegion region, string serverUrl)
    {
        var local = new Uri(LocalDevelopmentServerUrl(region));
        if (string.IsNullOrWhiteSpace(serverUrl) || !Uri.TryCreate(serverUrl.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var candidate))
            return false;
        return candidate.Scheme == "http" && (candidate.IsLoopback || candidate.Host == "10.0.2.2")
            && candidate.Port == local.Port && candidate.AbsolutePath == "/";
    }
}
