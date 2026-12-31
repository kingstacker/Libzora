using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Libzora.ApplicationServices;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile.Views;
using Xunit;

namespace Libzora.Mobile.Tests;

[Collection("Mobile UI")]
public sealed class ReaderSpeechEntryTests(MobileUiSession session)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task ToolbarDirectlyStartsOrReportsFailureWithoutASettingsSheet(bool fail, bool cacheWhilePlaying)
        => session.Session.Dispatch(async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "libzora-mobile-speech-entry-" + Guid.NewGuid().ToString("N"));
            var paths = new AppPaths(root);
            paths.EnsureDirectories();
            var engine = new OfflineEngine(fail);
            var player = new HoldingPlayer();
            var services = new MobileServices(paths, new Protector(), new BookMetadataService(),
                new UnavailableBookFormatConverter(), new NoFileImportSource(),
                CreateTtsEngine: () => engine, CreateTtsPlayer: () => player);
            using var modules = MobileComposition.Create(services);
            await modules.Reader.Data.InitializeAsync();
            await modules.Reader.TtsSettings.SaveAsync(new TtsSettings { Voice = "saved-mobile-voice", Speed = 1.3, Volume = 65, AutoAdvance = false, PrefetchCount = 0 });
            var shell = new MobileShell(modules, services, new MobilePreferencesStore(paths));
            var toasts = new List<string>();
            shell.NativeToast = toasts.Add;
            var book = new Book { Id = Guid.NewGuid(), Title = "离线听书入口测试" };
            var file = new BookFile { Id = Guid.NewGuid(), BookId = book.Id, Format = "epub", RelativePath = "synthetic.epub" };
            book.Files = [file];
            var reader = new ReaderPage(book, modules, shell);
            reader.UseNativeFrontend();
            using var host = new NativeReaderHost();
            var chapter = Path.Combine(root, "chapter.xhtml");
            await File.WriteAllTextAsync(chapter, "<html><body><p>这是用于听书控制验证的合成正文。不会发送到任何在线服务。</p></body></html>");
            Set(reader, "_readerHost", host);
            Set(reader, "_started", true);
            Set(reader, "_ready", true);
            Set(reader, "_bookFile", file);
            var nextChapter = Path.Combine(root, "next.xhtml");
            await File.WriteAllTextAsync(nextChapter, "<html><body><p>这是尚未播放的测试章节。</p></body></html>");
            Set(reader, "_epubDocument", new EpubReaderDocument(root, [chapter, nextChapter], [], ["合成章节", "缓存章节"]));
            reader.FindControl<ContentControl>("ReaderHostSlot")!.Content = host;
            var window = new Window { Width = 390, Height = 844, Content = reader };
            try
            {
                window.Show();
                await Render();
                var navigated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                host.NavigationCompleted += (_, args) => { if (args.IsSuccess) navigated.TrySetResult(); };
                host.Navigate(new Uri(chapter), new ReaderLayoutSettings(), false);
                await navigated.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await host.EnsureCompleteLayoutAsync();
                await Render();
                await reader.NativeToggleSpeechAsync();
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!(fail ? toasts.Count > 0 : player.Started) && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(30);
                    await Render();
                }
                Assert.False(shell.FindControl<Control>("SheetScope")!.IsVisible);
                if (fail)
                {
                    Assert.Contains(toasts, text => text.Contains("offline mobile failure"));
                    Assert.Equal(TtsPlaybackState.Error, reader.GetNativeState().SpeechState);
                    Assert.False(Get<bool>(reader, "_speechPreparing"));
                    Assert.False(Get<bool>(reader, "_speechExpanded"));
                    Assert.False(reader.FindControl<Control>("SpeechDock")!.IsVisible);
                    Assert.False(reader.FindControl<Control>("SpeechBar")!.IsVisible);
                }
                else
                {
                    Assert.True(player.Started);
                    Assert.Equal(TtsPlaybackState.Playing, reader.GetNativeState().SpeechState);
                    var speech = Get<Libzora.ApplicationServices.Tts.TtsService>(reader, "_tts");
                    Assert.Equal("saved-mobile-voice", speech.Settings.Voice);
                    var media = Assert.IsType<TtsMediaInfo>(reader.NativeSpeechMediaInfo("测试章"));
                    Assert.Equal(book.Title, media.Title);
                    Assert.Equal(1.3, media.Speed);
                    Assert.Null(reader.NativeSpeechSegmentTime());
                    var clockReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    reader.NativeStateChanged += _ =>
                    {
                        if (reader.NativeSpeechSegmentTime() is (2.5, 9.0)) clockReady.TrySetResult();
                    };
                    player.StartClock(2.5, 9);
                    await clockReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    reader.NativeHandleMediaCommand(media.Generation, TtsMediaCommand.Pause);
                    Assert.True(reader.NativeSpeechMediaInfo("测试章")!.Paused);
                    Assert.Equal((2.5, 9.0), reader.NativeSpeechSegmentTime());
                    player.StartClock(10, 9);
                    Assert.Equal((9.0, 9.0), reader.NativeSpeechSegmentTime());
                    player.StartClock(1, 0);
                    Assert.Null(reader.NativeSpeechSegmentTime());
                    player.StartClock(double.NaN, 3);
                    Assert.Null(reader.NativeSpeechSegmentTime());
                    player.StartClock(1, 3);
                    reader.NativeHandleMediaCommand(media.Generation, TtsMediaCommand.Play);
                    Assert.False(player.IsPaused);
                    if (!cacheWhilePlaying)
                    {
                        var settings = speech.Settings;
                        settings.SystemMediaControls = false;
                        await modules.Reader.TtsSettings.SaveAsync(settings);
                        await reader.NativeReloadSpeechSettingsAsync();
                        Assert.Null(reader.NativeSpeechMediaInfo("测试章"));
                        reader.NativeHandleMediaCommand(media.Generation, TtsMediaCommand.Pause);
                        Assert.Equal(TtsPlaybackState.Playing, speech.State);
                    }
                    if (cacheWhilePlaying)
                    {
                        await VerifyExclusiveDownloadAsync(reader, speech);
                    }
                    await reader.NativeToggleSpeechAsync();
                    await Render();
                    Assert.Equal(TtsPlaybackState.Stopped, reader.GetNativeState().SpeechState);
                    Assert.Null(reader.NativeSpeechSegmentTime());
                    Assert.False(shell.FindControl<Control>("SheetScope")!.IsVisible);
                }
            }
            finally
            {
                await reader.NativeStopSpeechAsync();
                ((CancellationTokenSource)Get<object>(reader, "_lifetime")).Cancel();
                window.Close();
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                // Only this test's uniquely created temporary fixture is removed.
                try { Directory.Delete(root, true); } catch (IOException) { }
            }
            return true;
        }, CancellationToken.None);

    private static async Task VerifyExclusiveDownloadAsync(ReaderPage reader, Libzora.ApplicationServices.Tts.TtsService speech)
    {
        static async Task WaitUntilAsync(Func<bool> ready)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!ready() && DateTime.UtcNow < deadline) await Task.Delay(20);
            Assert.True(ready());
        }

        void Start(int[] chapters, bool confirmed, bool valid = true) => reader.NativeStartSpeechCache(
            chapters, speech.Settings, LocalSystemTtsEngine.ProviderId, () => new OfflineEngine(false),
            _ => valid ? Task.CompletedTask : throw new InvalidOperationException("configuration changed"), confirmed);

        Assert.True(reader.NativeSpeechCacheRequiresStop(LocalSystemTtsEngine.ProviderId));
        Assert.False(reader.NativeSpeechCacheRequiresStop(FishAudioTtsEngine.ProviderId));
        Assert.Throws<InvalidOperationException>(() => Start([1], false));
        Assert.Throws<InvalidOperationException>(() => Start([1, 1], true));
        Assert.Throws<InvalidOperationException>(() => Start([100], true));
        Assert.False(reader.NativeGetSpeechCacheState().Running);
        Start([1], true, valid: false);
        await WaitUntilAsync(() => !reader.NativeGetSpeechCacheState().Running);
        Assert.NotNull(reader.NativeGetSpeechCacheState().Error);
        Assert.Equal(TtsPlaybackState.Playing, speech.State);

        await speech.SkipSegmentAsync(1);
        await WaitUntilAsync(() => speech.State == TtsPlaybackState.Playing && speech.SegmentIndex == 2);
        Start([1], true);
        Assert.True(reader.NativeSpeechCacheBlocksPlayback);
        await WaitUntilAsync(() => !reader.NativeGetSpeechCacheState().Running);
        Assert.Null(reader.NativeGetSpeechCacheState().Error);
        Assert.Equal(1, reader.NativeGetSpeechCacheState().Completed);
        Assert.Equal(TtsPlaybackState.Stopped, speech.State);
        Assert.False(reader.NativeSpeechCacheBlocksPlayback);
        await reader.NativeToggleSpeechAsync();
        await WaitUntilAsync(() => speech.State == TtsPlaybackState.Playing);
        Assert.Equal(2, speech.SegmentIndex);
    }

    private static void Set(object target, string name, object? value) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private static T Get<T>(object target, string name) => (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;
    private static async Task Render()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }
    private sealed class Protector : ISecretProtector
    {
        public byte[] Protect(byte[] value) => value.ToArray();
        public byte[] Unprotect(byte[] value) => value.ToArray();
    }
    private sealed class OfflineEngine(bool fail) : ITtsEngine
    {
        public string Id => LocalSystemTtsEngine.ProviderId;
        public bool IsAvailable => true;
        public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default) => Task.FromResult(new TtsAvailability(!fail, fail ? "offline mobile failure" : "ready"));
        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([]);
        public async Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".wav");
            await File.WriteAllBytesAsync(path, [1, 2, 3], cancellationToken);
            return TtsResult.Success(path, "wav");
        }
        public void Dispose() { }
    }
    private sealed class HoldingPlayer : ITtsAudioPlayer, INativeSpeechMediaClock
    {
        private (double Elapsed, double Duration)? _time;
        public event Action? AudioStarted;
        public (double Elapsed, double Duration)? ReadSegmentTime() => _time;
        public void StartClock(double elapsed, double duration)
        {
            _time = (elapsed, duration);
            AudioStarted?.Invoke();
        }

        public bool Started { get; private set; }
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPaused { get; private set; }
        public async Task PlayAsync(string audioPath, CancellationToken cancellationToken = default)
        {
            Started = true;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        public void Pause() => IsPaused = true;
        public void Resume() => IsPaused = false;
        public void Stop() { }
        public void Dispose() { }
    }
}
