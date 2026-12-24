using System.Text.Json.Serialization;

namespace Libzora.Infrastructure;

internal enum CalibreMirrorTarget
{
    WindowsMsi,
    MacOsDmg,
    KfxInputPlugin,
    WindowsX64Converter,
    MacOsArm64Converter,
    MacOsX64Converter,
    LinuxX64Converter,
    LinuxArm64Converter
}

internal sealed class CalibreMirrorManifest
{
    [JsonPropertyName("version")]
    public string? Version { get; init; }
    [JsonPropertyName("files")]
    public CalibreMirrorFile[] Files { get; init; } = [];

    internal CalibreMirrorFile? SelectFile(CalibreMirrorTarget target)
    {
        var files = Files ?? [];
        if (target == CalibreMirrorTarget.WindowsMsi
            && files.FirstOrDefault(file => file.Name == $"calibre-64bit-{Version}.msi") is { } exact)
            return exact;

        if (IsTrimmedConverterTarget(target))
            return SelectTrimmedConverterFile(files, target);

        return files.FirstOrDefault(file => file.Name is { } name && target switch
        {
            CalibreMirrorTarget.WindowsMsi => name.StartsWith("calibre-64bit-", StringComparison.Ordinal) && name.EndsWith(".msi", StringComparison.Ordinal),
            CalibreMirrorTarget.MacOsDmg => name.StartsWith("calibre-", StringComparison.Ordinal) && name.EndsWith(".dmg", StringComparison.Ordinal) && !name.Contains("portable", StringComparison.OrdinalIgnoreCase),
            CalibreMirrorTarget.KfxInputPlugin => name.StartsWith("kfx-input-", StringComparison.Ordinal) && name.EndsWith(".zip", StringComparison.Ordinal),
            _ => false
        });
    }

    internal static bool IsTrimmedConverterTarget(CalibreMirrorTarget target) => target is
        CalibreMirrorTarget.WindowsX64Converter
        or CalibreMirrorTarget.MacOsArm64Converter
        or CalibreMirrorTarget.MacOsX64Converter
        or CalibreMirrorTarget.LinuxX64Converter
        or CalibreMirrorTarget.LinuxArm64Converter;

    private CalibreMirrorFile? SelectTrimmedConverterFile(CalibreMirrorFile[] files, CalibreMirrorTarget target)
    {
        var (platformToken, preferredExtensions) = target switch
        {
            CalibreMirrorTarget.WindowsX64Converter => ("win-x64", new[] { ".zip", ".tar.xz", ".tar.gz" }),
            CalibreMirrorTarget.MacOsArm64Converter => ("osx-arm64", new[] { ".tar.xz", ".tar.gz" }),
            CalibreMirrorTarget.MacOsX64Converter => ("osx-x64", new[] { ".tar.xz", ".tar.gz" }),
            CalibreMirrorTarget.LinuxX64Converter => ("linux-x64", new[] { ".tar.xz", ".tar.gz" }),
            CalibreMirrorTarget.LinuxArm64Converter => ("linux-arm64", new[] { ".tar.xz", ".tar.gz" }),
            _ => (string.Empty, Array.Empty<string>())
        };
        if (platformToken.Length == 0) return null;

        // Prefer exact manifest version and smallest archive format (.tar.xz on Unix, .zip on Windows).
        if (!string.IsNullOrWhiteSpace(Version))
        {
            foreach (var ext in preferredExtensions)
            {
                var exactName = $"calibre-converter-{Version}-{platformToken}{ext}";
                if (files.FirstOrDefault(file => string.Equals(file.Name, exactName, StringComparison.Ordinal)) is { } exact)
                    return exact;
            }
        }

        foreach (var ext in preferredExtensions)
        {
            var suffix = $"-{platformToken}{ext}";
            if (files.FirstOrDefault(file =>
                    file.Name is { } name
                    && name.StartsWith("calibre-converter-", StringComparison.Ordinal)
                    && name.EndsWith(suffix, StringComparison.Ordinal)) is { } fallback)
            {
                return fallback;
            }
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
    [JsonPropertyName("url")]
    public string? Url { get; init; }
    [JsonPropertyName("official_url")]
    public string? OfficialUrl { get; init; }

    internal Uri GetDownloadUri()
    {
        if (Size <= 0 || Sha256 is not { Length: 64 } || !Sha256.All(Uri.IsHexDigit)
            || string.IsNullOrWhiteSpace(Url))
            throw new InvalidDataException("Calibre 镜像下载项无效。");
        var value = Url.StartsWith('/') ? "https://libzora.org" + Url : Url;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.IdnHost.Equals("libzora.org", StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
            throw new InvalidDataException("Calibre 镜像地址无效。");
        return uri;
    }
}
