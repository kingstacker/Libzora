using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.iOSHead;
using Xunit;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.Mobile.Tests;

public sealed class NativeBookLibraryPolicyTests
{
    [Theory]
    [InlineData("<p>Detective Herbert Burroughs</p><p>The <em>Gold</em> Bag</p>", "Detective Herbert Burroughs\nThe Gold Bag")]
    [InlineData("&lt;p&gt;第一行&lt;br/&gt;第二行&lt;/p&gt;", "第一行\n第二行")]
    [InlineData("<P class='intro'>A &amp; B&nbsp;&#8212; C</P>", "A & B — C")]
    [InlineData("<style>p { color: red }</style><p>正文<script>hidden</script></p>", "正文")]
    [InlineData("<p>&nbsp;<br/></p>", null)]
    [InlineData("&nbsp;", null)]
    [InlineData("A&nbsp;&amp; B", "A & B")]
    [InlineData("1 < 2 && 3 > 2\n\n保留 <名字> 和分段", "1 < 2 && 3 > 2\n\n保留 <名字> 和分段")]
    [InlineData(null, null)]
    public void DescriptionDisplaysOnlyReadableText(string? source, string? expected) =>
        Assert.Equal(expected, IOSNativeBookLibraryPolicy.DescriptionText(source));

    [Fact]
    public void SavingDetailsPreservesOriginalMarkupUnlessTheDescriptionChanges()
    {
        const string original = "<p>A &amp; <em>B</em></p>";
        var book = new Book { Description = original };
        IOSNativeBookLibraryPolicy.ApplyDescription(book, "A & B");
        Assert.Equal(original, book.Description);
        IOSNativeBookLibraryPolicy.ApplyDescription(book, "新简介");
        Assert.Equal("新简介", book.Description);
        IOSNativeBookLibraryPolicy.ApplyDescription(book, null);
        Assert.Null(book.Description);
    }

