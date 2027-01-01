using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;
using Xunit;
namespace Libzora.Ui.Tests;

[Collection("Settings UI")]
[Trait("Category", "Slow")]
public sealed class ReaderTtsSettingsTests(SettingsUiSession session)
{
    [Fact]
    public Task FloatingMenuKeepsSettingsWithoutSentenceButtonsOrPreviewCopy()
        => session.Session.Dispatch(async () =>
        {
            await using var scope = await ReaderTestWindow.Create();
            var popup = scope.Get<Popup>("ReaderTtsPopup");
            var settings = scope.Get<Expander>("SettingsTtsExpander");
            Assert.Null(scope.Window.FindControl<Button>("ReaderTtsPrevSegmentButton"));
            Assert.Null(scope.Window.FindControl<Button>("ReaderTtsNextSegmentButton"));
            Assert.Null(scope.Window.FindControl<TextBlock>("ReaderTtsPreviewSampleText"));
            Assert.Null(scope.Window.FindControl<MenuItem>("ReaderTtsSettingsMenuItem"));
            Assert.DoesNotContain(Assert.IsType<MenuFlyout>(scope.Get<Button>("ReaderMoreButton").Flyout)
                .Items.OfType<MenuItem>(), item => Equals(item.Header, "听书设置"));

            foreach (var name in new[] { "ReaderTtsEngineBox", "ReaderTtsVoiceBox", "ReaderFishAudioVoiceList",
                "ReaderTtsPreviewButton", "ReaderTtsSpeedSlider", "ReaderTtsVolumeSlider",
                "ReaderTtsAutoAdvanceCheck", "ReaderTtsSleepTimerBox" })
            {
                var control = scope.Get<Control>(name);
                Assert.Contains(popup, control.GetLogicalAncestors());
                Assert.DoesNotContain(settings, control.GetLogicalAncestors());
            }
            Assert.Contains(settings, scope.Get<TextBox>("ReaderFishAudioKeyBox").GetLogicalAncestors());
            Assert.Contains(settings, scope.Get<TextBox>("ReaderFishAudioCustomId").GetLogicalAncestors());
            Assert.NotNull(scope.Get<Button>("ReaderTtsFloatingMenuButton"));
            return true;
        }, CancellationToken.None);

    [Fact]
    public Task FishModelIsInApplicationSettingsAndSelectionPersistsIndependently()
        => session.Session.Dispatch(async () =>
        {
            await using var scope = await ReaderTestWindow.Create();
            var original = scope.Field<DesktopTtsEngine?>("_desktopTtsEngine");
            using var engine = new DesktopTtsEngine(new LocalSystemTtsEngine(), new FishAudioTtsEngine(() => null));
            scope.Set("_desktopTtsEngine", engine);
            try
            {
                scope.Set("_readerTtsSettings", new TtsSettings { Voice = "system-voice", Model = "system-model" });
                var store = scope.Field<FishAudioSettingsStore>("_fishAudioSettingsStore");
                await store.SaveAsync(true, FishAudioTtsEngine.PresetVoices[0].Id, string.Empty);
                await scope.Call<Task>("InitializeFishAudioAsync", CancellationToken.None);
                var expander = scope.Get<Expander>("SettingsTtsExpander");
                var modelBox = scope.Get<ComboBox>("SettingsFishAudioModelBox");
                Assert.Contains(expander, modelBox.GetLogicalAncestors());
                Assert.True(scope.Get<Control>("SettingsFishAudioModelPanel").IsVisible);
                Assert.True(scope.Get<Control>("SettingsFishAudioSettingsPanel").IsVisible);
                var models = modelBox.ItemsSource!.Cast<ComboBoxItem>().ToArray();
                Assert.Equal(FishAudioModelCatalog.Models.Select(model => model.Id), models.Select(item => item.Tag));
                Assert.Equal("s3-pro-free", ((ComboBoxItem)modelBox.SelectedItem!).Tag);
                modelBox.SelectedItem = models.Single(item => Equals(item.Tag, "s3-pro"));
                await Task.Delay(700);
                await ReaderTests.Render();
                Assert.Equal("s3-pro", (await store.LoadAsync()).Model);
                Assert.Equal(FishAudioTtsEngine.PresetVoices[0].Id, (await store.LoadAsync()).Voice);
                Assert.Equal("s3-pro", scope.Field<TtsSettings>("_readerTtsSettings").Model);
                var persistedPlatform = await new TtsSettingsStore(scope.Paths).LoadAsync();
                Assert.Equal("system-model", persistedPlatform.Model);
                Assert.Equal("system-voice", persistedPlatform.Voice);
                scope.Get<ComboBox>("SettingsTtsEngineBox").SelectedIndex = 0;
                await Task.Delay(700);
                await ReaderTests.Render();
                Assert.False(scope.Get<Control>("SettingsFishAudioModelPanel").IsVisible);
                Assert.False(scope.Get<Control>("SettingsFishAudioSettingsPanel").IsVisible);
                Assert.Equal("s3-pro", (await store.LoadAsync()).Model);
            }
            finally { scope.Set("_desktopTtsEngine", original); }
            return true;
        }, CancellationToken.None);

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

