namespace Libzora.Infrastructure;

/// <summary>Installation data presence and bundle containment checks.</summary>
public static class InstallationDataCompatibility
{
    public static bool HasPersistedData(string root) =>
        File.Exists(Path.Combine(root, "data", "libzora.db"))
        || File.Exists(Path.Combine(root, "data", "app-settings.json"))
        || File.Exists(Path.Combine(root, "mobile-preferences.json"))
        || File.Exists(Path.Combine(root, "app-root.json"));

    /// <summary>Updater safety checks must also recognize symlinked data roots inside a bundle.</summary>
    public static bool IsWithinDirectory(string path, string directory)
    {
        var physicalPath = ResolveStablePhysicalPath(path);
        var physicalDirectory = ResolveStablePhysicalPath(directory);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(physicalPath, physicalDirectory, comparison)
            || physicalPath.StartsWith(physicalDirectory + Path.DirectorySeparatorChar, comparison);
    }

    private static string ResolveStablePhysicalPath(string path)
    {
        var current = Path.GetFullPath(path);
        for (var attempt = 0; attempt < 32; attempt++)
        {
            // A symlink's target can itself contain a parent symlink (for
            // example /var -> /private/var on macOS). Resolve that spelling too.
            var resolved = AppDataMigrationService.ResolvePhysicalPath(current);
            if (string.Equals(current, resolved, StringComparison.Ordinal))
                return resolved.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            current = resolved;
        }
        throw new IOException("Cannot safely resolve the data directory for an application update.");
    }
}
