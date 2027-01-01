using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Layout;
using SkiaSharp;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed partial class ReaderPageTransitionTests
{
    // Use the async-result overload so assertions after the first await
    // propagate to xUnit rather than returning an unobserved nested Task.
    [Theory]
    [InlineData(MobilePageAnimation.Push)]
    [InlineData(MobilePageAnimation.Curl)]
    public Task NativeChapterDragTracksBothWaysAndCommitsOnlyOnRelease(MobilePageAnimation animation) => session.Session.Dispatch<bool>(async () =>
    {
        await using var f = await ScrollFixture.Create([28, 28, 28], flow: 1,
            configureHost: host => host.PaginatedChapterPreloadEnabled = true);
        await WaitUntil(() => CachedPaginatedLayout(f.Host, f.Chapters[1]) is not null);
        GetField<MobileShell>(f.Reader, "_shell").Preferences.Update(p => p with { ReaderPageAnimation = animation });
        var incoming = CachedPaginatedLayout(f.Host, f.Chapters[1]);
        var outgoing = GetField<ChapterLayout>(f.Host, "_layout");
        f.Host.SeekToBoundary(true);
        await Render();
        var snapshot = f.Reader.FindControl<Image>("TransitionSnapshot")!;
        var slot = f.Reader.FindControl<ContentControl>("ReaderHostSlot")!;
        async Task Drag(int from, int to, int chapter, int page)
        {
            f.Window.MouseDown(new Point(from, 400), MouseButton.Left);
            await Task.Delay(30);
            f.Window.MouseMove(new Point(to, 400));
            await Render();
            Assert.True(snapshot.IsVisible);
            if (animation == MobilePageAnimation.Push) Assert.NotNull(slot.RenderTransform);
            Assert.True(f.Host.IsChapterDragPreviewCurrent(to < from ? 1 : -1));
            Assert.Equal(f.Chapters[chapter], f.Host.LoadedChapterPath);
            Assert.Equal(chapter, GetField<int>(f.Reader, "_chapterIndex"));
            Assert.Equal(page, f.Host.CurrentPage);
            f.Window.MouseUp(new Point(to, 400), MouseButton.Left);
            await WaitUntil(() => !snapshot.IsVisible && slot.RenderTransform is null
                && !GetField<bool>(f.Reader, "_turning")
                && GetField<Task?>(f.Reader, "_activeTransitionTask") is null);
        }

        await Drag(340, 126, 0, outgoing.Pages.Count - 1);
        Assert.Same(incoming, GetField<ChapterLayout>(f.Host, "_layout"));
        Assert.Equal(0, f.Host.CurrentPage);
        await Drag(58, 278, 1, 0);
        Assert.Same(outgoing, GetField<ChapterLayout>(f.Host, "_layout"));
        Assert.Equal(outgoing.Pages.Count - 1, f.Host.CurrentPage);
        Assert.Equal(0, GetField<int>(f.Reader, "_chapterIndex"));
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task NativeChapterDragCancelLeavesPositionAndTurnDirectionUntouched() => session.Session.Dispatch<bool>(async () =>
    {
        await using var f = await ScrollFixture.Create([28, 28, 28], flow: 1,
            configureHost: host => host.PaginatedChapterPreloadEnabled = true);
        await WaitUntil(() => CachedPaginatedLayout(f.Host, f.Chapters[1]) is not null);
        f.Host.SeekToBoundary(true);
        await Render();
        var position = f.Host.GetScrollState();
        var snapshot = f.Reader.FindControl<Image>("TransitionSnapshot")!;
        f.Window.MouseDown(new Point(320, 400), MouseButton.Left);
        await Task.Delay(170);
        f.Window.MouseMove(new Point(290, 400));
        await Render();
        Assert.True(snapshot.IsVisible);
        f.Window.MouseUp(new Point(290, 400), MouseButton.Left);
        await WaitUntil(() => !snapshot.IsVisible && GetField<Task?>(f.Reader, "_activeTransitionTask") is null);
        Assert.Equal(position, f.Host.GetScrollState());
        Assert.False(f.Host.IsChapterDragPreviewCurrent(1));
        Assert.Equal(f.Chapters[0], f.Host.LoadedChapterPath);
        Assert.False(GetField<bool>(f.Reader, "_suppressScrollUpdatesDuringDrag"));
        await f.Reader.TurnAsync(1);
        Assert.Equal(f.Chapters[1], f.Host.LoadedChapterPath);
        Assert.Equal(0, f.Host.CurrentPage);
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task SmartComicSpreadsSeekAndReverseAcrossWidePages() => session.Session.Dispatch<bool>(async () =>
    {
        await using var f = await ScrollFixture.Create([0], flow: 1);
        await PrepareComic(f, direction: 1, preload: false);
        using var bitmap = new SKBitmap(720, 320);
        bitmap.Erase(SKColors.Green);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        await File.WriteAllBytesAsync(Path.Combine(f.Root, "wide.png"), data.ToArray());
        var imgs = Enumerable.Range(0, 8).Select(i => i == 4 ? "wide.png" : "page-0.jpg")
            .Select(path => $"<p><img src='{path}'/></p>");
        await File.WriteAllTextAsync(f.Chapters[0], $"<html><body>{string.Concat(imgs)}</body></html>");
        var settings = GetField<ReaderLayoutSettings>(f.Reader, "_layout") with
        {
            TwoPageMode = true, MangaCoverAlone = true, MangaAutoCrop = false
        };
        SetField(f, "_layout", settings);
        await f.Navigate(0);
        Assert.Equal(8, f.Host.PageCount);
        foreach (var expected in new[] { 1, 3, 4, 5, 7 })
        {
            Assert.True(f.Host.TurnPage(1));
            Assert.Equal(expected, f.Host.CurrentPage);
        }
        Assert.False(f.Host.CanTurn(1));
        foreach (var expected in new[] { 5, 4, 3, 1, 0 })
        {
            Assert.True(f.Host.TurnPage(-1));
            Assert.Equal(expected, f.Host.CurrentPage);
        }
        Assert.False(f.Host.CanTurn(-1));
        f.Host.SeekToRatio(6d / 7);
        Assert.Equal(5, f.Host.CurrentPage);
        await f.Host.Configure(settings with { MangaSmartSpread = false, MangaSpreadOffset = true },
            0, null, false, false);
        f.Host.SeekToBoundary(false);
        foreach (var expected in new[] { 1, 2, 4, 6 })
        {
            Assert.True(f.Host.TurnPage(1));
            Assert.Equal(expected, f.Host.CurrentPage);
        }
        Assert.False(f.Host.CanTurn(1));
        return true;
    }, CancellationToken.None);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ComicSpreadsPreloadAndJumpByReadingGroup(bool rtl) => session.Session.Dispatch<bool>(async () =>
    {
        await using var f = await ScrollFixture.Create([0, 0, 0, 0, 0, 0, 0, 0, 0], flow: 1);
        await PrepareComic(f, direction: rtl ? 1 : 0, preload: false);
        using var bitmap = new SKBitmap(810, 540);
        bitmap.Erase(SKColors.Green);
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 95);
        await File.WriteAllBytesAsync(Path.Combine(f.Root, "page-4.jpg"), data.ToArray());
        await File.WriteAllTextAsync(f.Chapters[7], "<html><body><p><img src='page-7.jpg'/></p>"
            + "<p><img src='page-8.jpg'/></p><p><img src='page-7.jpg'/></p></body></html>");
        var document = GetField<EpubReaderDocument>(f.Reader, "_epubDocument") with
        {
            AuxiliaryChapters = [f.Chapters[2]]
        };
        SetField(f.Reader, "_epubDocument", document);
        SetField(f.Reader, "_auxiliaryChapterPaths", new HashSet<string>([f.Chapters[2]], StringComparer.Ordinal));
        var settings = GetField<ReaderLayoutSettings>(f.Reader, "_layout") with
        {
            TwoPageMode = true, MangaCoverAlone = true, MangaRightToLeft = rtl, MangaAutoCrop = false
        };
        SetField(f, "_layout", settings);
        SetField(f.Reader, "_layout", settings);
        f.Host.SetMangaSpreadDocument(document);
        f.Host.PaginatedMangaPreloadEnabled = true;
        await f.Navigate(0);
        Assert.False(f.Host.IsShowingCompanionSpread);
        await f.Reader.TurnAsync(1);
        Assert.True(f.Host.IsShowingCompanionSpread);
        Assert.Equal(f.Chapters[1], f.Host.LoadedChapterPath);
        await WaitUntil(() => CachedPaginatedLayout(f.Host, f.Chapters[4]) is not null);
        Assert.Null(CachedPaginatedLayout(f.Host, f.Chapters[3]));
        // Directly opening the trailing sheet must not change the next group.
        await f.Navigate(3);
        Assert.True(f.Host.IsShowingCompanionSpread);
        Assert.Equal(0, f.Host.AdjacentReadingChapter(3, -1));
        await WaitUntil(() => CachedPaginatedLayout(f.Host, f.Chapters[4]) is not null);
        Assert.True(f.Host.IsMangaImageWarm(Path.Combine(f.Root, "page-4.jpg")));
        foreach (var (chapter, page) in new[] { (4, 0), (5, 0), (7, 0), (7, 2), (8, 0) })
        {
            await f.Reader.TurnAsync(1);
            Assert.Equal(f.Chapters[chapter], f.Host.LoadedChapterPath);
            Assert.Equal(page, f.Host.CurrentPage);
            Assert.Equal(chapter == 5, f.Host.IsShowingCompanionSpread);
            if (chapter == 4)
            {
                await WaitUntil(() => CachedPaginatedLayout(f.Host, f.Chapters[5]) is not null);
                Assert.True(f.Host.IsMangaImageWarm(Path.Combine(f.Root, "page-5.jpg")));
                Assert.True(f.Host.IsMangaImageWarm(Path.Combine(f.Root, "page-6.jpg")));
            }
        }
        foreach (var (chapter, page) in new[] { (7, 2), (7, 0), (5, 0), (4, 0), (1, 0), (0, 0) })
        {
            await f.Reader.TurnAsync(-1);
            Assert.Equal(f.Chapters[chapter], f.Host.LoadedChapterPath);
            Assert.Equal(page, f.Host.CurrentPage);
        }
        return true;
    }, CancellationToken.None);

    private static async Task PrepareComic(ScrollFixture f, int direction, bool preload = true)
    {
        for (var index = 0; index < f.Chapters.Length; ++index)
        {
            using var bitmap = new SKBitmap(540, 810);
            bitmap.Erase(new SKColor((byte)(45 + index * 10), 80, 95));
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, 85);
            await File.WriteAllBytesAsync(Path.Combine(f.Root, $"page-{index}.jpg"), data.ToArray());
            await File.WriteAllTextAsync(f.Chapters[index],
                $"<html><body><p><img src='page-{index}.jpg'/></p></body></html>");
        }
        GetField<MobileShell>(f.Reader, "_shell").Preferences.Update(p => p with
        {
            MangaMode = true, MangaDirection = direction, MangaAutoCrop = true,
            ReaderPageAnimation = MobilePageAnimation.None
        });
        var settings = GetField<ReaderLayoutSettings>(f.Reader, "_layout") with
        {
            MangaMode = true, MangaAutoCrop = true
        };
        SetField(f.Reader, "_layout", settings);
        SetField(f, "_layout", settings);
        f.Host.ReaderObjectsEnabled = true;
        f.Host.PaginatedMangaPreloadEnabled = preload;
        // ScrollFixture initially navigates as prose. Install the comic settings
        // before enabling preload so an old prose worker cannot skew the probe.
        await f.Navigate(0);
        f.Host.PaginatedChapterPreloadEnabled = true;
        await f.Navigate(0);
    }

    // Headless MouseDown also exercises the desktop host's distinct double-click
    // handler. Route touch through the mobile surface and child host instead.
    private static void ComicTouch(ScrollFixture f, int x)
    {
        var point = new Point(x, 420);
        var pointer = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Touch, isPrimary: true);
        f.Host.RaiseEvent(new PointerPressedEventArgs(f.Host, pointer, f.Window, point, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None, 1));
        f.Host.RaiseEvent(new PointerReleasedEventArgs(f.Host, pointer, f.Window, point, 1,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
            KeyModifiers.None, MouseButton.Left));
    }

    [Theory]
    [InlineData(0, 50)]
    [InlineData(1, 340)]
    public Task NativeFittedComicTurnsAtTheEdgeWithoutWaitingForZoom(int direction, int edge) =>
        session.Session.Dispatch<bool>(async () =>
    {
        await using var f = await ScrollFixture.Create([0, 0, 0], flow: 1);
        await PrepareComic(f, direction);
        await WaitUntil(() => f.Host.CanPreviewChapterDrag(1));
        var original = GetField<ChapterLayout>(f.Host, "_layout");
        var neighbor = CachedPaginatedLayout(f.Host, f.Chapters[1]);
        Assert.Single(neighbor!.Pages[0].Images);
        Assert.True(f.Host.TryBeginChapterDragPreview(1));
        f.Host.EndChapterDragPreview();
        Assert.Equal(f.Chapters[0], f.Host.LoadedChapterPath);
        for (var i = 1; i <= 2; i++)
        {
            ComicTouch(f, edge);
            // The immediate action is posted at input priority after object hits.
            // No wall-clock assertion: the zoom gesture timer must stay disarmed.
            await Render();
            Assert.Equal(DateTimeOffset.MinValue, GetField<DateTimeOffset>(f.Reader, "_lastPdfTapAt"));
            await WaitUntil(() => f.Host.LoadedChapterPath == f.Chapters[i]
                && !GetField<bool>(f.Reader, "_turning"));
            Assert.Equal(1, f.Host.MangaZoom);
            if (i == 1)
            {
                Assert.Same(neighbor, GetField<ChapterLayout>(f.Host, "_layout"));
                Assert.Same(original, CachedPaginatedLayout(f.Host, f.Chapters[0]));
            }
        }
        await f.Reader.TurnAsync(-1);
        Assert.Equal(f.Chapters[1], f.Host.LoadedChapterPath);
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task ComicDoubleTapZoomStillWorksAtCenterAndResetsAtEdge() =>
        session.Session.Dispatch<bool>(async () =>
    {
        await using var f = await ScrollFixture.Create([0, 0], flow: 1);
        await PrepareComic(f, direction: 1);
        await Render();
        ComicTouch(f, 195);
        ComicTouch(f, 195);
        Assert.Equal(2, f.Host.MangaZoom);
        ComicTouch(f, 340);
        ComicTouch(f, 340);
        Assert.Equal(1, f.Host.MangaZoom);
        await Render();
        Assert.Equal(f.Chapters[0], f.Host.LoadedChapterPath);
        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task ComicImagePinsKeepSharedDecodedPixelsAliveUnderEvictionPressure()
    {
        var resolve = typeof(NativeReaderHost).GetMethod("ResolveImage", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<string, SKImage?>>();
        var root = Directory.CreateTempSubdirectory("libzora-image-pins-");
        try
        {
            var path = Path.Combine(root.FullName, "shared.png");
            using var pin = NativeReaderHost.PinImages([path]);
            Assert.Null(resolve(path)); // A failed decode must not poison the next attempt.
            var expected = new SKColor(40, 120, 210);
            using (var source = new SKBitmap(32, 32))
            {
                source.Erase(expected);
                using var pixels = source.Encode(SKEncodedImageFormat.Png, 100);
                File.WriteAllBytes(path, pixels.ToArray());
            }
            var images = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => resolve(path))));
            var shared = Assert.IsType<SKImage>(images[0]);
            Assert.All(images, image => Assert.Same(shared, image));
            // Exceed the 24-image cache while holding only the original pinned.
            for (var i = 0; i < 25; ++i)
            {
                var copy = Path.Combine(root.FullName, $"{i}.png");
                File.Copy(path, copy);
                using var temporary = NativeReaderHost.PinImages([copy]);
                Assert.NotNull(resolve(copy));
            }
            Assert.Same(shared, resolve(path));
            // DecodeImageScaled has disposed its SKBitmap by this point.
            using var output = new SKBitmap(32, 32);
            using var canvas = new SKCanvas(output);
            canvas.DrawImage(shared, 0, 0);
            Assert.Equal(expected, output.GetPixel(16, 16));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(0, true, false)]
    [InlineData(1, false, false)]
    [InlineData(1, true, true)]
    public Task ComicPreloadRequiresOptInFittedModeAndPower(int flow, bool enabled, bool powerSaving) =>
        session.Session.Dispatch<bool>(async () =>
    {
        var started = 0;
        await using var f = await ScrollFixture.Create([0, 0, 0], flow: flow);
        f.Host.SetPowerSavingMode(powerSaving);
        f.Host.PaginatedComposeStarting = (path, _, _) =>
        {
            if (Path.GetFileName(path) == "chapter-1.xhtml") Interlocked.Increment(ref started);
        };
        await PrepareComic(f, flow == 0 ? 2 : 1, enabled);
        await Render();
        await f.Host.PaginatedPreloadIdleTask;
        Assert.Equal(0, started);
        Assert.Equal((0, 0L), f.Host.PaginatedPreloadSnapshot);
        Assert.False(f.Host.CanPreviewChapterDrag(1));
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task NativeChapterDragNeverUsesAnIncompleteEndOrStaleNeighbor() => session.Session.Dispatch<bool>(async () =>
    {
        await using var f = await ScrollFixture.Create([28, 300, 28], flow: 1,
            configureHost: host => host.PaginatedChapterPreloadEnabled = true);
        await WaitUntil(() => CachedPaginatedLayout(f.Host, f.Chapters[1]) is not null);
        Assert.False(f.Host.TryBeginChapterDragPreview(-1));
        f.Host.SeekToBoundary(true);
        await File.AppendAllTextAsync(f.Chapters[1], "<!-- changed source -->");
        Assert.False(f.Host.TryBeginChapterDragPreview(1));
        await f.Navigate(1, partial: true);
        Assert.False(f.Host.IsLayoutComplete);
        f.Host.SeekToBoundary(true);
        Assert.False(f.Host.TryBeginChapterDragPreview(1));
        Assert.Equal(f.Chapters[1], f.Host.LoadedChapterPath);
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task NativeChapterDragFragmentsStayDocumentScopedAndRebuildWithToc() => session.Session.Dispatch<bool>(async () =>
    {
        await using var f = await ScrollFixture.Create([28, 28, 28], flow: 1);
        var document = GetField<EpubReaderDocument>(f.Reader, "_epubDocument");
        var target = new Uri(f.Chapters[1]);
        var buildToc = f.Reader.GetType().GetMethod("BuildEpubToc", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var fragments = f.Reader.GetType().GetMethod("NavigationFragmentsFor", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<Uri, string[]>>(f.Reader);
        SetField(f.Reader, "_epubDocument", document with
        {
            Navigation = [
                new("A", target.AbsoluteUri + "#a", 1),
                new("B", target.AbsoluteUri + "?alt=1#b", 1),
                new("C", new Uri(f.Chapters[2]).AbsoluteUri + "#c", 2),
                new("D", target.AbsoluteUri + "#d", 1)]
        });
        buildToc.Invoke(f.Reader, null);
        var anchors = fragments(target);
        Assert.Equal(new[] { "#a", "#d" }, anchors);
        Assert.Same(anchors, fragments(new Uri(target.AbsoluteUri + "#current")));
        SetField(f.Reader, "_epubDocument", document);
        buildToc.Invoke(f.Reader, null);
        Assert.Empty(fragments(target));
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task NativeChapterDragPreviewPaintsIncomingChapterAnnotationsSynchronously() => session.Session.Dispatch<bool>(async () =>
    {
        await using var f = await ScrollFixture.Create([4, 4, 4], flow: 1,
            configureHost: host => host.PaginatedChapterPreloadEnabled = true);
        await WaitUntil(() => CachedPaginatedLayout(f.Host, f.Chapters[1]) is not null);
        var ch1Rel = Path.GetRelativePath(f.Root, f.Chapters[1]).Replace('\\', '/');
        var ch0Rel = Path.GetRelativePath(f.Root, f.Chapters[0]).Replace('\\', '/');
        var ch1Text = new XhtmlChapterLoader().Load(f.Chapters[1]).BodyText;
        var ch0Text = new XhtmlChapterLoader().Load(f.Chapters[0]).BodyText;
        var quoteStart = ch1Text.TakeWhile(char.IsWhiteSpace).Count();
        var quoteLen = Math.Min(24, ch1Text.Length - quoteStart);
        Assert.True(quoteLen > 5);
        var ch0Start = ch0Text.TakeWhile(char.IsWhiteSpace).Count();
        var ch0Len = Math.Min(16, ch0Text.Length - ch0Start);
        var ch1Mark = new ReaderAnnotation
        {
            Id = Guid.NewGuid(),
            ChapterPath = ch1Rel,
            StartOffset = quoteStart,
            EndOffset = quoteStart + quoteLen,
            SelectedText = ch1Text.Substring(quoteStart, quoteLen),
            UnderlineStyle = "marker",
            Color = "#FFD54F"
        };
        var ch0Mark = new ReaderAnnotation
        {
            Id = Guid.NewGuid(),
            ChapterPath = ch0Rel,
            StartOffset = ch0Start,
            EndOffset = ch0Start + ch0Len,
            SelectedText = ch0Text.Substring(ch0Start, ch0Len),
            UnderlineStyle = "marker",
            Color = "#64B5F6"
        };

        var annotations = GetField<List<ReaderAnnotation>>(f.Reader, "_annotations");
        annotations.Add(ch0Mark);
        annotations.Add(ch1Mark);
        f.Reader.GetType().GetMethod("ApplyHostAnnotations", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(f.Reader, [f.Host]);

        f.Host.SeekToBoundary(true);
        await Render();

        // Start dragging into chapter 1 WITHOUT releasing (intermediate swipe state).
        f.Window.MouseDown(new Point(340, 400), MouseButton.Left);
        await Task.Delay(30);
        f.Window.MouseMove(new Point(160, 400));
        await Render();
        Assert.True(f.Host.IsChapterDragPreviewCurrent(1));

        var dragBitmap = GetField<Avalonia.Media.Imaging.WriteableBitmap?>(f.Host, "_chapterDragBitmap");
        Assert.NotNull(dragBitmap);
        var yellowPixels = 0;
        var bluePixels = 0;
        using (var frame = dragBitmap!.Lock())
        {
            var bytes = new byte[frame.RowBytes * frame.Size.Height];
            System.Runtime.InteropServices.Marshal.Copy(frame.Address, bytes, 0, bytes.Length);
            for (var y = 0; y < frame.Size.Height; y++)
            {
                var rowOffset = y * frame.RowBytes;
                for (var x = 0; x < frame.Size.Width; x++)
                {
                    var b = bytes[rowOffset + x * 4 + 0];
                    var g = bytes[rowOffset + x * 4 + 1];
                    var r = bytes[rowOffset + x * 4 + 2];
                    var a = bytes[rowOffset + x * 4 + 3];
                    if (a < 20) continue;
                    if (r > b + 30 && g > b + 20) yellowPixels++;
                    if (b > r + 30 && g > r + 10) bluePixels++;
                }
            }
        }
        Assert.True(yellowPixels > 100, $"Expected incoming chapter yellow highlight during drag preview, found {yellowPixels} pixels.");
        Assert.Equal(0, bluePixels);

        f.Window.MouseUp(new Point(160, 400), MouseButton.Left);
        await WaitUntil(() => !f.Reader.FindControl<Image>("TransitionSnapshot")!.IsVisible
            && !GetField<bool>(f.Reader, "_turning")
            && GetField<Task?>(f.Reader, "_activeTransitionTask") is null);
        Assert.Equal(f.Chapters[1], f.Host.LoadedChapterPath);
        return true;
    }, CancellationToken.None);
}
