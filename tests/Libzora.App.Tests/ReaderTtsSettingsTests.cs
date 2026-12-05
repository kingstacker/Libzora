using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;
namespace Libzora.Ui.Tests;

[Collection("Settings UI")]
[Trait("Category", "Slow")]
public sealed class ReaderTtsSettingsTests(SettingsUiSession session)
{
    [Fact]
    public Task SpeedAndVolumeUpdateTheServiceAndPersistWithoutAnApplyButton()
        => session.Session.Dispatch(async () =>
        {
            await using var scope = await ReaderTestWindow.Create();
            scope.Set("_fishSettingsLoaded", true);
            scope.Set("_readerTtsSettings", new TtsSettings { Pitch = 45 });
            scope.Call("ApplyReaderTtsSettingsToControls");
            var popup = scope.Get<Popup>("ReaderTtsPopup");
            popup.PlacementTarget = scope.Get<Button>("ReaderTtsButton");
            popup.IsOpen = true;
            await ReaderTests.Render();

            scope.Get<Slider>("ReaderTtsSpeedSlider").Value = 1.5;
            scope.Get<Slider>("ReaderTtsVolumeSlider").Value = 60;
            await Task.Delay(700);
            await ReaderTests.Render();

            var service = scope.Field<TtsService>("_readerTts");
            Assert.Equal(1.5, service.Settings.Speed);
            Assert.Equal(60, service.Settings.Volume);
            Assert.Equal(0, service.Settings.Pitch);
            var saved = await new TtsSettingsStore(scope.Paths).LoadAsync();
            Assert.Equal(1.5, saved.Speed);
            Assert.Equal(60, saved.Volume);
            Assert.Equal(0, saved.Pitch);
            Assert.Null(scope.Window.FindControl<Slider>("ReaderTtsPitchSlider"));
            Assert.Null(scope.Window.FindControl<Button>("ReaderTtsApplyButton"));
            Assert.Null(scope.Window.FindControl<Button>("ReaderTtsPlayButton"));
            popup.IsOpen = false;
            return true;
        }, CancellationToken.None);

    [Fact]
    public Task ClosingThePanelFlushesPendingSpeedAndVolume()
        => session.Session.Dispatch(async () =>
        {
            await using var scope = await ReaderTestWindow.Create();
            scope.Set("_fishSettingsLoaded", true);
            var popup = scope.Get<Popup>("ReaderTtsPopup");
            popup.PlacementTarget = scope.Get<Button>("ReaderTtsButton");
            popup.IsOpen = true;
            await ReaderTests.Render();

            scope.Get<Slider>("ReaderTtsSpeedSlider").Value = 1.3;
            scope.Get<Slider>("ReaderTtsVolumeSlider").Value = 70;
            await ReaderTests.Render();
            popup.IsOpen = false;
            await Task.Delay(700);
            await ReaderTests.Render();

            var saved = await new TtsSettingsStore(scope.Paths).LoadAsync();
            Assert.Equal(1.3, saved.Speed);
            Assert.Equal(70, saved.Volume);
            Assert.Equal(1.3, scope.Field<TtsService>("_readerTts").Settings.Speed);
            Assert.Equal(70, scope.Field<TtsService>("_readerTts").Settings.Volume);
            return true;
        }, CancellationToken.None);

