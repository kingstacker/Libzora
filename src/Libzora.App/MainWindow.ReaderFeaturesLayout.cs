using System.Net;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Layout;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Libzora;

/// <summary>
/// Progress slider and reader layout settings panel.
/// </summary>
public partial class MainWindow
{
    private void ReaderProgressSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_readerProgressSliderUpdating || !IsInitialized) return;
        if (_readerSliderDragging || _readerSliderPreviewVisible)
            UpdateReaderSliderPreview(GetReaderProgressThumb());
        if (IsReaderMangaMode && _readerSliderDragging)
        {
            _mangaDragMoved = true;
            return;
        }
        _ = ObserveReaderTaskAsync(NavigateReaderProgressAsync(e.NewValue));
    }

    // The footer thumb and compact TOC share the same in-app chapter preview;
    // binding hover directly to Thumb keeps the track itself passive.
    private bool _readerSliderDragging;
    private bool _readerSliderPreviewVisible;
    private Thumb? _readerProgressHoverThumb;

    private void ReaderProgressSlider_Loaded(object? sender, RoutedEventArgs e)
    {
        Dispatcher.UIThread.Post(AttachReaderProgressThumbHover, DispatcherPriority.Background);
    }

    private void AttachReaderProgressThumbHover()
    {
        var thumb = GetReaderProgressThumb();
        if (thumb is null || ReferenceEquals(thumb, _readerProgressHoverThumb)) return;
        if (_readerProgressHoverThumb is not null)
        {
            _readerProgressHoverThumb.PointerEntered -= ReaderProgressThumb_PointerEntered;
            _readerProgressHoverThumb.PointerExited -= ReaderProgressThumb_PointerExited;
        }

        _readerProgressHoverThumb = thumb;
        thumb.PointerEntered += ReaderProgressThumb_PointerEntered;
        thumb.PointerExited += ReaderProgressThumb_PointerExited;
    }

    private void ReaderProgressThumb_PointerEntered(object? sender, PointerEventArgs e)
    {
        UpdateReaderSliderPreview(sender as Thumb);
    }

    private void ReaderProgressThumb_PointerExited(object? sender, PointerEventArgs e)
    {
        if (!_readerSliderDragging) CloseReaderSliderPreview();
    }

    private void ReaderProgressSlider_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(ReaderProgressSlider).Properties.IsLeftButtonPressed)
        {
            _readerAutoScrollHost?.SetAutoScroll(false);
            if (IsReaderMangaMode)
            {
                _mangaDragCounts = GetMangaProgressCounts().ToArray();
                _mangaDragDocument = _readerDocument;
                _mangaDragMoved = false;
            }
            _readerSliderDragging = true;
            UpdateReaderSliderPreview(GetReaderProgressThumb());
        }
    }

    private void ReaderProgressSlider_PointerMoved(object? sender, PointerEventArgs e)
    {
        var thumb = GetReaderProgressThumb();
        if (_readerSliderDragging || IsPointerOverReaderProgressThumb(e, thumb))
        {
            UpdateReaderSliderPreview(thumb);
            return;
        }

        CloseReaderSliderPreview();
    }

    private void ReaderProgressSlider_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _readerSliderDragging = false;
        if (_mangaDragCounts is not null)
        {
            if (_mangaDragMoved && IsReaderMangaMode)
                _ = ObserveReaderTaskAsync(NavigateMangaProgressAsync(ReaderProgressSlider.Value));
            _mangaDragCounts = null;
            _mangaDragDocument = null;
            _mangaDragMoved = false;
            CloseReaderSliderPreview();
            return;
        }
        var thumb = GetReaderProgressThumb();
        if (IsPointerOverReaderProgressThumb(e, thumb))
            UpdateReaderSliderPreview(thumb);
        else
            CloseReaderSliderPreview();
    }

    private void ReaderProgressSlider_PointerExited(object? sender, PointerEventArgs e)
    {
        if (!_readerSliderDragging) CloseReaderSliderPreview();
    }

    private Thumb? GetReaderProgressThumb() =>
        ReaderProgressSlider is null
            ? null
            : FindDescendants<Thumb>(ReaderProgressSlider).FirstOrDefault();

    private static bool IsPointerOverReaderProgressThumb(PointerEventArgs e, Thumb? thumb)
    {
        if (thumb is null || thumb.Bounds.Width <= 0 || thumb.Bounds.Height <= 0) return false;
        var point = e.GetPosition(thumb);
        return point.X >= 0
            && point.X <= thumb.Bounds.Width
            && point.Y >= 0
            && point.Y <= thumb.Bounds.Height;
    }

    private void UpdateReaderSliderPreview(Thumb? thumb)
    {
        if (ReaderProgressSlider is null) return;
        thumb ??= GetReaderProgressThumb();
        if (thumb is null) return;
        _readerSliderPreviewVisible = true;
        if (IsReaderMangaMode)
        {
            ShowMangaProgressPreview(thumb);
            return;
        }
        var index = _readerIsPdf
            ? Math.Clamp((int)Math.Round(ReaderProgressSlider.Value), 1, Math.Max(1, _readerPdfPages.Count)) - 1
            : Math.Clamp((int)Math.Round(ReaderProgressSlider.Value) - 1, 0, Math.Max(0, _readerTocItems.Count - 1));
        ShowReaderChapterPreview(thumb, index, placeAbove: true);
    }

    private void CloseReaderSliderPreview()
    {
        _readerSliderPreviewVisible = false;
        if (_mangaPreviewKey is not null) HideReaderCompactHoverLabel();
        if (ReaderTocCompactPanel is not null && ReaderTocCompactPanel.IsVisible)
            UpdateReaderCompactMarkerWave();
        else
            HideReaderCompactHoverLabel();
    }

    // EPUB uses the visible TOC sequence so fragment subchapters are reachable;
    // PDF remains page-granular.
    private async Task NavigateReaderProgressAsync(double value)
    {
        if (IsReaderMangaMode)
        {
            await NavigateMangaProgressAsync(value);
            return;
        }
        if (_readerIsPdf)
        {
            var page = Math.Clamp((int)Math.Round(value), 1, Math.Max(1, _readerPdfPages.Count));
            await NavigatePdfPageAsync(page, ReaderToken);
            return;
        }
        if (_readerTocItems.Count == 0) return;
        var tocIndex = Math.Clamp((int)Math.Round(value) - 1, 0, _readerTocItems.Count - 1);
        if (tocIndex == GetCurrentReaderTocIndex()) return;
        await NavigateToReaderItemAsync(
            _readerTocItems[tocIndex],
            ReaderToken,
            ReaderNavigationIntent.Toc,
            transitionDirection: tocIndex < GetCurrentReaderTocIndex() ? -1 : 1);
    }

    private void ReaderLayoutSettingsButton_Click(object? sender, RoutedEventArgs e)
    {
        SyncReaderAppearanceControls();
        SyncReaderBookScopeControls();
        ReaderVerticalWritingCheck.Content = OperatingSystem.IsLinux()
            ? T("竖排排版（自绘单页）")
            : T("竖排排版（仅支持单页）");
        SyncReaderLayoutControls(_readerBaseLayout);
        ReaderLayoutSettingsPopup.PlacementTarget = ReaderRoot;
        ReaderLayoutSettingsPopup.Placement = PlacementMode.AnchorAndGravity;
        ReaderLayoutSettingsPopup.PlacementAnchor = PopupAnchor.TopLeft;
        ReaderLayoutSettingsPopup.PlacementGravity = PopupGravity.BottomRight;
        ReaderLayoutSettingsPopup.HorizontalOffset = 0;
        ReaderLayoutSettingsPopup.VerticalOffset = 0;
        ReaderLayoutSettingsOverlay.Margin = new Thickness(0);
        UpdateReaderSettingsPopupSize();
        ReaderAdvancedTypographyExpander.IsExpanded = false;
        ReaderSettingsScroll.Offset = default;
        ReaderLayoutSettingsPopup.IsOpen = true;
    }

    private void SyncReaderLayoutControls(ReaderLayoutSettings baseLayout)
    {
        _suppressReaderLayoutChange = true;
        try
        {
            PopulateReaderFontOptions(baseLayout.FontFamily, baseLayout.LatinFontFamily);
            ReaderFontScaleSlider.Value = baseLayout.FontScale;
            ReaderLineHeightSlider.Value = baseLayout.LineHeight;
            ReaderMaxWidthSlider.Value = baseLayout.MaxWidth;
            ReaderBodyPaddingSlider.Value = baseLayout.BodyPadding;
            ReaderProseAutoScrollSpeedSlider.Value = Math.Clamp(baseLayout.AutoScrollSpeed, 10, 200);
            ReaderProseAutoScrollPanel.IsEnabled = !baseLayout.VerticalWriting;
            ReaderProseAutoScrollPanel.Opacity = baseLayout.VerticalWriting ? 0.5 : 1;
            ReaderTypographySmartOption.IsChecked = baseLayout.TypographyMode == ReaderTypographyMode.Smart;
            ReaderTypographyOriginalOption.IsChecked = baseLayout.TypographyMode == ReaderTypographyMode.Original;
            ReaderTypographyCleanOption.IsChecked = baseLayout.TypographyMode == ReaderTypographyMode.Clean;
            UpdateReaderTypographyControls(baseLayout.TypographyMode);
            SelectReaderParagraphSpacing(baseLayout.ParagraphSpacing);
            SelectReaderTextAlignment(baseLayout.AlignLeft);
            ReaderVerticalWritingCheck.IsChecked = baseLayout.VerticalWriting;
            ReaderParagraphIndentCheck.IsChecked = baseLayout.ParagraphIndent;
            ReaderHyphenationCheck.IsChecked = baseLayout.HyphenateEnglish;
            ReaderCjkLatinSpacingCheck.IsChecked = baseLayout.CjkLatinSpacing;
            ReaderAvoidWidowsCheck.IsChecked = baseLayout.AvoidWidowsAndOrphans;
            SelectReaderFontFamily(baseLayout.FontFamily);
            SelectReaderLatinFontFamily(baseLayout.LatinFontFamily);
            SyncReaderFlowMenu();
            SyncReaderAnimationMenu();
        }
        finally
        {
            _suppressReaderLayoutChange = false;
        }
        UpdateReaderLayoutSliderLabels();
    }

    private void UpdateReaderTypographyControls(ReaderTypographyMode mode)
    {
        var enabled = mode != ReaderTypographyMode.Original;
        ReaderParagraphSpacingPanel.IsEnabled = ReaderTextAlignmentPanel.IsEnabled = enabled;
        ReaderParagraphSpacingPanel.Opacity = ReaderTextAlignmentPanel.Opacity = enabled ? 1 : 0.5;
        ReaderParagraphIndentCheck.IsEnabled = enabled;
    }

    private void ReaderAdvancedTypographyExpander_Collapsed(object? sender, RoutedEventArgs e)
    {
        if (sender is not Expander expander || !ReferenceEquals(sender, e.Source)
            || !ReaderLayoutSettingsPopup.IsOpen) return;
        // Disabling the collapsing content may already have cleared focus by
        // the time Collapsed fires. Restore it without stealing valid focus
        // from another part of the popup.
        var focused = TopLevel.GetTopLevel(expander)?.FocusManager?.GetFocusedElement() as Control;
        if (focused is null || ReferenceEquals(focused, ReaderAdvancedTypographyPanel)
            || focused.GetVisualAncestors().Contains(ReaderAdvancedTypographyPanel))
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReaderLayoutSettingsPopup.IsOpen || expander.IsExpanded) return;
                var current = TopLevel.GetTopLevel(expander)?.FocusManager?.GetFocusedElement() as Control;
                if (current is not null && !current.GetVisualAncestors().Contains(ReaderAdvancedTypographyPanel)) return;
                expander.GetVisualDescendants().OfType<ToggleButton>()
                    .FirstOrDefault(control => control.Name == "PART_HeaderSite")?.Focus();
            }, DispatcherPriority.Loaded);
    }

    // ValueChanged / SelectionChanged can fire while XAML is still being
    // parsed (slider Minimum/Maximum/Value assignment clamps the value and
    // raises the event before sibling controls exist). Guard every layout
    // event handler so a partially-initialized panel can never be touched.
    private bool AreReaderLayoutControlsReady() =>
        ReaderTypographySmartOption is not null
        && ReaderTypographyOriginalOption is not null
        && ReaderTypographyCleanOption is not null
        && ReaderParagraphSpacingPanel is not null
        && ReaderTextAlignmentPanel is not null
        && ReaderFontScaleSlider is not null
        && ReaderLineHeightSlider is not null
        && ReaderMaxWidthSlider is not null
        && ReaderBodyPaddingSlider is not null
        && ReaderParagraphSpacingTightOption is not null
        && ReaderParagraphSpacingNormalOption is not null
        && ReaderParagraphSpacingLooseOption is not null
        && ReaderAlignJustifyOption is not null
        && ReaderAlignLeftOption is not null
        && ReaderFontFamilyBox is not null
        && ReaderLatinFontFamilyBox is not null
        && ReaderVerticalWritingCheck is not null
        && ReaderParagraphIndentCheck is not null
        && ReaderHyphenationCheck is not null
        && ReaderCjkLatinSpacingCheck is not null
        && ReaderAvoidWidowsCheck is not null
        && ReaderProseAutoScrollPanel is not null
        && ReaderProseAutoScrollButton is not null
        && ReaderProseAutoScrollSpeedSlider is not null;

    private bool _suppressReaderLayoutChange;
    private CancellationTokenSource? _readerLayoutApplyCancellation;

    private void ReaderLayoutSettingChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressReaderLayoutChange || !AreReaderLayoutControlsReady()) return;
        UpdateReaderLayoutSliderLabels();
        ScheduleReaderLayoutApply(_readerBaseLayout with
        {
            FontScale = ReaderFontScaleSlider.Value,
            LineHeight = ReaderLineHeightSlider.Value,
            MaxWidth = ReaderMaxWidthSlider.Value,
            BodyPadding = ReaderBodyPaddingSlider.Value,
            AutoScrollSpeed = (int)Math.Round(ReaderProseAutoScrollSpeedSlider.Value)
        });
    }

    private void ReaderFontFamilyBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressReaderLayoutChange || !AreReaderLayoutControlsReady()
            || ReaderFontFamilyBox.SelectedItem is not ComboBoxItem { Tag: string family }) return;
        ScheduleReaderLayoutApply(_readerBaseLayout with { FontFamily = family });
    }

    private void ReaderLatinFontFamilyBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressReaderLayoutChange || !AreReaderLayoutControlsReady()
            || ReaderLatinFontFamilyBox.SelectedItem is not ComboBoxItem { Tag: string family }) return;
        ScheduleReaderLayoutApply(_readerBaseLayout with { LatinFontFamily = family });
    }

    private void ReaderTypographyOption_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressReaderLayoutChange || !AreReaderLayoutControlsReady()
            || sender is not RadioButton { IsChecked: true }) return;
        var mode = sender == ReaderTypographyOriginalOption ? ReaderTypographyMode.Original :
            sender == ReaderTypographyCleanOption ? ReaderTypographyMode.Clean : ReaderTypographyMode.Smart;
        UpdateReaderTypographyControls(mode);
        ScheduleReaderLayoutApply(_readerBaseLayout with { TypographyMode = mode });
    }

    private void ReaderParagraphSpacingOption_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressReaderLayoutChange || !AreReaderLayoutControlsReady()
            || sender is not RadioButton { IsChecked: true, Tag: string tag }
            || !double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out var spacing)) return;
        ScheduleReaderLayoutApply(_readerBaseLayout with { ParagraphSpacing = spacing });
    }

    private void ReaderTextAlignmentOption_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressReaderLayoutChange || !AreReaderLayoutControlsReady()
            || sender is not RadioButton { IsChecked: true }) return;
        ScheduleReaderLayoutApply(_readerBaseLayout with { AlignLeft = sender == ReaderAlignLeftOption });
    }

    private void ReaderCjkLatinSpacingCheck_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressReaderLayoutChange || !AreReaderLayoutControlsReady()) return;
        ScheduleReaderLayoutApply(_readerBaseLayout with { CjkLatinSpacing = ReaderCjkLatinSpacingCheck.IsChecked == true });
    }

    private void ReaderVerticalWritingCheck_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressReaderLayoutChange || !AreReaderLayoutControlsReady()) return;
        var vertical = ReaderVerticalWritingCheck.IsChecked == true;
        ReaderProseAutoScrollPanel.IsEnabled = !vertical;
        ReaderProseAutoScrollPanel.Opacity = vertical ? 0.5 : 1;
        ScheduleReaderLayoutApply(_readerBaseLayout with { VerticalWriting = vertical }, immediate: true);
    }

    private void ReaderParagraphIndentCheck_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressReaderLayoutChange || !AreReaderLayoutControlsReady()) return;
        ScheduleReaderLayoutApply(_readerBaseLayout with { ParagraphIndent = ReaderParagraphIndentCheck.IsChecked == true });
    }

    private void ReaderHyphenationCheck_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressReaderLayoutChange || !AreReaderLayoutControlsReady()) return;
        ScheduleReaderLayoutApply(_readerBaseLayout with { HyphenateEnglish = ReaderHyphenationCheck.IsChecked == true });
    }

    private void ReaderAvoidWidowsCheck_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressReaderLayoutChange || !AreReaderLayoutControlsReady()) return;
        ScheduleReaderLayoutApply(_readerBaseLayout with { AvoidWidowsAndOrphans = ReaderAvoidWidowsCheck.IsChecked == true });
    }

    private bool CancelPendingReaderLayoutApply()
    {
        var pending = _readerLayoutApplyCancellation;
        _readerLayoutApplyCancellation = null;
        pending?.Cancel();
        return pending is not null;
    }

    private void ScheduleReaderLayoutApply(ReaderLayoutSettings layout, bool immediate = false)
    {
        if (_readerIsPdf || IsReaderMangaMode) return;
        CancelPendingReaderLayoutApply();
        // Capture preferences now so closing the reader or switching scope within
        // the debounce interval still saves exactly what the user selected.
        _readerBaseLayout = NormalizeReaderLayoutForPlatform(layout);
        _readerLayoutApplyCancellation = CancellationTokenSource.CreateLinkedTokenSource(ReaderToken);
        _ = ApplyReaderLayoutAfterDelayAsync(_readerLayoutApplyCancellation, immediate);
    }

    private async Task ApplyReaderLayoutAfterDelayAsync(CancellationTokenSource pending, bool immediate)
    {
        var token = pending.Token;
        try
        {
            if (!immediate) await Task.Delay(160, token);
            token.ThrowIfCancellationRequested();
            _readerLayout = BuildEffectiveReaderLayout(_readerBaseLayout);
            if (immediate) SyncReaderFlowMenu();
            UpdateReaderZoomLabel();
            await ApplyReaderLayoutToHostsAsync(token);
            token.ThrowIfCancellationRequested();
            await SaveCurrentReaderPreferencesAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (token.IsCancellationRequested) return;
            ReaderAppearanceSaveStatus.Text = T("保存失败：{0}", UiText.Localize(exception.Message));
            ReaderAppearanceSaveStatus.IsVisible = true;
        }
        finally
        {
            if (ReferenceEquals(_readerLayoutApplyCancellation, pending)) _readerLayoutApplyCancellation = null;
            pending.Dispose();
        }
    }

    private void ReaderLayoutSettingsCloseButton_Click(object? sender, RoutedEventArgs e)
        => ReaderLayoutSettingsPopup.IsOpen = false;

    private async void ReaderLayoutResetButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_readerIsPdf) return;
        CancelPendingReaderLayoutApply();

        if (IsReaderMangaMode)
        {
            await ApplyReaderMangaSettingsChangeAsync(new MangaBookSettings
            {
                Enabled = true,
                Direction = _readerDetectedMangaDirection,
                LastPaginatedDirection = _readerDetectedMangaDirection,
                AutoCrop = false,
                BlackBackground = false,
                TwoPageSpread = false
            });
            return;
        }

        if (ReaderUsesBookOverride)
        {
            await SetReaderBookOverrideAsync(false);
            return;
        }

        SetReaderBaseLayout(new ReaderLayoutSettings { ExtensionData = _readerBaseLayout.ExtensionData });
        _readerPageAnimation = ReaderAnimationFade;
        SyncReaderLayoutControls(_readerBaseLayout);
        UpdateReaderZoomLabel();
        await ApplyReaderLayoutToHostsAsync(ReaderToken);
        await SaveCurrentReaderPreferencesAsync(CancellationToken.None);
    }

    private void UpdateReaderLayoutSliderLabels()
    {
        ReaderFontScaleValueText.Text = $"{ReaderFontScaleSlider.Value:0.00}×";
        ReaderLineHeightValueText.Text = ReaderLineHeightSlider.Value.ToString("0.00");
        ReaderMaxWidthValueText.Text = $"{ReaderMaxWidthSlider.Value:0} px";
        ReaderBodyPaddingValueText.Text = $"{ReaderBodyPaddingSlider.Value:0} px";
        ReaderProseAutoScrollSpeedValue.Text = $"{(int)Math.Round(ReaderProseAutoScrollSpeedSlider.Value)}";
    }

    private void SelectReaderFontFamily(string family)
    {
        var item = ReaderFontFamilyBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(candidate => string.Equals(candidate.Tag as string, family, StringComparison.OrdinalIgnoreCase));
        ReaderFontFamilyBox.SelectedItem = item ?? ReaderFontFamilyBox.Items.OfType<ComboBoxItem>().FirstOrDefault();
    }

    private void SelectReaderLatinFontFamily(string? family)
    {
        var target = string.IsNullOrWhiteSpace(family) ? "auto" : family.Trim();
        var item = ReaderLatinFontFamilyBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(candidate => string.Equals(candidate.Tag as string, target, StringComparison.OrdinalIgnoreCase));
        ReaderLatinFontFamilyBox.SelectedItem = item ?? ReaderLatinFontFamilyBox.Items.OfType<ComboBoxItem>().FirstOrDefault();
    }

    private void SelectReaderParagraphSpacing(double spacing)
    {
        ReaderParagraphSpacingTightOption.IsChecked = spacing <= 0.1;
        ReaderParagraphSpacingNormalOption.IsChecked = spacing is > 0.1 and < 0.8;
        ReaderParagraphSpacingLooseOption.IsChecked = spacing >= 0.8;
    }

    private void SelectReaderTextAlignment(bool alignLeft)
    {
        ReaderAlignJustifyOption.IsChecked = !alignLeft;
        ReaderAlignLeftOption.IsChecked = alignLeft;
    }

    private void PopulateReaderFontOptions(string? activeBodyFamily, string? activeLatinFamily)
    {
        if (ReaderFontFamilyBox is not null)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var items = new List<ComboBoxItem>();

            void AddBodyItem(string label, string tag)
            {
                if (string.IsNullOrWhiteSpace(tag) || !seen.Add(tag)) return;
                items.Add(new ComboBoxItem { Content = label, Tag = tag });
            }

            AddBodyItem(T("京华老宋体（默认）"), ReaderFontDefaults.DefaultFamily);
            foreach (var entry in ReaderFontCatalog.Entries)
            {
                var key = ReaderFontDefaults.CatalogFamilyPrefix + entry.Id;
                if (ReaderFontRegistry.IsInstalled(key))
                    AddBodyItem($"{T(entry.DisplayName)} · {T("已下载")}", key);
            }

            AddBodyItem(T("系统默认"), ReaderFontDefaults.SystemDefaultFamily);
            AddBodyItem(T("微软雅黑"), "Microsoft YaHei UI");
            AddBodyItem(T("宋体 (SimSun)"), "SimSun");
            AddBodyItem(T("黑体 (SimHei)"), "SimHei");
            AddBodyItem(T("楷体 (KaiTi)"), "KaiTi");
            AddBodyItem(T("等线 (DengXian)"), "DengXian");
            AddBodyItem(T("思源宋体"), "Source Han Serif SC, Noto Serif CJK SC");

            foreach (var font in ManagedFonts)
            {
                if (!font.CssFamily.StartsWith(ReaderFontDefaults.CatalogFamilyPrefix, StringComparison.OrdinalIgnoreCase)
                    && ReaderFontRegistry.IsInstalled(font.CssFamily))
                {
                    AddBodyItem($"{font.DisplayName} · {T("已导入")}", font.CssFamily);
                }
            }

            foreach (var face in SystemFontCatalog.CjkFonts)
                AddBodyItem($"{T("系统")} · {face.DisplayName}", ReaderFontDefaults.SystemFamilyPrefix + face.Family);

            // A synced book profile may name a catalog font that is absent on this device.
            // Show the normal fallback until installed, never the internal catalog key.
            if (!string.IsNullOrWhiteSpace(activeBodyFamily) && !seen.Contains(activeBodyFamily.Trim())
                && !activeBodyFamily.StartsWith(ReaderFontDefaults.CatalogFamilyPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var trimmed = activeBodyFamily.Trim();
                var display = trimmed.StartsWith(ReaderFontDefaults.SystemFamilyPrefix, StringComparison.OrdinalIgnoreCase)
                    ? trimmed[ReaderFontDefaults.SystemFamilyPrefix.Length..]
                    : trimmed;
                AddBodyItem(display, trimmed);
            }

            ReaderFontFamilyBox.Items.Clear();
            foreach (var item in items) ReaderFontFamilyBox.Items.Add(item);
        }

        if (ReaderLatinFontFamilyBox is not null)
        {
            var seenLatin = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var latinItems = new List<ComboBoxItem>();

            void AddLatinItem(string label, string tag)
            {
                if (string.IsNullOrWhiteSpace(tag) || !seenLatin.Add(tag)) return;
                latinItems.Add(new ComboBoxItem { Content = label, Tag = tag });
            }

            AddLatinItem(T("跟随正文"), "auto");
            foreach (var face in SystemFontCatalog.LatinFonts)
                AddLatinItem(face.DisplayName, ReaderFontDefaults.SystemFamilyPrefix + face.Family);

            foreach (var font in ManagedFonts)
            {
                if (!ReaderFontRegistry.IsInstalled(font.CssFamily)) continue;
                var entry = ReaderFontCatalog.Find(font.Id);
                AddLatinItem(entry is null ? $"{font.DisplayName} · {T("已导入")}" : $"{T(entry.DisplayName)} · {T("已下载")}", font.CssFamily);
            }

            if (!string.IsNullOrWhiteSpace(activeLatinFamily)
                && !string.Equals(activeLatinFamily.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
                && !seenLatin.Contains(activeLatinFamily.Trim())
                && !activeLatinFamily.StartsWith(ReaderFontDefaults.CatalogFamilyPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var trimmed = activeLatinFamily.Trim();
                var display = trimmed.StartsWith(ReaderFontDefaults.SystemFamilyPrefix, StringComparison.OrdinalIgnoreCase)
                    ? trimmed[ReaderFontDefaults.SystemFamilyPrefix.Length..]
                    : trimmed;
                AddLatinItem(display, trimmed);
            }

            ReaderLatinFontFamilyBox.Items.Clear();
            foreach (var item in latinItems) ReaderLatinFontFamilyBox.Items.Add(item);
        }
    }

    private void ReaderZenMinimalTocButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!_readerZenMode) return;
        _readerTocExpanded = false;
        _readerTocMinimal = !_readerTocMinimal;
        ApplyReaderPanelLayout();
        UpdateReaderZenTocToggle();
    }

    private void ReaderExitZenButton_Click(object? sender, RoutedEventArgs e) => ExitReaderZenMode();

    private void ReaderAssistantToggleButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_readerZenMode) return;
        var visible = !ReaderAssistantPanel.IsVisible;
        ReaderAssistantPanel.IsVisible = visible;
        if (visible)
            SetReaderAiPanelWidth(GetReaderAssistantPanelWidth());
        else
            ReaderRoot.ColumnDefinitions[2].Width = new GridLength(0);
        ScheduleLinuxReaderTextFallbackReflow();
        ScheduleReaderRelayout();
    }
}
