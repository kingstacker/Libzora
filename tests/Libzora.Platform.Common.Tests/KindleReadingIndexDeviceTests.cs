using System.Text.Json.Nodes;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Platform.MacOS;
using Xunit;

namespace Libzora.Platform.Common.Tests;

public sealed class KindleReadingIndexDeviceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly KindleDevice _device;
    private readonly string _index;
    private readonly string _documents;
    private readonly IKindleDeviceService _service;
    private readonly KindleReadingBaseline _baseline = new(12, new string('A', 64), new string('F', 64), 1,
        DateTimeOffset.UtcNow, 20.5);

    public KindleReadingIndexDeviceTests()
    {
        _device = new KindleDevice { RootPath = Path.Combine(_root.FullName, "volume"), VolumeSerial = "PRIVATE-SERIAL" };
        _documents = Directory.CreateDirectory(Path.Combine(_device.RootPath, "documents")).FullName;
        File.WriteAllBytes(Path.Combine(_documents, "book.azw3"), [1, 2, 3]);
        _index = Path.Combine(_device.RootPath, "libzora-index.json");
        _service = NewClient();
    }

    private IKindleDeviceService NewClient()
    {
        var paths = new AppPaths(Path.Combine(_root.FullName, Guid.NewGuid().ToString("N")));
        var metadata = new Metadata();
        return new MacOSKindleDeviceService(new MassStorageKindleDeviceService(paths, metadata, [_root.FullName]),
            new MtpKindleDeviceService(paths, metadata));
    }

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public async Task LiveScanReadsTheBaselineOnWarmAndColdClientsAndPreservesItWhenOtherBooksChange()
    {
        var book = Assert.Single(await _service.ScanBooksAsync(_device));
        Assert.NotEqual(Guid.Empty, book.ReadingDeviceId);
        Assert.Null(book.ReadingSync);
        Assert.True(await _service.SaveReadingIndexAsync(_device, [new(book, null, _baseline)]));
        Assert.DoesNotContain(_device.VolumeSerial, File.ReadAllText(_index));
        Assert.Equal(_baseline, Assert.Single(await _service.ScanBooksAsync(_device)).ReadingSync);
        Assert.Equal(_baseline, Assert.Single(await NewClient().ScanBooksAsync(_device)).ReadingSync);
        File.WriteAllBytes(Path.Combine(_documents, "new.azw3"), [4, 5]);
        var refreshed = await _service.ScanBooksAsync(_device);
        Assert.Equal(_baseline, Assert.Single(refreshed, b => b.FileName == "book.azw3").ReadingSync);
        Assert.Null(Assert.Single(refreshed, b => b.FileName == "new.azw3").ReadingSync);
        File.WriteAllBytes(Path.Combine(_documents, "book.azw3"), [7, 8, 9, 10]);
        Assert.All(await _service.ScanBooksAsync(_device), b => Assert.Null(b.ReadingSync));
        Assert.False(await _service.SaveReadingIndexAsync(_device, [new(book, null, _baseline)]));
    }

    [Fact]
    public async Task OnlyOneWriterCanAdvanceTheSameExpectedBaseline()
    {
        var book = Assert.Single(await _service.ScanBooksAsync(_device));
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(i => _service.SaveReadingIndexAsync(_device,
            [new(book, null, _baseline with { KindlePosition = i })])));
        Assert.Single(results, success => success);
        var saved = Assert.Single(await _service.ScanBooksAsync(_device)).ReadingSync!;
        var next = _baseline with { SyncRevision = 2 };
        Assert.True(await _service.SaveReadingIndexAsync(_device, [new(book, saved, next)]));
        Assert.Equal(next, Assert.Single(await _service.ScanBooksAsync(_device)).ReadingSync);
        Assert.Single(Directory.GetFiles(_device.RootPath));
    }

    [Fact]
    public async Task MissingUnknownLinkedOrUnrelatedIndexesAreNeverReplaced()
    {
        var book = Assert.Single(await _service.ScanBooksAsync(_device));
        var original = File.ReadAllText(_index);
        File.Delete(_index);
        Assert.False(await _service.SaveReadingIndexAsync(_device, [new(book, null, _baseline)]));
        Assert.False(File.Exists(_index));
        var foreign = JsonNode.Parse(original)!;
        foreign["DeviceId"] = Guid.NewGuid().ToString("N");
        File.WriteAllText(_index, foreign.ToJsonString());
        Assert.False(await _service.SaveReadingIndexAsync(_device, [new(book, null, _baseline)]));
        Assert.Equal(foreign.ToJsonString(), File.ReadAllText(_index));
        foreach (var unsupported in new[] { "{", "{}", original.Replace("\"Version\":1", "\"Version\":2"),
                     original.Replace("\"Version\":1", "\"Version\":1,\"FutureField\":true") })
        {
            File.WriteAllText(_index, unsupported);
            Assert.False(await _service.SaveReadingIndexAsync(_device, [new(book, null, _baseline)]));
            Assert.Equal(Guid.Empty, Assert.Single(await _service.ScanBooksAsync(_device)).ReadingDeviceId);
            Assert.Equal(unsupported, File.ReadAllText(_index));
        }
        if (OperatingSystem.IsWindows()) return;
        File.Delete(_index);
        var other = Path.Combine(_root.FullName, "other.json");
        File.WriteAllText(other, original);
        File.CreateSymbolicLink(_index, other);
        Assert.False(await _service.SaveReadingIndexAsync(_device, [new(book, null, _baseline)]));
        Assert.Equal(original, File.ReadAllText(other));
    }

    private sealed class Metadata : IMetadataService
    {
        public Task<BookMetadata> ReadMetadataAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult(new BookMetadata { Title = "Book", Authors = "Author" });
    }
}
