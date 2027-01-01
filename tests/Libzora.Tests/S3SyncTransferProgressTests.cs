using System.Collections.Concurrent;
using System.Text;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Tests;

public sealed class S3SyncTransferProgressTests
{
    [Fact]
    public async Task UploadAndDownloadReportPerBookByteProgress()
    {
        var root = Path.Combine(Path.GetTempPath(), $"libzora-sync-progress-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var pathsA = new AppPaths(Path.Combine(root, "device-a"));
            var pathsB = new AppPaths(Path.Combine(root, "device-b"));
            pathsA.EnsureDirectories();
            pathsB.EnsureDirectories();

            var store = new MemorySyncObjectStore();

            var libraryA = new SqliteBookLibraryService(pathsA, new BookMetadataService());
            await libraryA.InitializeAsync();
            await new ReaderDataService(pathsA).InitializeAsync();
            var samplePath = Path.Combine(root, "sample.txt");
            var body = new StringBuilder(260_000);
            body.AppendLine("第一章 测试章节");
            for (var i = 0; i < 4000; i++)
                body.AppendLine("这是一段用于验证上传与下载字节进度百分比圆饼图覆盖的测试文本内容。");
            await File.WriteAllTextAsync(samplePath, body.ToString(), Encoding.UTF8);
            var import = await libraryA.ImportAsync([samplePath]);
            var bookId = Assert.Single(import.Items, i => i.Succeeded).BookId!.Value;
            var book = (await libraryA.GetBookAsync(bookId))!;

            var syncA = new S3SyncService(pathsA, new PassthroughSecretProtector(), _ => store, AllowAllFeatureAccess.Instance);
            var settings = new S3SyncSettings
            {
                Provider = SyncProvider.S3,
                Enabled = true,
                ProviderChosenByUser = true,
                AccessKey = "k",
                SecretKey = "s",
                Bucket = "b",
                Region = "us-east-1",
                Prefix = "libzora",
                EncryptionKey = "test-progress-key"
            };
            var storedA = await syncA.LoadSettingsAsync();

            var uploadEvents = new ConcurrentQueue<S3SyncFileProgress>();
            var uploadResult = await syncA.SyncAsync(storedA.DeviceId, settings, new CaptureProgress(uploadEvents));
            Assert.False(uploadResult.IsPartial);

            var bookUploadProgress = uploadEvents
                .Where(e => e.BookId == bookId && e.TotalBytes > 0 && e.Stage is S3SyncFileStage.Uploading or S3SyncFileStage.Checked)
                .ToArray();
            Assert.NotEmpty(bookUploadProgress);
            Assert.Contains(bookUploadProgress, e => e.CompletedBytes >= e.TotalBytes);

            var statusesAfterUpload = await syncA.GetBookSyncStatusesAsync(storedA.DeviceId, settings, [book]);
            Assert.Equal(BookSyncStatus.Synced, statusesAfterUpload[bookId]);

            // Device B pulls metadata only, then downloads on demand and observes byte-level download progress.
            var libraryB = new SqliteBookLibraryService(pathsB, new BookMetadataService());
            await libraryB.InitializeAsync();
            await new ReaderDataService(pathsB).InitializeAsync();
            var syncB = new S3SyncService(pathsB, new PassthroughSecretProtector(), _ => store, AllowAllFeatureAccess.Instance);
            var storedB = await syncB.LoadSettingsAsync();
            await syncB.SyncAsync(storedB.DeviceId, settings with { DownloadBookFilesOnSync = false });

            var remoteBook = Assert.Single((await libraryB.SearchPageAsync(pageIndex: 0, pageSize: 20)).Books);
            var remoteFile = Assert.Single(remoteBook.Files);
            var downloadEvents = new ConcurrentQueue<S3SyncFileProgress>();
            var localPath = await syncB.EnsureBookFileDownloadedAsync(
                storedB.DeviceId, settings, remoteFile, new CaptureProgress(downloadEvents));
            Assert.True(File.Exists(localPath));

            var bookDownloadProgress = downloadEvents
                .Where(e => e.BookId == remoteBook.Id && e.TotalBytes > 0 && e.Stage is S3SyncFileStage.Downloading or S3SyncFileStage.Downloaded)
                .ToArray();
            Assert.NotEmpty(bookDownloadProgress);
            Assert.Contains(bookDownloadProgress, e => e.Stage == S3SyncFileStage.Downloaded && e.CompletedBytes == e.TotalBytes);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task RemoteMergeProgressReportsBeforeConvergedSnapshotUpload()
    {
        var root = Path.Combine(Path.GetTempPath(), $"libzora-sync-early-merge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var pathsA = new AppPaths(Path.Combine(root, "device-a"));
            var pathsB = new AppPaths(Path.Combine(root, "device-b"));
            pathsA.EnsureDirectories();
            pathsB.EnsureDirectories();

            var timeline = new ConcurrentQueue<string>();
            var store = new MemorySyncObjectStore(key =>
            {
                if (key.EndsWith("/snapshot.bin", StringComparison.OrdinalIgnoreCase))
                    timeline.Enqueue("put:" + key);
            });

            var libraryA = new SqliteBookLibraryService(pathsA, new BookMetadataService());
            await libraryA.InitializeAsync();
            var readerA = new ReaderDataService(pathsA);
            await readerA.InitializeAsync();
            var samplePath = Path.Combine(root, "book.txt");
            await File.WriteAllTextAsync(samplePath, "第一章\n用于测试远端批注合并后立即通知 UI 刷新的样例正文。", Encoding.UTF8);
            var import = await libraryA.ImportAsync([samplePath]);
            var bookId = Assert.Single(import.Items, i => i.Succeeded).BookId!.Value;
            var fileA = Assert.Single((await libraryA.GetBookAsync(bookId))!.Files);
            await readerA.SaveAnnotationAsync(new ReaderAnnotation
            {
                Id = Guid.NewGuid(),
                BookId = bookId,
                BookFileId = fileA.Id,
                ChapterPath = "chapter1.xhtml",
                StartOffset = 0,
                EndOffset = 6,
                SelectedText = "样例正文",
                Color = "#FFD54F",
                UnderlineStyle = "highlight",
                Note = "early refresh test",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });

            var settings = new S3SyncSettings
            {
                Provider = SyncProvider.S3,
                Enabled = true,
                ProviderChosenByUser = true,
                AccessKey = "k",
                SecretKey = "s",
                Bucket = "b",
                Region = "us-east-1",
                Prefix = "libzora",
                EncryptionKey = "test-early-refresh-key",
                DownloadBookFilesOnSync = false
            };

            var syncA = new S3SyncService(pathsA, new PassthroughSecretProtector(), _ => store, AllowAllFeatureAccess.Instance);
            var storedA = await syncA.LoadSettingsAsync();
            Assert.False((await syncA.SyncAsync(storedA.DeviceId, settings)).IsPartial);
            while (timeline.TryDequeue(out _)) { }

            var libraryB = new SqliteBookLibraryService(pathsB, new BookMetadataService());
            await libraryB.InitializeAsync();
            await new ReaderDataService(pathsB).InitializeAsync();
            var syncB = new S3SyncService(pathsB, new PassthroughSecretProtector(), _ => store, AllowAllFeatureAccess.Instance);
            var storedB = await syncB.LoadSettingsAsync();

            S3SyncRemoteApplied? observedApplied = null;
            var progress = new CaptureProgress(new ConcurrentQueue<S3SyncFileProgress>(), applied =>
            {
                observedApplied = applied;
                timeline.Enqueue("remote-applied");
            });
            var resultB = await syncB.SyncAsync(storedB.DeviceId, settings, progress);
            Assert.False(resultB.IsPartial);
            Assert.NotNull(observedApplied);
            Assert.True(observedApplied!.Changed);
            Assert.Equal(1, observedApplied.AnnotationsApplied);

            var events = timeline.ToArray();
            var appliedIndex = Array.IndexOf(events, "remote-applied");
            var putIndex = Array.FindIndex(events, item => item.StartsWith("put:", StringComparison.Ordinal));
            Assert.True(appliedIndex >= 0, "Expected early remote-applied progress event.");
            Assert.True(putIndex > appliedIndex, $"Expected remote-applied before converged snapshot upload, got: {string.Join(", ", events)}");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DeferredProgressBookFileIdHoldsBackReadingPositionWhileSyncingAnnotationsAndFlushesOnExit()
    {
        var root = Path.Combine(Path.GetTempPath(), $"libzora-sync-defer-progress-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var pathsA = new AppPaths(Path.Combine(root, "device-a"));
            var pathsB = new AppPaths(Path.Combine(root, "device-b"));
            pathsA.EnsureDirectories();
            pathsB.EnsureDirectories();

            var store = new MemorySyncObjectStore();
            var libraryA = new SqliteBookLibraryService(pathsA, new BookMetadataService());
            await libraryA.InitializeAsync();
            var readerA = new ReaderDataService(pathsA);
            await readerA.InitializeAsync();
            var samplePath = Path.Combine(root, "book.txt");
            await File.WriteAllTextAsync(samplePath, "第一章\n用于验证阅读中批注立即同步、阅读位置仅退出书籍时才同步。", Encoding.UTF8);
            var import = await libraryA.ImportAsync([samplePath]);
            var bookId = Assert.Single(import.Items, i => i.Succeeded).BookId!.Value;
            var fileA = Assert.Single((await libraryA.GetBookAsync(bookId))!.Files);

            var settings = new S3SyncSettings
            {
                Provider = SyncProvider.S3,
                Enabled = true,
                ProviderChosenByUser = true,
                AccessKey = "k",
                SecretKey = "s",
                Bucket = "b",
                Region = "us-east-1",
                Prefix = "libzora",
                EncryptionKey = "test-defer-progress-key",
                DownloadBookFilesOnSync = false
            };

            var syncA = new S3SyncService(pathsA, new PassthroughSecretProtector(), _ => store, AllowAllFeatureAccess.Instance);
            var storedA = await syncA.LoadSettingsAsync();
            var libraryB = new SqliteBookLibraryService(pathsB, new BookMetadataService());
            await libraryB.InitializeAsync();
            var readerB = new ReaderDataService(pathsB);
            await readerB.InitializeAsync();
            var syncB = new S3SyncService(pathsB, new PassthroughSecretProtector(), _ => store, AllowAllFeatureAccess.Instance);
            var storedB = await syncB.LoadSettingsAsync();

            // Baseline: both devices start at progress 10%.
            await readerA.SaveProgressAsync(new ReaderProgressRow(
                bookId, fileA.Id, "chapter1.xhtml", null, 0, 100, 10, 1, DateTimeOffset.UtcNow.AddMinutes(-10)));
            Assert.False((await syncA.SyncAsync(storedA.DeviceId, settings)).IsPartial);
            Assert.False((await syncB.SyncAsync(storedB.DeviceId, settings)).IsPartial);
            var fileB = Assert.Single(Assert.Single((await libraryB.SearchPageAsync(pageIndex: 0, pageSize: 20)).Books).Files);
            Assert.Equal(10, (await readerB.GetProgressAsync(fileB.Id))!.ProgressPercent);

            // While reading on Device A: user turns pages to 45% and adds an annotation.
            await readerA.SaveProgressAsync(new ReaderProgressRow(
                bookId, fileA.Id, "chapter1.xhtml", null, 0, 450, 45, 1, DateTimeOffset.UtcNow));
            await readerA.SaveAnnotationAsync(new ReaderAnnotation
            {
                Id = Guid.NewGuid(),
                BookId = bookId,
                BookFileId = fileA.Id,
                ChapterPath = "chapter1.xhtml",
                StartOffset = 0,
                EndOffset = 6,
                SelectedText = "验证阅读中",
                Color = "#FFD54F",
                UnderlineStyle = "highlight",
                Note = "mid-reading note",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });

            // Mid-reading sync passes DeferredProgressBookFileId = fileA.Id:
            // annotation syncs immediately, reading progress stays at baseline 10%.
            Assert.False((await syncA.SyncAsync(storedA.DeviceId, settings,
                options: new S3SyncOptions { DeferredProgressBookFileId = fileA.Id })).IsPartial);
            Assert.False((await syncB.SyncAsync(storedB.DeviceId, settings)).IsPartial);
            Assert.Single(await readerB.GetAnnotationsAsync(fileB.Id));
            Assert.Equal(10, (await readerB.GetProgressAsync(fileB.Id))!.ProgressPercent);

            // User exits the book on Device A (DeferredProgressBookFileId = null):
            // now the 45% reading position syncs to Device B.
            Assert.False((await syncA.SyncAsync(storedA.DeviceId, settings)).IsPartial);
            Assert.False((await syncB.SyncAsync(storedB.DeviceId, settings)).IsPartial);
            Assert.Equal(45, (await readerB.GetProgressAsync(fileB.Id))!.ProgressPercent);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private sealed class CaptureProgress(
        ConcurrentQueue<S3SyncFileProgress> events,
        Action<S3SyncRemoteApplied>? onRemoteApplied = null)
        : IProgress<string>, IProgress<S3SyncFileProgress>, IProgress<S3SyncRemoteApplied>
    {
        public void Report(string value) { }
        public void Report(S3SyncFileProgress value) => events.Enqueue(value);
        public void Report(S3SyncRemoteApplied value) => onRemoteApplied?.Invoke(value);
    }

    private sealed class AllowAllFeatureAccess : IDeviceFeatureAccess
    {
        public static readonly AllowAllFeatureAccess Instance = new();
        public Task EnsureFeatureAsync(DeviceFeature feature, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class PassthroughSecretProtector : ISecretProtector
    {
        public byte[] Protect(byte[] plaintext) => plaintext.ToArray();
        public byte[] Unprotect(byte[] ciphertext) => ciphertext.ToArray();
    }

    private sealed class MemorySyncObjectStore(Action<string>? onPut = null) : ISyncObjectStore
    {
        private readonly ConcurrentDictionary<string, (byte[] Bytes, DateTimeOffset Modified)> _objects = new(StringComparer.Ordinal);

        public Task TestWriteAsync(string prefix, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>(_objects.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray());

        public Task<IReadOnlyList<SyncObjectMetadata>> ListObjectsAsync(string prefix, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SyncObjectMetadata>>(_objects
                .Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Select(kv => new SyncObjectMetadata(kv.Key, kv.Value.Modified, kv.Value.Bytes.Length))
                .ToArray());

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult(_objects.ContainsKey(key));

        public Task<SyncObjectRead> OpenReadAsync(string key, CancellationToken cancellationToken, long rangeStart = 0)
        {
            if (!_objects.TryGetValue(key, out var entry))
                throw new SyncObjectNotFoundException($"Missing key: {key}");
            var start = rangeStart > 0 ? (int)Math.Min(rangeStart, entry.Bytes.Length) : 0;
            var length = entry.Bytes.Length - start;
            var stream = new MemoryStream(entry.Bytes, start, length, writable: false);
            return Task.FromResult(new SyncObjectRead(stream, length, stream, rangeStart > 0, entry.Bytes.Length));
        }

        public async Task PutAsync(string key, Stream input, string contentType, CancellationToken cancellationToken, string? knownSha256 = null)
        {
            using var ms = new MemoryStream();
            await input.CopyToAsync(ms, cancellationToken);
            _objects[key] = (ms.ToArray(), DateTimeOffset.UtcNow);
            onPut?.Invoke(key);
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            _objects.TryRemove(key, out _);
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }
}
