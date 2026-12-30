using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

/// <summary>
/// Per-book desktop manga mode detection, settings, and layout/appearance projection.
/// </summary>
public partial class MainWindow
{
    private MangaBookSettings _readerMangaSettings = new();
    private MangaReadingDirection _readerDetectedMangaDirection = MangaReadingDirection.RightToLeft;
    private bool _suppressReaderMangaChange;
    private NativeReaderHost? _readerMangaHost;
    private NativeReaderHost? _readerAutoScrollHost;
    private DispatcherTimer? _readerMangaSliderTimer;

    private bool IsReaderMangaMode => !_readerIsPdf && _readerMangaSettings.Enabled;

    private bool IsReaderMangaVerticalScroll =>
        IsReaderMangaMode && _readerMangaSettings.Direction == MangaReadingDirection.VerticalScroll;

    private bool IsReaderMangaBlackCanvas =>
        IsReaderMangaMode && _readerMangaSettings.BlackBackground;

    private bool IsReaderRightToLeftPaging =>
        !_readerIsPdf
        && ((IsReaderMangaMode && _readerMangaSettings.Direction == MangaReadingDirection.RightToLeft)
            || _readerLayout.VerticalWriting);

    private void InitializeReaderMangaSettings(EpubReaderDocument document)
    {
        _readerMangaSliderTimer?.Stop();
        SetReaderMangaHost(null);
        SetReaderAutoScrollHost(null);
        CancelMangaProgressDrag();
        if (document.Chapters.Count == 0 || _readerBookFile is null)
        {
            _readerMangaSettings = new MangaBookSettings();
            _readerDetectedMangaDirection = MangaReadingDirection.RightToLeft;
            return;
        }

        if (_appSettings.TryGetMangaSettings(_readerBookFile.Id, out var saved))
        {
            _readerDetectedMangaDirection = saved.LastPaginatedDirection ?? MangaReadingDirection.RightToLeft;
            _readerMangaSettings = saved;
            return;
        }

        var detected = EpubMangaDetector.Detect(document);
        var direction = detected.IsLeftToRight
            ? MangaReadingDirection.LeftToRight
            : MangaReadingDirection.RightToLeft;
        _readerDetectedMangaDirection = direction;
        _readerMangaSettings = MangaBookSettings.Normalize(new MangaBookSettings
        {
            Enabled = detected.IsManga,
            Direction = direction,
            LastPaginatedDirection = direction
        });
        if (detected.IsManga)
        {
            _appSettings = AppSettings.Normalize(
                _appSettings.WithMangaSettings(_readerBookFile.Id, _readerMangaSettings));
            ScheduleAppSettingsAutoSave(showSavedStatus: false);
        }
    }

    private void ResetReaderMangaSession()
    {
        _mangaProgressRange = default;
        _readerMangaSettings = new MangaBookSettings();
        _readerDetectedMangaDirection = MangaReadingDirection.RightToLeft;
    }

    internal static ReaderLayoutSettings BuildEffectiveProseLayout(ReaderLayoutSettings normalizedBase)
    {
        var original = normalizedBase.TypographyMode == ReaderTypographyMode.Original;
        return normalizedBase with
        {
            MangaMode = false,
            MangaAutoCrop = false,
            MangaRightToLeft = false,
            ParagraphIndent = original || normalizedBase.ParagraphIndent,
            ParagraphSpacing = original ? 0 : normalizedBase.ParagraphSpacing,
            AlignLeft = !original && normalizedBase.AlignLeft,
            ParagraphSpacingMatchesLineHeight = !original && normalizedBase.ParagraphSpacing <= 0,
            OverridePublisherLineHeight = !original,
            OverridePublisherParagraphSpacing = !original,
            NaturalLatinTypography = !original
        };
    }

