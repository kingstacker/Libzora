using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Libzora.Infrastructure;
using Libzora.Layout;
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
}
