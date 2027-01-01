using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Tests;

public sealed class SyncSnapshotRetentionTests
{
    private static readonly DateTimeOffset Stamp = DateTimeOffset.UnixEpoch.AddDays(1);
    private static readonly string Hash = new('a', 64);
    private static readonly string Other = new('b', 64);
    private static readonly Func<S3SyncSnapshot, IReadOnlyList<S3SyncSnapshot>, bool> Covered =
        typeof(S3SyncService).GetMethod("SnapshotIsSubsumed", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<S3SyncSnapshot, IReadOnlyList<S3SyncSnapshot>, bool>>();

    [Fact]
    public void ReadingResetWithoutRowsAndReadingTombstonesRequireTheRightGeneration()
    {
        var reset = new ReadingDataReset(4, Guid.NewGuid());
        var peer = new S3SyncSnapshot { ReadingDataReset = reset };
        var target = new S3SyncSnapshot { ReadingDataReset = new(4, Guid.NewGuid()) };
        Assert.False(Covered(peer, [target]));
        target.ReadingDataReset = reset;
        Assert.True(Covered(peer, [target]));
        var file = Guid.NewGuid();
        peer.Progress.Add(new() { BookFileId = file, UpdatedAt = Stamp });
        target.Tombstones.Add(new() { EntityType = "progress", Key = file.ToString("N"), DeletedAt = Stamp });
        Assert.False(Covered(peer, [target]));
        target.Tombstones[0].ReadingDataResetId = reset.Id;
        Assert.True(Covered(peer, [target]));
        peer.Progress.Clear();
        peer.Tombstones.Add(new() { EntityType = "progress", Key = file.ToString("N"), DeletedAt = Stamp, ReadingDataResetId = reset.Id });
        target.Tombstones[0].ReadingDataResetId = Guid.NewGuid();
        Assert.False(Covered(peer, [target]));
    }

    [Fact]
    public void TrashBodyIsNotCoveredByBookDeletionOrByDifferentContentsWithTheSameId()
    {
        var id = Guid.NewGuid();
        var book = Guid.NewGuid();
        S3SyncTrashItem Trash(string hash) => new()
        {
            Id = id, BookId = book, Kind = LibraryTrashItemKind.Book, DeletedAt = Stamp,
            Files = [new() { BookId = book, Sha256 = hash }]
        };
        var peer = new S3SyncSnapshot { TrashItems = [Trash(Hash)] };
        var target = new S3SyncSnapshot
        {
            Tombstones = [new() { EntityType = "book", Key = book.ToString("N"), DeletedAt = Stamp }]
        };
        Assert.False(Covered(peer, [target]));
        target.TrashItems = [Trash(Other)];
        Assert.False(Covered(peer, [target]));
        target.TrashItems = [Trash(Hash)];
        Assert.True(Covered(peer, [target]));
        target.TrashItems = null;
        target.TerminalPurges = [new() { EntityKey = $"book:{book:N}", BookId = book, PurgedAt = Stamp }];
        Assert.True(Covered(peer, [target]));
    }

    [Fact]
    public void TerminalFenceRequiresScopeTimeAndEveryCandidateHash()
    {
        var book = Guid.NewGuid();
        var file = Guid.NewGuid();
        var key = $"file:{file:N}";
        var peer = new S3SyncSnapshot
        {
            TerminalPurges = [new() { BookId = book, BookFileId = file, EntityKey = key, PurgedAt = Stamp, CandidateBlobHashes = [Hash, Other] }]
        };
        var purge = new S3SyncTerminalPurge { BookId = book, BookFileId = file, EntityKey = key, PurgedAt = Stamp, CandidateBlobHashes = [Hash] };
        var target = new S3SyncSnapshot { TerminalPurges = [purge] };
        Assert.False(Covered(peer, [target]));
        purge.CandidateBlobHashes.Add(Other.ToUpperInvariant());
        purge.PurgedAt = Stamp.AddTicks(-1);
        Assert.False(Covered(peer, [target]));
        purge.PurgedAt = Stamp;
        purge.BookFileId = null;
        Assert.False(Covered(peer, [target]));
        purge.BookFileId = file;
        Assert.True(Covered(peer, [target]));
    }

    [Fact]
    public void NewerAggregateSettingTimestampDoesNotCoverAnOlderFieldClock()
    {
        S3SyncSettingsSnapshot Settings(string language, int counter) => new()
        {
            UpdatedAt = Stamp.AddHours(2), App = new() { UiLanguage = language },
            AppFieldVersions = new()
            {
                ["UiLanguage"] = new(S3SyncVersion.Create(Stamp.Ticks, counter, "fixture"),
                    Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(language))))
            }
        };
        var peer = new S3SyncSnapshot { Settings = Settings("zh-CN", 2) };
        var target = new S3SyncSnapshot { Settings = Settings("en-US", 1) };
        target.Settings.UpdatedAt = Stamp.AddHours(3);
        Assert.False(Covered(peer, [target]));
        target.Settings = Settings("zh-CN", 1);
        Assert.False(Covered(peer, [target]));
        target.Settings = Settings("zh-CN", 2);
        Assert.True(Covered(peer, [target]));
        target.Settings = Settings("en-US", 3);
        Assert.True(Covered(peer, [target]));
    }

    [Fact]
    public void WatermarkNamingSaltsAndLogicalDeletionClockAreNotLost()
    {
        var id = Guid.NewGuid().ToString("N");
        S3SyncTombstone Deleted(int counter) => new()
        {
            EntityType = "book", Key = id, DeletedAt = Stamp,
            SyncVersion = S3SyncVersion.Create(Stamp.Ticks, counter, "fixture")
        };
        var peer = new S3SyncSnapshot { TombstonesPrunedBefore = Stamp.AddDays(-1), BlobNamingSalts = [Hash], Tombstones = [Deleted(2)] };
        var target = new S3SyncSnapshot { BlobNamingSalts = [Other], Tombstones = [Deleted(1)] };
        Assert.False(Covered(peer, [target]));
        target.TombstonesPrunedBefore = Stamp.AddDays(-1);
        target.BlobNamingSalts = [Hash, Other];
        Assert.False(Covered(peer, [target]));
        target.Tombstones = [Deleted(3)];
        Assert.True(Covered(peer, [target]));
        target.BlobNamingSalts = [Other];
        Assert.False(Covered(peer, [target]));
        target.BlobNamingSalts = [Hash];
        target.TombstonesPrunedBefore = null;
        Assert.False(Covered(peer, [target]));
    }
}
