using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.McpServer;

/// <summary>Reads the current permission snapshot without enabling defaults on errors.</summary>
internal sealed class McpSettingsReader(AppPaths paths)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly AppPaths _installation = new(paths.InstallationRoot);
    public string SettingsPath => paths.Settings;
    public string SessionPath => McpRootPath.SessionPath(_installation);

    public McpServerSettings? Read()
    {
        try
        {
            if (File.Exists(Path.Combine(paths.Root, ".libzora-migrated.json")) ||
                File.Exists(Path.Combine(paths.InstallationRoot, ".libzora-migrated.json")))
                return null;
            var active = McpRootPath.ReadActivePaths(_installation);
            if (active is null || !string.Equals(Path.GetFullPath(active.Root), Path.GetFullPath(paths.Root), PathComparison))
                return null;
            using var stream = new FileStream(paths.Settings, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.EnumerateObject().Any(property =>
                    property.Name.Equals("McpServer", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.Object))
                return null;
            var settings = document.RootElement.Deserialize<AppSettings>(JsonOptions);
            return settings?.McpServer is null ? null : McpServerSettings.Normalize(settings.McpServer);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
