using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile.Localization;

namespace Libzora.Mobile;

public enum MobileThemeMode
{
    System = 0,
    Light = 1,
    Dark = 2
}

public enum MobileBookSort
{
    Recent = 0,
    Title = 1,
    Author = 2,
    Added = 3
}

public enum MobilePageAnimation
{
    None = 0,
    Fade = 1,
    // Value 2 (Cover) was retired; NormalizePageAnimation maps it to Push.
    Push = 3,
    Curl = 4
}

public enum MobileReaderProgressDisplay
{
    Pages = 0,
    Chapters = 1,
    BookTimeRemaining = 3,
    Off = 4
}

/// <summary>Battery-saving mode for mobile reading.</summary>
public enum MobileReaderPowerSavingMode
{
    Off = 0,
    System = 1,
    On = 2
}

/// <summary>Reading direction when reading comic/manga books.</summary>
public enum MobileMangaDirection
{
    /// <summary>Right-to-left pagination (standard Japanese manga).</summary>
    RightToLeft = 0,
    /// <summary>Left-to-right pagination (Western/Chinese comics).</summary>
    LeftToRight = 1,
    /// <summary>Vertical seamless webtoon scroll.</summary>
    VerticalScroll = 2
}

public sealed record MobileMangaBookSettings
{
    public bool Enabled { get; init; }
    public int Direction { get; init; }
    public bool AutoCrop { get; init; }
    public bool BlackBackground { get; init; }
    public bool CoverAlone { get; init; }
    public bool SmartSpread { get; init; } = true;
    public bool SpreadOffset { get; init; }
    public bool TwoPageInLandscape { get; init; }
    public int FitMode { get; init; }
    public int ImageGap { get; init; }
    public int Contrast { get; init; } = 100;
    public int Sharpness { get; init; }
    public int AutoScrollSpeed { get; init; } = 40;
    public double Zoom { get; init; } = 1;

    public MobileMangaBookSettings Normalize() => this with
    {
        Direction = Direction is >= 0 and <= 2 ? Direction : 0,
        FitMode = FitMode is >= 0 and <= 2 ? FitMode : 0,
        ImageGap = Math.Clamp(ImageGap, 0, 40),
        Contrast = Math.Clamp(Contrast, 50, 150),
        Sharpness = Math.Clamp(Sharpness, 0, 100),
        AutoScrollSpeed = Math.Clamp(AutoScrollSpeed, 10, 200),
        Zoom = double.IsFinite(Zoom) ? Math.Clamp(Zoom, 1, 4) : 1
    };
}

