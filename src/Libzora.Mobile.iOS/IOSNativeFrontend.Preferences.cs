#if LIBZORA_SWIFT_UI
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile;
using Libzora.Mobile.Localization;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    private static MobilePreferences NormalizePreferences(MobilePreferences value) =>
        value.ForSimpleReader().WithMangaSettings(null, value.GetMangaSettings()) with
    {
        UiLanguage = MobileUiLanguageService.NormalizePreference(value.UiLanguage),
        UiFont = Enum.IsDefined(value.UiFont) ? value.UiFont : AppUiFont.KingHwaOldSong,
        ThemeMode = Enum.IsDefined(value.ThemeMode) ? value.ThemeMode : MobileThemeMode.System,
        Sort = Enum.IsDefined(value.Sort) ? value.Sort : MobileBookSort.Recent,
        ReaderTheme = Enum.IsDefined(value.ReaderTheme) ? value.ReaderTheme : ReaderTheme.Classic,
        ReaderFlowMode = MobilePreferences.NormalizeFlowMode(value.ReaderFlowMode),
        PdfZoom = double.IsFinite(value.PdfZoom) ? Math.Clamp(value.PdfZoom, 1, 4) : 1,
        PdfFitMode = value.PdfFitMode is 0 or 1 ? value.PdfFitMode : 0,
        ReaderFontScale = double.IsFinite(value.ReaderFontScale)
            ? Math.Clamp(value.ReaderFontScale, ReaderLayoutDefaults.MinFontScale, ReaderLayoutDefaults.MaxFontScale) : 1.35,
        ReaderFontFamily = NormalizeReaderFontFamily(value.ReaderFontFamily),
        ReaderHighlightStyle = MobilePreferences.NormalizeReaderHighlightStyle(value.ReaderHighlightStyle),
        ReaderHighlightColor = MobilePreferences.NormalizeReaderHighlightColor(value.ReaderHighlightColor),
        PreviewTxtImport = value.PreviewTxtImport,
        PrecacheOnImport = value.PrecacheOnImport,
        ReaderCacheMode = MobilePreferences.NormalizeReaderCacheMode(value.ReaderCacheMode),
        ManualBookReadingStatuses = MobilePreferences.NormalizeManualReadingStatuses(value.ManualBookReadingStatuses),
        PreferencesSchemaVersion = Math.Max(value.PreferencesSchemaVersion, MobilePreferences.CurrentPreferencesSchemaVersion),
        OnboardingAccepted = value.OnboardingAccepted
    };

    private static string NormalizeReaderFontFamily(string? value)
    {
        var family = value?.Trim();
        if (string.IsNullOrEmpty(family)) return ReaderFontDefaults.DefaultFamily;
        if (string.Equals(family, ReaderFontDefaults.BundledFamily, StringComparison.OrdinalIgnoreCase))
            return ReaderFontDefaults.DefaultFamily;
        if (family.StartsWith(ReaderFontDefaults.SystemFamilyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var name = family[ReaderFontDefaults.SystemFamilyPrefix.Length..].Trim();
            return IsSafeReaderFontName(name) ? ReaderFontDefaults.SystemFamilyPrefix + name : ReaderFontDefaults.DefaultFamily;
        }
        if (family.StartsWith(ReaderFontDefaults.CatalogFamilyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var id = family[ReaderFontDefaults.CatalogFamilyPrefix.Length..].Trim();
            return ReaderFontCatalog.Find(id) is { } entry
                ? ReaderFontDefaults.CatalogFamilyPrefix + entry.Id : ReaderFontDefaults.DefaultFamily;
        }
        return IsSafeReaderFontName(family) ? family : ReaderFontDefaults.DefaultFamily;
    }

    private static bool IsSafeReaderFontName(string value) =>
        value.Length is > 0 and <= 160
        && value.All(character => char.IsLetterOrDigit(character) || character is ' ' or '-' or '.' or '_' or '+' or ',');
}
#endif
