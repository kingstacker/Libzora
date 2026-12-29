using System.Collections;
using System.Reflection;
using Libzora.Layout;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed partial class ReaderPageTransitionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task NativeOpeningStateDoesNotRepublishBeforeScrollRestore(bool webtoon) => session.Session.Dispatch(async () =>
    {
        await using var fixture = await ScrollFixture.Create(webtoon ? [2300, 1500] : [28, 40], webtoon: webtoon);
        var reader = fixture.Reader;
        const double saved = 280;
        // The layout is installed but Configure has not applied the saved position yet.
        SetField(reader, "_ready", false);
        SetField(reader, "_epubPosition", saved);
        try
        {
            Assert.False(reader.GetNativeState().Ready);
            // Check this first: a recursive implementation would overflow the stack
            // if an event subscriber were already attached.
            Assert.Equal(saved, GetField<double>(reader, "_epubPosition"));
            var notifications = 0;
            reader.NativeStateChanged += _ => notifications++;
            Assert.False(reader.GetNativeState().Ready);
            Assert.Equal(0, notifications);
            fixture.Host.SeekToPixelScroll(saved);
            Assert.InRange(notifications, 0, 1);
        }
        finally { SetField(reader, "_ready", true); }
        var restored = reader.GetNativeState();
        Assert.True(restored.Ready);
        Assert.Equal(saved, GetField<double>(reader, "_epubPosition"));
        Assert.True(restored.Progress > 0);
    }, CancellationToken.None);

    [Fact]
    public Task NativeScrollCoalescesChromeButKeepsEveryPixelAndTheFinalReport() => session.Session.Dispatch(async () =>
    {
        await using var fixture = await ScrollFixture.Create([28, 40, 28]);
        fixture.Reader.GetNativeState();
        var notifications = 0;
        fixture.Reader.NativeStateChanged += _ => notifications++;
        fixture.Host.SeekToPixelScroll(20);
        fixture.Host.SeekToPixelScroll(40);
        fixture.Host.SeekToPixelScroll(80);
        Assert.Equal(0, notifications);
        Assert.Equal(80, fixture.Host.GetScrollState().Position);
        Assert.True(GetField<bool>(fixture.Reader, "_scrollPositionPresentationPending"));
        await WaitUntil(() => notifications > 0);
        Assert.Equal(80, GetField<double>(fixture.Reader, "_epubPosition"));
        Assert.False(GetField<bool>(fixture.Reader, "_scrollPositionPresentationPending"));
        var state = fixture.Reader.GetNativeState();
        Assert.Contains($"{state.Progress:0}%", state.Position);
    }, CancellationToken.None);

    [Fact]
    public Task ExplicitNativeStateRequestFlushesPendingLabelsWithoutAnExtraNotification() => session.Session.Dispatch(async () =>
    {
        await using var fixture = await ScrollFixture.Create([28, 40, 28]);
        fixture.Reader.GetNativeState();
        var notifications = 0;
        fixture.Reader.NativeStateChanged += _ => notifications++;
        fixture.Host.SeekToPixelScroll(100);
        var state = fixture.Reader.GetNativeState();
        Assert.True(state.Progress > 0);
        Assert.Contains($"{state.Progress:0}%", state.Position);
        Assert.False(GetField<bool>(fixture.Reader, "_scrollPositionPresentationPending"));
        Assert.Equal(0, notifications);
    }, CancellationToken.None);

    [Fact]
    public Task PausingBeforeTheHostScrollReportSavesTheActualFinalPixels() => session.Session.Dispatch(async () =>
    {
        await using var fixture = await ScrollFixture.Create([28, 40, 28]);
        fixture.Host.SeekToPixelScroll(20);
        SetField(fixture.Host, "_lastScrollEmitUtc", DateTime.UtcNow);
        fixture.Host.ScrollByPixel(73);
        Assert.Equal(20, GetField<double>(fixture.Reader, "_epubPosition"));
        await fixture.Reader.PauseAsync();
        var saved = await fixture.Modules.Reader.Data.GetProgressAsync(fixture.FileId);
        Assert.NotNull(saved);
        Assert.Equal(93, saved.ScrollPosition);
        Assert.Equal(fixture.Reader.GetNativeState().Progress, saved.ProgressPercent, 6);
        Assert.False(GetField<bool>(fixture.Reader, "_scrollPositionPresentationPending"));
    }, CancellationToken.None);

    [Fact]
    public Task StoppedInertiaCannotBeResumedByAnOldDisplayCallback() => session.Session.Dispatch(async () =>
    {
        await using var fixture = await ScrollFixture.Create([28, 40, 28]);
        fixture.Host.SeekToPixelScroll(60);
        SetField(fixture.Reader, "_lastDragTicks", System.Diagnostics.Stopwatch.GetTimestamp());
        SetField(fixture.Reader, "_dragVelocityY", -800d);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(Libzora.Mobile.Views.ReaderPage).GetMethod("StartScrollInertia", flags)!.Invoke(fixture.Reader, [fixture.Host]);
        await WaitUntil(() => fixture.Host.GetScrollState().Position > 60);
        typeof(Libzora.Mobile.Views.ReaderPage).GetMethod("StopScrollInertia", flags)!.Invoke(fixture.Reader, [false]);
        fixture.Host.SeekToPixelScroll(200);
        for (var frame = 0; frame < 5; frame++) await Render();
        Assert.Equal(200, fixture.Host.GetScrollState().Position, 6);
        Assert.Equal(0, GetField<double>(fixture.Reader, "_scrollInertiaVelocityY"));
    }, CancellationToken.None);

    [Fact]
    public Task ContinuousHeightCacheUsesTheNewLayoutAndRemainsBounded() => session.Session.Dispatch(async () =>
    {
        await using var fixture = await ScrollFixture.Create([28, 40, 28]);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var method = typeof(NativeReaderHost).GetMethod("ComputeContinuousContentHeight", flags,
            null, [typeof(ChapterLayout)], null)!;
        var layout = GetField<ChapterLayout>(fixture.Host, "_layout");
        var original = (double)method.Invoke(fixture.Host, [layout])!;
        Assert.Equal(original, (double)method.Invoke(fixture.Host, [layout])!);
        for (var count = 1; count <= 5; count++)
        {
            var replacement = new ChapterLayout
            {
                Pages = [], BodyTextLength = 0, FragmentPages = new Dictionary<string, int>(), Options = layout.Options
            };
            // Empty layouts are not cached and cannot reuse a previous chapter's height.
            Assert.Equal(0d, (double)method.Invoke(fixture.Host, [replacement])!);
            replacement = new ChapterLayout
            {
                Pages = layout.Pages.Take(count).ToArray(), BodyTextLength = layout.BodyTextLength,
                FragmentPages = layout.FragmentPages, Options = layout.Options
            };
            var measured = (double)typeof(NativeReaderHost).GetMethod("MeasureContinuousContentHeight", flags | BindingFlags.Static)!
                .Invoke(null, [replacement, fixture.Host.GetScrollState().ClientHeight])!;
            Assert.Equal(measured, (double)method.Invoke(fixture.Host, [replacement])!, 6);
            // The eight-entry cache covers the current chapter and its expanded
            // forward/backward preview window without retaining unbounded layouts.
            Assert.InRange(GetField<IList>(fixture.Host, "_continuousHeightCache").Count, 1, 8);
        }
    }, CancellationToken.None);

    [Fact]
    public Task FrameDrivenWatchdogDoesNotDoubleStepActiveDisplayFrames() => session.Session.Dispatch(async () =>
    {
        await using var fixture = await ScrollFixture.Create([1320, 1510, 1770], webtoon: true);
        fixture.Host.SeekToPixelScroll(60);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var timerTick = typeof(Libzora.Mobile.Views.ReaderPage).GetMethod("OnScrollInertiaTimer", flags)!;
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        SetField(fixture.Reader, "_scrollInertiaVelocityY", 800d);
        SetField(fixture.Reader, "_scrollInertiaLastTicks", now);
        SetField(fixture.Reader, "_scrollInertiaLastFrameTicks", now);
        timerTick.Invoke(fixture.Reader, [null, EventArgs.Empty]);
        Assert.Equal(60, fixture.Host.GetScrollState().Position, 6);

        var freq = System.Diagnostics.Stopwatch.Frequency;
        SetField(fixture.Reader, "_scrollInertiaLastFrameTicks", now - (long)(0.08 * freq));
        SetField(fixture.Reader, "_scrollInertiaLastTicks", now - (long)(0.016 * freq));
        timerTick.Invoke(fixture.Reader, [null, EventArgs.Empty]);
        Assert.True(fixture.Host.GetScrollState().Position > 60);
    }, CancellationToken.None);
}
