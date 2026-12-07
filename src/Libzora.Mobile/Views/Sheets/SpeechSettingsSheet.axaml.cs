using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Mobile.Views.Sheets;

/// <summary>Device speech and Fish Audio choices are kept independently.</summary>
public partial class SpeechSettingsSheet : UserControl
{
    private readonly TtsSettingsStore? _store;
    private readonly TtsSettings? _settings;
    private readonly Action? _saved;
    private readonly Action<string>? _error;
    private MobileServices? _services;
    private Func<Task>? _stop;
    private string _savedKey = string.Empty;
    private IReadOnlyList<TtsVoiceInfo> _customVoices = [];
    private CancellationTokenSource? _previewCancellation;
    private bool _ready;

    public SpeechSettingsSheet() => InitializeComponent();

    public SpeechSettingsSheet(TtsSettingsStore store, TtsSettings settings,
        IReadOnlyList<TtsVoiceInfo> voices, Action saved, Action<string> error)
    {
        _store = store;
        _settings = settings;
        _saved = saved;
        _error = error;
        InitializeComponent();
        var items = new List<ComboBoxItem>
        {
            new() { Content = UiText.Get("系统默认（中文）"), Tag = TtsOptions.DefaultVoice }
        };
        items.AddRange(voices.Select(voice => new ComboBoxItem
        {
            Content = string.IsNullOrWhiteSpace(voice.Culture) ? voice.Name : $"{voice.Name} · {voice.Culture}",
            Tag = voice.Id
        }));
        VoiceBox.ItemsSource = items;
        VoiceBox.SelectedItem = items.FirstOrDefault(item => (string?)item.Tag == settings.Voice) ?? items[0];
        VoiceHint.Text = UiText.Get(voices.Count == 0
            ? "没有获取到语音列表，将使用设备默认语音。"
            : "语音由设备提供，可以在系统设置中下载更多语音。");
        SpeedSlider.Value = settings.Speed;
        SpeedText.Text = $"{settings.Speed:0.0}×";
        Unloaded += (_, _) => _previewCancellation?.Cancel();
    }

    public static async Task<SpeechSettingsSheet> CreateAsync(MobileServices services, TtsSettingsStore store,
        Func<Task>? stop, Action saved, Action<string> error, CancellationToken cancellationToken = default)
    {
        var settings = await store.LoadAsync(cancellationToken);
        IReadOnlyList<TtsVoiceInfo> voices = [];
        if (services.CreateTtsEngine is { } create)
        {
            using var system = create();
            voices = await system.GetVoicesAsync(cancellationToken);
        }
        var sheet = new SpeechSettingsSheet(store, settings, voices, saved, error)
        {
            _services = services, _stop = stop
        };
        sheet.ProviderPanel.IsVisible = services.FishAudioSettings is not null;
        if (services.FishAudioSettings is { } fishStore)
        {
            var fish = await fishStore.LoadAsync(cancellationToken);
            sheet._savedKey = fish.ApiKey;
            sheet._customVoices = fish.CustomVoices;
            sheet.ProviderBox.SelectedIndex = fish.Selected ? 1 : 0;
            var models = FishAudioModelCatalog.Models.Select(model => new ComboBoxItem { Content = model.Name, Tag = model.Id }).ToArray();
            sheet.FishModelBox.ItemsSource = models;
            sheet.FishModelBox.SelectedItem = models.First(item => Equals(item.Tag, fish.Model));
            var fishVoices = FishAudioTtsEngine.PresetVoices.Concat(fish.CustomVoices).Select(voice =>
                new ComboBoxItem { Content = UiText.Localize(voice.Name), Tag = voice.Id }).ToArray();
            sheet.FishVoiceBox.ItemsSource = fishVoices;
            sheet.FishVoiceBox.SelectedItem = fishVoices.FirstOrDefault(item => Equals(item.Tag, fish.Voice)) ?? fishVoices[0];
            sheet.ApiKeyBox.PlaceholderText = UiText.Get(fish.ApiKey.Length > 0 ? "已保存，留空保持不变" : "输入 API Key");
        }
        sheet._ready = true;
        sheet.UpdateProviderControls();
        return sheet;
    }

