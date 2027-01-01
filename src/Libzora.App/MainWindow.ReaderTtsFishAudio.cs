using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

public partial class MainWindow
{
    private readonly FishAudioSettingsStore _fishAudioSettingsStore;
    private readonly FishAudioTtsEngine? _fishAudioEngine;
    private readonly DesktopTtsEngine? _desktopTtsEngine;
    private bool _fishAudioWarmed;
    private string _fishAudioApiKey = string.Empty;
    private string _fishAudioVoice = FishAudioTtsEngine.PresetVoices[0].Id;
    private readonly List<TtsVoiceInfo> _fishCustomVoices = [];
    private string _platformTtsVoice = string.Empty;
    private string _platformTtsModel = string.Empty;
    private string _fishAudioModel = FishAudioModelCatalog.DefaultModel;
    private bool _updatingFishModel;
    private bool _updatingTtsEngine;
    private bool _fishSettingsLoaded;
    private Task? _fishAudioSettingsLoadTask;

    private async Task InitializeFishAudioAsync(CancellationToken cancellationToken)
    {
        var saved = await _fishAudioSettingsStore.LoadAsync(cancellationToken);
        _fishSettingsLoaded = true;
        Volatile.Write(ref _fishAudioApiKey, saved.ApiKey);
        _fishCustomVoices.Clear();
        _fishCustomVoices.AddRange(saved.CustomVoices.Where(voice => !string.IsNullOrWhiteSpace(voice.Id) && !string.IsNullOrWhiteSpace(voice.Name)));
        if (!string.IsNullOrWhiteSpace(saved.Voice)) _fishAudioVoice = saved.Voice;
        _platformTtsVoice = _readerTtsSettings.Voice;
        _platformTtsModel = _readerTtsSettings.Model;
        _fishAudioModel = saved.Model;
        if (_desktopTtsEngine is null) return;
        _desktopTtsEngine.FishSelected = saved.Selected;
        if (saved.Selected)
        {
            _readerTtsSettings.Voice = _fishAudioVoice;
            _readerTtsSettings.Model = _fishAudioModel;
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
        if (saved.Selected
            && _appSettings.NetworkEnabled
            && !_fishAudioWarmed
            && !string.IsNullOrWhiteSpace(_fishAudioApiKey)
            && _fishAudioEngine is not null)
        {
            // Opening a book is a good moment to establish TLS so the first
            // play click does not pay connection setup on top of synthesis.
            _fishAudioWarmed = true;
            _ = _fishAudioEngine.WarmConnectionAsync(_lifetimeCancellation.Token);
        }
    }

    private async void ReaderTtsEngineBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingTtsEngine || !_fishSettingsLoaded || _desktopTtsEngine is null || (sender as ComboBox)?.SelectedItem is not ComboBoxItem item || item.Tag is not bool fish) return;
        if (fish == _desktopTtsEngine.FishSelected) return;
        try
        {
            CancelReaderTtsContinuation();
            _readerTts.CancelPreview();
            await _readerTts.StopAsync();
            if (_desktopTtsEngine.FishSelected) _fishAudioVoice = _readerTtsSettings.Voice;
            else
            {
                _platformTtsVoice = _readerTtsSettings.Voice;
                _platformTtsModel = _readerTtsSettings.Model;
            }
            _desktopTtsEngine.FishSelected = fish;
            MarkReaderTtsFishSettingsDirty();
            ++_readerTtsVoicesRequest;
            _readerTtsVoicesLoading = false;
            _readerTtsSettings.Voice = fish ? _fishAudioVoice : _platformTtsVoice;
            _readerTtsSettings.Model = fish ? _fishAudioModel : _platformTtsModel;
            if (fish) _readerTtsSettings.AudioFormat = "mp3";
            else if (_desktopTtsEngine.PlatformId == LocalSystemTtsEngine.ProviderId) _readerTtsSettings.AudioFormat = "wav";
            _readerTtsNotice = fish && string.IsNullOrWhiteSpace(_fishAudioApiKey) ? FishAudioTtsEngine.MissingKeyMessage : null;
            await PersistReaderTtsSettingsAsync(_readerTtsSettings.Clone(), saveFishSettings: true, ReaderToken);
            if (fish && !_fishAudioWarmed && _appSettings.NetworkEnabled && !string.IsNullOrWhiteSpace(_fishAudioApiKey) && _fishAudioEngine is not null)
            {
                _fishAudioWarmed = true;
                _ = _fishAudioEngine.WarmConnectionAsync(_lifetimeCancellation.Token);
            }
            UpdateFishAudioControls();
            await _readerTts.CheckEnvironmentAsync(ReaderToken);
            await RefreshReaderTtsVoicesAsync();
            QueueReaderTtsOptionsUpdate();
        }
        catch (OperationCanceledException) when (ReaderToken.IsCancellationRequested) { }
        catch (Exception exception) { _readerTtsNotice = T("切换语音引擎失败：{0}", UiText.Localize(exception.Message)); UpdateReaderTtsUi(); }
    }

    private void UpdateFishAudioControls()
    {
        var fish = _desktopTtsEngine?.FishSelected == true;
        UpdateSettingsFishModelControls();
        ReaderFishAudioVoiceFrame.IsVisible = fish;
        ReaderTtsVoiceBox.IsVisible = !fish;
        ReaderTtsRefreshVoicesButton.IsVisible = !fish;
        if (_desktopTtsEngine is not null
            && ReaderTtsEngineBox?.ItemsSource is IEnumerable<ComboBoxItem> engineItems)
        {
            var platformItem = engineItems.FirstOrDefault(item => item.Tag is false);
            if (platformItem is not null)
            {
                var label = _desktopTtsEngine.PlatformId == LocalSystemTtsEngine.ProviderId
                    ? T("本机离线语音")
                    : _desktopTtsEngine.PlatformId;
                if (!Equals(platformItem.Content, label))
                {
                    platformItem.Content = label;
                    if (ReferenceEquals(ReaderTtsEngineBox.SelectedItem, platformItem))
                    {
                        var wasUpdating = _updatingTtsEngine;
                        _updatingTtsEngine = true;
                        try
                        {
                            ReaderTtsEngineBox.SelectedItem = null;
                            ReaderTtsEngineBox.SelectedItem = platformItem;
                        }
                        finally { _updatingTtsEngine = wasUpdating; }
                    }
                }
            }
        }
        ReaderFishAudioCustomLabel.Text = T("自定义音色");
        ReaderFishAudioCustomName.PlaceholderText = T("音色名称");
        ReaderFishAudioCustomId.PlaceholderText = T("音色 ID");
        ReaderFishAudioCustomSave.Content = T("添加音色");
        AutomationProperties.SetName(ReaderFishAudioCustomName, T("音色名称"));
        AutomationProperties.SetName(ReaderFishAudioCustomId, T("音色 ID"));
        ReaderFishAudioKeyBox.PlaceholderText = string.IsNullOrWhiteSpace(_fishAudioApiKey)
            ? T("输入 API Key") : T("已保存，留空保留原密钥");
        if (SettingsFishAudioClearKeyButton is not null)
            SettingsFishAudioClearKeyButton.IsVisible = !string.IsNullOrWhiteSpace(_fishAudioApiKey);
        if (ReaderTtsEngineBox is not null)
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
            ShowSettingsCapsule(T("设置已保存。"), 2200, success: true);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            ShowSettingsCapsule(
                T("保存听书设置失败：{0}", UiText.Localize(exception.Message)),
                4000);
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
        ReaderTtsVoiceBox.SelectedItem = items.FirstOrDefault(item =>
            string.Equals(item.Tag as string, voice, StringComparison.OrdinalIgnoreCase));
    }

    private async void SettingsFishAudioClearKeyButton_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_fishAudioApiKey)) return;
        var confirmed = await ConfirmCoreAsync(
            T("清除 Fish Audio API Key"),
            T("清除后将无法使用 Fish Audio 在线语音，直到重新输入密钥。继续吗？"),
            T("确认清除"),
            _lifetimeCancellation.Token,
            destructive: true);
        if (!confirmed) return;
        try
        {
            await EnsureFishAudioSettingsLoadedAsync();
            Volatile.Write(ref _fishAudioApiKey, string.Empty);
            _readerTtsApplyingControls = true;
            try { ReaderFishAudioKeyBox.Text = string.Empty; }
            finally { _readerTtsApplyingControls = false; }
            _readerTtsFishSettingsVersion++;
            await _readerTtsSettingsSaveGate.WaitAsync(_lifetimeCancellation.Token);
            try
            {
                await _fishAudioSettingsStore.SaveAsync(
                    _desktopTtsEngine?.FishSelected == true,
                    _desktopTtsEngine?.FishSelected == true ? _readerTtsSettings.Voice : _fishAudioVoice,
                    string.Empty,
                    _fishAudioModel,
                    _fishCustomVoices.ToArray(),
                    _lifetimeCancellation.Token);
                _readerTtsFishSettingsDirty = false;
            }
            finally { _readerTtsSettingsSaveGate.Release(); }
            UpdateFishAudioControls();
            if (_desktopTtsEngine?.FishSelected == true)
                SetReaderTtsNoticeFromSource(FishAudioTtsEngine.MissingKeyMessage);
            UpdateReaderTtsUi();
            ShowSettingsCapsule(T("已清除 Fish Audio API Key。"), 2200, success: true);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            ShowSettingsCapsule(
                T("清除 Fish Audio API Key 失败：{0}", UiText.Localize(exception.Message)),
                4000);
        }
    }

    private async void ReaderFishAudioCustomSave_Click(object? sender, RoutedEventArgs e)
    {
        var name = ReaderFishAudioCustomName.Text?.Trim();
        var id = ReaderFishAudioCustomId.Text?.Trim();
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id))
        {
            ShowSettingsCapsule(T("请输入音色名称和音色 ID。"), 3000);
            return;
        }
        if (FishAudioTtsEngine.PresetVoices.Any(voice => string.Equals(voice.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            ShowSettingsCapsule(T("该音色 ID 已在预设列表中。"), 3000);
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
            ShowSettingsCapsule(T("音色已保存。"), 2200, success: true);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            ShowSettingsCapsule(
                T("保存音色失败：{0}", UiText.Localize(exception.Message)),
                4000);
        }
    }

    private async void SettingsFishVoiceDeleteButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TtsVoiceInfo voice }) return;
        var confirmed = await ConfirmCoreAsync(
            T("删除自定义音色"),
            T("将从列表中移除“{0}”，不会删除 Fish Audio 账号中的音色。", voice.Name),
            T("确认删除"),
            _lifetimeCancellation.Token,
            destructive: true);
        if (!confirmed) return;
        try
        {
            await EnsureFishAudioSettingsLoadedAsync();
            var index = _fishCustomVoices.FindIndex(item =>
                string.Equals(item.Id, voice.Id, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return;
            _fishCustomVoices.RemoveAt(index);
            if (string.Equals(_fishAudioVoice, voice.Id, StringComparison.OrdinalIgnoreCase))
            {
                _fishAudioVoice = FishAudioTtsEngine.PresetVoices[0].Id;
                if (_desktopTtsEngine?.FishSelected == true)
                    _readerTtsSettings.Voice = _fishAudioVoice;
            }
            MarkReaderTtsFishSettingsDirty();
            await _readerTtsSettingsSaveGate.WaitAsync(_lifetimeCancellation.Token);
            try { await SaveFishAudioSettingsAsync(_lifetimeCancellation.Token); }
            finally { _readerTtsSettingsSaveGate.Release(); }
            RefreshSettingsFishVoices();
            ShowSettingsCapsule(T("音色已删除。"), 2200, success: true);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            ShowSettingsCapsule(
                T("删除音色失败：{0}", UiText.Localize(exception.Message)),
                4000);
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
        await _fishAudioSettingsStore.SaveAsync(selected, voice, key, _fishAudioModel, customVoices, cancellationToken);
        Volatile.Write(ref _fishAudioApiKey, key);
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