/// <summary>Phone-only interface choices; shared library data stays in the database.</summary>
public sealed record MobilePreferences
{
    /// <summary>auto follows OS preferences; manual choices are zh-CN or en-US.</summary>
    public string UiLanguage { get; init; } = MobileUiLanguageService.System;
    /// <summary>Interface font for the library, navigation and settings; reader body fonts are set separately.</summary>
    public AppUiFont UiFont { get; init; } = AppUiFont.KingHwaOldSong;
    public MobileThemeMode ThemeMode { get; init; }
    public bool ListView { get; init; }
    /// <summary>Grid gallery: show covers only, hiding title, author and progress.</summary>
    public bool GalleryMode { get; init; }
    /// <summary>Use colours sampled from book covers for the native app background.</summary>
    public bool ColorfulMode { get; init; }
    public bool ShowBookSyncStatus { get; init; }
    /// <summary>Overlay each book's rating on its cover in the library.</summary>
    public bool ShowBookRating { get; init; }
    public bool StackBookSeries { get; init; } = true;
    /// <summary>Offer encoding/chapter-rule previews before importing TXT files.</summary>
    public bool PreviewTxtImport { get; init; }
    /// <summary>Prepare local reader caches after import while no reader is active.</summary>
    public bool PrecacheOnImport { get; init; } = true;
    public ReaderCacheMode ReaderCacheMode { get; init; } = ReaderCacheMode.Smart;
    /// <summary>Explicit status choices; metadata remains authoritative when another device changes it.</summary>
    public Dictionary<string, int>? ManualBookReadingStatuses { get; init; }
    public bool CollectionsView { get; init; }
    public double PdfZoom { get; init; } = 1;
    /// <summary>PDF display mode: 0 = SinglePage, 1 = Continuous, 2 = TwoPage.</summary>
    public int PdfDisplayMode { get; init; }
    /// <summary>PDF fit mode: 0 = Page, 1 = Width.</summary>
    public int PdfFitMode { get; init; }
    /// <summary>Trim outer white margins on PDF pages automatically.</summary>
    public bool PdfAutoCrop { get; init; }
    /// <summary>Per-book remembered PDF zoom factors keyed by bookFileId.</summary>
    public Dictionary<string, double>? PdfBookZooms { get; init; }
    /// <summary>Active book's comic/manga reading mode.</summary>
    public bool MangaMode { get; init; }
    /// <summary>Manga reading direction: 0 = RTL (Japanese), 1 = LTR, 2 = Webtoon vertical scroll.</summary>
    public int MangaDirection { get; init; }
    /// <summary>Trim outer white scan borders on manga pages automatically.</summary>
    public bool MangaAutoCrop { get; init; }
    /// <summary>Use pure black canvas behind manga artwork.</summary>
    public bool MangaBlackBackground { get; init; }
    public bool MangaCoverAlone { get; init; }
    public bool MangaSmartSpread { get; init; } = true;
    public bool MangaSpreadOffset { get; init; }
    public bool MangaTwoPageInLandscape { get; init; }
    public int MangaFitMode { get; init; }
    public int MangaImageGap { get; init; }
    public int MangaContrast { get; init; } = 100;
    public int MangaSharpness { get; init; }
    public int MangaAutoScrollSpeed { get; init; } = 40;
    public double MangaZoom { get; init; } = 1;
    /// <summary>Per-book remembered comic/manga preferences keyed by bookFileId.</summary>
    public Dictionary<string, MobileMangaBookSettings>? MangaBooks { get; init; }
    public MobileBookSort Sort { get; init; }
    public ReaderTheme ReaderTheme { get; init; }
    /// <summary>Follow the app's effective light or dark appearance for reader paper.</summary>
    public bool ReaderThemeFollowsAppearance { get; init; } = true;
    public double ReaderFontScale { get; init; } = 1.35;
    /// <summary>
    /// Bundled family name, <c>system:Family</c> for a platform face, or
    /// <c>catalog:id</c> for a downloaded reader font.
    /// </summary>
    public string ReaderFontFamily { get; init; } = ReaderFontDefaults.DefaultFamily;
    /// <summary>
    /// Optional paired Latin reading font (<c>auto</c> follows <see cref="ReaderFontFamily"/>,
    /// or <c>system:Family</c> for a platform Latin face such as Georgia or Charter).
    /// </summary>
    public string ReaderLatinFontFamily { get; init; } = "auto";
    public ReaderTypographyMode ReaderTypographyMode { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool LoadParagraphIndent => ReaderParagraphIndent || (!MangaMode && ReaderTypographyMode == ReaderTypographyMode.Original);
    // -1 means the saved profile predates separate preset and override choices.
    public int ReaderSpacingPreset { get; init; } = -1;
    public bool ReaderLineHeightManual { get; init; }
    public bool ReaderParagraphSpacingManual { get; init; }
    public bool ReaderBodyPaddingManual { get; init; }
    public double ReaderLineHeight { get; init; } = 1.75;
    public double ReaderParagraphSpacing { get; init; } = OperatingSystem.IsIOS() ? 0.5 : ReaderLayoutDefaults.DefaultParagraphSpacing;
    /// <summary>Side margin of the reading column, in device-independent pixels.</summary>
    public double ReaderBodyPadding { get; init; } = ReaderLayoutDefaults.DefaultBodyPadding;
    /// <summary>iOS page tabs: smart auto-collapse, expanded titles, color strips or hidden. Never affects pagination.</summary>
    public int ReaderPageTabMode { get; init; }
    /// <summary>Indent the first line of each paragraph by two characters.</summary>
    public bool ReaderParagraphIndent { get; init; }
    // Explicit true on older installs wins over the automatic fallback.
    public bool ReaderAutomaticIndent { get; init; } = true;
    public bool ReaderAutomaticDirection { get; init; } = true;
    /// <summary>Break long English words at syllable boundaries with a display-only hyphen.</summary>
    public bool ReaderHyphenation { get; init; } = true;
    /// <summary>Left-align horizontal body prose instead of justifying both edges.</summary>
    public bool ReaderAlignLeft { get; init; }
    /// <summary>Insert a subtle visual gap between adjacent CJK and Latin/numeric runs.</summary>
    public bool ReaderCjkLatinSpacing { get; init; } = true;
    /// <summary>Keep at least two lines together at paragraph page boundaries.</summary>
    public bool ReaderAvoidWidowsAndOrphans { get; init; }
    /// <summary>Vertical right-to-left typesetting, the traditional CJK layout.</summary>
    public bool ReaderVerticalWriting { get; init; }
    public int ReaderFlowMode { get; init; } = 1;
    public int ReaderAutoScrollSpeed { get; init; } = 40;
    public bool ReaderTwoPageInLandscape { get; init; } = true;
    public MobilePageAnimation ReaderPageAnimation { get; init; } = MobilePageAnimation.Push;
    public MobileReaderProgressDisplay ReaderProgressDisplay { get; init; } = MobileReaderProgressDisplay.Pages;
    /// <summary>Power-saving mode during reading: Off, follow OS Low Power Mode (default), or always On.</summary>
    public MobileReaderPowerSavingMode ReaderPowerSavingMode { get; init; } = MobileReaderPowerSavingMode.System;
    /// <summary>Last used reader highlight/underline style: solid, double, dashed, dotted, wavy, marker.</summary>
    public string ReaderHighlightStyle { get; init; } = "solid";
    /// <summary>Last used reader highlight color (#RRGGBB).</summary>
    public string ReaderHighlightColor { get; init; } = "#000000";
    /// <summary>Schema version for one-time preference default migrations.</summary>
    public const int CurrentPreferencesSchemaVersion = 1;

    /// <summary>Last migrated preference schema version.</summary>
    public int PreferencesSchemaVersion { get; init; } = CurrentPreferencesSchemaVersion;
    /// <summary>Whether the user has accepted the welcome onboarding, user agreement, and privacy policy.</summary>
    public bool OnboardingAccepted { get; init; }

    public bool HasManualReadingStatus(Guid bookId, LibraryReadingStatus status) =>
        ManualBookReadingStatuses is { } choices && choices.TryGetValue(bookId.ToString("N"), out var saved) && saved == (int)status;

    public MobilePreferences WithManualReadingStatus(Guid bookId, LibraryReadingStatus status)
    {
        var choices = NormalizeManualReadingStatuses(ManualBookReadingStatuses) ?? new Dictionary<string, int>();
        choices[bookId.ToString("N")] = (int)status;
        return this with { ManualBookReadingStatuses = choices };
    }

    public static Dictionary<string, int>? NormalizeManualReadingStatuses(Dictionary<string, int>? values) =>
        values?.Where(item => Guid.TryParse(item.Key, out _) && Enum.IsDefined((LibraryReadingStatus)item.Value))
            .GroupBy(item => Guid.Parse(item.Key).ToString("N"))
            .ToDictionary(group => group.Key, group => group.Last().Value);

    public static int NormalizePageTabMode(int value) => value is >= 0 and <= 3 ? value : 0;

    public static string NormalizeReaderHighlightStyle(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "double" => "double",
            "dashed" => "dashed",
            "dotted" => "dotted",
            "wavy" => "wavy",
            "marker" => "marker",
            _ => "solid"
        };

    public static string NormalizeReaderHighlightColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "#000000";
        var normalized = value.Trim();
        if (normalized.Length != 7 || normalized[0] != '#') return "#000000";
        return int.TryParse(
            normalized.AsSpan(1),
            System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture,
            out _)
            ? normalized.ToUpperInvariant()
            : "#000000";
    }

