using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Libzora.Core;
using Libzora.Infrastructure;
using System.Diagnostics;
using System.Text.Json;

namespace Libzora;

/// <summary>
/// TTS voices, preview and playback commands.
/// </summary>
public partial class MainWindow
{
    private void ReaderTtsVoiceBox_SelectionChanged(
        object? sender,
        SelectionChangedEventArgs e)
    {
        if (ReaderTtsVoiceBox.SelectedItem is not ComboBoxItem item
            || item.Tag is not string voiceId)
        {
            return;
        }
        var voiceChanged = !string.Equals(_readerTtsSettings.Voice, voiceId, StringComparison.OrdinalIgnoreCase);
        _readerTtsSettings.Voice = voiceId;
        _readerTtsSettings.VoiceCulture = _readerTtsLastVoices
            .FirstOrDefault(voice => string.Equals(
                voice.Id,
                voiceId,
                StringComparison.OrdinalIgnoreCase))
            ?.Culture ?? string.Empty;
        ReaderTtsPreviewSampleText.Text = T(
            "试听内容：{0}",
            TtsService.GetPreviewText(
                _readerTtsSettings.Voice,
                _readerTtsSettings.VoiceCulture));
        if (voiceChanged && !_readerTtsApplyingControls && ReaderTtsPopup?.IsOpen == true)
        {
            if (_desktopTtsEngine?.FishSelected == true) MarkReaderTtsFishSettingsDirty();
            if (IsReaderTtsActiveState(_readerTts.State))
                _readerTts.UpdateSettings(_readerTtsSettings.Clone());
            QueueReaderTtsOptionsUpdate();
        }
    }

    private async void ReaderTtsPreviewButton_Click(
        object? sender,
        RoutedEventArgs e)
    {
        if (_readerTtsPreviewInProgress)
        {
            _readerTts.CancelPreview();
            return;
        }

        try
        {
            CaptureReaderTtsSettingsFromControls();
            await PersistReaderTtsSettingsAsync(_readerTtsSettings.Clone(), saveFishSettings: true, ReaderToken);
            if (IsReaderTtsActiveState(_readerTts.State))
            {
                // Auditioning a different voice should always work, even when
                // the reader is paused or speaking. Stop the current session
                // first; the reading position remains available for restart.
                CancelReaderTtsContinuation();
                await _readerTts.StopAsync();
            }
            _readerTtsPreviewInProgress = true;
            _readerTtsNotice = T(
                "正在试听：{0}",
                TtsService.GetPreviewText(
                    _readerTtsSettings.Voice,
                    _readerTtsSettings.VoiceCulture));
            UpdateReaderTtsUi();

            await _readerTts.PreviewAsync(
                _readerTtsSettings,
                ReaderToken);
            _readerTtsNotice = T("试听完成。");
        }
        catch (OperationCanceledException)
        {
            if (!ReaderToken.IsCancellationRequested)
                _readerTtsNotice = T("试听已取消。");
        }
        catch (Exception exception)
        {
            _readerTtsNotice = T(
                "声音试听失败：{0}",
                UiText.Localize(exception.Message));
        }
        finally
        {
            _readerTtsPreviewInProgress = false;
            UpdateReaderTtsUi();
        }
    }