    private ReaderLayoutSettings BuildEffectiveReaderLayout(ReaderLayoutSettings baseLayout)
    {
        var normalizedBase = NormalizeReaderLayoutForPlatform(baseLayout);
        if (_readerIsPdf) return normalizedBase with { TypographyMode = ReaderTypographyMode.Smart };
        if (!_readerMangaSettings.Enabled) return BuildEffectiveProseLayout(normalizedBase);

        var verticalScroll = _readerMangaSettings.Direction == MangaReadingDirection.VerticalScroll;
        return normalizedBase with
        {
            FlowMode = verticalScroll ? 0 : 1,
            VerticalWriting = false,
            TwoPageMode = !verticalScroll && _readerMangaSettings.TwoPageSpread,
            BodyPadding = 0,
            BodyBottomPadding = 0,
            MangaMode = true,
            TypographyMode = ReaderTypographyMode.Smart,
            MangaAutoCrop = _readerMangaSettings.AutoCrop,
            MangaRightToLeft = _readerMangaSettings.Direction == MangaReadingDirection.RightToLeft,
            MangaCoverAlone = _readerMangaSettings.CoverAlone,
            MangaSmartSpread = _readerMangaSettings.SmartSpread,
            MangaSpreadOffset = _readerMangaSettings.SpreadOffset,
            MangaFitMode = _readerMangaSettings.FitMode,
            MangaImageGap = _readerMangaSettings.ImageGap,
            MangaContrast = _readerMangaSettings.Contrast,
            MangaSharpness = _readerMangaSettings.Sharpness,
            MangaAutoScrollSpeed = _readerMangaSettings.AutoScrollSpeed,
            MangaZoom = _readerMangaSettings.Zoom
        };
    }

    private void SyncReaderMangaControls()
    {
        if (ReaderMangaSection is null) return;
        _suppressReaderMangaChange = true;
        try
        {
            var isEpub = !_readerIsPdf;
            var mangaEnabled = isEpub && _readerMangaSettings.Enabled;
            var isWebtoon = _readerMangaSettings.Direction == MangaReadingDirection.VerticalScroll;
            ReaderMangaSection.IsVisible = isEpub;
            ReaderMangaModeCheck.IsChecked = mangaEnabled;
            ReaderMangaOptionsPanel.IsVisible = mangaEnabled;
            ReaderMangaSpreadPanel.IsVisible = mangaEnabled && !isWebtoon;
            ReaderTextLayoutPanel.IsVisible = isEpub && !mangaEnabled;

            ReaderMangaRtlOption.IsChecked = _readerMangaSettings.Direction == MangaReadingDirection.RightToLeft;
            ReaderMangaLtrOption.IsChecked = _readerMangaSettings.Direction == MangaReadingDirection.LeftToRight;
            ReaderMangaWebtoonOption.IsChecked = isWebtoon;
            ReaderMangaSinglePageOption.IsChecked = !_readerMangaSettings.TwoPageSpread;
            ReaderMangaTwoPageOption.IsChecked = _readerMangaSettings.TwoPageSpread;
            ReaderMangaSpreadOptions.IsVisible = mangaEnabled && !isWebtoon && _readerMangaSettings.TwoPageSpread;
            ReaderMangaWebtoonPanel.IsVisible = mangaEnabled && isWebtoon;
            ReaderMangaCoverAloneCheck.IsChecked = _readerMangaSettings.CoverAlone;
            ReaderMangaSmartSpreadCheck.IsChecked = _readerMangaSettings.SmartSpread;
            ReaderMangaSpreadOffsetCheck.IsChecked = _readerMangaSettings.SpreadOffset;
            ReaderMangaFitPageOption.IsChecked = _readerMangaSettings.FitMode == 0;
            ReaderMangaFitWidthOption.IsChecked = _readerMangaSettings.FitMode == 1;
            ReaderMangaFitHeightOption.IsChecked = _readerMangaSettings.FitMode == 2;
            ReaderMangaImageGapSlider.Value = _readerMangaSettings.ImageGap;
            ReaderMangaAutoScrollSpeedSlider.Value = _readerMangaSettings.AutoScrollSpeed;
            ReaderMangaContrastSlider.Value = _readerMangaSettings.Contrast;
            ReaderMangaSharpnessSlider.Value = _readerMangaSettings.Sharpness;
            UpdateReaderMangaSliderLabels();
            ReaderMangaAutoCropCheck.IsChecked = _readerMangaSettings.AutoCrop;
            ReaderMangaBlackBgCheck.IsChecked = _readerMangaSettings.BlackBackground;
        }
        finally
        {
            _suppressReaderMangaChange = false;
        }
    }

