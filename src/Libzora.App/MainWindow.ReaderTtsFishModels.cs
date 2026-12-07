using Avalonia.Controls;
using Libzora.Core;

namespace Libzora;

public partial class MainWindow
{
    private long _fishModelSelectionVersion;

    private void UpdateSettingsFishModelControls()
    {
        if (SettingsTtsEngineBox is null || SettingsFishAudioModelBox is null) return;
        var fish = _desktopTtsEngine?.FishSelected == true;
        var wasUpdating = _updatingTtsEngine;
        _updatingTtsEngine = true;
        try
        {
            if (SettingsTtsEngineBox.ItemsSource is not ComboBoxItem[] providers)
            {
                providers =
                [
                    new ComboBoxItem { Content = T("本机离线语音"), Tag = false },
                    new ComboBoxItem { Content = "Fish Audio", Tag = true }
                ];
                SettingsTtsEngineBox.ItemsSource = providers;
            }
            var platformLabel = T("本机离线语音");
            if (!Equals(providers[0].Content, platformLabel)) providers[0].Content = platformLabel;
            if (SettingsTtsEngineBox.SelectedIndex != (fish ? 1 : 0)) SettingsTtsEngineBox.SelectedIndex = fish ? 1 : 0;
            if (ReaderTtsEngineBox.SelectedIndex != (fish ? 1 : 0)) ReaderTtsEngineBox.SelectedIndex = fish ? 1 : 0;
        }
        finally { _updatingTtsEngine = wasUpdating; }
        SettingsFishAudioSettingsPanel.IsVisible = fish;
        SettingsFishAudioModelPanel.IsVisible = fish;
        _updatingFishModel = true;
        try
        {
            if (SettingsFishAudioModelBox.ItemsSource is not ComboBoxItem[] items)
            {
                items = FishAudioModelCatalog.Models.Select(model => new ComboBoxItem
                {
                    Content = model.Name, Tag = model.Id
                }).ToArray();
                SettingsFishAudioModelBox.ItemsSource = items;
            }
            var selected = items.First(item => Equals(item.Tag, _fishAudioModel));
            if (!ReferenceEquals(SettingsFishAudioModelBox.SelectedItem, selected))
                SettingsFishAudioModelBox.SelectedItem = selected;
            SettingsFishAudioModelHint.Text = T(FishAudioModelCatalog.Find(_fishAudioModel).Description);
        }
        finally { _updatingFishModel = false; }
    }

    private async void SettingsFishAudioModelBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingFishModel || !_fishSettingsLoaded || _updatingTtsEngine
            || SettingsFishAudioModelBox.SelectedItem is not ComboBoxItem { Tag: string model }
            || model == _fishAudioModel) return;
        var version = ++_fishModelSelectionVersion;
        try
        {
            // Invalidate playback and every speculative request before publishing
            // another configuration. Stop does not remove completed cache entries.
            CancelReaderTtsContinuation();
            _readerTts.CancelPreview();
            await _readerTts.StopAsync();
            if (version != _fishModelSelectionVersion) return;
            _fishAudioModel = FishAudioModelCatalog.Normalize(model);
            if (_desktopTtsEngine?.FishSelected == true) _readerTtsSettings.Model = _fishAudioModel;
            _readerTts.UpdateSettings(_readerTtsSettings);
            MarkReaderTtsFishSettingsDirty();
            await PersistReaderTtsSettingsAsync(_readerTtsSettings.Clone(), saveFishSettings: true, _lifetimeCancellation.Token);
            UpdateSettingsFishModelControls();
            ShowSettingsCapsule(T("设置已保存。"), 2200, success: true);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            ShowSettingsCapsule(T("保存听书设置失败：{0}", UiText.Localize(exception.Message)), 4000);
        }
    }
}
