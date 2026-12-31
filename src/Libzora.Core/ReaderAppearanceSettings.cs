using System.Text.Json.Serialization;

namespace Libzora.Core;

public static class ReaderTocDefaults
{
    public const double DefaultFontSize = 14;
    public const double MinFontSize = 12;
    public const double MaxFontSize = 20;

    public static double NormalizeFontSize(double value) => double.IsFinite(value)
        ? Math.Clamp(value, MinFontSize, MaxFontSize)
        : DefaultFontSize;
}

public enum ReaderTheme
{
    Classic = 0,
    Beige = 1,
    Green = 2,
    // 3 and 4 are reserved: legacy settings holding them must fall back to Classic.
    Ink = 5
}

public enum ReaderAnnotationDisplayMode
{
    Pinned = 0,
    Click = 1
}

public enum ReaderPageTabMode { Automatic, Expanded, Strips, Hidden }

/// <summary>What the reader footer badge displays on desktop.</summary>
public enum ReaderProgressDisplayMode
{
    Chapters = 0,
    Pages = 1,
    BookTimeRemaining = 2,
    Off = 3
}

/// <summary>Global paint preferences, deliberately separate from pagination settings.</summary>
public sealed record ReaderAppearanceSettings
{
    public const double DefaultPaperStrength = 0.45;

    public ReaderTheme Theme { get; init; } = ReaderTheme.Classic;
    /// <summary>Follow the operating system light/dark appearance (Classic vs Ink).</summary>
    public bool FollowSystemAppearance { get; init; }
    public bool PaperEnabled { get; init; }
    public double PaperStrength { get; init; } = DefaultPaperStrength;
    public bool FibersEnabled { get; init; }
    public ReaderAnnotationDisplayMode AnnotationDisplayMode { get; init; } = ReaderAnnotationDisplayMode.Pinned;

    public static ReaderAppearanceSettings Normalize(ReaderAppearanceSettings? settings)
    {
        settings ??= new();
        return settings with
        {
            Theme = Enum.IsDefined(settings.Theme) ? settings.Theme : ReaderTheme.Classic,
            AnnotationDisplayMode = Enum.IsDefined(settings.AnnotationDisplayMode)
                ? settings.AnnotationDisplayMode
                : ReaderAnnotationDisplayMode.Pinned,
            PaperStrength = double.IsFinite(settings.PaperStrength)
                ? Math.Clamp(settings.PaperStrength, 0, 1)
                : DefaultPaperStrength
        };
    }

    // Keep the user's strength/fiber preferences when paper is disabled.
    [JsonIgnore]
    public double EffectivePaperStrength => PaperEnabled
        ? PaperStrength
        : 0;
}
