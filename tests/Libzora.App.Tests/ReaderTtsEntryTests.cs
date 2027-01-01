using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Ui.Tests;

[Collection("Settings UI")]
[Trait("Category", "Slow")]
public sealed class ReaderTtsEntryTests(SettingsUiSession session)
{
    [Fact]
    public Task HeaderStartsWithSavedSettingsAndStopsWithoutOpeningSettings()
        => Run(async scope =>
        {
            var engine = new TestEngine();
            var player = new TestPlayer();
            using var service = CreateService(scope, engine, player);
            var saved = new TtsSettings { Voice = "saved-voice", Model = "drama-3", Speed = 1.4, Volume = 72, AutoAdvance = false, PrefetchCount = 0 };
            scope.Set("_readerTtsSettings", saved);
            Click(scope);
            await WaitFor(() => player.Started);
            Assert.False(scope.Get<Popup>("ReaderTtsPopup").IsOpen);
            Assert.Equal("saved-voice", service.Settings.Voice);
            Assert.Equal("drama-3", service.Settings.Model);
            Assert.Equal(1.4, service.Settings.Speed);
            Assert.Equal(72, service.Settings.Volume);
            Assert.False(service.Settings.AutoAdvance);
            Assert.False(scope.Get<Control>("ReaderTtsErrorCapsule").IsVisible);
            service.PauseOrResume();
            await ReaderTests.Render();
            Assert.Equal(TtsPlaybackState.Paused, service.State);
            scope.Get<Button>("ReaderTtsFloatingToggleButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(TtsPlaybackState.Playing, service.State);
            Click(scope);
            await WaitFor(() => service.State == TtsPlaybackState.Stopped);
            Assert.False(scope.Get<Popup>("ReaderTtsPopup").IsOpen);
            Assert.False(scope.Field<bool>("_readerTtsFloatingRequested"));
        });

    [Fact]
    public Task MediaControlsTrackBookAndOptOutWithoutStoppingAudio()
        => Run(async scope =>
        {
            var controls = new TestMediaControls();
            scope.Set("_readerMediaControls", controls);
            using var card = new BookCardViewModel(new Book { Id = Guid.NewGuid(), Title = "听书测试" }, scope.Paths.Data);
            scope.Set("_readerBookCard", card);
            using var service = CreateService(scope, new TestEngine(), new TestPlayer());
            Click(scope);
            await WaitFor(() => controls.Info is not null);
            Assert.Equal(card.Title, controls.Info!.Title);
            Assert.Contains("纸上的时光", controls.Info.Album);
            controls.Dispatch!(TtsMediaCommand.Pause);
            await WaitFor(() => controls.Info?.Paused == true);
            controls.Dispatch!(TtsMediaCommand.Play);
            await WaitFor(() => controls.Info?.Paused == false);
            var check = scope.Get<CheckBox>("ReaderTtsMediaControlsCheck");
            Assert.True(check.IsVisible);
            check.IsChecked = false;
            check.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Null(controls.Info);
            Assert.Equal(TtsPlaybackState.Playing, service.State);
            check.IsChecked = true;
            check.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.NotNull(controls.Info);
            Click(scope);
            await WaitFor(() => controls.Info is null);
        });

    private sealed class TestMediaControls : ITtsMediaControls
    {
        public TtsMediaInfo? Info { get; private set; }
        public Action<TtsMediaCommand>? Dispatch { get; private set; }
        public void Update(TtsMediaInfo info, Action<TtsMediaCommand> dispatch) => (Info, Dispatch) = (info, dispatch);
        public void Clear() => (Info, Dispatch) = (null, null);
        public void Dispose() => Clear();
    }

    [Theory]
    [InlineData(TtsPlaybackState.Generating)]
    [InlineData(TtsPlaybackState.Paused)]
    public Task HeaderStopsLoadingOrPausedSessions(TtsPlaybackState state)
        => Run(async scope =>
        {
            var engine = new TestEngine { HoldSynthesis = state == TtsPlaybackState.Generating };
            var player = new TestPlayer();
            using var service = CreateService(scope, engine, player);
            Click(scope);
            await WaitFor(() => state == TtsPlaybackState.Generating ? engine.SynthesisStarted : player.Started);
            if (state == TtsPlaybackState.Paused) service.PauseOrResume();
            await ReaderTests.Render();
            Assert.Equal(state, service.State);
            Click(scope);
            await WaitFor(() => service.State == TtsPlaybackState.Stopped);
            Assert.False(scope.Get<Popup>("ReaderTtsPopup").IsOpen);
            Assert.False(scope.Get<Control>("ReaderTtsFloatingPanel").IsVisible);
        });

    [Fact]
    public Task MissingFishKeyShowsBottomCapsuleAndRetryDoesNotOpenSettings()
        => Run(async scope =>
        {
            using var engine = new DesktopTtsEngine(new TestEngine(), new FishAudioTtsEngine(() => null)) { FishSelected = true };
            scope.Set("_desktopTtsEngine", engine);
            scope.Set("_fishAudioApiKey", string.Empty);
            using var service = CreateService(scope, engine, new TestPlayer());
            Click(scope);
            await WaitFor(() => scope.Get<Control>("ReaderTtsErrorCapsule").IsVisible);
            Assert.Equal(TtsPlaybackState.Error, service.State);
            Assert.Contains(UiText.Localize(FishAudioTtsEngine.MissingKeyMessage), scope.Get<TextBlock>("ReaderTtsErrorText").Text);
            AssertTerminalUi(scope);
            // The reader error pill must look like every other feedback pill.
            var reference = scope.Get<Border>("SettingsSavedCapsule");
            var capsule = scope.Get<Border>("ReaderTtsErrorCapsule");
            Assert.Equal(reference.CornerRadius, capsule.CornerRadius);
            Assert.Equal(reference.BoxShadow, capsule.BoxShadow);
            Assert.NotNull(reference.Background);
            Assert.NotNull(capsule.Background);
            var body = capsule.Parent as Control;
            Assert.NotNull(body);
            Assert.InRange(capsule.Bounds.Center.X, body!.Bounds.Width / 2 - 2, body.Bounds.Width / 2 + 2);
            Assert.True(capsule.Bounds.Bottom <= body.Bounds.Height);
            scope.Get<Button>("ReaderTtsErrorCloseButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(400);
            await ReaderTests.Render();
            Assert.False(capsule.IsVisible);
            Click(scope);
            await WaitFor(() => capsule.IsVisible);
            AssertTerminalUi(scope);
        });

    [Theory]
    [InlineData("availability")]
    [InlineData("synthesis")]
    [InlineData("playback")]
    [InlineData("empty")]
    public Task FailuresResetControlsAndCanBeRetried(string failure)
        => Run(async scope =>
        {
            var engine = new TestEngine { Failure = failure };
            var player = new TestPlayer { Fail = failure == "playback" };
            using var service = CreateService(scope, engine, player, empty: failure == "empty");
            Click(scope);
            await WaitFor(() => scope.Get<Control>("ReaderTtsErrorCapsule").IsVisible);
            Assert.True(service.State is TtsPlaybackState.Stopped or TtsPlaybackState.Error);
            AssertTerminalUi(scope);
            Assert.NotEmpty(scope.Get<TextBlock>("ReaderTtsErrorText").Text!);
            if (failure == "empty") return;
            engine.Failure = null;
            player.Fail = false;
            Click(scope);
            await WaitFor(() => player.Started);
            Assert.False(scope.Get<Control>("ReaderTtsErrorCapsule").IsVisible);
            Assert.False(scope.Get<Popup>("ReaderTtsPopup").IsOpen);
            await service.StopAsync();
        });

    [Fact]
    public Task ErrorCapsuleWrapsLocalizesAndIsClearedOnReaderExit()
        => Run(async scope =>
        {
            scope.Call("ShowReaderTtsError", (Func<string>)(() => UiText.Get("听书失败：{0}", new string('错', 250))));
            await ReaderTests.Render();
            var capsule = scope.Get<Control>("ReaderTtsErrorCapsule");
            Assert.True(capsule.IsVisible);
            Assert.True(capsule.Bounds.Width <= 640);
            Assert.True(scope.Get<TextBlock>("ReaderTtsErrorText").Bounds.Height > 20);
            ((App)Avalonia.Application.Current!).ApplyLanguage("en-US");
            scope.Call("UpdateReaderTtsUi");
            Assert.StartsWith("Read", scope.Get<TextBlock>("ReaderTtsErrorText").Text);
            scope.Call("CancelReaderTtsContinuation");
            Assert.False(capsule.IsVisible);
            ((App)Avalonia.Application.Current!).ApplyLanguage("zh-CN");
        });

    private Task Run(Func<ReaderTestWindow, Task> test)
        => session.Session.Dispatch(async () =>
        {
            await using var scope = await ReaderTestWindow.Create();
            scope.Set("_readerTtsEnvironmentChecked", true);
            scope.Set("_fishSettingsLoaded", true);
            scope.Set("_readerTtsSettings", new TtsSettings { PrefetchCount = 0 });
            using var host = await ReaderAppearanceTests.LoadChapter(scope, new());
            var original = scope.Field<TtsService>("_readerTts");
            var originalEngine = scope.Field<DesktopTtsEngine?>("_desktopTtsEngine");
            try { await test(scope); }
            finally
            {
                scope.Call("CancelReaderTtsContinuation");
                scope.Set("_readerTts", original);
                scope.Set("_desktopTtsEngine", originalEngine);
            }
            return true;
        }, CancellationToken.None);

    private static TtsService CreateService(ReaderTestWindow scope, ITtsEngine engine, ITtsAudioPlayer player, bool empty = false)
    {
        var service = new TtsService(engine, new TtsCacheManager(Path.Combine(scope.Paths.Data, "entry-audio")), player,
            () => empty ? null : scope.Call<ReaderTtsDocument?>("GetCurrentReaderTtsDocument"));
        service.StateChanged += (sender, args) => scope.Call("ReaderTts_StateChanged", sender, args);
        scope.Set("_readerTts", service);
        return service;
    }

    private static void Click(ReaderTestWindow scope)
        => scope.Get<Button>("ReaderTtsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void AssertTerminalUi(ReaderTestWindow scope)
    {
        Assert.False(scope.Get<Popup>("ReaderTtsPopup").IsOpen);
        Assert.False(scope.Field<bool>("_readerTtsFloatingRequested"));
        Assert.False(scope.Field<bool>("_readerTtsFloatingStartupShowing"));
        Assert.False(scope.Get<Control>("ReaderTtsFloatingPanel").IsVisible);
        Assert.Equal("听书", AutomationProperties.GetName(scope.Get<Button>("ReaderTtsButton")));
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(30);
            await ReaderTests.Render();
        }
        Assert.True(condition(), "Timed out waiting for reader TTS state.");
        await ReaderTests.Render();
    }

    private sealed class TestEngine : ITtsEngine
    {
        public string? Failure { get; set; }
        public bool HoldSynthesis { get; init; }
        public bool SynthesisStarted { get; private set; }
        public string Id => "offline-entry-test";
        public bool IsAvailable => true;
        public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
            => Failure == "availability" ? throw new InvalidOperationException("offline availability failure") : Task.FromResult(new TtsAvailability(true, "ready"));
        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([]);
        public async Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        {
            SynthesisStarted = true;
            if (HoldSynthesis) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            if (Failure == "synthesis") return TtsResult.Failure("offline synthesis failure");
            var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.wav");
            await File.WriteAllBytesAsync(path, [1, 2, 3], cancellationToken);
            return TtsResult.Success(path);
        }
        public void Dispose() { }
    }

    private sealed class TestPlayer : ITtsAudioPlayer
    {
        public bool Fail { get; set; }
        public bool Started { get; private set; }
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPaused { get; private set; }
        public async Task PlayAsync(string audioPath, CancellationToken cancellationToken = default)
        {
            if (Fail) throw new InvalidOperationException("offline playback failure");
            Started = true;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        public void Pause() => IsPaused = true;
        public void Resume() => IsPaused = false;
        public void Stop() { }
        public void Dispose() { }
    }
}
