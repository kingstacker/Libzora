using System.Reflection;
using Libzora.Core;
using Libzora.Mobile.Views;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed partial class ReaderPersistenceRegressionTests
{
    [Fact]
    public Task ReaderLearnsOnceAndUsesTheSamePaceForAnotherBook() => session.Session.Dispatch(async () =>
    {
        using var state = await ReaderState.CreateAsync();
        var data = state.Modules.Reader.Data;
        var first = new ReaderWordSession(data, state.Book.Id, state.File.Id, () => { }, CancellationToken.None);
        await first.LoadAsync();
        first.Commit(new(100, 20_000));
        first.Commit(new(200, 40_000));
        await first.FlushAsync();
        Assert.True(first.HasPace);
        Assert.Equal(new ReadingPace(300, 20_000, 100), await data.GetReadingPaceAsync());

        var second = new ReaderWordSession(data, Guid.NewGuid(), Guid.NewGuid(), () => { }, CancellationToken.None);
        await second.LoadAsync();
        Assert.True(second.HasPace);
        second.Commit(new(150, 50_000));
        await second.FlushAsync();
        Assert.Equal(new ReadingPace(450, 20_000, 100), await data.GetReadingPaceAsync());
    }, CancellationToken.None);

    [Fact]
    public Task RemainingTimeSkipsNotesAndIncludesLaterReadingChapters() => session.Session.Dispatch(async () =>
    {
        using var state = await ReaderState.CreateAsync();
        var data = state.Modules.Reader.Data;
        await data.RecordReadingWordsAsync(state.Book.Id, state.File.Id, 60, 60_000);
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var words = new ReaderWordSession(data, state.Book.Id, state.File.Id, () => refreshed.TrySetResult(), CancellationToken.None);
        await words.LoadAsync();
        refreshed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var body = Path.Combine(state.Root, "body.xhtml");
        var notes = Path.Combine(state.Root, "notes.xhtml");
        var final = Path.Combine(state.Root, "final.xhtml");
        await File.WriteAllTextAsync(final, "<html><body>一二三</body></html>");
        var document = new Infrastructure.EpubReaderDocument(state.Root, [body, notes, final], [], [])
        {
            AuxiliaryChapters = [notes]
        };
        words.RemainingSeconds(state.Host, document, 0, [11, 0, 1]);
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(10, words.RemainingSeconds(state.Host, document, 0, [11, 0, 1]));
        Assert.Equal(3, words.RemainingSeconds(state.Host, document, 2, [11, 0, 1]));
    }, CancellationToken.None);

    [Fact]
    public Task RepeatedPauseWithoutPositionOrTimeChangeDoesNotDirtyTheReader() => session.Session.Dispatch(async () =>
    {
        using var state = await ReaderState.CreateAsync();
        var changes = 0;
        state.Modules.Reader.Data.DataChanged += (_, _) => changes++;
        await state.Reader.PauseAsync();
        Assert.True(changes > 0);
        var before = changes;
        await state.Reader.PauseAsync();
        Assert.Equal(before, changes);
    }, CancellationToken.None);

    [Fact]
    public Task LoadingReaderResumeDoesNotStartReadingClock() => session.Session.Dispatch(async () =>
    {
        using var state = await ReaderState.CreateAsync();
        var clock = Field("_activityClock").GetValue(state.Reader)!;
        var count = clock.GetType().GetMethod("CountUntil")!;
        Set(state.Reader, "_ready", false);
        state.Reader.Resume();
        Assert.Equal(0L, count.Invoke(clock, [DateTimeOffset.UtcNow.AddSeconds(60)]));
        Set(state.Reader, "_ready", true);
        state.Reader.Resume();
        var last = (DateTimeOffset)clock.GetType().GetField("_last", PrivateInstance)!.GetValue(clock)!;
        Assert.Equal(60L, count.Invoke(clock, [last.AddSeconds(60)]));
    }, CancellationToken.None);

    [Fact]
    public Task FailedSaveRetainsTheOriginalListeningDatesForRetry() => session.Session.Dispatch(async () =>
    {
        using var state = await ReaderState.CreateAsync();
        CaptureMidnightListening(state.Reader);
        await ExecuteAsync(state.Paths, "CREATE TRIGGER FailReadingTime BEFORE INSERT ON ReaderReadingStats BEGIN SELECT RAISE(FAIL,'blocked'); END;");
        await state.Reader.PauseAsync();
        Assert.Equal(60L, Field("_unsavedListeningSeconds").GetValue(state.Reader));
        await ExecuteAsync(state.Paths, "DROP TRIGGER FailReadingTime;");
        await state.Reader.PauseAsync();
        await state.Reader.PauseAsync();
        var dashboard = await state.Modules.Reader.Data.GetReadingDashboardAsync(dayCount: 2, throughDate: new(2026, 11, 26));
        Assert.Equal(60, dashboard.TotalSeconds);
        Assert.Equal(60, dashboard.ListeningSeconds);
        Assert.Equal(new long[] { 30, 30 }, dashboard.DailyReading.Select(day => day.ListeningSeconds));
    }, CancellationToken.None);

    [Fact]
    public Task DetachedHostDoesNotDiscardPendingTimeOrItsOriginalDates() => session.Session.Dispatch(async () =>
    {
        using var state = await ReaderState.CreateAsync();
        CaptureMidnightListening(state.Reader);
        Set(state.Reader, "_readerHost", null);
        await (Task)typeof(ReaderPage).GetMethod("SaveAndSyncOnExitAsync", PrivateInstance)!.Invoke(state.Reader, null)!;
        var dashboard = await state.Modules.Reader.Data.GetReadingDashboardAsync(dayCount: 2, throughDate: new(2026, 11, 26));
        Assert.Equal(60, dashboard.TotalSeconds);
        Assert.Equal(new long[] { 30, 30 }, dashboard.DailyReading.Select(day => day.ListeningSeconds));
        Assert.Equal(0L, Field("_unsavedListeningSeconds").GetValue(state.Reader));
    }, CancellationToken.None);

    private static void CaptureMidnightListening(ReaderPage reader)
    {
        var clock = Field("_listeningClock").GetValue(reader)!;
        var play = clock.GetType().GetMethod("SetPlaying")!;
        var start = DateTimeOffset.Parse("2026-11-25T23:59:30Z");
        play.Invoke(clock, [true, start]);
        typeof(ReaderPage).GetMethod("CountReadingTime", PrivateInstance)!.Invoke(reader, [start.AddSeconds(60)]);
        play.Invoke(clock, [false, start.AddSeconds(60)]);
    }
}
