using System.Reflection;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class S3SyncIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeferredProgressDoesNotRepublishAPositionFromBeforeTheReset(bool remoteReset)
    {
        var bucket = new MemoryBucket();
        await using var reader = await Device.CreateAsync(bucket);
        await using var peer = await Device.CreateAsync(bucket);
        var book = await reader.AddBookAsync();
        await SaveResetTestProgressAsync(reader, book.BookId, book.FileId, 90);
        await reader.SyncAsync();
        await peer.SyncAsync();

        if (remoteReset)
        {
            await peer.Reader.ResetReadingDataAsync();
            await peer.SyncAsync();
        }
        else
        {
            await reader.Reader.ResetReadingDataAsync();
            await SaveResetTestProgressAsync(reader, book.BookId, book.FileId, 7);
        }

        var result = await reader.Service.SyncAsync(reader.Id, reader.Settings,
            options: new S3SyncOptions { DeferredProgressBookFileId = book.FileId });
        Assert.False(result.IsPartial);
        var published = bucket.Snapshot(reader.SnapshotKey);
        Assert.NotNull(published.ReadingDataReset);
        Assert.Empty(published.Progress);
        Assert.DoesNotContain(published.Tombstones, row => row.EntityType == "progress");
        await peer.SyncAsync();
        Assert.Null(await peer.Reader.GetProgressAsync(book.FileId));

        if (remoteReset) Assert.Null(await reader.Reader.GetProgressAsync(book.FileId));
        else Assert.Equal(7, (await reader.Reader.GetProgressAsync(book.FileId))!.ProgressPercent);
        await SaveResetTestProgressAsync(reader, book.BookId, book.FileId, 11);
        await reader.SyncAsync();
        await peer.SyncAsync();
        Assert.Equal(11, (await peer.Reader.GetProgressAsync(book.FileId))!.ProgressPercent);
    }

    [Theory]
    [InlineData("progress")]
    [InlineData("stats")]
    public void DeletionLiftingIsScopedToTheReadingGeneration(string type)
    {
        var file = Guid.NewGuid();
        var reset = new ReadingDataReset(1, Guid.NewGuid());
        var now = DateTimeOffset.UtcNow;
        S3SyncSnapshot Rows(ReadingDataReset? generation, DateTimeOffset time) => new()
        {
            ReadingDataReset = generation,
            Progress = [new() { BookFileId = file, UpdatedAt = time }],
            ReadingStats = [new() { BookFileId = file, UpdatedAt = time }]
        };
        S3SyncTombstone Delete(Guid? generation, DateTimeOffset time) => new()
        {
            EntityType = type, Key = file.ToString("N"), DeletedAt = time, ReadingDataResetId = generation
        };
        var previous = Rows(reset, now);
        var local = Rows(reset, now);
        var stale = Rows(null, now.AddDays(10));
        var oldDeletion = Delete(null, now.AddDays(3));
        var currentDeletion = Delete(reset.Id, now.AddDays(-1));
        previous.Tombstones = [oldDeletion];
        local.Tombstones = [oldDeletion, currentDeletion];
        stale.Tombstones = [Delete(null, now.AddDays(4))];
        var current = new S3SyncSnapshot { ReadingDataReset = reset, Tombstones = [Delete(reset.Id, now.AddDays(-1))] };
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var liftRemote = typeof(S3SyncService).GetMethod("LiftRemoteDeletionVersionsOverUnchangedLocalRows", flags)!;
        var liftLocal = typeof(S3SyncService).GetMethod("LiftLocalDeletionVersionsOverObservedRemoteRows", flags)!;

        liftRemote.Invoke(null, [local, previous, new[] { stale }]);
        Assert.Equal(now.AddDays(-1), currentDeletion.DeletedAt);
        Assert.Equal(now.AddDays(3), oldDeletion.DeletedAt);
        liftRemote.Invoke(null, [local, previous, new[] { stale, current }]);
        Assert.Equal(now.AddTicks(1), currentDeletion.DeletedAt);
        Assert.Equal(now.AddDays(3), oldDeletion.DeletedAt);

        currentDeletion.DeletedAt = now.AddDays(-1);
        liftLocal.Invoke(null, [local, new[] { stale, current }, new[] { currentDeletion }, DateTimeOffset.MinValue]);
        Assert.Equal(now.AddTicks(1), currentDeletion.DeletedAt);
        Assert.Equal(now.AddDays(3), oldDeletion.DeletedAt);

        currentDeletion.DeletedAt = now.AddDays(-1);
        previous.ReadingDataReset = null;
        liftRemote.Invoke(null, [local, previous, new[] { current }]);
        Assert.Equal(now.AddDays(-1), currentDeletion.DeletedAt);
    }

    [Theory]
    [InlineData("progress")]
    [InlineData("stats")]
    public void CleanupCannotUseAnotherGenerationsDeletionForTheSameFile(string type)
    {
        var file = Guid.NewGuid().ToString("N");
        var reset = new ReadingDataReset(1, Guid.NewGuid());
        var time = DateTimeOffset.UtcNow.AddDays(-500);
        var current = new S3SyncSnapshot
        {
            DeviceId = Guid.NewGuid().ToString("N"), ReadingDataReset = reset,
            Tombstones = [new() { EntityType = type, Key = file, DeletedAt = time, ReadingDataResetId = reset.Id }]
        };
        var stale = new S3SyncSnapshot
        {
            DeviceId = Guid.NewGuid().ToString("N"),
            Tombstones = [new() { EntityType = type, Key = file, DeletedAt = time }]
        };
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var covered = typeof(S3SyncService).GetMethod("SnapshotIsSubsumed", flags)!;
        var compact = typeof(S3SyncService).GetMethod("GetTombstoneCompactionWatermark", flags)!;
        Assert.False((bool)covered.Invoke(null, [current, new[] { stale }])!);
        Assert.Equal(DateTimeOffset.MinValue, (DateTimeOffset)compact.Invoke(null, [new[] { current, stale }])!);
        stale.ReadingDataReset = reset;
        Assert.False((bool)covered.Invoke(null, [current, new[] { stale }])!);
        stale.Tombstones[0].ReadingDataResetId = reset.Id;
        Assert.True((bool)covered.Invoke(null, [current, new[] { stale }])!);
        Assert.Equal(time, (DateTimeOffset)compact.Invoke(null, [new[] { current, stale }])!);
    }
}
