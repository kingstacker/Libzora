using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.McpServer;

internal static class McpRootPath
{
    public static AppPaths ResolvePaths(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        AccountServerEndpoints.VerifyDesktopChannel();
        var configuredRoot = ReadArgument(args, "--root") ?? Environment.GetEnvironmentVariable("LIBZORA_ROOT");
        var installationRoot = ReadArgument(args, "--installation-root");
        if (!string.IsNullOrWhiteSpace(configuredRoot))
        {
            var root = Path.GetFullPath(configuredRoot.Trim());
            var resolvedInstallationRoot = string.IsNullOrWhiteSpace(installationRoot)
                ? InferInstallationRoot(root)
                : Path.GetFullPath(installationRoot.Trim());
            return new AppPaths(root, resolvedInstallationRoot);
        }

        string rootDirectory;
#if WINDOWS
        // Published server lives under the desktop app's mcp directory.
        var appDirectory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetFileName(appDirectory).Equals("mcp", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(appDirectory) ?? appDirectory : appDirectory;
        rootDirectory = AppRootConfiguration.ResolveRoot(parent);
#else
        if (OperatingSystem.IsMacOS())
            rootDirectory = AppRootConfiguration.ResolveRoot(
                Libzora.Platform.MacOS.MacOSAppData.PrepareConfigurationDirectory(),
                Libzora.Platform.MacOS.MacOSAppData.ResolveRoot());
        else if (OperatingSystem.IsLinux())
            rootDirectory = AppRootConfiguration.ResolveRoot(
                Libzora.Platform.Linux.LinuxAppData.ResolveConfigurationDirectory(),
                Libzora.Platform.Linux.LinuxAppData.ResolveRoot());
        else
            throw new PlatformNotSupportedException("MCP data paths are not supported on this platform.");
#endif
        return ReadActivePaths(new AppPaths(rootDirectory))
            ?? throw new InvalidOperationException("Cannot determine the active MCP library region.");
    }

    private const string LegacySession = "account-session.json";

    public static string SessionPath(AppPaths installation) => Path.Combine(installation.Data,
        AccountServerEndpoints.IsProductionBuild ? "account-session-production.json" :
        AccountServerEndpoints.IsFullBetaBuild ? "account-session-full-beta.json" :
        AccountServerEndpoints.IsDesktopFixture ? LegacySession :
        throw new InvalidOperationException("Unknown MCP account channel."));

    // Desktop startup tolerates unreadable selections and legacy migration. MCP
    // permissions require an unambiguous selection on every request.
    public static AppPaths? ReadActivePaths(AppPaths installation)
    {
        var path = SessionPath(installation);
        if (Attributes(path) is not { } attributes)
        {
            // A legacy selection may override the desktop guest default. Never
            // use it to grant a packaged server access to either library.
            if (!AccountServerEndpoints.IsDesktopFixture && Attributes(Path.Combine(installation.Data, LegacySession)) is not null)
                return null;
            var local = InstallationDataCompatibility.HasPersistedData(installation.Root)
                ? AccountRegion.China : AccountRegion.International;
            return AccountRegionPaths.ForRegion(installation, local);
        }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
        using var session = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var document = JsonDocument.Parse(session);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("activeRegion", out var property)
            || root.EnumerateObject().Count(p => p.Name.Equals("activeRegion", StringComparison.OrdinalIgnoreCase)) != 1
            || property.ValueKind != JsonValueKind.Number || !property.TryGetInt32(out var value)
            || !Enum.IsDefined((AccountRegion)value)) return null;
        return AccountRegionPaths.ForRegion(installation, (AccountRegion)value);
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static string InferInstallationRoot(string root)
    {
        var directory = new DirectoryInfo(root);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return directory.Name.Equals("international", comparison)
            && directory.Parent is { } regions
            && regions.Name.Equals("regions", comparison)
            && regions.Parent is { } installation
                ? installation.FullName : directory.FullName;
    }

    private static string? ReadArgument(IReadOnlyList<string> args, string name)
    {
        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            if (argument.Equals(name, StringComparison.OrdinalIgnoreCase))
                return index + 1 < args.Count ? args[index + 1] : throw new ArgumentException($"{name} requires a directory path.", nameof(args));
            var prefix = name + "=";
            if (argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return argument[prefix.Length..];
        }
        return null;
    }
}