    public bool ResolvePowerSaving(bool systemLowPowerMode) => ReaderPowerSavingMode switch
    {
        MobileReaderPowerSavingMode.On => true,
        MobileReaderPowerSavingMode.System => systemLowPowerMode,
        _ => false
    };

    /// <summary>
    /// Stored values can outlive a retired option. Value 2 used to mean Cover;
    /// normalize it to Push so upgrades never get stuck on a removed mode.
    /// </summary>
    public static MobilePageAnimation NormalizePageAnimation(MobilePageAnimation value) => value switch
    {
        (MobilePageAnimation)2 => MobilePageAnimation.Push,
        _ when Enum.IsDefined(value) => value,
        _ => MobilePageAnimation.Push
    };

    public static ReaderCacheMode NormalizeReaderCacheMode(ReaderCacheMode mode) =>
        Enum.IsDefined(mode) ? mode : ReaderCacheMode.Smart;

    public static ReaderTypographyMode NormalizeTypographyMode(ReaderTypographyMode mode) =>
        Enum.IsDefined(mode) ? mode : ReaderTypographyMode.Smart;

    public static int NormalizeFlowMode(int value) => value == 0 ? 0 : 1;

    /// <summary>
    /// Stored values can outlive a retired option. Value 2 used to mean the
    /// current chapter's remaining time; it now maps to the whole-book pace
    /// estimate so an upgrade never falls back to a chapter-only guess.
    /// </summary>
    public static MobileReaderProgressDisplay NormalizeProgressDisplay(
        MobileReaderProgressDisplay value) => value switch
    {
        (MobileReaderProgressDisplay)2 => MobileReaderProgressDisplay.BookTimeRemaining,
        _ when Enum.IsDefined(value) => value,
        _ => MobileReaderProgressDisplay.Pages
    };

