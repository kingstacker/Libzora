using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

public partial class MainWindow
{
    private readonly FishAudioSettingsStore _fishAudioSettingsStore;
    private readonly DesktopTtsEngine? _desktopTtsEngine;
    private string _fishAudioApiKey = string.Empty;
    private string _fishAudioVoice = FishAudioTtsEngine.PresetVoices[0].Id;
    private readonly List<TtsVoiceInfo> _fishCustomVoices = [];
    private string _platformTtsVoice = string.Empty;
    private bool _updatingTtsEngine;
    private bool _fishSettingsLoaded;

    private async Task InitializeFishAudioAsync(CancellationToken cancellationToken)
    {
        var saved = await _fishAudioSettingsStore.LoadAsync(cancellationToken);
        _fishSettingsLoaded = true;
        _fishAudioApiKey = saved.ApiKey;
        _fishCustomVoices.Clear();
        _fishCustomVoices.AddRange(saved.CustomVoices.Where(voice => !string.IsNullOrWhiteSpace(voice.Id) && !string.IsNullOrWhiteSpace(voice.Name)));
        if (!string.IsNullOrWhiteSpace(saved.Voice)) _fishAudioVoice = saved.Voice;
        _platformTtsVoice = _readerTtsSettings.Voice;
        if (_desktopTtsEngine is null) return;
        _desktopTtsEngine.FishSelected = saved.Selected;
        if (saved.Selected)
        {
            _readerTtsSettings.Voice = _fishAudioVoice;
            _readerTtsSettings.AudioFormat = "mp3";
        }
        _updatingTtsEngine = true;
        ReaderTtsEngineBox.ItemsSource = new[]
        {
            new ComboBoxItem { Content = _desktopTtsEngine.PlatformId == LocalSystemTtsEngine.ProviderId ? T("本机离线语音") : _desktopTtsEngine.PlatformId, Tag = false },
            new ComboBoxItem { Content = "Fish Audio", Tag = true }
        };
        ReaderTtsEngineBox.SelectedIndex = saved.Selected ? 1 : 0;
        _updatingTtsEngine = false;
        UpdateFishAudioControls();
    }

