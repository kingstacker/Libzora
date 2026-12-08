using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Libzora.ApplicationServices;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Layout;
using Libzora.Mobile.Views;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

namespace Libzora.Mobile.Tests;

[Collection("Mobile UI")]
public sealed class ReaderFigurePopupTests(MobileUiSession session)
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public Task FigureReferenceOpensFloatingCardCanExpandMediaAndCanJumpWithReturn() => session.Session.Dispatch(async () =>
    {
        using var state = await FixtureState.CreateAsync();
        var filler = string.Concat(Enumerable.Range(0, 30).Select(i =>
            $"<p>第{i + 1}段填充正文，" + string.Concat(Enumerable.Repeat("用于把插图推到后续页面的文字内容", 8)) + "</p>"));
        var imgPath = WritePng(state.Root, "metabolism.png", SKColors.CornflowerBlue);
        await File.WriteAllTextAsync(state.ChapterPath, $"""
            <?xml version="1.0" encoding="utf-8"?>
            <html xmlns="http://www.w3.org/1999/xhtml"><body>
            <p>现在，让我们来看看图 1-1 吧。</p>
            {filler}
            <div class="chatu">
              <img src="{Path.GetFileName(imgPath)}" alt=""/>
              <h5>▲ 图1–1 动物代谢率与其体重的关系</h5>
            </div>
            </body></html>
            """);

        await state.LoadChapterAsync();
        var figureZone = Assert.Single(state.Layout.Pages[0].HotZones,
            z => z.Href.EndsWith("#__libzora-figref-fig-1-1", StringComparison.Ordinal));
        var figurePage = state.Layout.GetPageIndexOfFragment("__libzora-figref-fig-1-1");
        Assert.True(figurePage > 0);

        NativeReaderFootnote? published = null;
        var mediaEvents = new List<NativeReaderMedia>();
        state.Reader.NativeFootnoteRequested += note => published = note;
        state.Reader.NativeReaderMediaRequested += mediaEvents.Add;

        // 1. Tapping the figure reference opens the floating card with the chart image, never full-screen directly.
        state.EmitLink(figureZone);
        await WaitUntilAsync(() => published is { Visible: true, Loading: false });

        Assert.NotNull(published);
        Assert.True(published!.Visible);
        Assert.False(published.Loading);
        Assert.True(published.CanJump);
        Assert.Equal("image", published.MediaKind);
        Assert.Equal(imgPath, published.MediaPath);
        Assert.Equal("图1–1", published.Title);
        Assert.Equal("▲ 图1–1 动物代谢率与其体重的关系", published.Text);
        Assert.Empty(mediaEvents);
        Assert.Equal(0, state.Host.CurrentPage);

        // 2. Tapping the image inside the floating card dismisses the card and opens the zoomable media viewer.
        await state.Reader.NativeOpenFootnoteMediaAsync();
        Assert.NotNull(published);
        Assert.False(published!.Visible);
        Assert.Single(mediaEvents);
        Assert.Equal("image", mediaEvents[0].Kind);
        Assert.Equal(imgPath, mediaEvents[0].Path);

        // 3. Re-opening the floating card and tapping the top-right jump button navigates to the figure page with a return pill.
        state.EmitLink(figureZone);
        await WaitUntilAsync(() => published is { Visible: true, MediaKind: "image" });
        await state.Reader.NativeJumpFootnoteAsync();

        Assert.False(published!.Visible);
        Assert.Equal(figurePage, state.Host.CurrentPage);
        Assert.True(state.Reader.GetNativeState().FootnoteReturnVisible);
        var saved = await state.Modules.Reader.Data.GetProgressAsync(state.File.Id);
        Assert.NotNull(saved);
        Assert.Equal(0, saved!.ScrollPosition);

        // 4. Returning restores page 0 and clears the return pill.
        await state.Reader.NativeReturnFromFootnoteAsync();
        Assert.Equal(0, state.Host.CurrentPage);
        Assert.False(state.Reader.GetNativeState().FootnoteReturnVisible);
    }, CancellationToken.None);

    [Fact]
    public Task TableReferenceOpensFloatingCardWithRenderedTableCanExpandAndCanJump() => session.Session.Dispatch(async () =>
    {
        using var state = await FixtureState.CreateAsync();
        var filler = string.Concat(Enumerable.Range(0, 30).Select(i =>
            $"<p>第{i + 1}段填充正文，" + string.Concat(Enumerable.Repeat("用于把表格推到后续页面的文字内容", 8)) + "</p>"));
        await File.WriteAllTextAsync(state.ChapterPath, $"""
            <?xml version="1.0" encoding="utf-8"?>
            <html xmlns="http://www.w3.org/1999/xhtml"><body>
            <p>详细数据参见表 2.1。</p>
            {filler}
            <table>
              <caption>表 2.1 城市规模标度律</caption>
              <tr><th>指标</th><th>指数</th></tr>
              <tr><td>专利数量</td><td>1.15</td></tr>
              <tr><td>基础设施</td><td>0.85</td></tr>
            </table>
            </body></html>
            """);

        await state.LoadChapterAsync();
        var tableZone = Assert.Single(state.Layout.Pages[0].HotZones,
            z => z.Href.EndsWith("#__libzora-figref-tab-2-1", StringComparison.Ordinal));
        var tablePage = state.Layout.GetPageIndexOfFragment("__libzora-figref-tab-2-1");
        Assert.True(tablePage > 0);

        NativeReaderFootnote? published = null;
        var mediaEvents = new List<NativeReaderMedia>();
        state.Reader.NativeFootnoteRequested += note => published = note;
        state.Reader.NativeReaderMediaRequested += mediaEvents.Add;

        state.EmitLink(tableZone);
        await WaitUntilAsync(() => published is { Visible: true, Loading: false, MediaPath.Length: > 0 });

        Assert.NotNull(published);
        Assert.Equal("table", published!.MediaKind);
        Assert.True(published.CanJump);
        Assert.Equal("表 2.1", published.Title);
        Assert.Equal("表 2.1 城市规模标度律", published.Text);
        Assert.True(File.Exists(published.MediaPath));
        var renderedPath = published.MediaPath!;

        // Tapping the table inside the floating card opens full-screen table inspector.
        await state.Reader.NativeOpenFootnoteMediaAsync();
        Assert.False(published.Visible);
        Assert.Single(mediaEvents);
        Assert.Equal("table", mediaEvents[0].Kind);
        Assert.Equal(renderedPath, mediaEvents[0].Path);

        // Re-opening uses the cached table preview and jumping moves to the table page with return pill.
        state.EmitLink(tableZone);
        await WaitUntilAsync(() => published is { Visible: true, Loading: false, MediaPath.Length: > 0 });
        await state.Reader.NativeJumpFootnoteAsync();

        Assert.False(published.Visible);
        Assert.Equal(tablePage, state.Host.CurrentPage);
        Assert.True(state.Reader.GetNativeState().FootnoteReturnVisible);
    }, CancellationToken.None);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 6000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            await Render();
            if (condition()) return;
            await Task.Delay(25);
        }
        Assert.True(condition(), "Timed out waiting for expected mobile floating figure card state.");
    }

    private static async Task Render()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    private static string WritePng(string directory, string name, SKColor color)
    {
        var path = Path.Combine(directory, name);
        using var surface = SKSurface.Create(new SKImageInfo(360, 220, SKColorType.Bgra8888, SKAlphaType.Premul));
        surface.Canvas.Clear(color);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    private sealed class FixtureState : IDisposable
    {
        public required string Root { get; init; }
        public required string ChapterPath { get; init; }
        public required ApplicationModules Modules { get; init; }
        public required BookFile File { get; init; }
        public required ReaderPage Reader { get; init; }
        public required NativeReaderHost Host { get; init; }
        public required Window Window { get; init; }

        public ChapterLayout Layout => (ChapterLayout)typeof(NativeReaderHost)
            .GetField("_layout", PrivateInstance)!.GetValue(Host)!;

        public static async Task<FixtureState> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "libzora-mobile-figref-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var paths = new AppPaths(root);
            var services = new MobileServices(paths, new TestProtector(), new BookMetadataService(),
                new UnavailableBookFormatConverter(), new NoFileImportSource());
            var modules = MobileComposition.Create(services);
            await modules.Reader.Data.InitializeAsync();
            var shell = new MobileShell(modules, services, new MobilePreferencesStore(paths));
            var book = new Book { Id = Guid.NewGuid(), Title = "手机图表浮窗测试" };
            var file = new BookFile { Id = Guid.NewGuid(), BookId = book.Id, Format = "epub", RelativePath = "book.epub" };
            book.Files = [file];
            var reader = new ReaderPage(book, modules, shell);
            reader.UseNativeFrontend();
            var host = new NativeReaderHost { Focusable = false, ReaderObjectsEnabled = true };
            var chapterPath = Path.Combine(root, "chapter.xhtml");

            var handler = typeof(ReaderPage).GetMethod("OnReaderWebMessage", PrivateInstance)!
                .CreateDelegate<EventHandler<ReaderWebMessageReceivedEventArgs>>(reader);
            host.WebMessageReceived += handler;
            reader.FindControl<ContentControl>("ReaderHostSlot")!.Content = host;

            typeof(ReaderPage).GetField("_started", PrivateInstance)!.SetValue(reader, true);
            typeof(ReaderPage).GetField("_readerHost", PrivateInstance)!.SetValue(reader, host);
            typeof(ReaderPage).GetField("_bookFile", PrivateInstance)!.SetValue(reader, file);
            typeof(ReaderPage).GetField("_epubDocument", PrivateInstance)!
                .SetValue(reader, new EpubReaderDocument(root, [chapterPath], [], ["第一章"]));
            typeof(ReaderPage).GetField("_ready", PrivateInstance)!.SetValue(reader, true);
            var clock = typeof(ReaderPage).GetField("_activityClock", PrivateInstance)!.GetValue(reader)!;
            clock.GetType().GetMethod("Pause")!.Invoke(clock, [DateTimeOffset.UtcNow]);

            var window = new Window { Width = 390, Height = 844, Content = reader };
            window.Show();
            await Render();

            return new FixtureState
            {
                Root = root,
                ChapterPath = chapterPath,
                Modules = modules,
                File = file,
                Reader = reader,
                Host = host,
                Window = window,
            };
        }

        public async Task LoadChapterAsync()
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Host.NavigationCompleted += (_, args) => { if (args.IsSuccess) ready.TrySetResult(); };
            Host.Navigate(new Uri(ChapterPath));
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await Host.EnsureCompleteLayoutAsync();
            await Render();
        }

        public void EmitLink(PlacedHotZone zone)
        {
            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                type = "link",
                href = zone.Href,
                footnote = false,
                navigate = false,
                footnoteText = zone.FootnoteText,
                marker = zone.Marker,
                x = zone.Rect.MidX,
                y = zone.Rect.MidY,
                anchor = new
                {
                    x = zone.Rect.Left,
                    y = zone.Rect.Top,
                    width = zone.Rect.Width,
                    height = zone.Rect.Height,
                    viewportWidth = Math.Max(1, Host.Bounds.Width),
                    viewportHeight = Math.Max(1, Host.Bounds.Height),
                },
            });
            typeof(ReaderPage).GetMethod("OnReaderWebMessage", PrivateInstance)!
                .Invoke(Reader, [Host, new ReaderWebMessageReceivedEventArgs(payload)]);
        }

        public void Dispose()
        {
            ((CancellationTokenSource)typeof(ReaderPage).GetField("_lifetime", PrivateInstance)!.GetValue(Reader)!).Cancel();
            Window.Close();
            Host.Dispose();
            Modules.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class TestProtector : ISecretProtector
    {
        public byte[] Protect(byte[] value) => value.ToArray();
        public byte[] Unprotect(byte[] value) => value.ToArray();
    }
}