    private static readonly (double Line, double Paragraph, double Margin)[] SpacingPresets =
        [(1.5, 0, 16), (1.75, 0.5, 24), (2.1, 1, 36)];

    // The renderer and old clients still read the three effective numbers. Keep
    // the user's intent separately, even when a manual value equals the preset.
    public MobilePreferences ResolveReaderSpacing()
    {
        var index = ReaderSpacingPreset;
        var legacy = (uint)index >= (uint)SpacingPresets.Length;
        if (legacy)
        {
            // Infer only what the old values tell us. Preserve every deviation.
            index = Array.FindIndex(SpacingPresets, p =>
                (ReaderLineHeight == p.Line ? 1 : 0) + (ReaderParagraphSpacing == p.Paragraph ? 1 : 0)
                + (ReaderBodyPadding == p.Margin ? 1 : 0) >= 2);
            if (index < 0) index = 1;
        }
        var preset = SpacingPresets[index];
        var line = ReaderLineHeightManual || (legacy && ReaderLineHeight != preset.Line);
        var paragraph = ReaderParagraphSpacingManual || (legacy && ReaderParagraphSpacing != preset.Paragraph);
        var margin = ReaderBodyPaddingManual || (legacy && ReaderBodyPadding != preset.Margin);
        // Builds 62–63 forced widow protection on when saving any of these exact
        // three profiles. Once a preset ID is present, always respect the switch.
        var forcedProtection = ReaderSpacingPreset == -1 && !line && !paragraph && !margin
            && ReaderTypographyMode == ReaderTypographyMode.Smart && ReaderPageAnimation == MobilePageAnimation.Push
            && ReaderTwoPageInLandscape && ReaderPageTabMode == 0 && !ReaderVerticalWriting && !ReaderParagraphIndent
            && ReaderPowerSavingMode == MobileReaderPowerSavingMode.System && ReaderHyphenation && ReaderCjkLatinSpacing
            && !ReaderAlignLeft && ReaderLatinFontFamily == "auto";
        return this with
        {
            ReaderSpacingPreset = index,
            ReaderAvoidWidowsAndOrphans = ReaderAvoidWidowsAndOrphans && !forcedProtection,
            ReaderLineHeightManual = line, ReaderLineHeight = line ? ReaderLineHeight : preset.Line,
            ReaderParagraphSpacingManual = paragraph, ReaderParagraphSpacing = paragraph ? ReaderParagraphSpacing : preset.Paragraph,
            ReaderBodyPaddingManual = margin, ReaderBodyPadding = margin ? ReaderBodyPadding : preset.Margin
        };
    }

    public ReaderTheme ResolveReaderTheme(bool darkAppearance) => ReaderThemeFollowsAppearance
        ? (darkAppearance ? Libzora.Core.ReaderTheme.Ink : Libzora.Core.ReaderTheme.Classic)
        : ReaderTheme;

    public double GetEffectivePdfZoom(Guid? bookFileId)
    {
        if (bookFileId is { } id && PdfBookZooms is { Count: > 0 } map
            && map.TryGetValue(id.ToString("N"), out var saved) && double.IsFinite(saved))
        {
            return Math.Clamp(saved, 1, 4);
        }
        return double.IsFinite(PdfZoom) ? Math.Clamp(PdfZoom, 1, 4) : 1;
    }

