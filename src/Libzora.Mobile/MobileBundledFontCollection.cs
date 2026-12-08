using Avalonia.Media.Fonts;
using Avalonia.Platform;
using Libzora.Core;

namespace Libzora.Mobile;

/// <summary>Loads the bundled UI font from disk when present, falling back to Android's embedded asset.</summary>
public sealed class MobileBundledFontCollection : FontCollectionBase
{
    public const string FamilyName = "fonts:LibzoraMobile#KingHwaOldSong, $Default";

    private static readonly Uri CollectionUri = new("fonts:LibzoraMobile");
    private static readonly Uri[] EmbeddedFallbackUris =
    [
        new("avares://Libzora.Mobile.Android/Assets/Fonts/KingHwaOldSong-v3.0.ttf"),
        new("avares://Libzora.Mobile/Assets/Fonts/KingHwaOldSong-v3.0.ttf"),
    ];

    public override Uri Key => CollectionUri;

    public MobileBundledFontCollection()
    {
        if (ResolveBundledFontPath() is { } diskPath)
        {
            using var stream = File.OpenRead(diskPath);
            if (TryAddGlyphTypeface(stream, out _))
                return;
        }

        foreach (var uri in EmbeddedFallbackUris)
        {
            if (!AssetLoader.Exists(uri))
                continue;
            using var stream = AssetLoader.Open(uri);
            if (TryAddGlyphTypeface(stream, out _))
                return;
        }
    }

    private static string? ResolveBundledFontPath()
    {
        var outputFont = Path.Combine(
            AppContext.BaseDirectory,
            "Assets",
            "Fonts",
            ReaderFontDefaults.BundledFontFileName);
        if (File.Exists(outputFont))
            return outputFont;

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; directory is not null && depth < 8; depth++, directory = directory.Parent)
        {
            var repoFont = Path.Combine(
                directory.FullName,
                "src",
                "Libzora.App",
                "Assets",
                "Fonts",
                ReaderFontDefaults.BundledFontFileName);
            if (File.Exists(repoFont))
                return repoFont;
        }

        return null;
    }
}