    private bool FishSelected => ProviderBox.SelectedIndex == 1;
    private string Model => FishAudioModelCatalog.Normalize((FishModelBox.SelectedItem as ComboBoxItem)?.Tag as string);

    private void UpdateProviderControls()
    {
        FishPanel.IsVisible = FishSelected;
        SystemPanel.IsVisible = !FishSelected;
        FishModelHint.Text = UiText.Get(FishAudioModelCatalog.Find(Model).Description);
        PreviewButton.IsVisible = _services?.CreateTtsPlayer is not null;
    }

    private async void OnConfigurationChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        _previewCancellation?.Cancel();
        UpdateProviderControls();
        try { if (_stop is not null) await _stop(); }
        catch (Exception exception) { _error?.Invoke(UiText.Localize(exception.Message)); }
    }

    private void OnSpeedChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (SpeedText is not null) SpeedText.Text = $"{e.NewValue:0.0}×";
    }

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_store is null || _settings is null) return;
        using var operation = MobileDataCoordinator.TryBeginOperation();
        if (operation is null) return;
        SaveButton.IsEnabled = false;
        try
        {
            _previewCancellation?.Cancel();
            if (_stop is not null) await _stop();
            // The platform voice remains in TtsSettings even while Fish is selected.
            if (VoiceBox.SelectedItem is ComboBoxItem { Tag: string voice }) _settings.Voice = voice;
            _settings.Speed = SpeedSlider.Value;
            await _store.SaveAsync(_settings);
            if (_services?.FishAudioSettings is { } fishStore)
                await fishStore.SaveAsync(FishSelected,
                    (FishVoiceBox.SelectedItem as ComboBoxItem)?.Tag as string ?? FishAudioTtsEngine.PresetVoices[0].Id,
                    string.IsNullOrWhiteSpace(ApiKeyBox.Text) ? _savedKey : ApiKeyBox.Text.Trim(), Model, _customVoices);
            ApiKeyBox.Text = string.Empty;
            _saved?.Invoke();
        }
        catch (Exception exception)
        {
            _error?.Invoke(UiText.Get("保存听书设置失败：{0}", UiText.Localize(exception.Message)));
            SaveButton.IsEnabled = true;
        }
    }

    private async void OnPreviewClick(object? sender, RoutedEventArgs e)
    {
        if (_services?.CreateTtsPlayer is not { } createPlayer || _settings is null) return;
        _previewCancellation?.Cancel();
        using var cts = new CancellationTokenSource();
        _previewCancellation = cts;
        string? audio = null;
        PreviewButton.IsEnabled = false;
        try
        {
            if (_stop is not null) await _stop();
            var key = string.IsNullOrWhiteSpace(ApiKeyBox.Text) ? _savedKey : ApiKeyBox.Text.Trim();
            using var engine = FishSelected ? new FishAudioTtsEngine(() => key) : _services.CreateTtsEngine!();
            using var player = createPlayer();
            var voice = ((FishSelected ? FishVoiceBox : VoiceBox).SelectedItem as ComboBoxItem)?.Tag as string ?? TtsOptions.DefaultVoice;
            var sample = TtsService.GetPreviewText(voice, _settings.VoiceCulture);
            var options = new TtsOptions { Provider = engine.Id, Model = Model, Voice = voice,
                Language = sample.StartsWith("Hello", StringComparison.Ordinal) ? "en-US" : "zh-CN",
                AudioFormat = FishSelected ? "mp3" : "wav", RatePercent = (int)Math.Round((SpeedSlider.Value - 1) * 100) };
            var generated = await engine.SynthesizeAsync(sample, options, cts.Token);
            audio = generated.AudioPath;
            cts.Token.ThrowIfCancellationRequested();
            if (!generated.IsSuccess || audio is null) throw new InvalidOperationException(generated.ErrorMessage);
            await player.PlayAsync(audio, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception exception) { _error?.Invoke(UiText.Localize(exception.Message)); }
        finally
        {
            if (audio is not null) { try { File.Delete(audio); } catch (IOException) { } }
            if (ReferenceEquals(_previewCancellation, cts)) _previewCancellation = null;
            PreviewButton.IsEnabled = true;
        }
    }
}
