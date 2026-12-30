using System.Reflection;
using Libzora.Core;
using Libzora.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Libzora.Tests;

public sealed partial class S3SyncIntegrationTests
{
    [Theory]
    [InlineData(SyncProvider.S3)]
    [InlineData(SyncProvider.WebDav)]
    [InlineData(SyncProvider.ICloud)]
    public async Task HistoricAnnotationImportsAndSameTimeEditsReachAnotherDevice(SyncProvider provider)
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        var book = await a.AddBookAsync();
        var settings = a.Settings with { Provider = provider, WebDavEndpoint = "https://example.invalid/dav" };
        S3SyncService ServiceFor(Device device) => provider == SyncProvider.ICloud
            ? new S3SyncService(device.Paths, new TestHelpers.PlaintextSecretProtector(),
                SyncProviderRegistry.CreateDefault().Register(new MemoryICloudFactory(bucket)), TestHelpers.ActivatedFeatures)
            : device.Service;
        var service = ServiceFor(a);
        await service.SyncAsync(a.Id, settings);
        var deviceTime = DateTimeOffset.UtcNow.AddYears(-2);
        var annotation = new ReaderAnnotation
        {
            BookId = book.BookId, BookFileId = book.FileId, ChapterPath = "chapter.xhtml",
            StartOffset = 1, EndOffset = 5, SelectedText = "word", Note = "before",
            CreatedAt = deviceTime, UpdatedAt = deviceTime
        };
        await a.Reader.SaveAnnotationAsync(annotation);
        await service.SyncAsync(a.Id, settings);
        var first = Assert.Single(bucket.Snapshot(a.SnapshotKey).Annotations);
        Assert.Equal(deviceTime, first.UpdatedAt);
        Assert.Equal("before", first.Note);
        annotation.Note = "after";
        await a.Reader.SaveAnnotationAsync(annotation);
        await service.SyncAsync(a.Id, settings);
        var edited = Assert.Single(bucket.Snapshot(a.SnapshotKey).Annotations);
        Assert.Equal(deviceTime, edited.UpdatedAt);
        Assert.NotEqual(first.SyncVersion, edited.SyncVersion);
        await service.SyncAsync(a.Id, settings);
        Assert.Equal(edited.SyncVersion, Assert.Single(bucket.Snapshot(a.SnapshotKey).Annotations).SyncVersion);
        Assert.Equal(0, service.MutationSchemaInstallCount);
        await ServiceFor(b).SyncAsync(b.Id, settings);
        Assert.Equal("after", Assert.Single(await b.Reader.GetAnnotationsAsync(book.FileId)).Note);
    }

    [Fact]
    public async Task HistoricImportsAreVisibleAtSyncStartInsideMergeAndAfterCommit()
    {
        var bucket = new MemoryBucket();
        await using var device = await Device.CreateAsync(bucket);
        var book = await device.AddBookAsync();
        var old = DateTimeOffset.UtcNow.AddYears(-1);
        Task Import(int index) => device.Reader.SaveAnnotationAsync(new ReaderAnnotation
        {
            BookId = book.BookId, BookFileId = book.FileId, ChapterPath = "chapter.xhtml",
            StartOffset = index * 10, EndOffset = index * 10 + 4, SelectedText = "word",
            Note = $"note {index}", CreatedAt = old, UpdatedAt = old
        });
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        Task<S3SyncSnapshot> Capture(string name, params object?[] args) =>
            (Task<S3SyncSnapshot>)typeof(S3SyncService).GetMethod(name, flags)!.Invoke(device.Service, args)!;
        var empty = Array.Empty<S3SyncTombstone>();
        var token = CancellationToken.None;
        var baseline = await Capture("CaptureSnapshotAsync", device.Id, empty, token);
        await Import(1);
        var start = await Capture("CaptureSnapshotWithBaselineAsync", device.Id, empty, token, baseline, baseline.CreatedAt, false);
        var first = Assert.Single(start.Annotations);
        await Import(2);
        S3SyncSnapshot merged;
        await using (var connection = new SqliteConnection($"Data Source={device.Paths.Database}"))
        {
            await connection.OpenAsync();
            await using var transaction = connection.BeginTransaction();
            merged = await Capture("CaptureCurrentMergeBaselineAsync", connection, transaction, start, token);
            Assert.Equal(2, merged.Annotations.Count);
            await transaction.CommitAsync();
        }
        await Import(3);
        var final = await Capture("CaptureConvergedSnapshotAsync", device.Id, empty, merged,
            new[] { first.Id }, false, token);
        Assert.Equal(new[] { "note 1", "note 2", "note 3" }, final.Annotations.Select(row => row.Note).Order());
        Assert.Equal(first.SyncVersion, final.Annotations.Single(row => row.Id == first.Id).SyncVersion);
        Assert.All(final.Annotations, row => Assert.Equal(old, row.UpdatedAt));
    }

    private sealed class MemoryICloudFactory(MemoryBucket bucket) : ISyncProviderFactory
    {
        public SyncProviderDescriptor Descriptor { get; } =
            new(SyncProvider.ICloud, SyncProviderIds.ICloud, "iCloud", new SyncProviderCapabilities());
        public ISyncObjectStore Create(S3SyncSettings settings) => new S3SyncObjectStore(settings, new MemoryClient(bucket));
        public string BuildStorageIdentity(S3SyncSettings settings) => $"fixture|icloud|{settings.Prefix}";
        public bool IsSameRemoteDirectory(S3SyncSettings left, S3SyncSettings right) => left.Prefix == right.Prefix;
    }
}
