using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Libzora.ApplicationServices;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile.Views.Sheets;

namespace Libzora.Mobile.Views;

/// <summary>
/// TOC, typography, theme and settings.
/// </summary>
public partial class ReaderPage
{
    private async Task CopyAsync(string text)
    {
        ClearSelection();
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(text);
        _shell.ShowToast(UiText.Get("已复制"));
    }

    private void OnSliderPressed(object? sender, PointerPressedEventArgs e) => _sliderActive = true;

    private void OnSliderValueChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_sliderActive) PercentText.Text = $"{e.NewValue:0}%";
    }

    private void OnSliderReleased(object? sender, PointerReleasedEventArgs e)
    {
        // The slider applies the final thumb position after this tunnel handler.
        Dispatcher.UIThread.Post(() =>
        {
            _sliderActive = false;
            _ = SeekAsync(ProgressSlider.Value);
        });
    }

    // Thumbnails and the final seek must agree, even before pagination has completed.
    private (int Chapter, double Ratio) ResolveSeekTarget(double percent)
    {
        if (_epubDocument is not { } document || !double.IsFinite(percent)) return (-1, 0);
        percent = Math.Clamp(percent, 0, 100);
        if (_bookPageCounts.Length == document.Chapters.Count)
            return UsesContinuousChapterScroll
                ? ReaderBookProgressPolicy.MapScrollPercentToChapterTarget(_bookPageCounts, percent)
                : ReaderBookProgressPolicy.MapPercentToChapterTarget(_bookPageCounts, percent);

        // Before exact counts are available, use reading chapters only. In particular,
        // 100% must land on the final content chapter rather than a notes container.
        var reading = new List<int>(document.Chapters.Count);
        for (var index = 0; index < document.Chapters.Count; index++)
            if (!IsAuxiliaryChapter(index)) reading.Add(index);
        if (reading.Count == 0) return (-1, 0);
        var position = percent / 100 * reading.Count;
        var ordinal = Math.Clamp((int)position, 0, reading.Count - 1);
        return (reading[ordinal], Math.Clamp(position - ordinal, 0, 1));
    }

    private async Task SeekAsync(double percent)
    {
        BeginReaderNavigation();
        ClearFootnoteNavigation();
        ClearActiveSyncedMarker();
        _tts?.NotifyManualNavigation();
        PauseSpeechForManualNavigation();
        try
        {
            if (_isPdf)
            {
                await GoToPdfPageAsync((int)Math.Round(percent / 100 * _pdfPageCount));
                ScheduleSpeechRestartAfterNavigation();
                return;
            }

            if (_readerHost is not NativeReaderHost host || _epubDocument is null) return;
            EnsureBookPageCountsScheduled(_epubDocument);
            var (chapter, chapterRatio) = ResolveSeekTarget(percent);
            if (chapter < 0 || chapter >= _epubDocument.Chapters.Count) return;
            if (chapter != _chapterIndex)
                await GoToChapterAsync(host, chapter, fromEnd: false, chapter - _chapterIndex);
            // A different chapter starts at page zero, which is exact even in
            // a partially composed layout. Larger ratios need the full page
            // table, but only for the destination chapter: completing the
            // chapter being left first would double the wait.
            if (!host.IsLayoutComplete && chapterRatio > 0)
                await EnsureLayoutCompleteAsync();
            host.SeekToRatio(chapterRatio);
            UpdateEpubLabels();
            _ = SaveProgressSoonAsync(force: true);
            ScheduleSpeechRestartAfterNavigation();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _shell.ShowToast(UiText.Localize(exception.Message));
        }
        finally
        {
            ResumePendingSpeechRestartIfIdle();
        }
    }

    private void OnBackClick(object? sender, RoutedEventArgs e) => _shell.GoBack();

    private void OnTocClick(object? sender, RoutedEventArgs e) => ShowToc();

    public void ShowToc()
    {
        HideSelectionBar();
        var selected = CurrentTocIndex();
        var items = _tocEntries
            .Select((entry, index) => new ChoiceItem(entry.DisplayTitle, null, index == selected, entry.Level, entry))
            .ToList();
        _shell.ShowSheet(_book.Title, new ChoiceSheet(items, choice =>
        {
            if (choice.Tag is TocEntry entry) _ = JumpToAsync(entry);
        }), ThemeScope.RequestedThemeVariant);
    }

    /// <summary>
    /// The entry for the current chapter or PDF page. Several entries often
    /// share one spine file, so the visible anchor decides between them;
    /// pages without their own entry, such as illustrations, belong to the
    /// nearest preceding entry.
    /// </summary>
    private int CurrentTocIndex()
    {
        var current = _isPdf ? _pdfPage - 1 : _chapterIndex;
        if (_isPdf && _hasPdfOutline && _readerHost is NativePdfReaderHost pdf)
        {
            var visible = pdf.NavigationTop + 0.005;
            var index = _tocEntries.FindLastIndex(entry => entry.ChapterIndex < current
                || entry.ChapterIndex == current && (entry.PdfTop ?? 0) <= visible);
            if (index >= 0) return index;
        }
        if (!_isPdf
            && _readerHost is NativeReaderHost host
            && host.GetCurrentNavigationFragment() is { Length: > 0 } fragment)
        {
            for (var index = 0; index < _tocEntries.Count; index++)
            {
                var entry = _tocEntries[index];
                if (entry.ChapterIndex != current) continue;
                if (string.Equals(entry.NavigationFragment, fragment, StringComparison.Ordinal))
                    return index;
            }
        }
        var selected = _tocEntries.FindIndex(entry => entry.ChapterIndex == current);
        return selected >= 0 ? selected : _tocEntries.FindLastIndex(entry => entry.ChapterIndex < current);
    }

    private static string DecodeTocFragment(string fragment)
    {
        var value = fragment.Trim().TrimStart('#');
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }

    private async void OnPreviousClick(object? sender, RoutedEventArgs e) => await MoveChapterAsync(-1);

    private async void OnNextClick(object? sender, RoutedEventArgs e) => await MoveChapterAsync(1);

    private void OnTypographyClick(object? sender, RoutedEventArgs e) => ShowTypography();

    public void ShowTypography()
    {
        HideSelectionBar();
        _shell.ShowSheet(_isPdf ? UiText.Get("显示") : UiText.Get("排版"), new ReaderSettingsSheet(_shell.Preferences, !_isPdf, OnReaderSettingsChanged),
            ThemeScope.RequestedThemeVariant);
    }

    private bool IsMangaMode => !_isPdf && _shell.Preferences.Current.MangaMode;
    private bool IsMangaVerticalScroll => IsMangaMode && _shell.Preferences.Current.MangaDirection == (int)MobileMangaDirection.VerticalScroll;
    private bool IsEpubScrollMode => !_isPdf && !IsMangaMode && _layout.FlowMode == 0;
    private bool IsContinuousVerticalScroll => IsMangaVerticalScroll || IsEpubScrollMode;
    private bool UsesContinuousChapterScroll => IsEpubScrollMode || (_usesNativeFrontend && IsMangaVerticalScroll);
    private bool IsMangaZoomed => IsMangaMode && _readerHost is NativeReaderHost manga && manga.MangaZoom > 1.01;
    private bool IsMangaPannable => IsMangaVerticalScroll || IsMangaMode && _readerHost is NativeReaderHost { CanPanManga: true };
    private bool IsRightToLeftPaging => (!_isPdf && _shell.Preferences.Current.MangaMode && _shell.Preferences.Current.MangaDirection == (int)MobileMangaDirection.RightToLeft)
        || (_layout.VerticalWriting && !_isPdf);
    private bool IsMangaBlackCanvas => IsMangaMode && _shell.Preferences.Current.MangaBlackBackground;

    private ReaderTheme CurrentTheme => (IsMangaBlackCanvas || IsPowerSavingActive)
        ? ReaderTheme.Ink
        : OperatingSystem.IsIOS() && (IsMangaMode || _isPdf)
            ? (DarkReaderAppearance ? ReaderTheme.Ink : ReaderTheme.Classic)
            : _shell.Preferences.Current.ResolveReaderTheme(DarkReaderAppearance);

    private bool DarkReaderAppearance => _nativeAppAppearanceDark ?? (_shell.ActualThemeVariant == ThemeVariant.Dark);

    public bool IsPowerSavingActive => _shell.Preferences.Current.ResolvePowerSaving(
        _shell.Services.IsSystemLowPowerMode?.Invoke() == true);

    private bool _powerSavingApplied;
    private bool _powerSavingActive;

    /// <summary>
    /// Single transition point for power saving. The host flag is mirrored on
    /// every refresh because the host can be rebuilt while the resolved state
    /// stays the same; the background work is only touched when the state
    /// actually changes, so unrelated appearance refreshes cannot pause or
    /// restart it.
    /// </summary>
    private void ApplyPowerSavingState()
    {
        var powerSaving = IsPowerSavingActive;
        if (_readerHost is NativeReaderHost epub) epub.SetPowerSavingMode(powerSaving);
        else if (_readerHost is NativePdfReaderHost pdf) pdf.SetPowerSavingMode(powerSaving);

        if (_powerSavingApplied && _powerSavingActive == powerSaving) return;
        var wasPowerSaving = _powerSavingApplied && _powerSavingActive;
        _powerSavingApplied = true;
        _powerSavingActive = powerSaving;
        if (powerSaving)
        {
            // Stop the two background jobs that can keep the CPU and radios
            // awake; both are restarted from the exit path below.
            _bookPageCountCancellation?.Cancel();
            StopReadingStatsTimer();
            return;
        }
        if (!wasPowerSaving) return;
        ResumeReadingStatsTimer();
        ResumeBookPageCountsAfterPowerSaving();
    }

    public void RefreshPowerSavingState()
    {
        if (_disposed) return;
        RefreshReaderAppearance();
    }

    private double PdfZoom => _shell.Preferences.Current.GetEffectivePdfZoom(_bookFile?.Id);

    private bool IsPdfZoomed => _isPdf && PdfZoom > 1.01;

    private bool IsPdfContinuous => _isPdf && _shell.Preferences.Current.PdfDisplayMode == 1;

    private bool IsPdfPannable => _isPdf && (IsPdfZoomed || IsPdfContinuous || _shell.Preferences.Current.PdfFitMode == 1);

    private PdfReaderDisplayMode DesiredPdfDisplayMode => _shell.Preferences.Current.PdfDisplayMode switch
    {
        1 => PdfReaderDisplayMode.Continuous,
        2 when !_usesNativeFrontend || _nativeViewportHint is not { Width: > 0 and < 520 } => PdfReaderDisplayMode.TwoPage,
        _ => PdfReaderDisplayMode.SinglePage,
    };

    private PdfReaderFitMode DesiredPdfFitMode => _shell.Preferences.Current.PdfFitMode == 1
        ? PdfReaderFitMode.Width
        : PdfReaderFitMode.Page;

    /// <summary>A zoomed or continuous page needs finger panning instead of swipe page turns.</summary>
    private async Task ApplyPdfZoomAsync(NativePdfReaderHost host, bool preserveZoomAnchor = false)
    {
        var desiredDisplay = DesiredPdfDisplayMode;
        if (host.DisplayMode != desiredDisplay)
        {
            await host.SetDisplayModeAsync(desiredDisplay);
        }

        var desiredAutoCrop = _shell.Preferences.Current.PdfAutoCrop;
        if (host.AutoCropMargins != desiredAutoCrop)
        {
            await host.SetAutoCropMarginsAsync(desiredAutoCrop);
        }

        var desiredFit = DesiredPdfFitMode;
        var targetZoom = PdfZoom;
        if (host.FitMode != desiredFit)
        {
            await host.SetFitModeAsync(desiredFit);
        }

        host.SetHandToolMode(IsPdfPannable);
        if (targetZoom > 1.01)
        {
            if (!preserveZoomAnchor && Math.Abs(host.Zoom - targetZoom) > 0.01)
            {
                await host.SetZoomAsync(targetZoom);
            }
        }
        else if (Math.Abs(host.Zoom - 1) > 0.01)
        {
            await host.SetFitModeAsync(desiredFit);
        }
    }

    private void ApplyTheme()
    {
        var dark = CurrentTheme == ReaderTheme.Ink;
        var paper = (IsMangaBlackCanvas || IsPowerSavingActive)
            ? Colors.Black
            : ReaderPalette.For(CurrentTheme, IsPowerSavingActive).Page;
        ThemeScope.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        Surface.Background = new SolidColorBrush(paper);
        _shell.SetPaperSystemBars(paper, dark);
    }

    private void OnAppThemeVariantChanged(object? sender, EventArgs e)
    {
        if (!_usesNativeFrontend && !_disposed) RefreshReaderAppearance();
    }

    private void RefreshReaderAppearance()
    {
        ClearFootnoteTablePreviewCache();
        (_readerHost as NativeReaderHost)?.SetCacheMode(_shell.Preferences.Current.ReaderCacheMode);
        ApplyPowerSavingState();
        ApplyTheme();
        ReaderFooter.IsVisible = !_usesNativeFrontend
            && _shell.Preferences.Current.ReaderProgressDisplay != MobileReaderProgressDisplay.Off;
        (_readerHost as IReaderAppearanceHost)?.SetAppearance(new ReaderAppearanceSettings { Theme = CurrentTheme });
        // Preserve the sheet's scroll position while the page updates live.
        _shell.SetSheetTheme(ThemeScope.RequestedThemeVariant);
    }

    private void UpdateReaderLayout(ReaderLayoutSettings layout)
    {
        // These display-only changes do not alter pagination. Keep exact counts (or
        // their pending worker) rather than falling back to byte estimates after a pinch.
        if (layout.MangaMode && _bookPageCountLayout == _layout && layout == (_layout with
            {
                MangaZoom = layout.MangaZoom, MangaFitMode = layout.MangaFitMode,
                MangaContrast = layout.MangaContrast, MangaSharpness = layout.MangaSharpness,
                MangaAutoScrollSpeed = layout.MangaAutoScrollSpeed
            }))
            _bookPageCountLayout = layout;
        _layout = layout;
    }

    private void OnMangaZoomChanged(double zoom)
    {
        // Do not serialize the entire preference file on each pinch frame. The release
        // and cancellation paths explicitly commit the final anchored zoom instead.
        if (_disposed || !_ready || _pinching || !_mangaSettingsInitialized || !IsMangaMode
            || _bookFile is null || !double.IsFinite(zoom)) return;
        zoom = Math.Clamp(zoom, 1, 4);
        // The host already applied the gesture. Reconfiguring it would reset the anchor.
        if (_layout.MangaZoom != zoom) UpdateReaderLayout(_layout with { MangaZoom = zoom });
        if (_shell.Preferences.Current.MangaZoom == zoom) return;
        _shell.Preferences.Update(value => value.WithMangaSettings(_bookFile.Id,
            value.GetMangaSettings() with { Zoom = zoom }));
    }

    private async void OnReaderSettingsChanged() => await ApplyReaderSettingsAsync();

    // iOS calls this before its atomic preferences write; non-native settings also
    // pass through here when applied, without a second write for an unchanged entry.
    public MobilePreferences RememberActiveMangaPreferences(MobilePreferences current)
    {
        if (_disposed || !_mangaSettingsInitialized || _isPdf || _bookFile is null) return current;
        var active = current.GetMangaSettings();
        // A prose edit is not a manual opt-out, but disabling an enabled book is.
        var hasRecord = current.TryGetMangaSettings(_bookFile.Id, out var stored);
        if (hasRecord ? stored == active : !active.Enabled) return current;
        return current.WithMangaSettings(_bookFile.Id, active);
    }

    private long _readerSettingsRevision;

    private async Task ApplyReaderSettingsAsync(bool allowConcurrentTypography = false)
    {
        if (_disposed) return;
        var current = _shell.Preferences.Current;
        var remembered = RememberActiveMangaPreferences(current);
        if (!ReferenceEquals(remembered, current)) _shell.Preferences.Update(_ => remembered);

        RefreshReaderAppearance();
        if (_readerHost is NativePdfReaderHost pdf)
        {
            // Keep per-book zoom synced if user picked a preset in Display Settings.
            if (Math.Abs(pdf.Zoom - _shell.Preferences.Current.PdfZoom) > 0.01 && _bookFile is not null)
            {
                _shell.Preferences.Update(value => value.WithPdfZoom(_bookFile.Id, value.PdfZoom));
            }
            await ApplyPdfZoomAsync(pdf);
        }

        var layout = ViewportLayout();
        if (layout == _layout)
        {
            RefreshPositionLabels();
            return;
        }
        var typographyOnly = _usesNativeFrontend && _ready && _readerHost is NativeReaderHost
            && !layout.MangaMode && layout == (_layout with { FontScale = layout.FontScale, LineHeight = layout.LineHeight });
        UpdateReaderLayout(layout);
        var revision = ++_readerSettingsRevision;
        if (_readerHost is not IReaderConfiguredHost configured)
        {
            RefreshPositionLabels();
            return;
        }
        var applying = ApplyReaderLayoutAsync(configured, layout, typographyOnly, revision, _readerNavigationGeneration);
        // Swift serializes preference writes. Acknowledge a size/spacing edit once
        // dispatched so the next tap can supersede the host's composition worker.
        if (!allowConcurrentTypography || !typographyOnly) await applying;
    }

    private async Task ApplyReaderLayoutAsync(IReaderConfiguredHost configured, ReaderLayoutSettings layout,
        bool typographyOnly, long revision, long navigation)
    {
        bool Current() => !_disposed && revision == _readerSettingsRevision && navigation == _readerNavigationGeneration
            && ReferenceEquals(configured, _readerHost);
        try
        {
            if (typographyOnly && configured is NativeReaderHost prose)
            {
                await prose.ConfigureTypographyAsync(layout);
            }
            else
            {
                if (configured is NativeReaderHost epubHost) SyncScrollNextChapterPath(epubHost, _chapterIndex);
                await configured.Configure(layout, _epubPosition, fragment: null,
                    restoreFromProgress: false, showVerticalDebugBoxes: false);
            }
            if (!Current()) return;
            UpdateEpubLabels();
            _tts?.NotifyLayoutChanged();
        }
        catch (Exception exception)
        {
            if (Current()) _shell.ShowToast(UiText.Localize(exception.Message));
        }
    }

    private ReaderBookmark? FindCurrentBookmark()
    {
        var chapter = _isPdf ? _pdfPage - 1 : _chapterIndex;
        var position = _isPdf ? 0 : (int)Math.Clamp(_epubPosition, 0, int.MaxValue);
        return _bookmarks.Find(mark => mark.ChapterIndex == chapter && mark.ScrollPosition == position);
    }

    private async void OnBookmarkClick(object? sender, RoutedEventArgs e) => await ToggleBookmarkAsync();

    private bool _bookmarkBusy;

    public async Task ToggleBookmarkAsync()
    {
        // A second tap while the first save runs would add the same mark twice.
        if (_bookmarkBusy || !_ready) return;
        using var operation = MobileDataCoordinator.TryBeginOperation();
        if (operation is null || _bookFile is null) return;
        _bookmarkBusy = true;
        try
        {
            if (FindCurrentBookmark() is { } existing)
            {
                await _modules.Reader.Data.DeleteBookmarkAsync(existing.Id, _lifetime.Token);
                _bookmarks.Remove(existing);
                BookmarkIcon.Filled = false;
                NotifyNativeState();
                _shell.ShowToast(UiText.Get("已移除书签"));
                return;
            }

            var title = _isPdf
                ? UiText.Get("第 {0} 页", _pdfPage)
                : _epubDocument?.ChapterTitles.ElementAtOrDefault(_chapterIndex) ?? UiText.Get("当前章节");
            var bookmark = new ReaderBookmark
            {
                BookId = _book.Id,
                BookFileId = _bookFile.Id,
                ChapterPath = _isPdf ? $"{PdfPageChapterPrefix}{_pdfPage}" : ChapterPathAt(_chapterIndex),
                ChapterIndex = _isPdf ? _pdfPage - 1 : _chapterIndex,
                ScrollPosition = _isPdf ? 0 : (int)Math.Clamp(_epubPosition, 0, int.MaxValue),
                FlowMode = _isPdf ? 1 : _layout.FlowMode,
                Title = title,
                Quote = CurrentPageQuote() ?? UiText.Get("进度 {0:0}%", _overallProgress * 100)
            };
            await _modules.Reader.Data.SaveBookmarkAsync(bookmark, _lifetime.Token);
            _bookmarks.Add(bookmark);
            BookmarkIcon.Filled = true;
            NotifyNativeState();
            _shell.ShowToast(UiText.Get("已添加书签"));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _shell.ShowToast(UiText.Localize(exception.Message));
        }        finally
        {
            _bookmarkBusy = false;
        }
    }
}
