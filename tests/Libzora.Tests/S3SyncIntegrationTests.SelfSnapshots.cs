using System.Security.Cryptography;
using System.Text;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Tests;

public sealed partial class S3SyncIntegrationTests
{
    [Fact]
    public async Task AutomaticDownloadsRetryMissingS3BodiesWithOnlyAnUnchangedSelfSnapshot()
    {
        var bucket = new MemoryBucket { TrackModified = true };
        await using var source = await Device.CreateAsync(bucket);
        await using var target = await Device.CreateAsync(bucket);
        var added = await source.AddBookAsync();
        await source.SyncAsync();
        await target.SyncAsync();
        Assert.True(bucket.Objects.TryRemove(source.SnapshotKey, out _));
        var key = Assert.Single(bucket.Objects.Keys, key => key.Contains("/objects/", StringComparison.Ordinal));
        Assert.True(bucket.Objects.TryRemove(key, out var body));
        var file = Assert.Single(Assert.Single(await target.Library.SearchAsync()).Files);
        var path = Path.Combine(target.Paths.Data, file.RelativePath);
        Assert.False((await target.SyncAsync()).IsPartial);
        Assert.False(File.Exists(path));
        Assert.DoesNotContain(key, bucket.GetCounts.Keys);

        target.Settings = target.Settings with { DownloadBookFilesOnSync = true };
        var missing = await target.SyncAsync();
        Assert.True(missing.IsPartial);
        Assert.Contains(added.BookId, missing.MissingBookIds);
        Assert.Equal(1, (await target.Service.GetStatusAsync(target.Id, target.Settings)).PendingFileDownloadCount);
        bucket.Objects[key] = body!;
        var result = await target.SyncAsync();
        Assert.False(result.IsPartial);
        Assert.True(result.Changed);
        Assert.Equal(0, result.DeviceCount);
        Assert.Equal(1, result.FilesDownloaded);
        Assert.Equal(added.Hash, await Hashing.Sha256Async(path));
        Assert.Equal(0, (await target.Service.GetStatusAsync(target.Id, target.Settings)).PendingFileDownloadCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingLocalBodyCanPublishAndRecoverFromListedLegacyCiphertext(bool releasedName)
    {
        var bucket = new MemoryBucket();
        await using var device = await Device.CreateAsync(bucket);
        var book = await device.AddBookAsync();
        await device.SyncAsync();
        var modern = Assert.Single(bucket.Objects.Keys, key => key.Contains("/objects/", StringComparison.Ordinal));
        Assert.True(bucket.Objects.TryRemove(modern, out var ciphertext));
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(device.Settings.EncryptionKey))).ToLowerInvariant();
        const string root = "sync/objects/encrypted/";
        var legacy = root + (releasedName ? fingerprint : "v2") + "/" + book.Hash;
        bucket.Objects[legacy] = ciphertext!;
        var path = Path.Combine(device.Paths.Library, book.BookId.ToString("N"), "book.epub");
        File.Delete(path);
        var added = await device.AddBookAsync();
        bucket.ListPrefixes.Clear();
        var result = await device.SyncAsync();
        Assert.True(result.IsPartial); // Local copy missing, but publication need not be deferred.
        Assert.Contains(book.BookId, result.MissingBookIds);
        Assert.Contains(bucket.Snapshot(device.SnapshotKey).Books, row => row.Id == added.BookId);
        Assert.Contains(root, bucket.ListPrefixes);
        Assert.DoesNotContain(legacy, bucket.GetCounts.Keys);
        Assert.False(File.Exists(path));

        bucket.ListPrefixes.Clear();
        bucket.BeforeGet = (key, _) =>
        {
            if (key.Contains(book.Hash, StringComparison.Ordinal))
            {
                Assert.Equal(legacy, key);
                Assert.Contains(root, bucket.ListPrefixes);
            }
            return Task.CompletedTask;
        };
        device.Settings = device.Settings with { DownloadBookFilesOnSync = true };
        var restored = await device.SyncAsync();
        Assert.False(restored.IsPartial);
        Assert.Equal(1, restored.FilesDownloaded);
        Assert.Equal(book.Hash, await Hashing.Sha256Async(path));
        Assert.DoesNotContain(bucket.ListPrefixes, prefix => prefix.Contains(fingerprint, StringComparison.Ordinal)
            || prefix.Contains(book.Hash, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("incompatible")]
    [InlineData("wrong-device")]
    [InlineData("wrong-key")]
    public async Task ChangedSelfSnapshotIsAuthenticatedBeforeAnyUpload(string change)
    {
        var bucket = new MemoryBucket { TrackModified = true };
        await using var device = await Device.CreateAsync(bucket);
        await device.AddBookAsync();
        await device.SyncAsync();
        await device.SyncAsync(); // attest the first LIST version
        var snapshot = bucket.Snapshot(device.SnapshotKey);
        if (change == "incompatible") snapshot.MinimumReaderVersion = snapshot.Version = 7;
        if (change == "wrong-device") snapshot.DeviceId = Guid.NewGuid().ToString("N");
        var replaced = change == "wrong-key" ? EncodeEncryptedSnapshot(snapshot, "different-test-key") : MemoryBucket.Encode(snapshot);
        bucket.Objects[device.SnapshotKey] = replaced; // keep LastModified unchanged
        await device.AddBookAsync();
        var writes = bucket.WriteCount;
        await Assert.ThrowsAsync<InvalidDataException>(() => device.SyncAsync());
        Assert.Equal(writes, bucket.WriteCount);
        Assert.Equal(replaced, bucket.Objects[device.SnapshotKey]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RolledBackDeviceMergesDivergentSelfHeadWithoutRepublishingOldProgress(bool deferProgress)
    {
        var bucket = new MemoryBucket { TrackModified = true };
        await using var device = await Device.CreateAsync(bucket);
        var first = await device.AddBookAsync();
        await device.Reader.SaveProgressAsync(new ReaderProgressRow(first.BookId, first.FileId,
            "chapter.xhtml", null, 0, 12, 10, 0, DateTimeOffset.UtcNow.AddMinutes(-1)));
        await device.SyncAsync();
        await device.SyncAsync();

        // Simulate another copy of this device publishing changes after the
        // restored database and its matching local sync state were backed up.
        await using var writer = await Device.CreateAsync(bucket);
        var remoteBook = await writer.AddBookAsync();
        await writer.SyncAsync();
        var remote = bucket.Snapshot(writer.SnapshotKey);
        Assert.True(bucket.Objects.TryRemove(writer.SnapshotKey, out _));
        remote.DeviceId = device.Id;
        remote.CreatedAt = DateTimeOffset.UtcNow.AddHours(-1); // wall time cannot determine ancestry
        var progress = Assert.Single(remote.Progress);
        progress.ProgressPercent = 74;
        progress.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(1);
        progress.SyncVersion = S3SyncVersion.Create(progress.UpdatedAt.UtcTicks, 1, device.Id);
        bucket.Objects[device.SnapshotKey] = MemoryBucket.Encode(remote);
        var localBook = await device.AddBookAsync();

        var result = await device.Service.SyncAsync(device.Id, device.Settings, options: new S3SyncOptions
        {
            DeferredProgressBookFileId = deferProgress ? first.FileId : null
        });
        Assert.False(result.IsPartial);
        Assert.Equal(0, result.DeviceCount);
        Assert.Equal(1, result.BooksAdded);
        Assert.Contains(await device.Library.SearchAsync(), book => book.Id == remoteBook.BookId);
        var merged = bucket.Snapshot(device.SnapshotKey);
        Assert.Contains(merged.Books, book => book.Id == localBook.BookId);
        Assert.Contains(merged.Books, book => book.Id == remoteBook.BookId);
        Assert.Equal(74, Assert.Single(merged.Progress).ProgressPercent);
        Assert.Equal(74, (await device.Reader.GetProgressAsync(first.FileId))!.ProgressPercent);
    }

    [Fact]
    public async Task UnchangedSelfSnapshotIsNotReplayedWhenLocalDeletionAndDeferredProgressArePending()
    {
        var bucket = new MemoryBucket();
        await using var device = await Device.CreateAsync(bucket);
        var kept = await device.AddBookAsync();
        var removed = await device.AddBookAsync();
        await device.Reader.SaveProgressAsync(new ReaderProgressRow(kept.BookId, kept.FileId,
            "chapter.xhtml", null, 0, 12, 10, 0, DateTimeOffset.UtcNow.AddMinutes(-1)));
        await device.SyncAsync();
        await device.DeleteBookAsync(removed.BookId);
        await device.Reader.SaveProgressAsync(new ReaderProgressRow(kept.BookId, kept.FileId,
            "chapter.xhtml", null, 0, 180, 63, 0, DateTimeOffset.UtcNow));
        var result = await device.Service.SyncAsync(device.Id, device.Settings,
            options: new S3SyncOptions { DeferredProgressBookFileId = kept.FileId });
        Assert.False(result.IsPartial);
        Assert.Equal(kept.BookId, Assert.Single(await device.Library.SearchAsync()).Id);
        var published = bucket.Snapshot(device.SnapshotKey);
        Assert.Equal(kept.BookId, Assert.Single(published.Books).Id);
        Assert.Equal(10, Assert.Single(published.Progress).ProgressPercent);
        Assert.Equal(63, (await device.Reader.GetProgressAsync(kept.FileId))!.ProgressPercent);
        await device.SyncAsync();
        Assert.Equal(63, Assert.Single(bucket.Snapshot(device.SnapshotKey).Progress).ProgressPercent);
    }
}
