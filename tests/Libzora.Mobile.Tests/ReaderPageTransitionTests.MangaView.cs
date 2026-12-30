using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Libzora.Mobile.Views;
using Libzora.Core;
using Libzora.Layout;
using SkiaSharp;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed partial class ReaderPageTransitionTests
{
    [Fact]
    public Task MangaNoteOnVisibleNeighborUsesItsOwnChapter() => session.Session.Dispatch<bool>(async () =>
    {
        await using var f = await ScrollFixture.Create([200, 1400], webtoon: true);
        await WaitUntil(() => GetField<object?>(f.Host, "_scrollNextChapterPreview") is not null);
        var point = new Point(130, f.NextStart + 50);
        var hit = f.Host.MangaNoteAt(point)!.Value;
        Assert.Equal(f.Chapters[1], hit.Chapter);
        Assert.Equal(0, hit.Anchor.Image);
        Assert.InRange(hit.Anchor.Y, 0.01, 0.09);
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task MangaPointNoteSurvivesZoomSlicingAndChapterJump() => session.Session.Dispatch<bool>(async () =>
    {
        await using var f = await ScrollFixture.Create([3120, 1800], webtoon: true);
        var host = f.Host;
        var reader = f.Reader;
        host.SeekToPixelScroll(930);
        await Render();
        var point = new Point(160, 250);
        var hit = host.MangaNoteAt(point)!.Value;
        Assert.True(hit.Anchor.Y > 0.3);
        Assert.True(MangaPointAnchor.TryParse(hit.Anchor.Encode(), out var decoded));
        Assert.Equal(hit.Anchor, decoded);
        Assert.False(MangaPointAnchor.TryParse("manga-point:0:NaN:0.5", out _));
        Assert.False(MangaPointAnchor.TryParse("manga-point:-1:1:0", out _));
        NativeReaderDialog? dialog = null;
        reader.NativeDialogRequested += value => dialog = value;
        reader.NativePlacePageNote(true);
        var tap = host.TranslatePoint(point, f.Window)!.Value;
        f.Window.MouseDown(tap, MouseButton.Left);
        f.Window.MouseUp(tap, MouseButton.Left);
        Assert.Equal("pageNote", dialog?.Kind);
        var id = dialog!.AnnotationId!.Value;
        await reader.NativeSavePageNoteAsync(id, "manga note", "#FFD54F");
        await reader.NativeRefreshAnnotationsAsync();
        Assert.Equal(id, host.MangaNoteAt(point)?.Existing);
        Assert.Equal("manga note", Assert.Single(reader.NativePageNotes()).Note);
        var saved = Assert.Single(await f.Modules.Reader.Data.GetAnnotationsAsync(f.FileId));
        Assert.Equal(hit.Anchor.Encode(), saved.Fragment);
        Assert.Equal("chapter-0.xhtml", saved.ChapterPath);
        await f.Navigate(1);
        await reader.NativeJumpPageNoteAsync(id);
        await Render();
        Assert.Equal(id, host.MangaNoteAt(new Point(point.X, host.Bounds.Height / 2))?.Existing);
        await host.Configure(new ReaderLayoutSettings { FlowMode = 1, MangaMode = true, MangaFitMode = 1 }, 0, null, false, false);
        host.SetMangaZoom(2);
        Assert.True(host.RevealMangaNote(decoded));
        var center = new Point(host.Bounds.Width / 2, host.Bounds.Height / 2);
        Assert.Equal(id, host.MangaNoteAt(center)?.Existing);
        tap = host.TranslatePoint(center, f.Window)!.Value;
        f.Window.MouseDown(tap, MouseButton.Left);
        f.Window.MouseUp(tap, MouseButton.Left);
        Assert.Equal("editPageNote", dialog?.Kind);
        Assert.Equal(id, dialog?.AnnotationId);
        await reader.NativeEditAnnotationAsync(id, "revised");
        Assert.Equal("revised", Assert.Single(reader.NativePageNotes()).Note);
        await reader.NativeDeleteAnnotationAsync(id);
        Assert.Empty(reader.NativePageNotes());
        Assert.Null(host.MangaNoteAt(center)?.Existing);
        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task MangaPreviewUsesTheRequestedBandAndKeepsWholePageThumbnailsSeparate()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var chapter = Path.Combine(root.FullName, "chapter.xhtml");
            await File.WriteAllTextAsync(chapter, "<html><body><p><img src='strip.png'/></p></body></html>");
            using var strip = new SKBitmap(400, 4000);
            strip.Erase(SKColors.Red);
            strip.Erase(SKColors.Blue, new SKRectI(0, 2000, 400, 4000));
            using var png = strip.Encode(SKEncodedImageFormat.Png, 100);
            await File.WriteAllBytesAsync(Path.Combine(root.FullName, "strip.png"), png.ToArray());
            using var start = SKBitmap.Decode(await Libzora.Reader.MangaThumbnail.LoadAsync(chapter, 0, default, true));
            using var end = SKBitmap.Decode(await Libzora.Reader.MangaThumbnail.LoadAsync(chapter, 1, default, true));
            using var page = SKBitmap.Decode(await Libzora.Reader.MangaThumbnail.LoadAsync(chapter, 0, default));
            Assert.Equal(SKColors.Red, start.GetPixel(30, 100));
            Assert.Equal(SKColors.Blue, end.GetPixel(30, 100));
            Assert.True(start.Width > page.Width);
            Assert.Equal(300, page.Height);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public Task MangaHeightFitCanPanAndEffectsDoNotChangeTheCachedSource() => session.Session.Dispatch<bool>(async () =>
    {
        await using var f = await ScrollFixture.Create([195], flow: 1, webtoon: true);
        var host = f.Host;
        var settings = new ReaderLayoutSettings { MangaMode = true, MangaFitMode = 2 };
        await host.Configure(settings, 0, null, false, false);
        await Render();
        Assert.True(host.CanPanManga);
        host.PanMangaBy(new Vector(200, 100));
        var pan = GetField<Point>(host, "_mangaPan");
        Assert.Equal(200, pan.X, 2);
        Assert.Equal(0, pan.Y, 2);
        async Task<SKColor> Center()
        {
            await Render();
            using var capture = SKBitmap.Decode(await host.CaptureVisiblePageAsync(CancellationToken.None));
            return capture.GetPixel(capture.Width / 2, capture.Height / 2);
        }
        var original = await Center();
        Assert.True(original.Red > 200 && original.Blue < 10);
        await host.Configure(settings with { MangaContrast = 50, MangaSharpness = 50 }, 0, null, false, false);
        var adjusted = await Center();
        Assert.True(adjusted.Red < original.Red && adjusted.Blue > original.Blue);
        await host.Configure(settings, 0, null, false, false);
        Assert.Equal(original, await Center());
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task MangaWidthFitPanRoundTripsThroughStripAndManualZoomSurvivesTurn() => session.Session.Dispatch<bool>(async () =>
    {
        await using var f = await ScrollFixture.Create([3120, 1800], flow: 1, webtoon: true);
        await File.WriteAllTextAsync(f.Chapters[0],
            "<html><body><div><img src='0.png'/></div><div><img src='1.png'/></div></body></html>");
        await f.Navigate(0);
        var host = f.Host;
        var settings = new ReaderLayoutSettings { MangaMode = true, MangaFitMode = 1 };
        await host.Configure(settings, 0, null, false, false);
        Assert.True(host.CanPanManga);
        Assert.Equal(2, host.PageCount);
        host.PanMangaBy(new Vector(0, 600));
        var anchor = Assert.IsType<ReaderContentPosition>(host.CaptureContentPosition());
        Assert.Equal(0, anchor.ImageIndex);
        Assert.Equal(600 / (host.Bounds.Width * 8), anchor.ImageFraction!.Value, 4);
        var strip = settings with { FlowMode = 0, MangaImageGap = 17 };
        await host.Configure(strip, 0, null, false, false);
        Assert.Equal(600, host.GetScrollState().Position, 2);
        var layout = GetField<ChapterLayout>(host, "_layout");
        var start = layout.Pages.SelectMany(p => p.Images.Select(i => (Page: p, Image: i)))
            .First(i => i.Image.SourceImageIndex == 1);
        Assert.Equal(host.Bounds.Width * 8 + 17, start.Page.Index * start.Page.Height + start.Image.Rect.Top, 2);
        await host.Configure(settings, 0, null, false, false);
        Assert.Equal(600, GetField<Point>(host, "_mangaPan").Y, 2);
        var changes = new List<double>();
        host.MangaZoomChanged += changes.Add;
        host.SetMangaZoom(1.75);
        Assert.True(host.TurnPage(1));
        Assert.Equal(1.75, host.MangaZoom);
        Assert.Equal(0, GetField<Point>(host, "_mangaPan").Y);
        host.ResetMangaZoom();
        Assert.Equal(new double[] { 1.75, 1 }, changes);
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task MangaAutoScrollStopsOnManualInputAtBookEndAndOnExit() => session.Session.Dispatch<bool>(async () =>
    {
        await using var f = await ScrollFixture.Create([2300], webtoon: true);
        var host = f.Host;
        var changes = new List<bool>();
        host.MangaAutoScrollChanged += changes.Add;
        host.SetMangaAutoScroll(true);
        await WaitUntil(() => host.GetScrollState().Position > 2);
        host.ScrollByPixel(20);
        Assert.False(host.IsMangaAutoScrolling);
        host.SeekToPixelScroll(10000);
        host.SetMangaAutoScroll(true);
        await WaitUntil(() => !host.IsMangaAutoScrolling);
        host.SeekToPixelScroll(0);
        host.SetMangaAutoScroll(true);
        host.Stop();
        Assert.Equal(new[] { true, false, true, false, true, false }, changes);
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task ProseAutoScrollSwitchesToScrollModeAdvancesAndStopsOnManualInput() => session.Session.Dispatch<bool>(async () =>
    {
        await using var f = await ScrollFixture.Create([60], flow: 1, webtoon: false);
        var host = f.Host;
        var reader = f.Reader;
        Assert.True(host.IsPaginated);
        var changes = new List<bool>();
        host.AutoScrollChanged += changes.Add;

        var shell = GetField<MobileShell>(reader, "_shell");
        shell.Preferences.Update(value => value with { ReaderAutoScrollSpeed = 120 });
        await reader.NativeSetAutoScrollAsync(true);
        Assert.False(host.IsPaginated);
        Assert.True(host.IsAutoScrolling);
        Assert.False(host.IsMangaAutoScrolling);
        Assert.True(reader.GetNativeState().IsAutoScrolling);
        await WaitUntil(() => host.GetScrollState().Position > 2);

        host.ScrollByPixel(15);
        Assert.False(host.IsAutoScrolling);
        Assert.False(reader.GetNativeState().IsAutoScrolling);

        await reader.NativeSetAutoScrollAsync(true);
        Assert.True(host.IsAutoScrolling);
        await reader.PauseAsync();
        Assert.False(host.IsAutoScrolling);
        Assert.Equal(new[] { true, false, true, false }, changes);
        return true;
    }, CancellationToken.None);
}
