using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Libzora.Infrastructure;

internal enum CalibreMirrorTarget
{
    KfxInputPlugin,
    WindowsX64Converter,
    MacOsArm64Converter,
    MacOsX64Converter,
    LinuxX64Converter,
    LinuxArm64Converter
}

// Only the manifest packaged with the application is authoritative. In
// particular, never deserialize a mirror URL as a source for executable code.
internal sealed class CalibreMirrorManifest
{
    [JsonPropertyName("version")]
    public string? Version { get; init; }
    [JsonPropertyName("releaseTag")]
    public string? ReleaseTag { get; init; }
    [JsonPropertyName("files")]
    public CalibreMirrorFile[] Files { get; init; } = [];

    internal CalibreMirrorFile? SelectFile(CalibreMirrorTarget target)
    {
        if (Files is null || Files.Any(file => file is null)) return null;
        if (target == CalibreMirrorTarget.KfxInputPlugin)
            return Files.FirstOrDefault(file => file.Name is { Length: <= 128 } name
                && Regex.IsMatch(name, @"\Akfx-input-[a-zA-Z0-9_.-]+\.zip\z"));

        if (Version is not { Length: <= 32 } || !Regex.IsMatch(Version, @"\A[0-9]+\.[0-9]+\.[0-9]+\z"))
            return null;
        var (rid, extensions) = target switch
        {
            CalibreMirrorTarget.WindowsX64Converter => ("win-x64", new[] { ".zip", ".tar.xz", ".tar.gz" }),
            CalibreMirrorTarget.MacOsArm64Converter => ("osx-arm64", new[] { ".tar.xz", ".tar.gz" }),
            CalibreMirrorTarget.MacOsX64Converter => ("osx-x64", new[] { ".tar.xz", ".tar.gz" }),
            CalibreMirrorTarget.LinuxX64Converter => ("linux-x64", new[] { ".tar.xz", ".tar.gz" }),
            CalibreMirrorTarget.LinuxArm64Converter => ("linux-arm64", new[] { ".tar.xz", ".tar.gz" }),
            _ => (string.Empty, Array.Empty<string>())
        };
        foreach (var extension in extensions)
        {
            var name = $"calibre-converter-{Version}-{rid}{extension}";
            var matches = Files.Where(file => file.Name == name).Take(2).ToArray();
            if (matches.Length != 0) return matches.Length == 1 ? matches[0] : null;
        }
        return null;
    }
}

internal sealed class CalibreMirrorFile
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }
    [JsonPropertyName("size")]
    public long Size { get; init; }
    [JsonPropertyName("sha256")]
    public string? Sha256 { get; init; }
}