    private async Task RefreshReaderTtsVoicesAsync()
    {
        if (_readerTtsVoicesLoading) return;
        _readerTtsVoicesLoading = true;
        var request = ++_readerTtsVoicesRequest;
        _readerTtsNotice = T("正在加载语音…");
        UpdateReaderTtsUi();
        try
        {
            var voices = _desktopTtsEngine?.FishSelected == true
                ? FishAudioTtsEngine.PresetVoices.Concat(_fishCustomVoices).ToArray()
                : await _readerTts.GetVoicesAsync(ReaderToken);
            if (request != _readerTtsVoicesRequest) return;
            _readerTtsLastVoices = voices;
            var localEngine = _readerTts.EngineId == LocalSystemTtsEngine.ProviderId;
            var supportedVoices = localEngine
                ? TtsVoicePicker.Select(
                    voices,
                    _readerTtsSettings.ShowAllVoices,
                    _readerTtsSettings.Voice)
                : _desktopTtsEngine?.FishSelected == true
                    ? voices
                    : voices.Where(voice => TtsSelectionVoicePolicy.IsSupportedVoice(voice)).ToArray();
            var items = supportedVoices
                .Select(voice => new ComboBoxItem
                {
                    Content = _desktopTtsEngine?.FishSelected == true
                        ? $"{voice.Name} · {voice.Id}"
                        : string.IsNullOrWhiteSpace(voice.Culture)
                        ? voice.Name
                        : $"{voice.Name} · {voice.Culture}",
                    Tag = voice.Id
                })
                .ToArray();
            ReaderTtsVoiceBox.ItemsSource = items;
            var selected = items.FirstOrDefault(item =>
                string.Equals(
                    item.Tag as string,
                    _readerTtsSettings.Voice,
                    StringComparison.OrdinalIgnoreCase));
            if (selected is null)
            {
                selected = items.FirstOrDefault(item =>
                    string.Equals(
                        item.Tag as string,
                        TtsOptions.DefaultVoice,
                        StringComparison.OrdinalIgnoreCase))
                    ?? items.FirstOrDefault(item => voices.Any(voice => voice.Id == (item.Tag as string)
                        && voice.Culture == "zh-CN"))
                    ?? items.FirstOrDefault();
                if (selected?.Tag is string fallbackVoice)
                    _readerTtsSettings.Voice = fallbackVoice;
            }
            ReaderTtsVoiceBox.SelectedItem = selected;
            ReaderTtsVoiceBox.Text = _readerTtsSettings.Voice;
            if (_desktopTtsEngine?.FishSelected == true)
            {
                var fishItems = voices.Select(CreateFishAudioVoiceItem).ToArray();
                ReaderFishAudioVoiceList.ItemsSource = fishItems;
                ReaderFishAudioVoiceList.SelectedItem = fishItems.FirstOrDefault(item =>
                    string.Equals(item.Tag as string, _readerTtsSettings.Voice, StringComparison.OrdinalIgnoreCase));
            }
            _readerTtsSettings.VoiceCulture = voices
                .FirstOrDefault(voice => string.Equals(
                    voice.Id,
                    _readerTtsSettings.Voice,
                    StringComparison.OrdinalIgnoreCase))
                ?.Culture ?? _readerTtsSettings.VoiceCulture;
            if (items.Length == 0
                && _readerTts.Availability is { IsAvailable: false } unavailable)
            {
                SetReaderTtsNoticeFromSource(unavailable.Message);
            }
            else
            {
                SetReaderTtsNotice(items.Length == 0
                    ? "未找到可用语音，请检查系统语音设置。"
                    : _desktopTtsEngine?.FishSelected == true && string.IsNullOrWhiteSpace(_fishAudioApiKey)
                        ? FishAudioTtsEngine.MissingKeyMessage : null);
            }
            UpdateReaderTtsUi();
        }
        catch (OperationCanceledException)
            when (ReaderToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (request != _readerTtsVoicesRequest) return;
            _readerTtsNotice = T(
                "加载语音失败：{0}",
                UiText.Localize(exception.Message));
            UpdateReaderTtsUi();
        }
        finally
        {
            if (request == _readerTtsVoicesRequest) _readerTtsVoicesLoading = false;
        }
    }

