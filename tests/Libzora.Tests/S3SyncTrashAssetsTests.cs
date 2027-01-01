using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Libzora.Tests;

public sealed partial class S3SyncIntegrationTests
{
    [Fact]
    public async Task RemoteFormatPurgePrunesLocalWholeBookTrashAndOnlyItsMatchingBytes()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        b.Settings = b.Settings with { DownloadBookFilesOnSync = true };
        var source = await a.AddBookAsync();
        await AddLifecycleSecondFormatAsync(a, source.BookId);
        var pdf = Assert.Single(Assert.Single(await a.Library.SearchAsync()).Files, f => f.Format == "pdf");
        var note = await AddReadingNoteAsync(a, source.BookId, pdf.Id, "keep this note");
        await a.SyncAsync();
        await b.SyncAsync();

        await a.Library.DeleteFileAsync(source.BookId, source.FileId);
        await a.Library.PurgeTrashItemAsync(Assert.Single(await a.Library.GetTrashItemsAsync()).Id);
        await a.SyncAsync();
        // B has not received the purge. Its independent whole-book deletion
        // still moves both formats to the same physical directory.
        var files = Assert.Single(await b.Library.SearchAsync()).Files;
        await b.Library.DeleteAsync(source.BookId);
        var trash = Assert.Single(await b.Library.GetTrashItemsAsync());
        var directory = Path.Combine(b.Paths.Trash, "books", trash.Id.ToString("N"));
        string PathInTrash(Guid id) => Path.Combine(directory, Path.GetFileName(files.Single(f => f.Id == id).RelativePath));
        Assert.True(File.Exists(PathInTrash(source.FileId)));
        Assert.True(File.Exists(PathInTrash(pdf.Id)));

        // A failed transaction must not discard bytes or persist a partial edit.
        await b.SqlAsync("""
            CREATE TRIGGER FailPruning BEFORE UPDATE OF BookJson ON LibraryTrash
            BEGIN SELECT RAISE(ABORT, 'pruning failed'); END;
            """);
        await Assert.ThrowsAsync<SqliteException>(() => b.SyncAsync());
        Assert.True(File.Exists(PathInTrash(source.FileId)));
        Assert.True(File.Exists(PathInTrash(pdf.Id)));
        await b.SqlAsync("DROP TRIGGER FailPruning;");
        await b.SyncAsync();

