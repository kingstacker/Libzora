using System.Buffers.Binary;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Platform.MacOS;
using Xunit;

namespace Libzora.Platform.Common.Tests;

public sealed class KindleReadingStateDeviceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly AppPaths _paths;
    private readonly KindleDevice _device;
    private readonly KindleBook _book = new() { RelativePath = "documents/series/book.azw3" };
    private readonly IKindleDeviceService _service;
    private readonly string _folder;
    private readonly string _state;
    private static readonly byte[] Original = [1, 2, 3];
    private static readonly byte[] Replacement = [4, 5, 6, 7];
    private static readonly byte[] PdfOriginal = PdfPoint("AQEAAAAAAAAA:2"u8, 1_760_000_000_000);
    private static readonly byte[] PdfReplacement = PdfPoint("AQIAAAAAAAAA:65538"u8, 1_760_000_001_000);

    private static byte[] PdfPoint(ReadOnlySpan<byte> last, long timestamp)
    {
        using var data = new MemoryStream();
        data.Write(Convert.FromHexString("00000000001AB1260200000000000000010100000003"));
        data.WriteByte(0xfe);
        data.Write("\0\0\u0003fpr\u0003"u8);
        var furthest = "AQMAAAAAAAAA:131074"u8;
        data.Write([0, 0, (byte)furthest.Length]);
        data.Write(furthest);
        for (var i = 0; i < 2; i++) data.Write([2, 255, 255, 255, 255, 255, 255, 255, 255]);
        data.Write([3, 1, 3, 1, 0xff, 0xfe]);
        data.Write("\0\0\u0012page.history.store"u8);
        data.Write([1, 0, 0, 0, 0, 0xff, 0xfe]);
        data.Write("\0\0\u0003lpr\u0007\u0002\u0003"u8);
        data.Write([0, 0, (byte)last.Length]);
        data.Write(last);
        data.WriteByte(2);
        Span<byte> time = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(time, timestamp);
        data.Write(time);
        data.WriteByte(0xff);
        return data.ToArray();
    }

    public KindleReadingStateDeviceTests()
    {
        _paths = new AppPaths(Path.Combine(_root.FullName, "app"));
        _device = new KindleDevice { RootPath = Path.Combine(_root.FullName, "volume") };
        var book = Path.Combine(_device.RootPath, _book.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(book)!);
        File.WriteAllBytes(book, [0]);
        _folder = Path.ChangeExtension(book, ".sdr");
        _state = Path.Combine(_folder, "B012345678.AZW3F");
        var metadata = new BookMetadataService();
        _service = new MacOSKindleDeviceService(
            new MassStorageKindleDeviceService(_paths, metadata, [_root.FullName]),
            new MtpKindleDeviceService(_paths, metadata));
    }

    public void Dispose() => _root.Delete(recursive: true);

    private byte[] Backup(string pattern = "*.azw3f") => File.ReadAllBytes(Assert.Single(
        Directory.GetFiles(_paths.Backups, pattern, SearchOption.AllDirectories)));

    private KindleBook AddBook(string extension)
    {
        var book = new KindleBook { RelativePath = Path.ChangeExtension(_book.RelativePath, extension) };
        File.WriteAllBytes(Path.Combine(_device.RootPath, book.RelativePath), [0]);
        Directory.CreateDirectory(_folder);
        return book;
    }

    [Fact]
    public async Task MountedMobiOnlyWritesUniqueMbsAndKeepsOtherSidecarsIntact()
    {
        var mobi = AddBook("MOBI");
        var state = Path.Combine(_folder, "device.MBS");
        var notes = Path.Combine(_folder, "device.mbp1");
        File.WriteAllBytes(notes, [10]);
        File.WriteAllBytes(_state, [11]);
        Assert.Null(await _service.ReadReadingStateAsync(_device, mobi));
        await Assert.ThrowsAsync<IOException>(() => _service.WriteReadingStateAsync(_device, mobi, Original, Replacement));
        File.WriteAllBytes(state, Original);
        var other = Path.Combine(_folder, "second.mbs");
        File.WriteAllBytes(other, [12]);
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.ReadReadingStateAsync(_device, mobi));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.WriteReadingStateAsync(_device, mobi, Original, Replacement));
        File.Delete(other);
        Assert.Equal(Original, await _service.ReadReadingStateAsync(_device, mobi));
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Record.ExceptionAsync(
            () => _service.WriteReadingStateAsync(_device, mobi, Original, Replacement))));
        Assert.Single(results, error => error is null);
        Assert.Single(results, error => error is IOException);
        Assert.Equal(Original, Backup("*.mbs"));
        Assert.Equal(Replacement, File.ReadAllBytes(state));
        Assert.Equal(new byte[] { 10 }, File.ReadAllBytes(notes));
        Assert.Equal(new byte[] { 11 }, File.ReadAllBytes(_state));
    }

    [Fact]
    public async Task MountedPdfReadsOnlyNestedYjfAndClearsIdentityOnMissingOrAmbiguousRecords()
    {
        var pdf = AddBook("PDF");
        var mobi = AddBook("mobi");
        var id = Guid.NewGuid();
        var uuid = id.ToString("D").ToUpperInvariant();
        foreach (var ignored in new[] { "kpp_" + uuid, id.ToString("N"), id.ToString("B"), " " + uuid })
        {
            var other = Directory.CreateDirectory(Path.Combine(_folder, ignored, "book.sdr"));
            File.WriteAllBytes(Path.Combine(other.FullName, "unrelated.yjf"), [0]);
        }
        File.WriteAllBytes(Path.Combine(_folder, "wrong.yjf"), [0]);
        File.WriteAllBytes(Path.Combine(_folder, "other.mbs"), Replacement);
        var folder = Directory.CreateDirectory(Path.Combine(_folder, uuid, "book.sdr")).FullName;
        var state = Path.Combine(folder, "device.YJF");
        var journal = Path.Combine(folder, "device.yjr");
        var data = Path.Combine(folder, "book.kdf");
        File.WriteAllBytes(journal, [10]);
        File.WriteAllBytes(data, [11]);
        pdf.PdfSidecarId = Guid.NewGuid();
        Assert.Null(await _service.ReadReadingStateAsync(_device, pdf));
        Assert.Null(pdf.PdfSidecarId);
        File.WriteAllBytes(state, Original);
        Assert.Equal(Original, await _service.ReadReadingStateAsync(_device, pdf));
        Assert.Equal(id, pdf.PdfSidecarId);
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.WriteReadingStateAsync(_device, pdf, Original, Replacement));
        Assert.Equal(Original, File.ReadAllBytes(state));
        Assert.Equal(new byte[] { 10 }, File.ReadAllBytes(journal));
        Assert.Equal(new byte[] { 11 }, File.ReadAllBytes(data));
        var batch = Assert.IsAssignableFrom<IKindleReadingBatch>(_service);
        var states = await batch.ReadReadingStatesAsync(_device, [pdf, mobi], default);
        Assert.Equal(Original, states[pdf]);
        Assert.Equal(id, pdf.PdfSidecarId);
        Assert.Equal(Replacement, states[mobi]);
        var duplicate = Path.Combine(folder, "second.yjf");
        File.WriteAllBytes(duplicate, [0]);
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.ReadReadingStateAsync(_device, pdf));
        Assert.Null(pdf.PdfSidecarId);
        File.Delete(duplicate);
        File.WriteAllBytes(state, new byte[KindleReadingStateFiles.MaximumBytes + 1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.ReadReadingStateAsync(_device, pdf));
        Assert.Null(pdf.PdfSidecarId);
        File.WriteAllBytes(state, Original);
        Directory.CreateDirectory(Path.Combine(_folder, Guid.NewGuid().ToString("D")));
        pdf.PdfSidecarId = id;
        states = await batch.ReadReadingStatesAsync(_device, [pdf, mobi], default);
        Assert.Empty(states[pdf]);
        Assert.Null(pdf.PdfSidecarId);
        Assert.Equal(Replacement, states[mobi]);
    }

    [Fact]
    public async Task MountedPdfBacksUpAndReplacesOnlyThePreviouslyReadNestedState()
    {
        var pdf = AddBook("pdf");
        var id = Guid.NewGuid();
        var folder = Directory.CreateDirectory(Path.Combine(_folder, id.ToString("D"), "book.sdr")).FullName;
        var state = Path.Combine(folder, "device.YJF");
        var kpp = Directory.CreateDirectory(Path.Combine(_folder, $"kpp_{id:D}", "book.sdr")).FullName;
        var neighbors = new[] { Path.Combine(kpp, "device.yjf"), Path.Combine(_folder, "wrong.yjf"),
            Path.Combine(folder, "device.yjr"), Path.Combine(folder, "book.kdf"), Path.Combine(folder, "ink.bin") };
        foreach (var neighbor in neighbors) File.WriteAllBytes(neighbor, Original);
        File.WriteAllBytes(state, PdfOriginal);
        Assert.Equal(PdfOriginal, await _service.ReadReadingStateAsync(_device, pdf));
        Assert.Equal(id, pdf.PdfSidecarId);
        await _service.WriteReadingStateAsync(_device, pdf, PdfOriginal, PdfReplacement);
        Assert.Equal(PdfOriginal, Backup("*.yjf"));
        Assert.Equal(PdfReplacement, File.ReadAllBytes(state));
        await Assert.ThrowsAsync<IOException>(() => _service.WriteReadingStateAsync(_device, pdf, PdfOriginal, PdfReplacement));
        Assert.All(neighbors, file => Assert.Equal(Original, File.ReadAllBytes(file)));
        Assert.Equal(neighbors.Length + 1, Directory.GetFiles(_folder, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task MountedPdfRejectsMissingWrongOrAmbiguousIdentityAndUnrelatedEditsBeforeBackup()
    {
        var pdf = AddBook("pdf");
        var id = Guid.NewGuid();
        var folder = Directory.CreateDirectory(Path.Combine(_folder, id.ToString("D"), "book.sdr")).FullName;
        var state = Path.Combine(folder, "device.yjf");
        File.WriteAllBytes(state, PdfOriginal);
        Task Write() => _service.WriteReadingStateAsync(_device, pdf, PdfOriginal, PdfReplacement);
        await Assert.ThrowsAsync<NotSupportedException>(Write);
        pdf.PdfSidecarId = Guid.Empty;
        await Assert.ThrowsAsync<NotSupportedException>(Write);
        pdf.PdfSidecarId = Guid.NewGuid();
        await Assert.ThrowsAsync<IOException>(Write);
        Assert.Equal(PdfOriginal, await _service.ReadReadingStateAsync(_device, pdf));
        var altered = PdfReplacement.ToArray();
        altered[Array.IndexOf(altered, (byte)':') + 1] = (byte)'2'; // furthest page, outside the last position
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.WriteReadingStateAsync(_device, pdf, PdfOriginal, altered));
        var duplicate = Path.Combine(folder, "duplicate.yjf");
        File.WriteAllBytes(duplicate, PdfOriginal);
        await Assert.ThrowsAsync<InvalidDataException>(Write);
        File.Delete(duplicate);
        Directory.CreateDirectory(Path.Combine(_folder, Guid.NewGuid().ToString("D")));
        await Assert.ThrowsAsync<InvalidDataException>(Write);
        Assert.Equal(PdfOriginal, File.ReadAllBytes(state));
        Assert.False(Directory.Exists(Path.Combine(_paths.Backups, "KindleReadingState")));
    }

    [Fact]
    public async Task EmptyPdfStateDoesNotEstablishIdentity()
    {
        var pdf = AddBook("pdf");
        var id = Guid.NewGuid();
        var folder = Directory.CreateDirectory(Path.Combine(_folder, id.ToString("D"), "book.sdr"));
        File.WriteAllBytes(Path.Combine(folder.FullName, "empty.yjf"), []);
        pdf.PdfSidecarId = id;
        Assert.Empty((await _service.ReadReadingStateAsync(_device, pdf))!);
        Assert.Null(pdf.PdfSidecarId);
        var store = new FakeStore();
        store.PdfFolders.Add(id.ToString("D"));
        store.PdfFiles.Add("empty.yjf", []);
        pdf.PdfSidecarId = id;
        Assert.Empty(store.ReadBatch(_device, [pdf], default)[pdf]);
        Assert.Null(pdf.PdfSidecarId);
    }

    [Fact]
    public async Task CancelledMountedReadsClearAllPreviousIdentities()
    {
        var pdf = AddBook("pdf");
        var cancelled = new CancellationToken(canceled: true);
        pdf.PdfSidecarId = Guid.NewGuid();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.ReadReadingStateAsync(_device, pdf, cancelled));
        Assert.Null(pdf.PdfSidecarId);
        var other = new KindleBook { RelativePath = "documents/other.pdf", PdfSidecarId = Guid.NewGuid() };
        pdf.PdfSidecarId = Guid.NewGuid();
        var batch = Assert.IsAssignableFrom<IKindleReadingBatch>(_service);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => batch.ReadReadingStatesAsync(_device, [pdf, other], cancelled));
        Assert.Null(pdf.PdfSidecarId);
        Assert.Null(other.PdfSidecarId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task MountedPdfRejectsLinksAtEveryNestedLevel(int depth)
    {
        if (OperatingSystem.IsWindows()) return;
        var pdf = AddBook("pdf");
        pdf.PdfSidecarId = Guid.NewGuid();
        var segments = new[] { Guid.NewGuid().ToString("D"), "book.sdr", "state.yjf" };
        var link = Path.Combine(_folder, Path.Combine(segments[..(depth + 1)]));
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var target = Path.Combine(_root.FullName, "elsewhere");
        var file = depth == 2 ? target : Path.Combine(target, Path.Combine(segments[(depth + 1)..]));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, Original);
        if (depth == 2) File.CreateSymbolicLink(link, target);
        else Directory.CreateSymbolicLink(link, target);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ReadReadingStateAsync(_device, pdf));
        Assert.Null(pdf.PdfSidecarId);
        pdf.PdfSidecarId = Guid.Parse(segments[0]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.WriteReadingStateAsync(_device, pdf, PdfOriginal, PdfReplacement));
        Assert.Equal(Original, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task MountedOnlyReplacesUniqueExistingSidecarAndBacksUpOriginal()
    {
        Assert.Null(await _service.ReadReadingStateAsync(_device, _book));
        await Assert.ThrowsAsync<IOException>(() => _service.WriteReadingStateAsync(_device, _book, Original, Replacement));
        Assert.False(Directory.Exists(_folder));
        var nested = Directory.CreateDirectory(Path.Combine(_folder, "nested"));
        File.WriteAllBytes(Path.Combine(nested.FullName, "other.azw3f"), [0]);
        File.WriteAllBytes(_state + ".bak", [0]);
        Assert.Null(await _service.ReadReadingStateAsync(_device, _book));
        File.WriteAllBytes(_state, Original);
        Assert.Equal(Original, await _service.ReadReadingStateAsync(_device, _book));
        await _service.WriteReadingStateAsync(_device, _book, Original, Replacement);
        Assert.Equal(Replacement, File.ReadAllBytes(_state));
        Assert.Equal(Original, Backup());
        Assert.Equal(2, Directory.GetFiles(_folder).Length);
        await Assert.ThrowsAsync<IOException>(() => _service.WriteReadingStateAsync(_device, _book, Original, [0]));
        Assert.Equal(Replacement, File.ReadAllBytes(_state));
    }

    [Fact]
    public async Task MountedRejectsAmbiguousOrOversizedFilesAndNeverCreatesAnotherState()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllBytes(_state, Original);
        var second = Path.Combine(_folder, "book.azw3f");
        File.WriteAllBytes(second, [1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.ReadReadingStateAsync(_device, _book));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.WriteReadingStateAsync(_device, _book, Original, Replacement));
        Assert.Equal(Original, File.ReadAllBytes(_state));
        File.Delete(second);
        var oversized = new byte[KindleReadingStateFiles.MaximumBytes + 1];
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.WriteReadingStateAsync(_device, _book, Original, oversized));
        Assert.Equal(Original, File.ReadAllBytes(_state));
        File.WriteAllBytes(_state, oversized);
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.ReadReadingStateAsync(_device, _book));
        File.WriteAllBytes(_state, oversized[..^1]);
        Assert.Equal(KindleReadingStateFiles.MaximumBytes, (await _service.ReadReadingStateAsync(_device, _book))!.Length);
    }

    [Theory]
    [InlineData("../documents/book.azw3")]
    [InlineData("documents\\..\\outside.azw3")]
    [InlineData("other/book.azw3")]
    [InlineData("documents/series/book.sdr/book.azw3")]
    [InlineData("documents/series/book:ads.azw3")]
    [InlineData("/documents/book.azw3")]
    public async Task UnsafePathsAreRejectedBeforeDeviceAccess(string path)
    {
        var book = new KindleBook { RelativePath = path };
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ReadReadingStateAsync(_device, book));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.WriteReadingStateAsync(_device, book, Original, Replacement));
    }

    [Fact]
    public async Task MountedNeverFollowsLinksToAnotherFolderOrFile()
    {
        if (OperatingSystem.IsWindows()) return; // Requires symlink privileges.
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root.FullName, "elsewhere"));
        var file = Path.Combine(elsewhere.FullName, "outside.azw3f");
        File.WriteAllBytes(file, Original);
        Directory.CreateSymbolicLink(_folder, elsewhere.FullName);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ReadReadingStateAsync(_device, _book));
        Directory.Delete(_folder);
        Directory.CreateDirectory(_folder);
        File.CreateSymbolicLink(_state, file);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.WriteReadingStateAsync(_device, _book, Original, Replacement));
        Assert.Equal(Original, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task OnlyOneConcurrentWriterCanCommitTheSameExpectedVersion()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllBytes(_state, Original);
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Record.ExceptionAsync(
            () => _service.WriteReadingStateAsync(_device, _book, Original, Replacement))));
        Assert.Single(results, error => error is null);
        Assert.Single(results, error => error is IOException);
        Assert.Equal(Original, Backup());
        Assert.Equal(Replacement, File.ReadAllBytes(_state));
    }

    [Theory]
    [InlineData(KindleTransport.Mtp, "documents/series/book.azw3")]
    [InlineData(KindleTransport.Wpd, "series\\book.azw3")]
    public void PortableUsesScanPathConventionAndVerifiesReadback(KindleTransport transport, string path)
    {
        var device = new KindleDevice { Transport = transport };
        var parts = KindleReadingStateFiles.BookPath(device, new KindleBook { RelativePath = path })!;
        var store = new FakeStore();
        Assert.Equal(Original, store.Read(parts, default));
        store.Write(_paths, device, parts, Original, Replacement, default);
        Assert.Equal(Original, Backup());
        Assert.Equal(Replacement, store.Read(parts, default));
        Assert.Single(store.Files);
    }

    [Fact]
    public void PortableFailsClosedOnMissingAmbiguousAndOversizedState()
    {
        var parts = KindleReadingStateFiles.BookPath(_device, _book)!;
        var store = new FakeStore();
        store.Files.Clear();
        Assert.Null(store.Read(parts, default));
        Assert.Throws<IOException>(() => store.Write(_paths, _device, parts, Original, Replacement, default));
        Assert.Empty(store.Files);
        store.Files.Add("one.azw3f", Original);
        store.Files.Add("two.azw3f", Original);
        Assert.Throws<InvalidDataException>(() => store.Write(_paths, _device, parts, Original, Replacement, default));
        Assert.Equal(2, store.Files.Count);
        store.Files.Clear();
        store.Files.Add("one.azw3f", new byte[KindleReadingStateFiles.MaximumBytes + 1]);
        Assert.Throws<InvalidDataException>(() => store.Read(parts, default));
    }

    [Fact]
    public void PortableRetainsBackupWhenReaderDisconnectsDuringInstallation()
    {
        var parts = KindleReadingStateFiles.BookPath(_device, _book)!;
        var store = new FakeStore { DisconnectOnDelete = true };
        var failure = Assert.Throws<IOException>(() => store.Write(_paths, _device, parts, Original, Replacement, default));
        Assert.IsType<AggregateException>(failure.InnerException);
        Assert.Equal(Original, Backup());
    }

    [Fact]
    public void PortableDoesNotOverwriteAnEditMadeDuringStaging()
    {
        var store = new FakeStore { ChangeDuringStaging = true };
        var parts = KindleReadingStateFiles.BookPath(_device, _book)!;
        Assert.Throws<IOException>(() => store.Write(_paths, _device, parts, Original, Replacement, default));
        Assert.Equal(new byte[] { 7, 8, 9 }, store.Read(parts, default));
        Assert.Single(store.Files);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PortableRestoresAndVerifiesOriginalOnReadbackMismatchOrCancellation(bool cancel)
    {
        using var source = new CancellationTokenSource();
        var store = new FakeStore { CorruptInstallation = true, CancelInstallation = cancel ? source : null };
        var parts = KindleReadingStateFiles.BookPath(_device, _book)!;
        var error = Record.Exception(() => store.Write(_paths, _device, parts, Original, Replacement, source.Token));
        if (cancel) Assert.IsType<OperationCanceledException>(error);
        else Assert.IsType<IOException>(error);
        Assert.Equal(Original, store.Read(parts, default));
        Assert.Equal(Original, Backup());
        Assert.Single(store.Files);
    }

    [Fact]
    public void BatchSkipsUnknownFilesAndReportsAmbiguousSidecarsWithoutAWrite()
    {
        var store = new FakeStore();
        var missing = new KindleBook { RelativePath = "documents/series/another.azw3" };
        var read = store.ReadBatch(_device, [_book, missing], default);
        Assert.Equal(Original, Assert.Single(read).Value);
        store.Files.Add("other.azw3f", [42]);
        Assert.Empty(store.ReadBatch(_device, [_book, missing], default)[_book]);
        Assert.Equal(2, store.Files.Count);
    }

    [Theory]
    [InlineData(KindleTransport.Mtp, "documents/series/book.mobi")]
    [InlineData(KindleTransport.Wpd, "series\\book.mobi")]
    public void PortableMobiOnlyTouchesMbsAndRestoresCorruptWrites(KindleTransport transport, string path)
    {
        var device = new KindleDevice { Transport = transport };
        var mobi = new KindleBook { RelativePath = path };
        var parts = KindleReadingStateFiles.BookPath(device, mobi, forWrite: true)!;
        var store = new FakeStore { CorruptInstallation = true };
        store.Files.Add("device.mbp1", [10]);
        Assert.Null(store.Read(parts, default, mobi));
        store.Files.Add("device.MBS", Original);
        Assert.Equal(Original, store.ReadBatch(device, [mobi], default)[mobi]);
        Assert.Throws<IOException>(() => store.Write(_paths, device, parts, Original, Replacement, default));
        Assert.Equal(Original, Backup("*.mbs"));
        Assert.Equal(Original, store.Files["device.MBS"]);
        store.CorruptInstallation = false;
        store.Write(_paths, device, parts, Original, Replacement, default);
        Assert.Equal(Replacement, store.Read(parts, default, mobi));
        Assert.Equal(new byte[] { 10 }, store.Files["device.mbp1"]);
        Assert.Equal(Original, store.Files["random.azw3f"]);
        Assert.Equal(3, store.Files.Count);
    }

    [Theory]
    [InlineData(KindleTransport.Mtp, "documents/series/book.pdf")]
    [InlineData(KindleTransport.Wpd, "series\\book.pdf")]
    public void PortablePdfOnlyDownloadsUniqueNestedStateAndRejectsWritesWithoutIdentity(KindleTransport transport, string path)
    {
        var device = new KindleDevice { Transport = transport };
        var pdf = new KindleBook { RelativePath = path, PdfSidecarId = Guid.NewGuid() };
        var parts = KindleReadingStateFiles.BookPath(device, pdf)!;
        var store = new FakeStore();
        var id = Guid.NewGuid();
        store.Files.Add("wrong.yjf", [0]);
        store.PdfFolders.Add($"kpp_{id:D}");
        store.PdfFolders.Add(id.ToString("N"));
        store.PdfFiles.Add("book.kdf", [10]);
        store.PdfFiles.Add("device.yjr", [11]);
        store.PdfFiles.Add("device.YJF", Original);
        Assert.Null(store.Read(parts, default, pdf));
        Assert.Null(pdf.PdfSidecarId);
        store.PdfFolders.Add(id.ToString("D"));
        Assert.Equal(Original, store.Read(parts, default, pdf));
        Assert.Equal(id, pdf.PdfSidecarId);
        Assert.Equal(parts, KindleReadingStateFiles.BookPath(device, pdf, forWrite: true));
        Assert.Throws<NotSupportedException>(() => store.Write(_paths, device, parts, PdfOriginal, PdfReplacement, default));
        Assert.Throws<NotSupportedException>(() => store.Write(_paths, device, parts, PdfOriginal, PdfReplacement, default, Guid.Empty));
        Assert.Throws<IOException>(() => store.Write(_paths, device, parts, PdfOriginal, PdfReplacement, default, Guid.NewGuid()));
        Assert.Throws<InvalidDataException>(() => store.Write(_paths, device, parts, Original, Replacement, default, id));
        pdf.PdfSidecarId = null;
        Assert.Null(KindleReadingStateFiles.BookPath(device, pdf, forWrite: true));
        Assert.Equal(Original, store.ReadBatch(device, [pdf], default)[pdf]);
        Assert.Equal(id, pdf.PdfSidecarId);
        store.PdfFiles.Add("another.yjf", [0]);
        Assert.Empty(store.ReadBatch(device, [pdf], default)[pdf]);
        Assert.Null(pdf.PdfSidecarId);
        store.PdfFiles.Remove("another.yjf");
        store.PdfFiles["device.YJF"] = new byte[KindleReadingStateFiles.MaximumBytes + 1];
        Assert.Throws<InvalidDataException>(() => store.Read(parts, default, pdf));
        Assert.Null(pdf.PdfSidecarId);
        store.PdfFiles["device.YJF"] = Original;
        store.PdfFolders.Add(Guid.NewGuid().ToString("D"));
        Assert.Throws<InvalidDataException>(() => store.Read(parts, default, pdf));
        Assert.Null(pdf.PdfSidecarId);
        Assert.Equal(new[] { "nested/device.YJF", "nested/device.YJF" }, store.Downloads);
        Assert.Equal(0, store.Mutations);
    }

    [Theory]
    [InlineData(KindleTransport.Mtp, "documents/series/book.pdf", false)]
    [InlineData(KindleTransport.Wpd, "series\\book.pdf", false)]
    [InlineData(KindleTransport.Mtp, "documents/series/book.pdf", true)]
    [InlineData(KindleTransport.Wpd, "series\\book.pdf", true)]
    public void PortablePdfVerifiesBackupAndRestoresOnlyNestedYjfOnCorruption(KindleTransport transport, string path, bool corrupt)
    {
        var device = new KindleDevice { Transport = transport };
        var pdf = new KindleBook { RelativePath = path };
        var store = new FakeStore { RenameStaged = transport == KindleTransport.Mtp, CorruptInstallation = corrupt };
        var id = Guid.NewGuid();
        store.PdfFolders.Add(id.ToString("D"));
        store.PdfFolders.Add($"kpp_{id:D}");
        store.Files.Add("wrong.yjf", Original);
        store.PdfFiles.Add("device.YJF", PdfOriginal);
        store.PdfFiles.Add("device.yjr", Original);
        store.PdfFiles.Add("book.kdf", Original);
        store.PdfFiles.Add("ink.bin", Original);
        Assert.Equal(PdfOriginal, store.ReadBatch(device, [pdf], default)[pdf]);
        Assert.Equal(id, pdf.PdfSidecarId);
        var parts = KindleReadingStateFiles.BookPath(device, pdf, forWrite: true)!;
        void Write() => store.Write(_paths, device, parts, PdfOriginal, PdfReplacement, default, pdf.PdfSidecarId);
        if (corrupt) Assert.Throws<IOException>(Write);
        else Write();
        Assert.Equal(PdfOriginal, Backup("*.yjf"));
        Assert.Equal(corrupt ? PdfOriginal : PdfReplacement, store.PdfFiles["device.YJF"]);
        Assert.Equal(Original, store.Files["wrong.yjf"]);
        Assert.Equal(2, store.Files.Count);
        Assert.Equal(4, store.PdfFiles.Count);
        foreach (var name in new[] { "device.yjr", "book.kdf", "ink.bin" }) Assert.Equal(Original, store.PdfFiles[name]);
        Assert.All(store.Downloads, file => Assert.True(file == "nested/device.YJF" || file.EndsWith(".part", StringComparison.Ordinal)));
    }

    [Fact]
    public void PortablePdfNeverRollsBackOverAnUnrelatedObjectWithTheSameName()
    {
        var device = new KindleDevice { Transport = KindleTransport.Mtp };
        var pdf = new KindleBook { RelativePath = "documents/series/book.pdf" };
        var store = new FakeStore { RenameStaged = true, ReplaceAfterRename = true };
        store.PdfFolders.Add(Guid.NewGuid().ToString("D"));
        store.PdfFiles.Add("device.YJF", PdfOriginal);
        Assert.Equal(PdfOriginal, store.ReadBatch(device, [pdf], default)[pdf]);
        var parts = KindleReadingStateFiles.BookPath(device, pdf, forWrite: true)!;
        var error = Assert.Throws<IOException>(() => store.Write(_paths, device, parts, PdfOriginal, PdfReplacement,
            default, pdf.PdfSidecarId));
        Assert.IsType<AggregateException>(error.InnerException);
        Assert.Equal(PdfOriginal, Backup("*.yjf"));
        Assert.Equal(Original, Assert.Single(store.PdfFiles).Value);
    }

    [Theory]
    [InlineData("book")]
    [InlineData("uuid")]
    [InlineData("nested")]
    [InlineData("file")]
    [InlineData("content")]
    [InlineData("backup")]
    public void PortablePdfRechecksIdentityContentAndBackupAfterStaging(string change)
    {
        var device = new KindleDevice { Transport = KindleTransport.Mtp };
        var pdf = new KindleBook { RelativePath = "documents/series/book.pdf" };
        var store = new FakeStore();
        store.PdfFolders.Add(Guid.NewGuid().ToString("D"));
        store.PdfFiles.Add("device.YJF", PdfOriginal);
        Assert.Equal(PdfOriginal, store.ReadBatch(device, [pdf], default)[pdf]);
        var parts = KindleReadingStateFiles.BookPath(device, pdf, forWrite: true)!;
        store.OnStaged = () =>
        {
            switch (change)
            {
                case "book": store.BookId = "other-book"; break;
                case "uuid": store.PdfFolders[0] = Guid.NewGuid().ToString("D"); break;
                case "nested": store.NestedId = "other-folder"; break;
                case "file": store.PdfFileId = "other-file"; break;
                case "content": store.PdfFiles["device.YJF"] = Original; break;
                case "backup":
                    var backup = Assert.Single(Directory.GetFiles(_paths.Backups, "*.yjf", SearchOption.AllDirectories));
                    File.WriteAllBytes(backup, Original);
                    break;
            }
        };
        Assert.Throws<IOException>(() => store.Write(_paths, device, parts, PdfOriginal, PdfReplacement, default, pdf.PdfSidecarId));
        Assert.Equal(change == "content" ? Original : PdfOriginal, Assert.Single(store.PdfFiles).Value);
        Assert.Equal(2, store.Mutations); // Only the temporary upload and cleanup.
    }

    private sealed class FakeStore : KindleReadingStateFiles.Portable<string>
    {
        private const string Name = "random.azw3f";
        public Dictionary<string, byte[]> Files { get; } = new() { [Name] = Original };
        public List<string> PdfFolders { get; } = [];
        public Dictionary<string, byte[]> PdfFiles { get; } = new();
        public bool ReplaceAfterRename { get; init; }
        public string BookId { get; set; } = "6";
        public string NestedId { get; set; } = "7";
        public string PdfFileId { get; set; } = "8";
        public Action? OnStaged { get; set; }
        public bool RenameStaged { get; init; }
        public List<string> Downloads { get; } = [];
        public int Mutations { get; private set; }
        public bool ChangeDuringStaging { get; init; }
        public bool DisconnectOnDelete { get; init; }
        public bool CorruptInstallation { get; set; }
        public CancellationTokenSource? CancelInstallation { get; init; }

        protected override IEnumerable<Entry> Children(string? folder, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return folder switch
            {
                null => [new("documents", "1", "documents", true, 0)],
                "documents" => [new("series", "2", "series", true, 0)],
                "series" => [new("book", "3", "book.azw3", false, 10), new("state", "4", "book.sdr", true, 0),
                    new("mobi", "5", "book.mobi", false, 10), new("pdf", BookId, "book.pdf", false, 10)],
                "state" => Files.Select(pair => new Entry(pair.Key, pair.Key, pair.Key, false, pair.Value.Length))
                    .Concat(PdfFolders.Select(name => new Entry(name, name, name, true, 0))),
                "nested" => PdfFiles.Select(pair => new Entry("nested/" + pair.Key,
                    pair.Key == "device.YJF" ? PdfFileId : pair.Key, pair.Key, false, pair.Value.Length)),
                _ when PdfFolders.Contains(folder) && !folder.StartsWith("kpp_", StringComparison.Ordinal) =>
                    [new("nested", NestedId, "book.sdr", true, 0)],
                _ => throw new InvalidOperationException()
            };
        }

        protected override void Download(string file, string destination, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Downloads.Add(file);
            File.WriteAllBytes(destination, file.StartsWith("nested/", StringComparison.Ordinal) ? PdfFiles[file[7..]] : Files[file]);
        }

        protected override void Upload(string folder, string source, string name, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Mutations++;
            if (DisconnectOnDelete && !Files.ContainsKey(Name)) throw new IOException("Disconnected");
            var bytes = File.ReadAllBytes(source);
            var staging = name.EndsWith(".part", StringComparison.Ordinal);
            if (staging && ChangeDuringStaging) Files[Name] = [7, 8, 9];
            if (!staging && CorruptInstallation && (bytes.SequenceEqual(Replacement) || bytes.SequenceEqual(PdfReplacement)))
            {
                bytes[0]++;
                CancelInstallation?.Cancel();
            }
            (folder == "nested" ? PdfFiles : Files).Add(name, bytes);
            if (staging) OnStaged?.Invoke();
        }

        protected override string? Install(string folder, string current, string staged, string candidate, string name,
            string verifiedBackup, CancellationToken token)
        {
            if (!RenameStaged) return base.Install(folder, current, staged, candidate, name, verifiedBackup, token);
            Assert.Equal("nested", folder);
            Assert.Equal("nested/" + name, current);
            var stageName = staged[7..];
            var bytes = PdfFiles[stageName];
            PdfFiles.Remove(stageName);
            if (CorruptInstallation) bytes[0]++;
            PdfFiles[name] = ReplaceAfterRename ? Original : bytes;
            PdfFileId = ReplaceAfterRename ? "other-file" : stageName;
            Mutations++;
            return stageName;
        }

        protected override void Delete(string file)
        {
            Mutations++;
            if (file.StartsWith("nested/", StringComparison.Ordinal)) PdfFiles.Remove(file[7..]);
            else Files.Remove(file);
        }
    }
}
