using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Platform;
using Libzora.Core;

namespace Libzora;

/// <summary>Creates UI font variants from the bundled font file on disk.</summary>
public sealed class BundledAppFontCollection : FontCollectionBase
{
    private static readonly Uri CollectionUri = new("fonts:Libzora");
    private readonly IFontManagerImpl _fontManager = AvaloniaLocator.Current.GetRequiredService<IFontManagerImpl>();
    private readonly string? _fontPath = ResolveBundledFontPath();

    public override Uri Key => CollectionUri;

    public BundledAppFontCollection()
    {
        if (_fontPath is null)
            return;

        using var stream = File.OpenRead(_fontPath);
        TryAddGlyphTypeface(stream, out _);
    }

    public override bool TryCreateSyntheticGlyphTypeface(
        GlyphTypeface glyphTypeface,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        [NotNullWhen(true)] out GlyphTypeface? syntheticGlyphTypeface)
    {
        syntheticGlyphTypeface = null;
        if (_fontPath is null
            || !string.Equals(glyphTypeface.FamilyName, ReaderFontDefaults.BundledFamily, StringComparison.OrdinalIgnoreCase)
            || (glyphTypeface.Style == style && glyphTypeface.Weight == weight && glyphTypeface.Stretch == stretch))
            return false;

        // This collection contains one regular face. Derive both simulations
        // from that source even when the nearest cached face is already bold
        // or italic, so requesting both does not discard the existing style.
        var simulations = FontSimulations.None;
        if (style != FontStyle.Normal) simulations |= FontSimulations.Oblique;
        if ((int)weight >= 600) simulations |= FontSimulations.Bold;
        if (simulations == FontSimulations.None) return false;

        // Avalonia 12.1.1 reopens the Skia typeface stream for synthesis. That
        // native read can crash during GC (see FontLifetimeTests). Reopening
        // our original managed file stream avoids that path and owns its lifetime.
        using var stream = File.OpenRead(_fontPath);
        if (!_fontManager.TryCreateGlyphTypeface(stream, simulations, out var platformTypeface))
            return false;

        GlyphTypeface created;
        try
        {
            created = new GlyphTypeface(platformTypeface, simulations);
        }
        catch
        {
            platformTypeface.Dispose();
            throw;
        }

        if (TryAddGlyphTypeface(created, new FontCollectionKey(style, weight, stretch)))
        {
            syntheticGlyphTypeface = created;
            return true;
        }

        // Another request may have populated this variant while it was being
        // created. Keep the cached instance and release the duplicate.
        created.Dispose();
        return TryGetGlyphTypeface(glyphTypeface.FamilyName, style, weight, stretch, out syntheticGlyphTypeface);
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