        Assert.False(File.Exists(PathInTrash(source.FileId)));
        Assert.Equal(pdf.Sha256, await Hashing.Sha256Async(PathInTrash(pdf.Id)));
        Assert.Equal(pdf.Size, Assert.Single(await b.Library.GetTrashItemsAsync()).Size);
        var saved = JsonSerializer.Deserialize<Book>(Assert.IsType<string>(await b.ScalarValueAsync("SELECT BookJson FROM LibraryTrash;")));
        Assert.Equal(pdf.Id, Assert.Single(saved!.Files).Id);
        var published = Assert.Single(bucket.Snapshot(b.SnapshotKey).TrashItems!);
        Assert.Equal(pdf.Size, published.Size);
        Assert.Equal(pdf.Id, Assert.Single(published.Files!).Id);
        Assert.Empty(Directory.GetFiles(b.Paths.Trash, "purged-*.tmp"));
        await b.Library.InitializeAsync();
        await b.Library.RestoreTrashItemAsync(trash.Id);
        var restored = Assert.Single(await b.Library.SearchAsync());
        Assert.Equal(pdf.Id, Assert.Single(restored.Files).Id);
        Assert.False(File.Exists(b.Library.GetAbsoluteFilePath(files.Single(f => f.Id == source.FileId))));
        Assert.Equal(note.Id, Assert.Single(await b.Reader.GetAllAnnotationsAsync()).Id);
    }

    [Fact]
    public async Task ColdMergeFiltersNestedFileFromAnOlderPeerAndPreservesRemainingDownload()
    {
        var bucket = new MemoryBucket();
        await using var source = await Device.CreateAsync(bucket);
        var book = await source.AddBookAsync();
        await AddLifecycleSecondFormatAsync(source, book.BookId);
        await source.Library.DeleteAsync(book.BookId);
        await source.SyncAsync();
        var stale = bucket.Snapshot(source.SnapshotKey);
        var pdf = Assert.Single(Assert.Single(stale.TrashItems!).Files!, f => f.Format == "pdf");
        var peer = Guid.NewGuid().ToString("N");
        var purge = new S3SyncSnapshot
        {
            DeviceId = peer, CreatedAt = DateTimeOffset.UtcNow, Version = stale.Version,
            MinimumReaderVersion = stale.MinimumReaderVersion, BlobNamingSalts = stale.BlobNamingSalts,
            TerminalPurges = [new S3SyncTerminalPurge
            {
                BookId = book.BookId, BookFileId = book.FileId, EntityKey = $"file:{book.FileId:N}",
                PurgedAt = DateTimeOffset.UtcNow, CandidateBlobHashes = [book.Hash]
            }]
        };
        bucket.Objects[$"{source.Settings.Prefix}/devices/{peer}/snapshot.bin"] = MemoryBucket.Encode(purge);
        await using var cold = await Device.CreateAsync(bucket);
        await cold.SyncAsync();
        var entry = Assert.Single(await cold.Library.GetTrashItemsAsync());
        Assert.Equal(pdf.Size, entry.Size);
        Assert.Equal(pdf.Id, Assert.Single(Assert.Single(bucket.Snapshot(cold.SnapshotKey).TrashItems!).Files!).Id);
        await cold.Library.RestoreTrashItemAsync(entry.Id);
        var file = Assert.Single(Assert.Single(await cold.Library.SearchAsync()).Files);
        Assert.Equal(pdf.Id, file.Id);
        var path = await cold.Service.EnsureBookFileDownloadedAsync(cold.Id, cold.Settings, file);
        Assert.Equal(pdf.Sha256, await Hashing.Sha256Async(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoreRechecksLegacyNestedFormatsEvenWithoutSync(bool purgeAll)
    {
        await using var device = await Device.CreateAsync(new MemoryBucket());
        var source = await device.AddBookAsync();
        if (!purgeAll) await AddLifecycleSecondFormatAsync(device, source.BookId);
        await device.Library.DeleteAsync(source.BookId);
        var trash = Assert.Single(await device.Library.GetTrashItemsAsync());
        await device.SqlAsync("""
            INSERT INTO TerminalBookPurges(EntityKey,BookId,BookFileId,PurgedAt)
            VALUES ($key,$book,$file,$now);
            """, ("$key", $"file:{source.FileId:N}"), ("$book", source.BookId.ToString()),
            ("$file", source.FileId.ToString()), ("$now", DateTimeOffset.UtcNow.ToString("O")));
        if (purgeAll)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => device.Library.RestoreTrashItemAsync(trash.Id));
            Assert.Empty(await device.Library.SearchAsync());
            return;
        }
        await device.Library.RestoreTrashItemAsync(trash.Id);
        var pdf = Assert.Single(Assert.Single(await device.Library.SearchAsync()).Files);
        Assert.Equal("pdf", pdf.Format);
        Assert.True(File.Exists(device.Library.GetAbsoluteFilePath(pdf)));
        Assert.False(File.Exists(Path.Combine(device.Paths.Library, source.BookId.ToString("N"), "book.epub")));
    }

    [Fact]
    public async Task FailedTrashCoverMergeDiscardsTemporaryFilesAndRetries()
    {
        var bucket = new MemoryBucket();
        await using var source = await Device.CreateAsync(bucket);
        var book = await source.AddBookAsync();
        var hash = await source.SetCoverAsync(book.BookId, "staged cover", DateTimeOffset.UtcNow);
        await source.Library.DeleteAsync(book.BookId);
        await source.SyncAsync();
        await using var cold = await Device.CreateAsync(bucket);
        await cold.SqlAsync("""
            CREATE TRIGGER FailTrashCover BEFORE UPDATE OF TrashCoverPath ON LibraryTrash
            BEGIN SELECT RAISE(ABORT, 'cover update failed'); END;
            """);
        await Assert.ThrowsAsync<SqliteException>(() => cold.SyncAsync());
        Assert.Empty(await cold.Library.GetTrashItemsAsync());
        Assert.Empty(Directory.GetFiles(cold.Paths.Trash, "*", SearchOption.AllDirectories));
        await cold.SqlAsync("DROP TRIGGER FailTrashCover;");
        Assert.False((await cold.SyncAsync()).IsPartial);
        var cover = Assert.Single(Directory.GetFiles(cold.Paths.Trash, "*", SearchOption.AllDirectories));
        Assert.Equal(hash, await Hashing.Sha256Async(cover));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColdTrashRestoreRetainsCustomCoverAndRetriesMissingObject(bool missingInitially)
    {
        var bucket = new MemoryBucket();
        await using var source = await Device.CreateAsync(bucket);
        var book = await source.AddBookAsync();
        var hash = await source.SetCoverAsync(book.BookId, "custom cover only in trash", DateTimeOffset.UtcNow);
        await source.Library.DeleteAsync(book.BookId);
        await source.SyncAsync();
        var snapshot = bucket.Snapshot(source.SnapshotKey);
        var key = ExpectedEncryptedBlobKey(source.Settings, hash, snapshot);
        var bytes = bucket.Objects[key];
        if (missingInitially) Assert.True(bucket.Objects.TryRemove(key, out _));

        await using var cold = await Device.CreateAsync(bucket);
        var result = await cold.SyncAsync();
        var entry = Assert.Single(await cold.Library.GetTrashItemsAsync());
        if (missingInitially)
        {
            Assert.True(result.IsPartial);
            await Assert.ThrowsAsync<InvalidDataException>(() => cold.Library.RestoreTrashItemAsync(entry.Id));
            Assert.Single(await cold.Library.GetTrashItemsAsync());
            bucket.Objects[key] = bytes;
            Assert.False((await cold.SyncAsync()).IsPartial);
        }
        var trashCover = Assert.IsType<string>(await cold.ScalarValueAsync("SELECT TrashCoverPath FROM LibraryTrash;"));
        var trashPath = Path.Combine(cold.Paths.Data, trashCover);
        Assert.Equal(hash, await Hashing.Sha256Async(trashPath));
        Assert.Equal(hash, Assert.Single(bucket.Snapshot(cold.SnapshotKey).TrashItems!).CoverHash);
        await cold.Library.InitializeAsync();
        await cold.Library.RestoreTrashItemAsync(entry.Id);
        Assert.False(File.Exists(trashPath));
        var restored = Assert.Single(await cold.Library.SearchAsync());
        Assert.Equal(hash, await Hashing.Sha256Async(Path.Combine(cold.Paths.Data, restored.CoverPath!)));
        Assert.False(File.Exists(cold.Library.GetAbsoluteFilePath(Assert.Single(restored.Files))));
        Assert.False((await cold.SyncAsync()).IsPartial);
        Assert.Equal(hash, Assert.Single(bucket.Snapshot(cold.SnapshotKey).Books).CoverHash);
        await source.SyncAsync();
        var mirrored = Assert.Single(await source.Library.SearchAsync());
        Assert.Equal(hash, await Hashing.Sha256Async(Path.Combine(source.Paths.Data, mirrored.CoverPath!)));
    }
}