    private static ListBoxItem CreateFishAudioVoiceItem(TtsVoiceInfo voice)
    {
        var name = new TextBlock
        {
            Text = voice.Name,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        var id = new TextBlock
        {
            Text = voice.Id,
            FontSize = 10,
            MaxWidth = 210,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        id.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("ReaderMutedBrush"));
        ToolTip.SetTip(id, voice.Id);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        Grid.SetColumn(id, 1);
        row.Children.Add(name);
        row.Children.Add(id);
        var border = new Border { Padding = new Thickness(10, 7), Child = row };
        border.Classes.Add("fishVoiceRow");
        var item = new ListBoxItem { Content = border, Tag = voice.Id };
        AutomationProperties.SetName(item, $"{voice.Name} · {voice.Id}");
        return item;
    }

    private async void ReaderTtsPlayButton_Click(
        object? sender,
        RoutedEventArgs e)
    {
        try
        {
            if (_readerTts.State is TtsPlaybackState.Playing
                or TtsPlaybackState.Paused)
            {
                _readerTts.PauseOrResume();
                return;
            }

            CaptureReaderTtsSettingsFromControls();
            await PersistReaderTtsSettingsAsync(_readerTtsSettings.Clone(), saveFishSettings: true, ReaderToken);
            await StartReaderTtsWithSavedSettingsAsync("启动听书失败：{0}");
        }
        catch (OperationCanceledException)
            when (ReaderToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _readerTtsNotice = T(
                "启动听书失败：{0}",
                UiText.Localize(exception.Message));
            UpdateReaderTtsUi();
        }
    }

    private async void ReaderSelectionSpeakButton_Click(object? sender, RoutedEventArgs e)
        => await SpeakReaderSelectionAsync();

    private async Task SpeakReaderSelectionAsync()
    {
        var text = (_readerPendingSelection ?? string.Empty).Trim();
        if (_readerIsPdf)
            text = PdfTextSelectionLayout.NormalizeCopy(text);
        if (string.IsNullOrWhiteSpace(text)) return;
        var document = GetCurrentReaderTtsDocument();
        if (document is null) return;

        CancelReaderTtsContinuation();
        // Keep this alive for playback; the next reader action or reader close
        // cancels and disposes it.
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ReaderToken);
        _readerSelectionTtsCancellation = cancellation;
        HideReaderSelectionPopup();
        try
        {
            // Preserve the live selection. PDF columns can have discontinuous
            // source offsets, so selection sentence offsets cannot be used as
            // full-page highlight offsets.
            var selection = new ReaderTtsDocument(
                document.Key, text, 0,
                (_, _) => Task.CompletedTask,
                () => { },
                BookKey: document.BookKey,
                ChapterKey: document.ChapterKey);
            if (!_fishSettingsLoaded) await InitializeReaderTtsAsync(cancellation.Token);
            if (!_fishSettingsLoaded) throw new InvalidOperationException("读取听书设置失败，请重新打开应用后重试。");
            await _readerTts.CancelPreviewAsync(cancellation.Token);
            var settings = _readerTtsSettings.Clone();
            if (_readerTts.EngineId == FishAudioTtsEngine.ProviderId)
                settings.PrefetchCount = FishAudioTtsEngine.BufferLowWaterSegments;
            if (_readerTts.EngineId != LocalSystemTtsEngine.ProviderId && _readerTts.EngineId != FishAudioTtsEngine.ProviderId)
                settings.Voice = TtsSelectionVoicePolicy.SelectVoice(text, settings.Voice);
            _readerTtsNotice = null;
            _readerTtsFloatingRequested = true;
            ShowReaderTtsFloatingPanelTemporarily();
            await _readerTts.StartSelectionAsync(selection, settings, cancellation.Token);
            UpdateReaderTtsUi();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _readerTtsNotice = T("启动听书失败：{0}", UiText.Localize(exception.Message));
            ReaderStatusText.Text = _readerTtsNotice;
            UpdateReaderTtsUi();
        }
    }

    private void ReaderTtsFloatingToggleButton_Click(
        object? sender,
        RoutedEventArgs e)
    {
        if (_readerTts.State is TtsPlaybackState.Playing
            or TtsPlaybackState.Paused)
        {
            _readerTts.PauseOrResume();
        }
        else if (_readerTts.State is TtsPlaybackState.Stopped
            or TtsPlaybackState.Error)
        {
            ReaderTtsPlayButton_Click(sender, e);
        }
    }

    private async void ReaderTtsFloatingStopButton_Click(
        object? sender,
        RoutedEventArgs e)
    {
        CancelReaderTtsContinuation();
        StopReaderTtsSleepTimer(resetSelection: true);
        await _readerTts.StopAsync();
    }

