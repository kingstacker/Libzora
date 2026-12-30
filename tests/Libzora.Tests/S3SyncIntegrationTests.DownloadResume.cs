using System.Text;
using Libzora.Core;
using Libzora.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Libzora.Tests;

public sealed partial class S3SyncIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledBatchKeepsOnlyCiphertextAndRechecksItOnRetry(bool corruptCheckpoint)
    {
        var bucket = new MemoryBucket();
        await using var source = await Device.CreateAsync(bucket);
        await source.AddBookAsync();
        await source.AddBookAsync();
        await source.SyncAsync();
        await using var receiver = await Device.CreateAsync(bucket);
        receiver.Settings = receiver.Settings with { DownloadBookFilesOnSync = true, ConcurrentRequests = 1 };
        bucket.GetCounts.Clear();
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receiver.Service.SyncAsync(receiver.Id,
            receiver.Settings, new OnBookDownloaded(_ => stop.Cancel()), stop.Token));

        Assert.Equal(0, await receiver.BookCountAsync());
        var checkpoint = Assert.Single(Directory.GetFiles(receiver.Paths.Library, "*", SearchOption.AllDirectories));
        Assert.EndsWith(".verified.part", checkpoint);
        var ciphertext = await File.ReadAllBytesAsync(checkpoint);
        Assert.True(ciphertext.AsSpan().StartsWith("LIBZORA-SYNC3"u8));
        Assert.Equal(1, BodyReadCount(bucket));
        if (corruptCheckpoint)
        {
            ciphertext[^1] ^= 1;
            await File.WriteAllBytesAsync(checkpoint, ciphertext);
        }

        var restarted = new S3SyncService(receiver.Paths, new TestHelpers.PlaintextSecretProtector(),
            _ => new MemoryClient(bucket), TestHelpers.ActivatedFeatures);
        Assert.False((await restarted.SyncAsync(receiver.Id, receiver.Settings)).IsPartial);
        Assert.Equal(corruptCheckpoint ? 3 : 2, BodyReadCount(bucket));
        Assert.Equal(2, await receiver.BookCountAsync());
        Assert.Equal(2, Directory.GetFiles(receiver.Paths.Library, "*", SearchOption.AllDirectories).Length);
        foreach (var book in await receiver.Library.SearchAsync())
        {
            var file = Assert.Single(book.Files);
            Assert.Equal("book.epub", Path.GetFileName(file.RelativePath));
            Assert.Equal(file.Sha256, await Hashing.Sha256Async(receiver.Library.GetAbsoluteFilePath(file)));
        }
    }

    [Fact]
    public async Task BatchSqlRollbackRestoresReusableCheckpointWithoutLeavingAnInstalledBook()
    {
        var bucket = new MemoryBucket();
        await using var source = await Device.CreateAsync(bucket);
        var book = await source.AddBookAsync();
        await source.SyncAsync();
        await using var receiver = await Device.CreateAsync(bucket);
        receiver.Settings = receiver.Settings with { DownloadBookFilesOnSync = true };
        await receiver.SqlAsync("""
            CREATE TRIGGER FailBookInsert BEFORE INSERT ON BookFiles
            BEGIN SELECT RAISE(ABORT, 'test rollback'); END;
            """);
        bucket.GetCounts.Clear();
        await Assert.ThrowsAsync<SqliteException>(() => receiver.SyncAsync());
        Assert.Equal(0, await receiver.BookCountAsync());
        var directory = Path.Combine(receiver.Paths.Library, book.BookId.ToString("N"));
        Assert.EndsWith(".verified.part", Assert.Single(Directory.GetFiles(directory)));
        await receiver.SqlAsync("DROP TRIGGER FailBookInsert;");
        Assert.False((await receiver.SyncAsync()).IsPartial);
        Assert.Equal(1, BodyReadCount(bucket));
        Assert.Equal(book.Hash, await Hashing.Sha256Async(Assert.Single(Directory.GetFiles(directory))));
    }

    [Fact]
    public async Task BatchNeverOverwritesAFileCreatedAfterPlanning()
    {
        var bucket = new MemoryBucket();
        await using var source = await Device.CreateAsync(bucket);
        var book = await source.AddBookAsync();
        await source.SyncAsync();
        await using var receiver = await Device.CreateAsync(bucket);
        receiver.Settings = receiver.Settings with { DownloadBookFilesOnSync = true };
        var target = Path.Combine(receiver.Paths.Library, book.BookId.ToString("N"), "book.epub");
        bucket.GetCounts.Clear();
        await Assert.ThrowsAnyAsync<IOException>(() => receiver.Service.SyncAsync(receiver.Id, receiver.Settings,
            new OnBookDownloaded(_ => File.WriteAllText(target, "unrelated local file"))));
        Assert.Equal("unrelated local file", await File.ReadAllTextAsync(target));
        Assert.Equal(0, await receiver.BookCountAsync());
        Assert.False((await receiver.SyncAsync()).IsPartial);
        var file = Assert.Single(Assert.Single(await receiver.Library.SearchAsync()).Files);
        Assert.Equal(1, BodyReadCount(bucket));
        Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(target)!).Length);
        Assert.NotEqual("book.epub", Path.GetFileName(file.RelativePath));
        Assert.Equal(book.Hash, await Hashing.Sha256Async(receiver.Library.GetAbsoluteFilePath(file)));
        Assert.Equal("unrelated local file", await File.ReadAllTextAsync(target));
    }

    [Theory]
    [InlineData(175, "x")]
    [InlineData(180, "x")]
    [InlineData(180, "书")]
    [InlineData(180, "📖")]
    public async Task LongNamesPreserveExtensionAndUseShortTransferPaths(int length, string unit)
    {
        var bucket = new MemoryBucket();
        await using var source = await Device.CreateAsync(bucket);
        var book = await source.AddBookAsync();
        await source.SyncAsync();
        var snapshot = bucket.Snapshot(source.SnapshotKey);
        var name = string.Concat(Enumerable.Repeat(unit, (length - 5) / unit.Length)) + ".epub";
        Assert.Single(snapshot.Files).FileName = name;
        bucket.Objects[source.SnapshotKey] = MemoryBucket.Encode(snapshot);
        await using var receiver = await Device.CreateAsync(bucket);
        receiver.Settings = receiver.Settings with { DownloadBookFilesOnSync = true };
        var directory = Path.Combine(receiver.Paths.Library, book.BookId.ToString("N"));
        var progress = new OnBookDownloaded(_ =>
        {
            var pending = Directory.GetFiles(directory);
            Assert.Equal(2, pending.Length);
            Assert.All(pending, path => Assert.True(Encoding.UTF8.GetByteCount(Path.GetFileName(path)) < 100));
        });
        Assert.False((await receiver.Service.SyncAsync(receiver.Id, receiver.Settings, progress)).IsPartial);
        var installed = Assert.Single(Directory.GetFiles(directory));
        Assert.Equal(book.Hash, await Hashing.Sha256Async(installed));
        Assert.EndsWith(".epub", installed);
        Assert.DoesNotContain('\uFFFD', installed);
        if (unit == "x") Assert.Equal(name, Path.GetFileName(installed));
    }

    [Fact]
    public async Task LegacyEncryptedPartialResumesAtItsOriginalByteOffset()
    {
        var bucket = new MemoryBucket();
        await using var source = await Device.CreateAsync(bucket);
        var book = await source.AddBookAsync();
        await source.SyncAsync();
        var offsets = new List<long>();
        await using var receiver = await Device.CreateAsync(bucket, store: settings => new ResumeStore(
            new S3SyncObjectStore(settings, new MemoryClient(bucket)), bucket, offsets));
        await receiver.SyncAsync();
        var file = Assert.Single(Assert.Single(await receiver.Library.SearchAsync()).Files);
        var target = receiver.Library.GetAbsoluteFilePath(file);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var legacy = target + $".sync-{book.Hash}.part";
        var bytes = Assert.Single(bucket.Objects, pair => pair.Key.Contains("/objects/", StringComparison.Ordinal)).Value;
        await File.WriteAllBytesAsync(legacy, bytes[..37]);
        await receiver.Service.EnsureBookFileDownloadedAsync(receiver.Id, receiver.Settings, file);
        Assert.Equal(37, Assert.Single(offsets));
        Assert.Equal(book.Hash, await Hashing.Sha256Async(target));
        Assert.Equal(target, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(target)!)));
    }

    private static int BodyReadCount(MemoryBucket bucket) => bucket.GetCounts
        .Where(pair => pair.Key.Contains("/objects/", StringComparison.Ordinal)).Sum(pair => pair.Value);

    private sealed class OnBookDownloaded(Action<S3SyncFileProgress> action) : IProgress<string>, IProgress<S3SyncFileProgress>
    {
        public void Report(string value) { }
        public void Report(S3SyncFileProgress value)
        {
            if (value.Stage == S3SyncFileStage.Downloaded) action(value);
        }
    }

    private sealed class ResumeStore(ISyncObjectStore inner, MemoryBucket bucket, List<long> offsets) : ISyncObjectStore
    {
        public Task<SyncObjectRead> OpenReadAsync(string key, CancellationToken token, long rangeStart = 0)
        {
            if (!key.Contains("/objects/", StringComparison.Ordinal)) return inner.OpenReadAsync(key, token, rangeStart);
            offsets.Add(rangeStart);
            var bytes = bucket.Objects[key];
            var body = new MemoryStream(bytes[(int)rangeStart..], writable: false);
            return Task.FromResult(new SyncObjectRead(body, body.Length, body, rangeStart > 0, bytes.Length));
        }
        public Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken token) => inner.ListKeysAsync(prefix, token);
        public Task<IReadOnlyList<SyncObjectMetadata>> ListObjectsAsync(string prefix, CancellationToken token) => inner.ListObjectsAsync(prefix, token);
        public Task<bool> ExistsAsync(string key, CancellationToken token) => inner.ExistsAsync(key, token);
        public Task PutAsync(string key, Stream input, string contentType, CancellationToken token, string? knownSha256 = null) =>
            inner.PutAsync(key, input, contentType, token, knownSha256);
        public Task DeleteAsync(string key, CancellationToken token) => inner.DeleteAsync(key, token);
        public Task TestWriteAsync(string prefix, CancellationToken token) => inner.TestWriteAsync(prefix, token);
        public void Dispose() => inner.Dispose();
    }
}