    [Fact]
    public Task SavingSettingsUnderFishAudioPreservesPlatformVoice()
        => session.Session.Dispatch(async () =>
        {
            await using var scope = await ReaderTestWindow.Create();
            var oldDesktopEngine = scope.Field<DesktopTtsEngine?>("_desktopTtsEngine");
            using var desktopEngine = new DesktopTtsEngine(
                new LocalSystemTtsEngine(),
                new FishAudioTtsEngine(() => null));
            desktopEngine.FishSelected = true;
            scope.Set("_desktopTtsEngine", desktopEngine);
            try
            {
                scope.Set("_fishSettingsLoaded", true);
                scope.Set("_platformTtsVoice", "Tingting");
                scope.Set("_fishAudioVoice", FishAudioTtsEngine.PresetVoices[0].Id);
                scope.Set("_readerTtsSettings", new TtsSettings
                {
                    Voice = FishAudioTtsEngine.PresetVoices[0].Id,
                    AudioFormat = "mp3"
                });
                scope.Call("ApplyReaderTtsSettingsToControls");

                var popup = scope.Get<Popup>("ReaderTtsPopup");
                popup.PlacementTarget = scope.Get<Button>("ReaderTtsButton");
                popup.IsOpen = true;
                await ReaderTests.Render();

                scope.Get<Slider>("ReaderTtsSpeedSlider").Value = 1.4;
                await ReaderTests.Render();
                popup.IsOpen = false;
                await Task.Delay(700);
                await ReaderTests.Render();

                var saved = await new TtsSettingsStore(scope.Paths).LoadAsync();
                Assert.Equal("Tingting", saved.Voice);
                Assert.Equal("wav", saved.AudioFormat);
                Assert.Equal(1.4, saved.Speed);
            }
            finally
            {
                scope.Set("_desktopTtsEngine", oldDesktopEngine);
            }
            return true;
        }, CancellationToken.None);

    [Fact]
    public Task ClearingFishAudioKeyRequiresDestructiveConfirmation()
        => session.Session.Dispatch(async () =>
        {
            await using var scope = await ReaderTestWindow.Create();
            var expander = scope.Get<Expander>("SettingsTtsExpander");
            expander.IsExpanded = true;
            await scope.Call<Task>("EnsureFishAudioSettingsLoadedAsync");

            var keyBox = scope.Get<TextBox>("ReaderFishAudioKeyBox");
            var clearButton = scope.Get<Button>("SettingsFishAudioClearKeyButton");
            var key = Guid.NewGuid().ToString("N");
            keyBox.Text = key;
            await ReaderTests.Render();
            scope.Get<Button>("SettingsFishAudioSaveButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(700);
            await ReaderTests.Render();

            var store = scope.Field<FishAudioSettingsStore>("_fishAudioSettingsStore");
            Assert.Equal(key, (await store.LoadAsync()).ApiKey);
            Assert.True(clearButton.IsVisible);

            clearButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await ReaderTests.Render();
            Assert.Contains("destructive", scope.Get<Button>("ConfirmationOkButton").Classes);
            scope.Get<Button>("ConfirmationCancelButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(200);
            await ReaderTests.Render();
            Assert.Equal(key, (await store.LoadAsync()).ApiKey);
            Assert.True(clearButton.IsVisible);

            clearButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await ReaderTests.Render();
            scope.Get<Button>("ConfirmationOkButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(700);
            await ReaderTests.Render();
            Assert.Equal(string.Empty, (await store.LoadAsync()).ApiKey);
            Assert.False(clearButton.IsVisible);
            return true;
        }, CancellationToken.None);

    [Fact]
    public Task PausedTtsDoesNotAutoResumeOnPageTurnAndRapidTurnsDebounce()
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
                new TtsCacheManager(Path.Combine(scope.Paths.Data, "pause-resume-audio")),
                player,
                () => scope.Call<ReaderTtsDocument?>("GetCurrentReaderTtsDocument"));
            scope.Set("_readerTts", service);
            try
            {
                await scope.Call<Task>("StartReaderTtsWithSavedSettingsAsync", "启动听书失败：{0}", true);
                await player.WaitForPlayCountAsync(1);
                service.PauseOrResume();
                Assert.Equal(TtsPlaybackState.Paused, service.State);
                var pausedRequests = engine.RequestCount;

                await scope.Call<Task>("TurnReaderPageAsync", 1, false);
                await ReaderTests.Render();
                await Task.Delay(2500);
                await ReaderTests.Render();

                Assert.False(scope.Field<bool>("_readerTtsResumePendingAfterUserNavigation"));
                Assert.Equal(TtsPlaybackState.Stopped, service.State);
                Assert.Equal(pausedRequests, engine.RequestCount);

                await scope.Call<Task>("StartReaderTtsWithSavedSettingsAsync", "启动听书失败：{0}", true);
                await player.WaitForPlayCountAsync(2);

                await scope.Call<Task>("TurnReaderPageAsync", 1, false);
                await scope.Call<Task>("TurnReaderPageAsync", 1, false);
                await ReaderTests.Render();
                Assert.True(scope.Field<bool>("_readerTtsResumePendingAfterUserNavigation"));
                Assert.Equal(2, player.PlayCount);

                await player.WaitForPlayCountAsync(3);
                await ReaderTests.Render();

                Assert.False(scope.Field<bool>("_readerTtsResumePendingAfterUserNavigation"));
                Assert.Equal(3, player.PlayCount);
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

    [Fact]
    public Task SelectionPlaybackDoesNotEscalateToFullBookOnPageTurn()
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
                new TtsCacheManager(Path.Combine(scope.Paths.Data, "selection-turn-audio")),
                player,
                () => scope.Call<ReaderTtsDocument?>("GetCurrentReaderTtsDocument"));
            scope.Set("_readerTts", service);
            try
            {
                scope.Set("_readerPendingSelection", "窗外的树影");
                await scope.Call<Task>("SpeakReaderSelectionAsync");
                await player.WaitForPlayCountAsync(1);
                Assert.True(service.IsSelectionPlayback);
                var selectionRequests = engine.RequestCount;

                await scope.Call<Task>("TurnReaderPageAsync", 1, false);
                await ReaderTests.Render();
                await Task.Delay(2500);
                await ReaderTests.Render();

                Assert.False(scope.Field<bool>("_readerTtsResumePendingAfterUserNavigation"));
                Assert.Equal(TtsPlaybackState.Stopped, service.State);
                Assert.Equal(selectionRequests, engine.RequestCount);
            }
            finally
            {
                scope.Call("CancelReaderTtsContinuation");
                await service.StopAsync();
                scope.Set("_readerTts", oldService);
            }
            return true;
        }, CancellationToken.None);

