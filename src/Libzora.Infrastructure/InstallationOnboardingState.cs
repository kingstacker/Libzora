using System.Text.Json;

namespace Libzora.Infrastructure;

/// <summary>Welcome completion belongs to the installation, not a version or account region.</summary>
public static class InstallationOnboardingState
{
    private const string MarkerName = ".libzora-onboarding-completed";

    public static bool IsCompleted(AppPaths paths, bool completed = false)
    {
        if (completed || File.Exists(Path.Combine(paths.InstallationRoot, "data", MarkerName))) return true;
        // Only the welcome flag is installation-wide. Never import regional
        // settings, library records, account sessions or sync credentials.
        foreach (var root in new[] { paths.Root, paths.InstallationRoot,
                     Path.Combine(paths.InstallationRoot, "regions", "international") }.Distinct())
        {
            if (ReadCompletion(Path.Combine(root, "data", "app-settings.json"), "OnboardingCompleted")
                || ReadCompletion(Path.Combine(root, "mobile-preferences.json"), "OnboardingAccepted"))
                return true;
        }
        return false;
    }

    private static bool ReadCompletion(string path, string property)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            // Settings saved before welcome was introduced identify an
            // existing installation. Explicit false still means unfinished
            // first-run consent and must not be inferred from an empty DB.
            return root.ValueKind == JsonValueKind.Object
                && (!root.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.True);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    public static void MarkCompleted(AppPaths paths)
    {
        // The saved preference remains the primary acknowledgement. A marker
        // makes it survive later regional/settings changes; failure to write
        // this extra compatibility record must not undo a successful save.
        try
        {
            Directory.CreateDirectory(Path.Combine(paths.InstallationRoot, "data"));
            using var stream = new FileStream(Path.Combine(paths.InstallationRoot, "data", MarkerName),
                FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            stream.Flush(flushToDisk: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