    private async void ReaderMangaModeCheck_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressReaderMangaChange || _readerIsPdf) return;
        var enabled = ReaderMangaModeCheck.IsChecked == true;
        await ApplyReaderMangaSettingsChangeAsync(_readerMangaSettings with { Enabled = enabled });
        ShowReaderTransientStatus(enabled ? T("已开启漫画模式。") : T("已关闭漫画模式。"));
    }

    private async void ReaderMangaDirectionOption_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressReaderMangaChange || _readerIsPdf
            || sender is not RadioButton { IsChecked: true, Tag: string tag })
            return;

        var direction = tag switch
        {
            "ltr" => MangaReadingDirection.LeftToRight,
            "webtoon" => MangaReadingDirection.VerticalScroll,
            _ => MangaReadingDirection.RightToLeft
        };
        var lastPaginated = direction is MangaReadingDirection.RightToLeft or MangaReadingDirection.LeftToRight
            ? direction
            : _readerMangaSettings.LastPaginatedDirection ?? _readerDetectedMangaDirection;
        var next = _readerMangaSettings with
        {
            Direction = direction,
            LastPaginatedDirection = lastPaginated
        };
        await ApplyReaderMangaSettingsChangeAsync(next);
    }

    private async void ReaderMangaSpreadOption_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressReaderMangaChange || _readerIsPdf
            || sender is not RadioButton { IsChecked: true, Tag: string tag })
            return;

        var twoPage = string.Equals(tag, "double", StringComparison.Ordinal);
        await ApplyReaderMangaSettingsChangeAsync(_readerMangaSettings with { TwoPageSpread = twoPage });
    }

    private async void ReaderMangaAutoCropCheck_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressReaderMangaChange || _readerIsPdf) return;
        var autoCrop = ReaderMangaAutoCropCheck.IsChecked == true;
        await ApplyReaderMangaSettingsChangeAsync(_readerMangaSettings with { AutoCrop = autoCrop });
    }

    private async void ReaderMangaBlackBgCheck_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressReaderMangaChange || _readerIsPdf) return;
        var blackBg = ReaderMangaBlackBgCheck.IsChecked == true;
        await ApplyReaderMangaSettingsChangeAsync(_readerMangaSettings with { BlackBackground = blackBg });
    }

    private async void ReaderMangaSpreadCheck_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (!IsInitialized || _suppressReaderMangaChange || !IsReaderMangaMode) return;
        await ApplyReaderMangaSettingsChangeAsync(_readerMangaSettings with
        {
            CoverAlone = ReaderMangaCoverAloneCheck.IsChecked == true,
            SmartSpread = ReaderMangaSmartSpreadCheck.IsChecked == true,
            SpreadOffset = ReaderMangaSpreadOffsetCheck.IsChecked == true
        });
    }

    private async void ReaderMangaFitOption_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (!IsInitialized || _suppressReaderMangaChange || !IsReaderMangaMode
            || sender is not RadioButton { IsChecked: true, Tag: string tag }
            || !int.TryParse(tag, out var fit)) return;
        await ApplyReaderMangaSettingsChangeAsync(_readerMangaSettings with { FitMode = fit });
    }

    private void UpdateReaderMangaSliderLabels()
    {
        ReaderMangaContrastValue.Text = $"{_readerMangaSettings.Contrast}%";
        ReaderMangaSharpnessValue.Text = $"{_readerMangaSettings.Sharpness}%";
        ReaderMangaImageGapValue.Text = $"{_readerMangaSettings.ImageGap}";
        ReaderMangaAutoScrollSpeedValue.Text = $"{_readerMangaSettings.AutoScrollSpeed}";
    }

    private void ReaderMangaSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (!IsInitialized || _suppressReaderMangaChange || !IsReaderMangaMode) return;
        _readerMangaSettings = MangaBookSettings.Normalize(_readerMangaSettings with
        {
            ImageGap = (int)Math.Round(ReaderMangaImageGapSlider.Value),
            AutoScrollSpeed = (int)Math.Round(ReaderMangaAutoScrollSpeedSlider.Value),
            Contrast = (int)Math.Round(ReaderMangaContrastSlider.Value),
            Sharpness = (int)Math.Round(ReaderMangaSharpnessSlider.Value)
        });
        UpdateReaderMangaSliderLabels();
        RememberMangaPreferences();
        // Coalesce layout and page-count work while the slider is moving.
        if (_readerMangaSliderTimer is null)
        {
            _readerMangaSliderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _readerMangaSliderTimer.Tick += (_, _) =>
            {
                _readerMangaSliderTimer.Stop();
                if (IsReaderMangaMode)
                    _ = ObserveReaderTaskAsync(ApplyReaderMangaSettingsChangeAsync(_readerMangaSettings, persist: false));
            };
        }
        _readerMangaSliderTimer.Stop();
        _readerMangaSliderTimer.Start();
    }

    private void RememberMangaPreferences()
    {
        if (_readerBookFile is null) return;
        _appSettings = _appSettings.WithMangaSettings(_readerBookFile.Id, _readerMangaSettings);
        ScheduleAppSettingsAutoSave(showSavedStatus: false);
    }

    private void SetReaderMangaHost(NativeReaderHost? host)
    {
        if (ReferenceEquals(host, _readerMangaHost)) return;
        if (_readerMangaHost is { } previous)
        {
            previous.MangaZoomChanged -= ReaderMangaZoomChanged;
        }
        _readerMangaHost = host;
        if (host is null) return;
        host.MangaZoomChanged += ReaderMangaZoomChanged;
    }

    private void SetReaderAutoScrollHost(NativeReaderHost? host)
    {
        if (ReferenceEquals(host, _readerAutoScrollHost)) return;
        if (_readerAutoScrollHost is { } previous)
        {
            previous.AutoScrollChanged -= UpdateReaderAutoScrollButtons;
            previous.SetAutoScroll(false);
        }
        _readerAutoScrollHost = host;
        if (host is null) return;
        host.AutoScrollChanged += UpdateReaderAutoScrollButtons;
    }

    private void ReaderMangaZoomChanged(double zoom)
    {
        if (!IsReaderMangaMode || !ReferenceEquals(CurrentReaderHost, _readerMangaHost)
            || !double.IsFinite(zoom) || _readerMangaSettings.Zoom == zoom) return;
        // The host has already applied the gesture. Reconfiguring it here would reset the pan.
        _readerMangaSettings = _readerMangaSettings with { Zoom = Math.Clamp(zoom, 1, 4) };
        _readerLayout = _readerLayout with { MangaZoom = _readerMangaSettings.Zoom };
        RememberMangaPreferences();
        UpdateReaderZoomLabel();
    }

    private void UpdateReaderAutoScrollButtons(bool running)
    {
        var label = running ? T("暂停自动滚动") : T("开始自动滚动");
        if (ReaderMangaAutoScrollButton is not null)
        {
            var mangaRunning = running && IsReaderMangaVerticalScroll;
            var mangaLabel = mangaRunning ? T("暂停自动滚动") : T("开始自动滚动");
            ReaderMangaPlayIcon.IsVisible = !mangaRunning;
            ReaderMangaPauseIcon.IsVisible = mangaRunning;
            if (ReaderMangaAutoScrollLabel is not null) ReaderMangaAutoScrollLabel.Text = mangaLabel;
            ToolTip.SetTip(ReaderMangaAutoScrollButton, mangaLabel);
            AutomationProperties.SetName(ReaderMangaAutoScrollButton, mangaLabel);
        }
        if (ReaderProseAutoScrollButton is not null)
        {
            var proseRunning = running && !_readerIsPdf && !IsReaderMangaMode;
            var proseLabel = proseRunning ? T("暂停自动滚动") : T("开始自动滚动");
            ReaderProsePlayIcon.IsVisible = !proseRunning;
            ReaderProsePauseIcon.IsVisible = proseRunning;
            if (ReaderProseAutoScrollLabel is not null) ReaderProseAutoScrollLabel.Text = proseLabel;
            ToolTip.SetTip(ReaderProseAutoScrollButton, proseLabel);
            AutomationProperties.SetName(ReaderProseAutoScrollButton, proseLabel);
        }
        _ = label;
    }

    private void ReaderMangaAutoScrollButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!IsReaderMangaVerticalScroll || CurrentReaderHost is not NativeReaderHost host) return;
        if (host.MangaZoom > 1.01) host.ResetMangaZoom();
        var start = !host.IsAutoScrolling;
        host.SetAutoScroll(start);
        if (start && ReaderLayoutSettingsPopup is not null) ReaderLayoutSettingsPopup.IsOpen = false;
    }

    private async void ReaderProseAutoScrollButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_readerIsPdf || IsReaderMangaMode || _readerBaseLayout.VerticalWriting) return;
        if (CurrentReaderHost is not NativeReaderHost host) return;
        if (host.IsAutoScrolling)
        {
            host.SetAutoScroll(false);
            return;
        }
        if (_readerBaseLayout.FlowMode != 0)
        {
            CancelPendingReaderLayoutApply();
            SetReaderBaseLayout(_readerBaseLayout with { FlowMode = 0, TwoPageMode = false });
            SyncReaderFlowMenu();
            UpdateReaderZoomLabel();
            await ApplyReaderLayoutToHostsAsync(ReaderToken);
            await SaveCurrentReaderPreferencesAsync(ReaderToken);
            if (_readerIsPdf || IsReaderMangaMode || _readerBaseLayout.VerticalWriting
                || CurrentReaderHost is not NativeReaderHost updatedHost)
                return;
            host = updatedHost;
        }
        host.CanContinueAutoScrollPastEnd = _readerDocument is not null && _readerChapterIndex + 1 < _readerDocument.Chapters.Count;
        SetReaderAutoScrollHost(host);
        host.SetAutoScroll(true);
        if (ReaderLayoutSettingsPopup is not null) ReaderLayoutSettingsPopup.IsOpen = false;
    }

    private async Task ApplyReaderMangaSettingsChangeAsync(MangaBookSettings next, bool persist = true)
    {
        _readerMangaSliderTimer?.Stop();
        if (next.Enabled != IsReaderMangaMode || next.Direction != _readerMangaSettings.Direction)
            CancelMangaProgressDrag();
        if (!IsReaderMangaMode && next.Enabled && CancelPendingReaderLayoutApply())
            await SaveCurrentReaderPreferencesAsync(CancellationToken.None);

        _readerMangaSettings = MangaBookSettings.Normalize(next);
        _readerLayout = BuildEffectiveReaderLayout(_readerBaseLayout);
        var save = Task.CompletedTask;
        if (persist && _readerBookFile is not null)
        {
            _appSettings = _appSettings.WithMangaSettings(_readerBookFile.Id, _readerMangaSettings);
            save = SaveAppSettingsDirectAsync(CancellationToken.None);
        }
        SyncReaderMangaControls();
        SyncReaderFlowMenu();
        ApplyReaderAppearance();
        UpdateReaderBookmarkCornerSurface();
        UpdateReaderZoomLabel();
        try
        {
            await ApplyReaderLayoutToHostsAsync(_readerSession.GetTokenOr(CancellationToken.None));
        }
        catch (OperationCanceledException) when (_readerSession.IsCancellationRequested)
        {
        }
        catch
        {
        }
        await save;
    }

    private async Task SaveAppSettingsDirectAsync(CancellationToken cancellationToken)
    {
        await _appSettingsSaveGate.WaitAsync(cancellationToken);
        try
        {
            await _appSettingsStore.SaveAsync(_appSettings, cancellationToken);
            ReaderAppearanceSaveStatus.IsVisible = false;
        }
        catch (Exception exception)
        {
            ReaderAppearanceSaveStatus.Text = T("保存失败：{0}", UiText.Localize(exception.Message));
            ReaderAppearanceSaveStatus.IsVisible = true;
        }
        finally
        {
            _appSettingsSaveGate.Release();
        }
    }
}
