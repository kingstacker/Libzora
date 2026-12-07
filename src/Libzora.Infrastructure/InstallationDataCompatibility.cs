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

    // Keep the database and its WAL together under their original name. A
    // filename-only copy would lose committed WAL transactions on upgrade.
    public static string ResolveDatabase(string dataDirectory)
    {
        var current = Path.Combine(dataDirectory, "libzora.db");
        var legacy = Path.Combine(dataDirectory, "kkindle.db");
        return File.Exists(current) || !File.Exists(legacy) ? current : legacy;
    }
}
