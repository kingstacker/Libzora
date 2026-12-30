using Avalonia.Interactivity;
using Libzora.Core;

namespace Libzora;

public partial class MainWindow
{
    private bool CanOpenReaderFontCatalog => _modules.DataRegion == AccountRegion.International
        && _syncAccountStatus is not { Region: AccountRegion.China } and not { RequiresDataRestart: true };

    private void UpdateReaderFontCatalogVisibility() =>
        SettingsMoreFontsButton.IsVisible = ReaderMoreFontsButton.IsVisible = CanOpenReaderFontCatalog;

    private async Task RefreshManagedFontsAsync(CancellationToken token)
    {
        var fonts = await _fontLibrary.ListAsync(token);
        ManagedFonts.Clear();
        foreach (var font in fonts)
        {
            var entry = ReaderFontCatalog.Find(font.Id);
            ManagedFonts.Add(entry is null ? font : font with { DisplayName = T(entry.DisplayName) });
        }
    }

    private async void MoreFontsButton_Click(object? sender, RoutedEventArgs e)
    {
        var reader = ReferenceEquals(sender, ReaderMoreFontsButton);
        if (!CanOpenReaderFontCatalog || reader && (_readerIsPdf || IsReaderMangaMode)) return;
        var token = reader ? ReaderToken : _lifetimeCancellation.Token;
        var network = GetAccountNetworkPermit();
        var current = reader ? _readerBaseLayout : _appSettings.DefaultReaderLayout;
        var dialog = new ReaderFontCatalogWindow
        {
            CurrentFamily = current.FontFamily,
            BookOnly = reader && ReaderUsesBookOverride,
            NetworkPermit = network,
            Install = InstallAsync,
            Remove = RemoveAsync,
            Apply = family => ApplyCatalogFontAsync(reader, family, remove: false, token)
        };

        // Native reader popups can otherwise cover the owned dialog. Reopen the
        // existing panel in place, preserving scroll position and advanced options.
        if (reader) ReaderLayoutSettingsPopup.IsOpen = false;
        try
        {
            await dialog.ShowDialog(this);
        }
        finally
        {
            if (reader && !token.IsCancellationRequested && ReaderRoot.IsVisible && !_readerIsPdf && !IsReaderMangaMode)
            {
                SyncReaderLayoutControls(_readerBaseLayout);
                UpdateReaderSettingsPopupSize();
                ReaderLayoutSettingsPopup.IsOpen = true;
                ReaderMoreFontsButton.Focus();
            }
        }

        async Task InstallAsync(ReaderFontCatalogEntry entry, IProgress<double> progress, CancellationToken download)
        {
            var font = await _fontLibrary.InstallCatalogAsync(entry, progress, download);
            await RefreshManagedFontsAsync(token);
            // Restoring a synced preference may replace the fallback while the book is open.
            if (reader && !token.IsCancellationRequested
                && (string.Equals(_readerBaseLayout.FontFamily, font.CssFamily, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(_readerBaseLayout.LatinFontFamily, font.CssFamily, StringComparison.OrdinalIgnoreCase)))
                ScheduleReaderLayoutApply(_readerBaseLayout, immediate: true);
        }

        async Task RemoveAsync(ReaderFontCatalogEntry entry)
        {
            await _fontLibrary.RemoveAsync(entry.Id, token);
            await RefreshManagedFontsAsync(token);
            await ApplyCatalogFontAsync(reader, ReaderFontDefaults.CatalogFamilyPrefix + entry.Id, remove: true, token);
        }
    }

    private async Task ApplyCatalogFontAsync(bool reader, string family, bool remove, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ReaderLayoutSettings Change(ReaderLayoutSettings layout) => remove
            ? layout with
            {
                FontFamily = string.Equals(layout.FontFamily, family, StringComparison.OrdinalIgnoreCase)
                    ? ReaderFontDefaults.DefaultFamily : layout.FontFamily,
                LatinFontFamily = string.Equals(layout.LatinFontFamily, family, StringComparison.OrdinalIgnoreCase)
                    ? null : layout.LatinFontFamily
            }
            : layout with { FontFamily = family };

        if (reader)
        {
            var layout = Change(_readerBaseLayout);
            if (layout != _readerBaseLayout) ScheduleReaderLayoutApply(layout, immediate: true);
            return;
        }

        await _appSettingsSaveGate.WaitAsync(token);
        try
        {
            var layout = Change(_appSettings.DefaultReaderLayout);
            if (layout == _appSettings.DefaultReaderLayout) return;
            var settings = _appSettings with { DefaultReaderLayout = layout };
            await _appSettingsStore.SaveAsync(settings, token);
            _appSettings = _appSettings with { DefaultReaderLayout = layout };
        }
        finally { _appSettingsSaveGate.Release(); }
    }
}
