using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Layout;
using SkiaSharp;
using Xunit;

namespace Libzora.Ui.Tests;

[Collection("Settings UI")]
public sealed class ReaderFigurePopupTests(SettingsUiSession session)
{
    [Fact]
    public Task HoveringFigureTableAndFootnotePopupsShowExpectedMediaAndCaption() => Run(async () =>
    {
        await using var scope = await ReaderTestWindow.Create();
        using var host = new NativeReaderHost();
        var chapterPath = Path.Combine(scope.Paths.ReaderCache, "figures.xhtml");
        var img1Path = WritePng(scope.Paths.ReaderCache, "chart1.png", SKColors.SteelBlue);
        var img2Path = WritePng(scope.Paths.ReaderCache, "chart2.png", SKColors.DarkSeaGreen);
        await File.WriteAllTextAsync(chapterPath, $"""
            <?xml version="1.0" encoding="utf-8"?>
            <html xmlns="http://www.w3.org/1999/xhtml"><body>
            <p>正文中引用图 1-1 与表 2.1，以及<a href="#fig-explicit">自定义附图</a>和一条脚注<a class="zy" href="#fn1" id="fnref1">[1]</a>。</p>
            <div class="chatu">
              <img src="{Path.GetFileName(img1Path)}" alt=""/>
              <h5>▲ 图1–1 动物代谢率与其体重的关系</h5>
            </div>
            <table>
              <caption>表 2.1 核心指标</caption>
              <tr><th>指标</th><th>幂律指数</th></tr>
              <tr><td>代谢率</td><td>3/4</td></tr>
            </table>
            <figure id="fig-explicit">
              <img src="{Path.GetFileName(img2Path)}" alt=""/>
              <figcaption>显式链接插图说明</figcaption>
            </figure>
            <p class="zs" id="fn1">这是一条纯文本脚注。</p>
            </body></html>
            """);

        EventHandler<ReaderWebMessageReceivedEventArgs> handler = (_, args) =>
            scope.Call("HandleReaderBridgeMessage", args.Body);
        host.WebMessageReceived += handler;

        try
        {
            scope.Get<ContentControl>("ReaderActiveHostSlot").Content = host;
            scope.Get<Control>("LibraryRoot").IsVisible = false;
            scope.Get<Control>("ReaderRoot").IsVisible = true;
            scope.Set("_readerActiveHost", host);
            scope.Set("_readerDocument", new EpubReaderDocument(scope.Paths.ReaderCache, [chapterPath], [], []));
            scope.Set("_readerChapterIndex", 0);
            await ReaderTests.Render();

            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.NavigationCompleted += (_, args) => { if (args.IsSuccess) ready.TrySetResult(); };
            host.Navigate(new Uri(chapterPath), new ReaderLayoutSettings(), false);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await host.EnsureCompleteLayoutAsync();
            await ReaderTests.Render();

            var layout = (ChapterLayout)typeof(NativeReaderHost)
                .GetField("_layout", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(host)!;

            var popupHost = scope.Get<Popup>("ReaderFootnoteHostPopup");
            var mediaBorder = scope.Get<Border>("ReaderFootnoteMediaBorder");
            var mediaImage = scope.Get<Image>("ReaderFootnoteImage");
            var footnoteText = scope.Get<TextBlock>("ReaderFootnoteText");

            // 1. Plain-text recognized figure ("图 1-1")
            var figZone = Assert.Single(layout.Pages[0].HotZones, z => z.Href.EndsWith("#__libzora-figref-fig-1-1", StringComparison.Ordinal));
            MoveMouseToZone(scope.Window, host, figZone);
            await WaitUntilAsync(() => popupHost.IsOpen && mediaBorder.IsVisible && mediaImage.Source is WriteableBitmap);
            Assert.IsType<WriteableBitmap>(mediaImage.Source);
            Assert.Equal("▲ 图1–1 动物代谢率与其体重的关系", footnoteText.Text);

            // Moving off the hot-zone hides the popup and clears the image source.
            scope.Window.MouseMove(new Point(2, 2));
            await WaitUntilAsync(() => !popupHost.IsOpen);
            Assert.False(mediaBorder.IsVisible);
            Assert.Null(mediaImage.Source);

            // 2. Plain-text recognized table ("表 2.1")
            var tableZone = Assert.Single(layout.Pages[0].HotZones, z => z.Href.EndsWith("#__libzora-figref-tab-2-1", StringComparison.Ordinal));
            MoveMouseToZone(scope.Window, host, tableZone);
            await WaitUntilAsync(() => popupHost.IsOpen && mediaBorder.IsVisible && mediaImage.Source is WriteableBitmap);
            Assert.IsType<WriteableBitmap>(mediaImage.Source);
            Assert.Equal("表 2.1 核心指标", footnoteText.Text);

            // 3. Explicit publisher link ("#fig-explicit")
            var explicitZone = Assert.Single(layout.Pages[0].HotZones, z => z.Href.EndsWith("#fig-explicit", StringComparison.Ordinal));
            MoveMouseToZone(scope.Window, host, explicitZone);
            await WaitUntilAsync(() => popupHost.IsOpen && mediaBorder.IsVisible && footnoteText.Text == "显式链接插图说明");
            Assert.IsType<WriteableBitmap>(mediaImage.Source);

            // 4. Normal text footnote keeps media hidden
            var noteZone = Assert.Single(layout.Pages[0].HotZones, z => z.Kind == HotZoneKind.FootnoteMarker);
            MoveMouseToZone(scope.Window, host, noteZone);
            await WaitUntilAsync(() => popupHost.IsOpen && footnoteText.Text == "这是一条纯文本脚注。");
            Assert.False(mediaBorder.IsVisible);
            Assert.Null(mediaImage.Source);

            // 5. Rapid hover followed by HideReaderFootnotePopup cancels stale async preview
            var hoverPayload = System.Text.Json.JsonSerializer.Serialize(new
            {
                type = "footnoteHover",
                href = figZone.Href,
                footnoteText = figZone.FootnoteText,
                x = figZone.Rect.MidX,
                y = figZone.Rect.MidY,
            });
            scope.Call("ClearReaderFootnoteMediaCache");
            scope.Call("HandleReaderBridgeMessage", hoverPayload);
            scope.Call("HideReaderFootnotePopup");
            await Task.Delay(200);
            await ReaderTests.Render();
            Assert.False(popupHost.IsOpen);
            Assert.Null(mediaImage.Source);
        }
        finally
        {
            host.WebMessageReceived -= handler;
            scope.Call("ClearReaderFootnoteMediaCache");
            scope.Get<ContentControl>("ReaderActiveHostSlot").Content = null;
            scope.Set("_readerActiveHost", null);
        }
    });

    [Fact]
    public Task HoveringExplicitImageLinkWithoutCaptionOrAltShowsImageOnlyPopup() => Run(async () =>
    {
        await using var scope = await ReaderTestWindow.Create();
        using var host = new NativeReaderHost();
        var chapterPath = Path.Combine(scope.Paths.ReaderCache, "image-only.xhtml");
        var imagePath = WritePng(scope.Paths.ReaderCache, "image-only.png", SKColors.SteelBlue);
        await File.WriteAllTextAsync(chapterPath, $"""
            <?xml version="1.0" encoding="utf-8"?>
            <html xmlns="http://www.w3.org/1999/xhtml"><body>
            <p>参见<a href="#fig-bare">插图</a>。</p>
            <figure id="fig-bare"><img src="{Path.GetFileName(imagePath)}" alt=""/></figure>
            </body></html>
            """);

        EventHandler<ReaderWebMessageReceivedEventArgs> handler = (_, args) =>
            scope.Call("HandleReaderBridgeMessage", args.Body);
        host.WebMessageReceived += handler;
        try
        {
            scope.Get<ContentControl>("ReaderActiveHostSlot").Content = host;
            scope.Get<Control>("LibraryRoot").IsVisible = false;
            scope.Get<Control>("ReaderRoot").IsVisible = true;
            scope.Set("_readerActiveHost", host);
            scope.Set("_readerDocument", new EpubReaderDocument(scope.Paths.ReaderCache, [chapterPath], [], []));
            scope.Set("_readerChapterIndex", 0);
            await ReaderTests.Render();

            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.NavigationCompleted += (_, args) => { if (args.IsSuccess) ready.TrySetResult(); };
            host.Navigate(new Uri(chapterPath), new ReaderLayoutSettings(), false);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await host.EnsureCompleteLayoutAsync();
            await ReaderTests.Render();

            var layout = (ChapterLayout)typeof(NativeReaderHost)
                .GetField("_layout", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(host)!;
            var zone = Assert.Single(layout.Pages[0].HotZones,
                z => z.Href.EndsWith("#fig-bare", StringComparison.Ordinal));
            Assert.True(string.IsNullOrWhiteSpace(zone.FootnoteText));
            Assert.True(host.TryGetFragmentMediaTarget("fig-bare", out _, out _,
                out var resolvedImage, out var tableIndex, out var caption));
            Assert.Equal(imagePath, resolvedImage);
            Assert.Equal(-1, tableIndex);
            Assert.True(string.IsNullOrWhiteSpace(caption));

            var popup = scope.Get<Popup>("ReaderFootnoteHostPopup");
            var image = scope.Get<Image>("ReaderFootnoteImage");
            MoveMouseToZone(scope.Window, host, zone);
            await WaitUntilAsync(() => popup.IsOpen && image.Source is WriteableBitmap);
            Assert.True(scope.Get<Border>("ReaderFootnoteMediaBorder").IsVisible);
            Assert.False(scope.Get<TextBlock>("ReaderFootnoteText").IsVisible);
            Assert.Equal(string.Empty, scope.Get<TextBlock>("ReaderFootnoteText").Text);

            scope.Window.MouseMove(new Point(2, 2));
            await WaitUntilAsync(() => !popup.IsOpen);
            Assert.Null(image.Source);
        }
        finally
        {
            host.WebMessageReceived -= handler;
            scope.Call("ClearReaderFootnoteMediaCache");
            scope.Get<ContentControl>("ReaderActiveHostSlot").Content = null;
            scope.Set("_readerActiveHost", null);
        }
    });

    private static void MoveMouseToZone(Window window, Control host, PlacedHotZone zone)
    {
        var point = host.TranslatePoint(new Point(zone.Rect.MidX, zone.Rect.MidY), window)!.Value;
        window.MouseMove(point);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            await ReaderTests.Render();
            if (condition()) return;
            await Task.Delay(25);
        }
        Assert.True(condition(), "Timed out waiting for expected desktop popup state.");
    }

    private static string WritePng(string directory, string name, SKColor color)
    {
        var path = Path.Combine(directory, name);
        using var surface = SKSurface.Create(new SKImageInfo(320, 200, SKColorType.Bgra8888, SKAlphaType.Premul));
        surface.Canvas.Clear(color);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    private Task Run(Func<Task> action) => session.Session.Dispatch(async () =>
    {
        await action();
        return true;
    }, CancellationToken.None);
}
