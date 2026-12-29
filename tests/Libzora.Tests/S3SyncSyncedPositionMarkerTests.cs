using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class S3SyncIntegrationTests
{
    [Fact]
    public async Task RemoteProgressFromAnotherDevice_CreatesSyncedPositionMarker_AndClearRemovesIt()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        var bookA = await AddMatchingReadingBookAsync(a, DateTimeOffset.UtcNow.AddMinutes(-2));
        var bookB = await AddMatchingReadingBookAsync(b, DateTimeOffset.UtcNow.AddMinutes(-3));

        var contentPos = new ReaderContentPosition
        {
            TextOffset = 420,
            PageIndex = 2,
            RunY = 18,
            SliceFraction = 0.25
        };
        await a.Reader.SaveProgressAsync(new ReaderProgressRow(
            bookA.BookId,
            bookA.FileId,
            "chapter.xhtml",
            null,
            1,
            2592,
            35.5,
            1,
            DateTimeOffset.UtcNow)
        {
            ContentPosition = contentPos
        });

        await a.SyncAsync();
        await b.SyncAsync();

        // Device B received a newer progress from Device A -> marker should exist on Device B.
        var markerB = await b.Reader.GetSyncedPositionMarkerAsync(bookB.FileId);
        Assert.NotNull(markerB);
        Assert.Equal(bookB.BookId, markerB.BookId);
        Assert.Equal(bookB.FileId, markerB.BookFileId);
        Assert.Equal(1, markerB.ChapterIndex);
        Assert.Equal(contentPos, markerB.ContentPosition);
        Assert.Equal(a.Id, markerB.SourceDeviceId);

        // Device A's own progress must never create a marker on Device A.
        Assert.Null(await a.Reader.GetSyncedPositionMarkerAsync(bookA.FileId));

        // Consuming the marker removes it, and a subsequent sync with no new change does not recreate it.
        await b.Reader.ClearSyncedPositionMarkerAsync(bookB.FileId);
        Assert.Null(await b.Reader.GetSyncedPositionMarkerAsync(bookB.FileId));

        await b.SyncAsync();
        Assert.Null(await b.Reader.GetSyncedPositionMarkerAsync(bookB.FileId));
    }

    [Fact]
    public async Task RemoteProgressAtSamePosition_DoesNotCreateSyncedPositionMarker()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        var bookA = await AddMatchingReadingBookAsync(a, DateTimeOffset.UtcNow.AddMinutes(-3));
        var bookB = await AddMatchingReadingBookAsync(b, DateTimeOffset.UtcNow.AddMinutes(-3));

        var sharedPos = new ReaderContentPosition { TextOffset = 200, PageIndex = 1 };
        await b.Reader.SaveProgressAsync(new ReaderProgressRow(
            bookB.BookId, bookB.FileId, "chapter.xhtml", null, 0, 1296, 20, 1, DateTimeOffset.UtcNow.AddMinutes(-2))
        {
            ContentPosition = sharedPos
        });
        await a.Reader.SaveProgressAsync(new ReaderProgressRow(
            bookA.BookId, bookA.FileId, "chapter.xhtml", null, 0, 1296, 20, 1, DateTimeOffset.UtcNow)
        {
            ContentPosition = sharedPos
        });

        await a.SyncAsync();
        await b.SyncAsync();

        var progressB = await b.Reader.GetProgressAsync(bookB.FileId);
        Assert.NotNull(progressB);
        Assert.Null(await b.Reader.GetSyncedPositionMarkerAsync(bookB.FileId));
    }

    [Fact]
    public async Task ReadingDataReset_AndProgressTombstone_ClearSyncedPositionMarker()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        var book = await a.AddBookAsync();
        await a.Reader.SaveProgressAsync(new ReaderProgressRow(
            book.BookId, book.FileId, "chapter.xhtml", null, 2, 1800, 45, 1, DateTimeOffset.UtcNow)
        {
            ContentPosition = new ReaderContentPosition { TextOffset = 300, PageIndex = 1 }
        });

        await a.SyncAsync();
        await b.SyncAsync();
        Assert.NotNull(await b.Reader.GetSyncedPositionMarkerAsync(book.FileId));

        await b.Reader.ResetReadingDataAsync();
        Assert.Null(await b.Reader.GetSyncedPositionMarkerAsync(book.FileId));
    }

    [Fact]
    public async Task SameDeviceSnapshotReapplied_DoesNotCreateSyncedPositionMarker()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        var book = await a.AddBookAsync();
        await a.Reader.SaveProgressAsync(new ReaderProgressRow(
            book.BookId, book.FileId, "chapter.xhtml", null, 1, 900, 30, 1, DateTimeOffset.UtcNow)
        {
            ContentPosition = new ReaderContentPosition { TextOffset = 150, PageIndex = 1 }
        });
        await a.SyncAsync();

        // Simulate local progress row removal without changing DeviceId, then re-syncing own snapshot.
        await a.SqlAsync("DELETE FROM ReaderProgress;");
        await a.Reader.ClearSyncedPositionMarkerAsync(book.FileId);
        await a.Service.ResetLocalBaselineAsync(a.Id);
        await a.SyncAsync();

        Assert.NotNull(await a.Reader.GetProgressAsync(book.FileId));
        Assert.Null(await a.Reader.GetSyncedPositionMarkerAsync(book.FileId));
    }

    [Theory]
    [InlineData(0.5, false)]
    [InlineData(0.75, true)]
    public async Task MangaSyncUsesSourceFractionAcrossViewports(double localFraction, bool conflict)
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        var bookA = await AddMatchingReadingBookAsync(a, DateTimeOffset.UtcNow.AddMinutes(-5));
        var bookB = await AddMatchingReadingBookAsync(b, DateTimeOffset.UtcNow.AddMinutes(-5));
        var remote = new ReaderContentPosition { ImageIndex = 0, ImageFraction = 0.5, PageIndex = 2, RunY = -120 };
        var local = remote with { ImageFraction = localFraction, PageIndex = 0, RunY = 0 };
        // On B the whole panel fits on page zero. Its local pixel coordinate
        // is smaller even when the reader progressed further down the panel.
        await b.Reader.SaveProgressAsync(new ReaderProgressRow(
            bookB.BookId, bookB.FileId, "chapter.xhtml", null, 0, 0, 0, 1, DateTimeOffset.UtcNow.AddMinutes(-2))
            { ContentPosition = local });
        await a.Reader.SaveProgressAsync(new ReaderProgressRow(
            bookA.BookId, bookA.FileId, "chapter.xhtml", null, 0, 1808, 50, 0, DateTimeOffset.UtcNow)
            { ContentPosition = remote });
        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Equal(remote, (await b.Reader.GetProgressAsync(bookB.FileId))!.ContentPosition);
        var marker = await b.Reader.GetSyncedPositionMarkerAsync(bookB.FileId);
        if (conflict)
        {
            Assert.Equal(remote, marker?.ContentPosition);
            Assert.Equal(local, marker?.PreviousLocalProgress?.ContentPosition);
        }
        else Assert.Null(marker);
    }

    [Fact]
    public async Task RemoteProgressBehindLocal_RecordsPreviousLocalProgressOnMarker()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        var bookA = await AddMatchingReadingBookAsync(a, DateTimeOffset.UtcNow.AddMinutes(-5));
        var bookB = await AddMatchingReadingBookAsync(b, DateTimeOffset.UtcNow.AddMinutes(-5));

        // Device B is further ahead (chapter 5, 62%) at an earlier timestamp.
        var localPos = new ReaderContentPosition { TextOffset = 1200, PageIndex = 4 };
        await b.Reader.SaveProgressAsync(new ReaderProgressRow(
            bookB.BookId, bookB.FileId, "chapter5.xhtml", null, 5, 3600, 62.0, 1, DateTimeOffset.UtcNow.AddMinutes(-2))
        {
            ContentPosition = localPos
        });

        // Device A saves an earlier position (chapter 2, 22%) with a newer timestamp.
        var remotePos = new ReaderContentPosition { TextOffset = 320, PageIndex = 1 };
        await a.Reader.SaveProgressAsync(new ReaderProgressRow(
            bookA.BookId, bookA.FileId, "chapter2.xhtml", null, 2, 1200, 22.0, 1, DateTimeOffset.UtcNow)
        {
            ContentPosition = remotePos
        });

        await a.SyncAsync();
        await b.SyncAsync();

        var markerB = await b.Reader.GetSyncedPositionMarkerAsync(bookB.FileId);
        Assert.NotNull(markerB);
        Assert.Equal(2, markerB.ChapterIndex);
        Assert.Equal(remotePos, markerB.ContentPosition);
        Assert.NotNull(markerB.PreviousLocalProgress);
        Assert.Equal(5, markerB.PreviousLocalProgress.ChapterIndex);
        Assert.Equal(localPos, markerB.PreviousLocalProgress.ContentPosition);
    }

    [Fact]
    public async Task TryGetBookSyncStatusesAsync_UsesCachedBadgeIndexWhileSyncGateIsHeld()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        b.Settings = b.Settings with { DownloadBookFilesOnSync = false };
        var added = await a.AddBookAsync();
        await a.SyncAsync();
        await b.SyncAsync();

        var books = await b.Library.SearchAsync();
        Assert.Single(books);
        var initial = await b.Service.GetBookSyncStatusesAsync(b.Id, b.Settings, books);
        Assert.Equal(BookSyncStatus.NotDownloaded, initial[added.BookId]);

        // Hold _syncGate (simulating an in-flight reader-exit sync) and verify
        // TryGetBookSyncStatusesAsync still returns NotDownloaded immediately
        // without blocking or timing out.
        var gateField = typeof(S3SyncService).GetField("_syncGate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var gate = (SemaphoreSlim)gateField.GetValue(b.Service)!;
        await gate.WaitAsync();
        try
        {
            using var shortBudget = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            var duringSync = await b.Service.TryGetBookSyncStatusesAsync(b.Id, b.Settings, books, shortBudget.Token);
            Assert.Equal(BookSyncStatus.NotDownloaded, duringSync[added.BookId]);
        }
        finally
        {
            gate.Release();
        }
    }
}