    private async Task<bool> StartReaderTtsWithSavedSettingsAsync(
        string failureFormat,
        bool isNavigationResume = false)
    {
        try
        {
            if (!_fishSettingsLoaded) await InitializeReaderTtsAsync(ReaderToken);
            if (!_fishSettingsLoaded) throw new InvalidOperationException("读取听书设置失败，请重新打开应用后重试。");
            await _readerTts.CancelPreviewAsync(ReaderToken);
            LogTtsDebug("start.begin", $"isNavigationResume={isNavigationResume}");
            if (!isNavigationResume)
                CancelReaderTtsContinuation();
            _readerTtsNotice = null;
            _readerTtsFloatingRequested = true;
            ShowReaderTtsFloatingPanelTemporarily();
            _readerTts.StopAfterCurrentChapter = _readerTtsSleepMode == ReaderTtsSleepMode.EndOfChapter;
            var settings = _readerTtsSettings.Clone();
            if (_readerTts.EngineId == FishAudioTtsEngine.ProviderId)
                settings.PrefetchCount = FishAudioTtsEngine.BufferLowWaterSegments;
            await _readerTts.StartAsync(settings, ReaderToken);
            LogTtsDebug("start.done", "StartAsync returned");
            UpdateReaderTtsUi();
            return true;
        }
        catch (OperationCanceledException)
            when (ReaderToken.IsCancellationRequested)
        {
            LogTtsDebug("start.cancelled", "reader token cancelled");
            return false;
        }
        catch (Exception exception)
        {
            LogTtsDebug("start.exception", exception.ToString());
            _readerTtsNotice = T(
                failureFormat,
                UiText.Localize(exception.Message));
            UpdateReaderTtsUi();
            return false;
        }
    }

    private async Task ResumeReaderTtsAfterNavigationAsync(bool shouldResume)
    {
        if (!shouldResume
            || !ReaderRoot.IsVisible
            || (_readerIsPdf ? _readerPdfPages.Count == 0 : _readerDocument is null))
        {
            return;
        }

        await StartReaderTtsWithSavedSettingsAsync(
            "切换章节后启动听书失败：{0}",
            isNavigationResume: true);
    }

    private async void ReaderTtsFloatingPreviousButton_Click(
        object? sender,
        RoutedEventArgs e)
        => await MoveReaderTtsChapterAsync(-1, positionAtStart: true);

    private async void ReaderTtsFloatingNextButton_Click(
        object? sender,
        RoutedEventArgs e)
        => await MoveReaderTtsChapterAsync(1);

    private async Task MoveReaderTtsChapterAsync(
        int direction,
        bool positionAtStart = false)
    {
        var state = _readerTts.State;
        var shouldContinue = !_readerTts.IsSelectionPlayback
            && (_readerTtsResumeAfterNavigation
                || _readerTtsResumePendingAfterUserNavigation
                || IsReaderTtsRunningState(state));
        var navigationRequestVersion = BeginReaderTtsNavigationRequest(
            shouldContinue);
        var previousPosition = _readerIsPdf ? _readerPdfPage : _readerChapterIndex;

        try
        {
            await _readerTts.StopAsync();
            if (!IsCurrentReaderTtsNavigationRequest(navigationRequestVersion))
                return;

            await MoveReaderChapterAsync(
                direction,
                positionAtStart: positionAtStart);

            var currentPosition = _readerIsPdf ? _readerPdfPage : _readerChapterIndex;
            if (!CanResumeReaderTtsNavigation(
                    navigationRequestVersion,
                    shouldContinue)
                || previousPosition == currentPosition
                || !ReaderRoot.IsVisible
                || (_readerIsPdf ? _readerPdfPages.Count == 0 : _readerDocument is null))
            {
                return;
            }

            await ResumeReaderTtsAfterNavigationAsync(true);
        }
        finally
        {
            CompleteReaderTtsNavigationRequest(navigationRequestVersion);
        }
    }
}