    [Fact]
    public Task KeyAndCustomVoicesAreSearchableAndSavedInApplicationSettings()
        => session.Session.Dispatch(async () =>
        {
            await using var scope = await ReaderTestWindow.Create();
            var expander = scope.Get<Expander>("SettingsTtsExpander");
            var popup = scope.Get<Popup>("ReaderTtsPopup");
            var keyBox = scope.Get<TextBox>("ReaderFishAudioKeyBox");
            Assert.Contains(expander, keyBox.GetLogicalAncestors());
            Assert.DoesNotContain(popup, keyBox.GetLogicalAncestors());
            Assert.Contains(expander, scope.Get<TextBox>("ReaderFishAudioCustomId").GetLogicalAncestors());
            var results = scope.Call<List<SettingsSearchResult>>("BuildSettingsSearchResults", "听书");
            Assert.Contains(results, result => ReferenceEquals(result.Expander, expander));

            expander.IsExpanded = true;
            await scope.Call<Task>("EnsureFishAudioSettingsLoadedAsync");
            var key = Guid.NewGuid().ToString("N");
            keyBox.Text = key;
            await ReaderTests.Render();
            scope.Get<Button>("SettingsFishAudioSaveButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(700);
            await ReaderTests.Render();
            var store = scope.Field<FishAudioSettingsStore>("_fishAudioSettingsStore");
            Assert.Equal(key, (await store.LoadAsync()).ApiKey);
            Assert.True(string.IsNullOrEmpty(keyBox.Text));

            scope.Get<TextBox>("ReaderFishAudioCustomName").Text = "测试声音";
            scope.Get<TextBox>("ReaderFishAudioCustomId").Text = "voice-test";
            scope.Get<Button>("ReaderFishAudioCustomSave").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(700);
            await ReaderTests.Render();
            Assert.Contains((await store.LoadAsync()).CustomVoices, voice => voice.Id == "voice-test" && voice.Name == "测试声音");
            Assert.True(scope.Get<Control>("SettingsSavedCapsule").IsVisible);
            Assert.Contains("音色已保存", scope.Get<TextBlock>("SettingsSavedCapsuleText").Text);

            var deleteButton = new Button { DataContext = new TtsVoiceInfo("voice-test", "测试声音") };
            scope.Call("SettingsFishVoiceDeleteButton_Click", deleteButton, new RoutedEventArgs());
            await ReaderTests.Render();
            Assert.Contains("destructive", scope.Get<Button>("ConfirmationOkButton").Classes);
            scope.Get<Button>("ConfirmationOkButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(700);
            await ReaderTests.Render();
            Assert.DoesNotContain((await store.LoadAsync()).CustomVoices, voice => voice.Id == "voice-test");
            Assert.False(scope.Get<ItemsControl>("SettingsFishCustomVoiceList").IsVisible);
            return true;
        }, CancellationToken.None);

    [Fact]
    public Task TurningAPageResumesReadingFromTheNewPosition()
        => session.Session.Dispatch(async () =>
        {
            await using var scope = await ReaderTestWindow.Create();
            scope.Set("_readerTtsEnvironmentChecked", true);
            scope.Set("_fishSettingsLoaded", true);
            using var host = await ReaderAppearanceTests.LoadChapter(scope, new());
            var oldService = scope.Field<TtsService>("_readerTts");
            var engine = new CountingEngine();
            var player = new HoldingPlayer();
            using var service = new TtsService(
                engine,
                new TtsCacheManager(Path.Combine(scope.Paths.Data, "resume-audio")),
                player,
                () => scope.Call<ReaderTtsDocument?>("GetCurrentReaderTtsDocument"));
            scope.Set("_readerTts", service);
            try
            {
                await scope.Call<Task>("StartReaderTtsWithSavedSettingsAsync", "启动听书失败：{0}", true);
                await player.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var firstRequestCount = engine.RequestCount;

                await scope.Call<Task>("TurnReaderPageAsync", 1, false);
                await ReaderTests.Render();
                await Task.Delay(2500);
                await ReaderTests.Render();

                Assert.True(engine.RequestCount > firstRequestCount,
                    "Reading should restart after the page settles.");
                Assert.True(service.State is TtsPlaybackState.Playing or TtsPlaybackState.Generating);
            }
            finally
            {
                scope.Call("CancelReaderTtsContinuation");
                await service.StopAsync();
                scope.Set("_readerTts", oldService);
            }
            return true;
        }, CancellationToken.None);

    private sealed class CountingEngine : ITtsEngine
    {
        private int _requestCount;
        public int RequestCount => Volatile.Read(ref _requestCount);
        public string Id => FishAudioTtsEngine.ProviderId;
        public bool IsAvailable => true;
        public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new TtsAvailability(true, "ready"));
        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([]);
        public async Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _requestCount);
            var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mp3");
            await File.WriteAllBytesAsync(path, [1, 2, 3], cancellationToken);
            return TtsResult.Success(path);
        }
        public void Dispose() { }
    }

    private sealed class HoldingPlayer : ITtsAudioPlayer
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPaused => false;
        public async Task PlayAsync(string audioPath, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        public void Pause() { }
        public void Resume() { }
        public void Stop() { }
        public void Dispose() { }
    }
}
