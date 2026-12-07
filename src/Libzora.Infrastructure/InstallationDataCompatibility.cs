namespace Libzora.Infrastructure;

/// <summary>Recognizes historical installations without copying or merging their libraries.</summary>
public static class InstallationDataCompatibility
{
    public static bool HasPersistedData(string root) =>
        File.Exists(Path.Combine(root, "data", "libzora.db"))
        || File.Exists(Path.Combine(root, "data", "kkindle.db"))
        || File.Exists(Path.Combine(root, "data", "app-settings.json"))
        || File.Exists(Path.Combine(root, "mobile-preferences.json"))
        || File.Exists(Path.Combine(root, "app-root.json"));

    // Continue using the original root, preserving absolute book paths and
    // device-local keys. Never overwrite a newer installation or merge roots.
    public static string ResolveRoot(string currentRoot, string legacyRoot) =>
        HasPersistedData(currentRoot)
        || HasPersistedData(Path.Combine(currentRoot, "regions", "international"))
        || !HasPersistedData(legacyRoot)
            ? currentRoot : legacyRoot;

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

    // Keep the database and its WAL together under their original name. A
    // filename-only copy would lose committed WAL transactions on upgrade.
    public static string ResolveDatabase(string dataDirectory)
    {
        var current = Path.Combine(dataDirectory, "libzora.db");
        var legacy = Path.Combine(dataDirectory, "kkindle.db");
        return File.Exists(current) || !File.Exists(legacy) ? current : legacy;
    }
}