    public MobilePreferences WithPdfZoom(Guid? bookFileId, double zoom)
    {
        var clamped = double.IsFinite(zoom) ? Math.Clamp(zoom, 1, 4) : 1;
        if (bookFileId is not { } id)
        {
            return this with { PdfZoom = clamped };
        }
        var updated = PdfBookZooms is not null
            ? new Dictionary<string, double>(PdfBookZooms, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var key = id.ToString("N");
        if (Math.Abs(clamped - 1) < 0.01) updated.Remove(key);
        else updated[key] = clamped;
        while (updated.Count > 64)
        {
            var oldest = updated.Keys.First();
            updated.Remove(oldest);
        }
        return this with { PdfZoom = clamped, PdfBookZooms = updated };
    }

    public MobileMangaBookSettings GetMangaSettings() => new MobileMangaBookSettings
    {
        Enabled = MangaMode,
        Direction = MangaDirection,
        AutoCrop = MangaAutoCrop,
        BlackBackground = MangaBlackBackground,
        CoverAlone = MangaCoverAlone,
        SmartSpread = MangaSmartSpread,
        SpreadOffset = MangaSpreadOffset,
        TwoPageInLandscape = MangaTwoPageInLandscape,
        FitMode = MangaFitMode,
        ImageGap = MangaImageGap,
        Contrast = MangaContrast,
        Sharpness = MangaSharpness,
        AutoScrollSpeed = MangaAutoScrollSpeed,
        Zoom = MangaZoom
    }.Normalize();

    public bool TryGetMangaSettings(Guid? bookFileId, out MobileMangaBookSettings settings)
    {
        if (bookFileId is { } id && MangaBooks is { Count: > 0 } map
            && map.TryGetValue(id.ToString("N"), out var saved) && saved is not null)
        {
            settings = saved.Normalize();
            return true;
        }

        settings = new MobileMangaBookSettings();
        return false;
    }

    public MobilePreferences WithMangaSettings(Guid? bookFileId, MobileMangaBookSettings settings)
    {
        var normalized = settings.Normalize();
        var active = this with
        {
            MangaMode = normalized.Enabled,
            MangaDirection = normalized.Direction,
            MangaAutoCrop = normalized.AutoCrop,
            MangaBlackBackground = normalized.BlackBackground,
            MangaCoverAlone = normalized.CoverAlone,
            MangaSmartSpread = normalized.SmartSpread,
            MangaSpreadOffset = normalized.SpreadOffset,
            MangaTwoPageInLandscape = normalized.TwoPageInLandscape,
            MangaFitMode = normalized.FitMode,
            MangaImageGap = normalized.ImageGap,
            MangaContrast = normalized.Contrast,
            MangaSharpness = normalized.Sharpness,
            MangaAutoScrollSpeed = normalized.AutoScrollSpeed,
            MangaZoom = normalized.Zoom
        };
        if (bookFileId is not { } id) return active;

        var updated = MangaBooks is not null
            ? new Dictionary<string, MobileMangaBookSettings>(MangaBooks, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, MobileMangaBookSettings>(StringComparer.OrdinalIgnoreCase);
        var key = id.ToString("N");
        updated[key] = normalized;
        while (updated.Count > 128)
        {
            var oldest = updated.Keys.First();
            updated.Remove(oldest);
        }

        return active with { MangaBooks = updated };
    }
}

/// <summary>
/// Reads on the UI thread at startup, so it stays a small synchronous JSON file.
/// A damaged file only loses interface choices and must never block launch.
/// </summary>
public sealed class MobilePreferencesStore(AppPaths paths)
{
    private readonly string _path = Path.Combine(paths.Root, "mobile-preferences.json");

    public MobilePreferences Current { get; private set; } = new();

    public void Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(_path));
                var root = document.RootElement;
                var current = root.Deserialize<MobilePreferences>() ?? new();
                // Older settings cannot tell whether the paper was chosen manually.
                // Preserve their existing appearance instead of changing it on upgrade.
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty(nameof(MobilePreferences.ReaderTheme), out _)
                    && !root.TryGetProperty(nameof(MobilePreferences.ReaderThemeFollowsAppearance), out _))
                    current = current with { ReaderThemeFollowsAppearance = false };
                var migrated = false;
                if (root.ValueKind == JsonValueKind.Object
                    && (!root.TryGetProperty(nameof(MobilePreferences.PreferencesSchemaVersion), out _)
                        || current.PreferencesSchemaVersion < MobilePreferences.CurrentPreferencesSchemaVersion))
                {
                    current = current with
                    {
                        ReaderAvoidWidowsAndOrphans = false,
                        PreferencesSchemaVersion = MobilePreferences.CurrentPreferencesSchemaVersion
                    };
                    migrated = true;
                }
                Current = current.WithMangaSettings(null, current.GetMangaSettings()) with
                {
                    OnboardingAccepted = InstallationOnboardingState.IsCompleted(paths, current.OnboardingAccepted),
                    UiLanguage = MobileUiLanguageService.NormalizePreference(current.UiLanguage),
                    UiFont = Enum.IsDefined(current.UiFont) ? current.UiFont : AppUiFont.KingHwaOldSong,
                    ReaderCacheMode = MobilePreferences.NormalizeReaderCacheMode(current.ReaderCacheMode),
                    ReaderTypographyMode = MobilePreferences.NormalizeTypographyMode(current.ReaderTypographyMode),
                    ReaderFlowMode = MobilePreferences.NormalizeFlowMode(current.ReaderFlowMode),
                    ReaderPageTabMode = MobilePreferences.NormalizePageTabMode(current.ReaderPageTabMode),
                    ReaderPageAnimation = MobilePreferences.NormalizePageAnimation(current.ReaderPageAnimation),
                    ReaderProgressDisplay = MobilePreferences.NormalizeProgressDisplay(
                        current.ReaderProgressDisplay),
                    ReaderHighlightStyle = MobilePreferences.NormalizeReaderHighlightStyle(current.ReaderHighlightStyle),
                    ReaderHighlightColor = MobilePreferences.NormalizeReaderHighlightColor(current.ReaderHighlightColor),
                    ManualBookReadingStatuses = MobilePreferences.NormalizeManualReadingStatuses(current.ManualBookReadingStatuses),
                    PreferencesSchemaVersion = Math.Max(current.PreferencesSchemaVersion, MobilePreferences.CurrentPreferencesSchemaVersion)
                };
                if (migrated)
                {
                    try
                    {
                        var temporary = _path + ".tmp";
                        File.WriteAllText(temporary, JsonSerializer.Serialize(Current));
                        File.Move(temporary, _path, overwrite: true);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException
            or UnauthorizedAccessException)
        {
            Current = new();
        }
        if (OperatingSystem.IsIOS()) Current = Current.ResolveReaderSpacing();
        Current = Current with { OnboardingAccepted = InstallationOnboardingState.IsCompleted(paths, Current.OnboardingAccepted) };
        if (Current.OnboardingAccepted) InstallationOnboardingState.MarkCompleted(paths);
    }

