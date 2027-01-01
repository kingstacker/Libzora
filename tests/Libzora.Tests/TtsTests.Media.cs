using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class TtsTests
{
    [Fact]
    public async Task MediaControlsDefaultOnForOlderSettingsAndRoundTripOptOut()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppPaths(root);
            paths.EnsureDirectories();
            await File.WriteAllTextAsync(Path.Combine(paths.Data, "tts-settings.json"), "{\"Speed\":1.25}");
            var store = new TtsSettingsStore(paths);
            var settings = await store.LoadAsync();
            Assert.True(settings.SystemMediaControls);
            settings.SystemMediaControls = false;
            await store.SaveAsync(settings.Clone());
            var loaded = await store.LoadAsync();
            Assert.False(loaded.SystemMediaControls);
            Assert.Equal(1.25, loaded.Speed);
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task MediaControlsFollowPlaybackBoundariesAndRejectObsoleteCommands()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var player = new LivePlayer();
            var document = new ReaderTtsDocument("chapter", "第一句。第二句。", 0,
                (_, _) => Task.CompletedTask, () => { });
            using var service = new TtsService(new FakeEngine(), new TtsCacheManager(root), player, () => document);
            TtsMediaInfo? Media() => service.GetMediaInfo("书名", "作者", "序章", "cover.jpg");
            Assert.Null(Media());
            var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            service.StateChanged += (_, args) =>
            {
                if (args.State == TtsPlaybackState.Playing && args.SegmentIndex == 2) second.TrySetResult();
            };
            await service.StartAsync(new TtsSettings { Speed = 1.25 });
            await player.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var first = Assert.IsType<TtsMediaInfo>(Media());
            Assert.Equal("序章 · 1/2", first.Album);
            Assert.Equal(1.25, first.Speed);
            Assert.Equal("cover.jpg", first.CoverPath);
            bool Send(TtsMediaCommand command) => service.TryHandleMediaCommand(first.Generation, command);
            Assert.False(Send(TtsMediaCommand.Previous));
            Assert.False(Send(TtsMediaCommand.Play));
            Assert.True(Send(TtsMediaCommand.Pause));
            Assert.True(Media()!.Paused);
            Assert.True(player.IsPaused);
            Assert.False(Send(TtsMediaCommand.Pause));
            Assert.False(Send(TtsMediaCommand.Next));
            Assert.True(Send(TtsMediaCommand.Play));
            Assert.False(player.IsPaused);
            Assert.True(Send(TtsMediaCommand.Next));
            await second.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("序章 · 2/2", Media()!.Album);
            Assert.False(Send(TtsMediaCommand.Next));
            Assert.True(Media()!.Allows(TtsMediaCommand.Previous));
            var settings = service.Settings;
            settings.SystemMediaControls = false;
            service.UpdateSettings(settings);
            Assert.Null(Media());
            Assert.False(Send(TtsMediaCommand.Toggle));
            Assert.Equal(TtsPlaybackState.Playing, service.State);
            settings.SystemMediaControls = true;
            service.UpdateSettings(settings);
            Assert.NotNull(Media());
            await service.StopAsync();
            Assert.Null(Media());
            var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            service.StateChanged += (_, args) => { if (args.State == TtsPlaybackState.Playing) restarted.TrySetResult(); };
            await service.StartAsync(settings);
            await restarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotEqual(first.Generation, Media()!.Generation);
            Assert.False(Send(TtsMediaCommand.Pause));
            await service.StopAsync();
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task ChapterTransitionKeepsMetadataButRejectsCommandsUntilPlaybackResumes()
    {
        var root = CreateTemporaryDirectory();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var document = new ReaderTtsDocument("one", "第一章。", 0, (_, _) => Task.CompletedTask, () => { });
            var changing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var advances = 0;
            using var service = new TtsService(new FakeEngine(), new TtsCacheManager(root), new FakePlayer(),
                () => document, async token =>
                {
                    advances++;
                    changing.TrySetResult();
                    await release.Task.WaitAsync(token);
                    document = document with { Key = "two", Text = "第二章。" };
                    return true;
                });
            service.StateChanged += (_, args) => { if (args.State == TtsPlaybackState.Stopped) ended.TrySetResult(); };
            await service.StartAsync(new TtsSettings { AutoAdvance = true });
            await changing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var gap = Assert.IsType<TtsMediaInfo>(service.GetMediaInfo("书", "作者", "一", null));
            Assert.Equal(TtsMediaCommand.None, gap.Commands);
            Assert.False(service.TryHandleMediaCommand(gap.Generation, TtsMediaCommand.Toggle));
            service.StopAfterCurrentChapter = true;
            release.SetResult();
            await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, advances);
            Assert.Null(service.GetMediaInfo("书", "作者", "二", null));
        }
        finally { release.TrySetCanceled(); DeleteTemporaryDirectory(root); }
    }

    [Fact]
    public async Task SelectionAndInitialSynthesisNeverClaimNowPlaying()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var player = new LivePlayer();
            var doc = new ReaderTtsDocument("chapter", "选区。", 0, (_, _) => Task.CompletedTask, () => { });
            using var service = new TtsService(new FakeEngine(), new TtsCacheManager(root), player, () => doc);
            await service.StartSelectionAsync(doc, new TtsSettings());
            await player.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(service.GetMediaInfo("书", "", "", null));
            await service.StopAsync();
            var engine = new FakeEngine { BlockGeneration = true };
            using var loading = new TtsService(engine, new TtsCacheManager(root), new FakePlayer(), () => doc);
            await loading.StartAsync(new TtsSettings());
            await engine.GenerationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(loading.GetMediaInfo("书", "", "", null));
            await loading.StopAsync();
        }
        finally { DeleteTemporaryDirectory(root); }
    }
}
