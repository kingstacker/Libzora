using Libzora.Core;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed class ReaderWarmupCatalogTests
{
    [Theory]
    [InlineData(2, 1)]
    [InlineData(5, 4)]
    [InlineData(8, 6)]
    public void LargeImportBoundsProbesBeforeCheckingCloudFiles(int capacity, int expected)
    {
        var now = DateTimeOffset.UtcNow;
        var books = Enumerable.Range(0, 300).Select(i => MakeBook(now.AddMinutes(-i))).ToArray();
        var probes = 0;
        var candidates = MobileReaderWarmupCatalog.SelectCandidates(books, [], now, capacity, 1000, false,
            _ => { probes++; return probes != 1; });
        Assert.Equal(expected, probes);
        Assert.Equal(books.Take(expected).Skip(1).Select(book => book.Id), candidates.Select(item => item.Id));
    }

    [Fact]
    public void OnlyRecentReadingAndNewBooksQualifyAndProgressSavesDoNotRestartPreparation()
    {
        var now = DateTimeOffset.UtcNow;
        var old = MakeBook(now.AddDays(-100));
        old.UpdatedAt = now;
        var reading = MakeBook(now.AddDays(-90));
        var fresh = MakeBook(now.AddDays(-1));
        var pdf = MakeBook(now, "pdf");
        var finished = MakeBook(now);
        finished.ReadingStatus = LibraryReadingStatus.Finished;
        var large = MakeBook(now);
        large.Files[0].Size = 2000;
        var books = new[] { old, reading, fresh, pdf, finished, large };
        var progress = new ReadingDashboardBook(reading.Id, reading.Files[0].Id, 20, 100, now.AddHours(-1));
        var plan = new MobileReaderWarmupCatalog();
        void Refresh(ReadingDashboardBook item) => plan.Update(MobileReaderWarmupCatalog.SelectCandidates(
            books, [item], now, 5, 1000, false, _ => true));
        Refresh(progress);
        Assert.Equal(new[] { reading.Id, fresh.Id }, plan.PendingBooks);
        plan.Complete(reading.Id, plan.Version(reading.Id));
        Refresh(progress with { UpdatedAt = now, ProgressPercent = 30 });
        Assert.Equal(new[] { fresh.Id }, plan.PendingBooks);
        plan.SuppressCurrentPlan();
        Refresh(progress);
        Assert.Empty(plan.PendingBooks);
        fresh.Files[0].Sha256 = new string('a', 64);
        Refresh(progress);
        Assert.Equal(new[] { fresh.Id }, plan.PendingBooks);
        Refresh(progress with { UpdatedAt = now.AddDays(-45) });
        Assert.Null(plan.Version(reading.Id));
    }

    private static Book MakeBook(DateTimeOffset created, string format = "epub") => new()
    {
        Id = Guid.NewGuid(), CreatedAt = created,
        Files = [new BookFile { Id = Guid.NewGuid(), Format = format, Size = 100 }]
    };

    [Fact]
    public void CompletedBooksAreSkippedUntilContentOrResumeVersionChanges()
    {
        var plan = new MobileReaderWarmupCatalog();
        var book = Guid.NewGuid();
        plan.Update([(book, "content:chapter-0")]);
        var firstVersion = plan.Version(book);
        plan.Complete(book, firstVersion);
        Assert.Empty(plan.PendingBooks);
        plan.Update([(book, "content:chapter-1")]);
        Assert.Equal(new[] { book }, plan.PendingBooks);
        // A late old warmup cannot mark a newer resume target as ready.
        plan.Complete(book, firstVersion);
        Assert.Equal(new[] { book }, plan.PendingBooks);
        plan.Complete(book, plan.Version(book));
        Assert.Empty(plan.PendingBooks);
        plan.Clear();
        Assert.Equal(new[] { book }, plan.PendingBooks);
    }

    [Fact]
    public async Task CatalogRefillsTheBoundedWorkerUntilTheEntireLibraryIsPrepared()
    {
        var plan = new MobileReaderWarmupCatalog();
        var books = Enumerable.Range(0, 300).Select(_ => (Guid.NewGuid(), "version")).ToArray();
        plan.Update(books);
        var calls = 0;
        MobileReaderCacheWarmup? worker = null;
        await using var queue = new MobileReaderCacheWarmup((id, _) =>
        {
            Interlocked.Increment(ref calls);
            plan.Complete(id, plan.Version(id));
            worker!.Enqueue(plan.PendingBooks);
            return Task.CompletedTask;
        }, maximumPending: 8);
        worker = queue;
        queue.Enqueue(plan.PendingBooks);
        await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(300, calls);
        Assert.Empty(plan.PendingBooks);
    }

    [Fact]
    public void OnlySixLikelyOpensWarmParsedChaptersAndDeletedBooksLeaveThePlan()
    {
        var plan = new MobileReaderWarmupCatalog();
        var books = Enumerable.Range(0, 10).Select(_ => (Id: Guid.NewGuid(), Version: "v1")).ToArray();
        plan.Update(books);
        Assert.All(books.Take(6), book => Assert.True(plan.ShouldWarmChapter(book.Id)));
        Assert.All(books.Skip(6), book => Assert.False(plan.ShouldWarmChapter(book.Id)));
        plan.Update(books.Skip(1));
        Assert.Null(plan.Version(books[0].Id));
        Assert.DoesNotContain(books[0].Id, plan.PendingBooks);
    }

    [Fact]
    public void BoundedCatalogLimitsDiskPrewarmToTopLikelyBooks()
    {
        var plan = new MobileReaderWarmupCatalog(maximumBooks: 6);
        var books = Enumerable.Range(0, 20).Select(_ => (Id: Guid.NewGuid(), Version: "v1")).ToArray();
        plan.Update(books);
        Assert.Equal(books.Take(6).Select(book => book.Id), plan.PendingBooks);
        Assert.Null(plan.Version(books[6].Id));
        plan.Complete(books[0].Id, books[0].Version);
        Assert.Empty(plan.PendingWithin(1));
        Assert.Equal(books.Skip(1).Take(3).Select(book => book.Id), plan.PendingWithin(4));
    }
}
