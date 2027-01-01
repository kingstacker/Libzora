using System.Buffers.Binary;
using System.Text;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Layout;
using Xunit;

namespace Libzora.Platform.Common.Tests;

public sealed class KindlePositionRoundTripTests
{
    [Fact]
    public async Task MountedAzw3AndDesktopEpubRecoverLostIndexWithoutRecountingTime()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var device = new KindleDevice { RootPath = Path.Combine(root.FullName, "volume"), VolumeSerial = "TEST-DEVICE" };
            var docs = Path.Combine(device.RootPath, "documents");
            var stateDir = Directory.CreateDirectory(Path.Combine(docs, "fixture.sdr"));
            var record = Path.Combine(stateDir.FullName, "state.azw3f");
            var index = Path.Combine(device.RootPath, "libzora-index.json");
            var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Azw3", "native-compressed.azw3");
            File.Copy(fixture, Path.Combine(docs, "fixture.azw3"));
            var epub = Path.Combine(root.FullName, "fixture.epub");
            await Azw3ReaderService.PrepareEpubAsync(fixture, epub);
            var paths = new AppPaths(Path.Combine(root.FullName, "app"));
            paths.EnsureDirectories();
            var metadata = new BookMetadataService();
            var library = new SqliteBookLibraryService(paths, metadata);
            await library.InitializeAsync();
            await library.ImportAsync([epub]);
            var file = Assert.Single(Assert.Single(await library.SearchAsync()).Files);
            var reader = new ReaderDataService(paths);
            await reader.InitializeAsync();
            var service = new MassStorageKindleDeviceService(paths, metadata, [root.FullName]);
            var sync = new KindleAnnotationSyncService(paths, library, reader, new EpubBookContentService(reader));
            var initial = State();
            await File.WriteAllBytesAsync(record, initial);
            var books = await service.ScanBooksAsync(device);
            var before = await File.ReadAllBytesAsync(index);
            var preview = await sync.AnalyzeReadingAsync(device, books, service);
            Assert.Equal(1, preview.Imported);
            Assert.Equal(before, await File.ReadAllBytesAsync(index));
            var pulled = await sync.SynchronizeReadingAsync(device, books, service, preview, []);
            Assert.False(pulled.IndexWriteFailed);
            Assert.Equal(60_000, pulled.Milliseconds);
            var local = Assert.IsType<ReaderProgressRow>(await reader.GetProgressAsync(file.Id));
            var document = await new EpubReaderPreparationService(paths).PrepareAsync(library.GetAbsoluteFilePath(file), file.Sha256);
            var text = new XhtmlChapterLoader().Load(document.Chapters[local.ChapterIndex]).BodyText;
            var offset = local.ContentPosition!.TextOffset;
            Assert.StartsWith("你好", text[offset..]);
            var moved = new ReaderContentPosition { TextOffset = offset + 1 }.WithTextAnchor(text);
            await reader.SaveProgressAsync(local with { ContentPosition = moved, UpdatedAt = DateTimeOffset.UtcNow });
            books = await service.ScanBooksAsync(device);
            var prior = Assert.Single(books).ReadingSync!;
            Assert.Equal(1, prior.SyncRevision);
            var push = await sync.AnalyzeReadingAsync(device, books, service);
            Assert.Equal(1, push.Exported);
            var pushed = await sync.SynchronizeReadingAsync(device, books, service, push, []);
            Assert.Equal(1, pushed.Exported);
            Assert.False(pushed.IndexWriteFailed);
            var after = await File.ReadAllBytesAsync(record);
            Assert.Equal(initial[..^14], after[..^14]);
            var persisted = Assert.Single(await service.ScanBooksAsync(device)).ReadingSync!;
            Assert.Equal(prior.KindlePosition + 3, persisted.KindlePosition);
            Assert.Equal(2, persisted.SyncRevision);
            Assert.DoesNotContain("你好", await File.ReadAllTextAsync(index));
            File.Delete(index);
            books = await service.ScanBooksAsync(device);
            Assert.Null(Assert.Single(books).ReadingSync);
            var restore = await sync.AnalyzeReadingAsync(device, books, service);
            Assert.Equal(1, restore.Baselines);
            Assert.Equal(0, restore.Milliseconds);
            Assert.False((await sync.SynchronizeReadingAsync(device, books, service, restore, [])).IndexWriteFailed);
            Assert.Equal(after, await File.ReadAllBytesAsync(record));
            Assert.Empty((await sync.AnalyzeReadingAsync(device, await service.ScanBooksAsync(device), service)).Books);
            Assert.Equal(60, (await reader.GetReadingDashboardAsync()).TotalSeconds);
        }
        finally { root.Delete(true); }
    }

    // Hand-built, independent of production serialization. The start of “你好” in
    // the checked-in AZW3 fixture is at byte 1537 in its assembled text stream.
    private static byte[] State()
    {
        using var s = new MemoryStream();
        void Field(string name)
        {
            s.Write([0xfe, 0, 0, (byte)name.Length]);
            s.Write(Encoding.ASCII.GetBytes(name));
        }
        void Number(long value)
        {
            Span<byte> data = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(data, value);
            s.WriteByte(2); s.Write(data);
        }
        s.Write(Convert.FromHexString("00000000001AB1260200000000000000010100000005"));
        Field("timer.model"); Number(0); Number(60000); Number(300); s.Write([4,0,0,0,0,0,0,0,0]);
        Field("timer.average.calculator"); s.Write([1,0,0,0,0,255,255]);
        Field("fpr"); s.Write([3,0,0,4]); s.Write("1537"u8); Number(-1); Number(-1); s.Write([3,1,3,1,255]);
        Field("book.info.store"); Number(100); s.Write([4,0,0,0,0,0,0,0,0,255]);
        Field("page.history.store"); s.Write([1,0,0,0,0,255]);
        Field("lpr"); s.Write([7,2,3,0,0,4]); s.Write("1537"u8); Number(1750000000000); s.WriteByte(255);
        return s.ToArray();
    }
}