    [Fact]
    public void UploadBadgeFollowsOnlyActiveBodiesAndWaitsForEveryConcurrentReceipt()
    {
        var progress = new IOSBookUploadProgress();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var item = new S3SyncFileProgress(S3SyncFileStage.Uploading, 0, 5, "book.epub", 100, a, 40, 100);
        Assert.Null(progress.Update(item with { BookId = null }));
        Assert.Null(progress.Update(item with { Stage = S3SyncFileStage.Encrypting }));
        Assert.Null(progress.Update(item with { Stage = S3SyncFileStage.Downloading }));
        Assert.Null(progress.Update(new(S3SyncFileStage.Checked, 1, 5)));
        Assert.Equal((0.4, false), progress.Update(item));
        Assert.Equal((0.99, false), progress.Update(item with { BookId = b, CompletedBytes = 100 }));
        Assert.Equal((1d, true), progress.Update(item with { BookId = b, Stage = S3SyncFileStage.Checked, CompletedBytes = 100 }));
        var second = item with { FileName = "book.pdf", CompletedBytes = 60, TotalBytes = 300 };
        Assert.Equal((0.25, false), progress.Update(second));
        Assert.Equal((0.4, false), progress.Update(item with { Stage = S3SyncFileStage.Checked, CompletedBytes = 100 }));
        Assert.Equal((1d, true), progress.Update(second with { Stage = S3SyncFileStage.Checked, CompletedBytes = 300 }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KindleSendsOnlyTheApprovedBookAndDestination(bool approve)
    {
        var settings = new KindleEmailSettings { KindleEmailAddress = "reader@example.invalid", SmtpHost = "mail.example.invalid" };
        var sent = 0;
        var result = await IOSNativeBookLibraryPolicy.SendKindleAfterConfirmationAsync(
            settings, "private/book.epub", "Fiction", (_, summary, _) =>
            {
                Assert.Contains(settings.KindleEmailAddress, summary);
                Assert.Contains(settings.SmtpHost, summary);
                Assert.Contains("Fiction", summary);
                Assert.Contains("book.epub", summary);
                Assert.DoesNotContain("private/", summary);
                settings.KindleEmailAddress = "other@example.invalid";
                return Task.FromResult(approve);
            }, (delivery, path, title, _) =>
            {
                Assert.Equal("reader@example.invalid", delivery.KindleEmailAddress);
                Assert.Equal("private/book.epub", path);
                Assert.Equal("Fiction", title);
                sent++;
                return Task.CompletedTask;
            }, CancellationToken.None);
        Assert.Equal(approve, result);
        Assert.Equal(approve ? 1 : 0, sent);
    }

    [Fact]
    public async Task CancellingKindleWhilePromptIsVisibleNeverSends()
    {
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            IOSNativeBookLibraryPolicy.SendKindleAfterConfirmationAsync(
                new KindleEmailSettings(), "book.pdf", "Fiction", (_, _, _) =>
                {
                    cancellation.Cancel();
                    return Task.FromResult(true);
                }, (_, _, _, _) => throw new InvalidOperationException("Unexpected send"), cancellation.Token));
    }

    [Theory]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.NaN)]
    public void HistoricalNonFiniteSeriesIndicesCannotBreakLibrarySerialization(double value)
    {
        using var document = JsonDocument.Parse(Serialize(Data(("books", new[]
        {
            Data(("id", Guid.NewGuid()), ("seriesIndex", IOSNativeBookLibraryPolicy.FiniteSeriesIndex(value))),
            Data(("id", Guid.NewGuid()), ("seriesIndex", IOSNativeBookLibraryPolicy.FiniteSeriesIndex(2.5)))
        }))));
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("books")[0].GetProperty("seriesIndex").ValueKind);
        Assert.Equal(2.5, document.RootElement.GetProperty("books")[1].GetProperty("seriesIndex").GetDouble());
    }

    [Fact]
    public void ChangingOrClearingSeriesCannotCarryItsOldPosition()
    {
        var book = new Book { Series = "A", SeriesIndex = 10 };
        IOSNativeBookLibraryPolicy.ApplySeries(book, "B", null, hasIndex: false);
        Assert.Equal("B", book.Series);
        Assert.Null(book.SeriesIndex);
        book.SeriesIndex = 3;
        IOSNativeBookLibraryPolicy.ApplySeries(book, " ", "3", hasIndex: true);
        Assert.Null(book.Series);
        Assert.Null(book.SeriesIndex);
    }

    [Fact]
    public void OlderFormsPreserveAnUnchangedSeriesPosition()
    {
        var book = new Book { Series = " Library Series ", SeriesIndex = 2.5 };
        IOSNativeBookLibraryPolicy.ApplySeries(book, "library series", null, hasIndex: false);
        Assert.Equal("library series", book.Series);
        Assert.Equal(2.5, book.SeriesIndex);
    }

    [Fact]
    public void ExplicitPositionCanBeUpdatedOrCleared()
    {
        var book = new Book { Series = "A", SeriesIndex = 10 };
        IOSNativeBookLibraryPolicy.ApplySeries(book, "B", "1.5", hasIndex: true);
        Assert.Equal(1.5, book.SeriesIndex);
        IOSNativeBookLibraryPolicy.ApplySeries(book, "B", "", hasIndex: true);
        Assert.Null(book.SeriesIndex);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1e999")]
    [InlineData("not a number")]
    public void InvalidSeriesPositionDoesNotMutateTheBook(string value)
    {
        var book = new Book { Series = "A", SeriesIndex = 10 };
        Assert.Throws<InvalidOperationException>(() => IOSNativeBookLibraryPolicy.ApplySeries(book, "B", value, true));
        Assert.Equal("A", book.Series);
        Assert.Equal(10, book.SeriesIndex);
    }

    [Fact]
    public async Task BusySyncGateCannotHoldTheLocalLibraryAndLeavesNoWaiter()
    {
        using var syncGate = new SemaphoreSlim(0, 1);
        var result = await IOSNativeBookLibraryPolicy.OptionalSyncStatusesAsync(async token =>
        {
            await syncGate.WaitAsync(token);
            try { return new Dictionary<Guid, BookSyncStatus>(); }
            finally { syncGate.Release(); }
        }, CancellationToken.None, TimeSpan.FromMilliseconds(20)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(result);
        syncGate.Release();
        Assert.Equal(1, syncGate.CurrentCount);
    }

    [Fact]
    public async Task AvailableBadgesAreReturnedWithoutChangingTheirValues()
    {
        var statuses = new Dictionary<Guid, BookSyncStatus> { [Guid.NewGuid()] = BookSyncStatus.Synced };
        var result = await IOSNativeBookLibraryPolicy.OptionalSyncStatusesAsync(
            _ => Task.FromResult<IReadOnlyDictionary<Guid, BookSyncStatus>>(statuses), CancellationToken.None);
        Assert.Same(statuses, result);
    }

    [Fact]
    public async Task MissingOptionalBaselineDoesNotFailLibraryLoading()
    {
        var result = await IOSNativeBookLibraryPolicy.OptionalSyncStatusesAsync(
            _ => Task.FromException<IReadOnlyDictionary<Guid, BookSyncStatus>>(new IOException("Missing baseline")), CancellationToken.None);
        Assert.Null(result);
    }

    [Fact]
    public async Task CancellingLibraryRequestIsNotSwallowedAsAnOptionalBadgeFailure()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => IOSNativeBookLibraryPolicy.OptionalSyncStatusesAsync(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new Dictionary<Guid, BookSyncStatus>();
        }, cancellation.Token));
    }

    [Fact]
    public void PartiallySuccessfulImportMustReachTheNativeRefresh()
    {
        var result = new ImportBatchResult();
        result.Items.Add(new("first.epub", true, null, null, Added: true));
        result.Items.Add(new("broken.epub", false, "Invalid EPUB", null));
        Assert.False(IOSNativeBookLibraryPolicy.ImportFailedCompletely(result));
        result.Items.RemoveAt(0);
        Assert.True(IOSNativeBookLibraryPolicy.ImportFailedCompletely(result));
    }

    [Theory]
    [InlineData("EPUB", false)]
    [InlineData(".epub", false)]
    [InlineData("pdf", true)]
    public void NativeImportCannotAttachAnInaccessibleSecondFileOfTheSameFormat(string format, bool allowed)
    {
        var book = new Book { Files = [new BookFile { Format = "epub" }] };
        var conflict = new ImportBookConflict("volume.epub", book, "Series", "Author", format);
        Assert.Equal(allowed, IOSNativeBookLibraryPolicy.CanAddFormat(conflict));
    }
}
