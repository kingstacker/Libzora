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
    private Task? _fishAudioSettingsLoadTask;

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
            MarkReaderTtsFishSettingsDirty();
            ++_readerTtsVoicesRequest;
            _readerTtsVoicesLoading = false;
            _readerTtsSettings.Voice = fish ? _fishAudioVoice : _platformTtsVoice;
            if (fish) _readerTtsSettings.AudioFormat = "mp3";
            _readerTtsNotice = fish && string.IsNullOrWhiteSpace(_fishAudioApiKey) ? FishAudioTtsEngine.MissingKeyMessage : null;
            UpdateFishAudioControls();
            await RefreshReaderTtsVoicesAsync();
            QueueReaderTtsOptionsUpdate();
        }
        catch (Exception exception) { _readerTtsNotice = T("切换语音引擎失败：{0}", exception.Message); UpdateReaderTtsUi(); }
    }

    private void UpdateFishAudioControls()
    {
        var fish = _desktopTtsEngine?.FishSelected == true;
        ReaderFishAudioVoiceFrame.IsVisible = fish;
        ReaderTtsVoiceBox.IsVisible = !fish;
        ReaderTtsRefreshVoicesButton.IsVisible = !fish;
        ReaderFishAudioCustomLabel.Text = T("自定义音色");
        ReaderFishAudioCustomName.PlaceholderText = T("音色名称");
        ReaderFishAudioCustomId.PlaceholderText = T("音色 ID");
        ReaderFishAudioCustomSave.Content = T("添加音色");
        AutomationProperties.SetName(ReaderFishAudioCustomName, T("音色名称"));
        AutomationProperties.SetName(ReaderFishAudioCustomId, T("音色 ID"));
        ReaderFishAudioKeyBox.PlaceholderText = string.IsNullOrWhiteSpace(_fishAudioApiKey)
            ? T("输入 API Key") : T("已保存，留空保留原密钥");
        AutomationProperties.SetName(ReaderTtsEngineBox, T("语音引擎"));
    }

    private async Task EnsureFishAudioSettingsLoadedAsync()
    {
        if (!_fishSettingsLoaded)
        {
            if (_fishAudioSettingsLoadTask is not { IsCompleted: false })
                _fishAudioSettingsLoadTask = LoadFishAudioSettingsPageAsync();
            await _fishAudioSettingsLoadTask;
        }
        RefreshSettingsFishVoices();
        UpdateFishAudioControls();
    }

    private async Task LoadFishAudioSettingsPageAsync()
    {
        _readerTtsSettings = await _ttsSettingsStore.LoadAsync(_lifetimeCancellation.Token);
        await InitializeFishAudioAsync(_lifetimeCancellation.Token);
    }

    private void RefreshSettingsFishVoices()
    {
        SettingsFishCustomVoiceList.ItemsSource = _fishCustomVoices.ToArray();
        SettingsFishCustomVoiceList.IsVisible = _fishCustomVoices.Count > 0;
    }

    private async void SettingsFishAudioSaveButton_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            await EnsureFishAudioSettingsLoadedAsync();
            if (_readerTtsFishSettingsDirty || !string.IsNullOrWhiteSpace(ReaderFishAudioKeyBox.Text))
            {
                await _readerTtsSettingsSaveGate.WaitAsync(_lifetimeCancellation.Token);
                try { await SaveFishAudioSettingsAsync(_lifetimeCancellation.Token); }
                finally { _readerTtsSettingsSaveGate.Release(); }
            }
            SettingsFishAudioStatusText.Text = T("设置已保存。");
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            SettingsFishAudioStatusText.Text = T("保存听书设置失败：{0}", UiText.Localize(exception.Message));
        }
    }

    private void MarkReaderTtsFishSettingsDirty()
    {
        _readerTtsFishSettingsDirty = true;
        _readerTtsFishSettingsVersion++;
    }

    private void ReaderFishAudioKeyBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_fishSettingsLoaded && !_readerTtsApplyingControls && SettingsTtsExpander?.IsExpanded == true)
            MarkReaderTtsFishSettingsDirty();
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
            SettingsFishAudioStatusText.Text = T("请输入音色名称和音色 ID。");
            return;
        }
        if (FishAudioTtsEngine.PresetVoices.Any(voice => string.Equals(voice.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            SettingsFishAudioStatusText.Text = T("该音色 ID 已在预设列表中。");
            return;
        }
        try
        {
            await EnsureFishAudioSettingsLoadedAsync();
            var old = _fishCustomVoices.FindIndex(voice => string.Equals(voice.Id, id, StringComparison.OrdinalIgnoreCase));
            var custom = new TtsVoiceInfo(id, name);
            if (old < 0) _fishCustomVoices.Add(custom); else _fishCustomVoices[old] = custom;
            MarkReaderTtsFishSettingsDirty();
            _fishAudioVoice = id;
            if (_desktopTtsEngine?.FishSelected == true) _readerTtsSettings.Voice = id;
            await _readerTtsSettingsSaveGate.WaitAsync(_lifetimeCancellation.Token);
            try { await SaveFishAudioSettingsAsync(_lifetimeCancellation.Token); }
            finally { _readerTtsSettingsSaveGate.Release(); }
            ReaderFishAudioCustomName.Text = string.Empty;
            ReaderFishAudioCustomId.Text = string.Empty;
            RefreshSettingsFishVoices();
            SettingsFishAudioStatusText.Text = T("音色已保存。");
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            SettingsFishAudioStatusText.Text = T("保存音色失败：{0}", UiText.Localize(exception.Message));
        }
    }

    private async Task SaveFishAudioSettingsAsync(CancellationToken cancellationToken)
    {
        if (!_fishSettingsLoaded) throw new InvalidOperationException("Fish Audio 设置读取失败，请重新打开应用后重试。");
        var version = _readerTtsFishSettingsVersion;
        var entered = ReaderFishAudioKeyBox.Text?.Trim();
        var key = string.IsNullOrEmpty(entered) ? _fishAudioApiKey : entered;
        if (_desktopTtsEngine?.FishSelected == true) _fishAudioVoice = _readerTtsSettings.Voice;
        var selected = _desktopTtsEngine?.FishSelected == true;
        var voice = _fishAudioVoice;
        var customVoices = _fishCustomVoices.ToArray();
        await _fishAudioSettingsStore.SaveAsync(selected, voice, key, customVoices, cancellationToken);
        _fishAudioApiKey = key;
        if (version == _readerTtsFishSettingsVersion
            && string.Equals(ReaderFishAudioKeyBox.Text?.Trim(), entered, StringComparison.Ordinal))
        {
            _readerTtsApplyingControls = true;
            try { ReaderFishAudioKeyBox.Text = string.Empty; }
            finally { _readerTtsApplyingControls = false; }
            _readerTtsFishSettingsDirty = false;
        }
        UpdateFishAudioControls();
    }
}