    private async void ReaderTtsEngineBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingTtsEngine || !_fishSettingsLoaded || _desktopTtsEngine is null || ReaderTtsEngineBox.SelectedItem is not ComboBoxItem item || item.Tag is not bool fish) return;
        if (fish == _desktopTtsEngine.FishSelected) return;
        try
        {
            CancelReaderTtsContinuation();
            await _readerTts.StopAsync();
            if (_desktopTtsEngine.FishSelected) _fishAudioVoice = _readerTtsSettings.Voice;
            else _platformTtsVoice = _readerTtsSettings.Voice;
            _desktopTtsEngine.FishSelected = fish;
            ++_readerTtsVoicesRequest;
            _readerTtsVoicesLoading = false;
            _readerTtsSettings.Voice = fish ? _fishAudioVoice : _platformTtsVoice;
            if (fish) _readerTtsSettings.AudioFormat = "mp3";
            _readerTtsNotice = fish && string.IsNullOrWhiteSpace(_fishAudioApiKey) ? FishAudioTtsEngine.MissingKeyMessage : null;
            UpdateFishAudioControls();
            await RefreshReaderTtsVoicesAsync();
        }
        catch (Exception exception) { _readerTtsNotice = T("切换语音引擎失败：{0}", exception.Message); UpdateReaderTtsUi(); }
    }

    private void UpdateFishAudioControls()
    {
        var fish = _desktopTtsEngine?.FishSelected == true;
        ReaderFishAudioKeyPanel.IsVisible = fish;
        ReaderFishAudioVoiceList.IsVisible = fish;
        ReaderFishAudioCustomPanel.IsVisible = fish;
        ReaderTtsVoiceBox.IsVisible = !fish;
        ReaderFishAudioCustomLabel.Text = T("自定义音色");
        ReaderFishAudioCustomName.PlaceholderText = T("音色名称");
        ReaderFishAudioCustomId.PlaceholderText = T("音色 ID");
        ReaderFishAudioCustomSave.Content = T("添加音色");
        AutomationProperties.SetName(ReaderFishAudioCustomName, T("音色名称"));
        AutomationProperties.SetName(ReaderFishAudioCustomId, T("音色 ID"));
        ReaderFishAudioKeyBox.PlaceholderText = string.IsNullOrWhiteSpace(_fishAudioApiKey)
            ? T("输入 API Key") : T("已保存，留空保留原密钥");
        ReaderFishAudioOptionsNote.Text = T("Fish Audio 暂不支持调节音调。");
        AutomationProperties.SetName(ReaderTtsEngineBox, T("语音引擎"));
        ReaderTtsSpeedSlider.IsEnabled = true;
        ReaderTtsVolumeSlider.IsEnabled = true;
        ReaderTtsPitchSlider.IsEnabled = !fish && _readerTts.EngineId != LocalSystemTtsEngine.ProviderId;
    }

    private void ReaderFishAudioVoiceList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ReaderFishAudioVoiceList.SelectedItem is not ListBoxItem { Tag: string voice }) return;
        if (ReaderTtsVoiceBox.ItemsSource is not IEnumerable<ComboBoxItem> items) return;
        ReaderTtsVoiceBox.SelectedItem = items.FirstOrDefault(item => (string?)item.Tag == voice);
    }

    private async void ReaderFishAudioCustomSave_Click(object? sender, RoutedEventArgs e)
    {
        var name = ReaderFishAudioCustomName.Text?.Trim();
        var id = ReaderFishAudioCustomId.Text?.Trim();
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id))
        {
            SetReaderTtsNotice("请输入音色名称和音色 ID。");
            UpdateReaderTtsUi();
            return;
        }
        if (FishAudioTtsEngine.PresetVoices.Any(voice => string.Equals(voice.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            SetReaderTtsNotice("该音色 ID 已在预设列表中。");
            UpdateReaderTtsUi();
            return;
        }
        try
        {
            var old = _fishCustomVoices.FindIndex(voice => string.Equals(voice.Id, id, StringComparison.OrdinalIgnoreCase));
            var custom = new TtsVoiceInfo(id, name);
            if (old < 0) _fishCustomVoices.Add(custom); else _fishCustomVoices[old] = custom;
            _readerTtsSettings.Voice = id;
            await SaveFishAudioSettingsAsync(ReaderToken);
            await _ttsSettingsStore.SaveAsync(_readerTtsSettings, ReaderToken);
            ReaderFishAudioCustomName.Text = string.Empty;
            ReaderFishAudioCustomId.Text = string.Empty;
            await RefreshReaderTtsVoicesAsync();
            SetReaderTtsNotice("音色已保存。");
            UpdateReaderTtsUi();
        }
        catch (Exception exception)
        {
            _readerTtsNotice = T("保存音色失败：{0}", exception.Message);
            UpdateReaderTtsUi();
        }
    }

    private async Task SaveFishAudioSettingsAsync(CancellationToken cancellationToken)
    {
        if (!_fishSettingsLoaded) throw new InvalidOperationException("Fish Audio 设置读取失败，请重新打开应用后重试。");
        var entered = ReaderFishAudioKeyBox.Text?.Trim();
        var key = string.IsNullOrEmpty(entered) ? _fishAudioApiKey : entered;
        if (_desktopTtsEngine?.FishSelected == true) _fishAudioVoice = _readerTtsSettings.Voice;
        await _fishAudioSettingsStore.SaveAsync(_desktopTtsEngine?.FishSelected == true, _fishAudioVoice, key, _fishCustomVoices, cancellationToken);
        _fishAudioApiKey = key;
        ReaderFishAudioKeyBox.Text = string.Empty;
        UpdateFishAudioControls();
    }
}