    [Fact]
    public Task PdfReaderActivatesFloatingTtsPanelAndOpensFloatingMenu()
        => session.Session.Dispatch(async () =>
        {
            await using var scope = await ReaderTestWindow.Create();
            scope.Set("_readerTtsEnvironmentChecked", true);
            scope.Set("_fishSettingsLoaded", true);
            var path = PdfFixture.Write(scope.Paths.ReaderCache);
            var library = scope.Field<IBookLibraryService>("_library");
            await library.ImportAsync([path]);
            var book = Assert.Single(await library.SearchAsync());
            using var card = new BookCardViewModel(book, scope.Paths.Data);
            await scope.Call<Task>("OpenPdfReaderAsync", card, book.Files[0], library.GetAbsoluteFilePath(book.Files[0]));
            await scope.Call<Task>("NavigatePdfPageAsync", 2, CancellationToken.None, true);
            await ReaderTests.Render();

            var oldService = scope.Field<TtsService>("_readerTts");
            var engine = new CountingEngine();
            var player = new HoldingPlayer();
            using var service = new TtsService(
                engine,
                new TtsCacheManager(Path.Combine(scope.Paths.Data, "pdf-tts-audio")),
                player,
                () => scope.Call<ReaderTtsDocument?>("GetCurrentReaderTtsDocument"));
            scope.Set("_readerTts", service);
            try
            {
                await scope.Call<Task>("StartReaderTtsWithSavedSettingsAsync", "启动听书失败：{0}", true);
                await player.WaitForPlayCountAsync(1);
                await ReaderTests.Render();

                var floating = scope.Get<Control>("ReaderTtsFloatingPanel");
                Assert.True(floating.IsVisible);
                Assert.Equal("上一页", ToolTip.GetTip(scope.Get<Button>("ReaderTtsFloatingPreviousButton")));
                Assert.Equal("下一页", ToolTip.GetTip(scope.Get<Button>("ReaderTtsFloatingNextButton")));

                scope.Call("ReaderTtsFloatingMenuButton_Click", scope.Get<Button>("ReaderTtsFloatingMenuButton"), new RoutedEventArgs());
                await ReaderTests.Render();
                var popup = scope.Get<Popup>("ReaderTtsPopup");
                Assert.True(popup.IsOpen);
                popup.IsOpen = false;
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
        private int _playCount;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int PlayCount => Volatile.Read(ref _playCount);
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPaused { get; private set; }
        public async Task PlayAsync(string audioPath, CancellationToken cancellationToken = default)
        {
            IsPaused = false;
            Interlocked.Increment(ref _playCount);
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        public async Task WaitForPlayCountAsync(int target)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (PlayCount >= target) return;
                await Task.Delay(20);
            }
            Assert.Fail($"Expected PlayCount >= {target}, actual {PlayCount}.");
        }
        public void Pause() => IsPaused = true;
        public void Resume() => IsPaused = false;
        public void Stop() { }
        public void Dispose() { }
    }
}