    public event EventHandler? Changed;

    public void Update(Func<MobilePreferences, MobilePreferences> change) =>
        Apply(change, requirePersistence: false);

    /// <summary>Native save requests must report failure and retain their rollback baseline.</summary>
    public void UpdateAndSave(Func<MobilePreferences, MobilePreferences> change) =>
        Apply(change, requirePersistence: true);

    private void Apply(Func<MobilePreferences, MobilePreferences> change, bool requirePersistence)
    {
        var changed = change(Current);
        var next = changed with
        {
            OnboardingAccepted = Current.OnboardingAccepted || InstallationOnboardingState.IsCompleted(paths, changed.OnboardingAccepted),
            UiLanguage = MobileUiLanguageService.NormalizePreference(changed.UiLanguage),
            UiFont = Enum.IsDefined(changed.UiFont) ? changed.UiFont : AppUiFont.KingHwaOldSong,
            ReaderCacheMode = MobilePreferences.NormalizeReaderCacheMode(changed.ReaderCacheMode),
            ReaderTypographyMode = MobilePreferences.NormalizeTypographyMode(changed.ReaderTypographyMode),
            ReaderFlowMode = MobilePreferences.NormalizeFlowMode(changed.ReaderFlowMode),
            ReaderPageTabMode = MobilePreferences.NormalizePageTabMode(changed.ReaderPageTabMode),
            ReaderPageAnimation = MobilePreferences.NormalizePageAnimation(changed.ReaderPageAnimation),
            ManualBookReadingStatuses = MobilePreferences.NormalizeManualReadingStatuses(changed.ManualBookReadingStatuses),
            PreferencesSchemaVersion = Math.Max(changed.PreferencesSchemaVersion, MobilePreferences.CurrentPreferencesSchemaVersion)
        };
        try
        {
            var temporary = _path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(next));
            File.Move(temporary, _path, overwrite: true);
            if (next.OnboardingAccepted) InstallationOnboardingState.MarkCompleted(paths);
        }
        catch (Exception exception) when (!requirePersistence && (exception is IOException or UnauthorizedAccessException))
        {
            // Gesture-driven choices still apply for this session.
        }
        if (next == Current) return;
        Current = next;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
