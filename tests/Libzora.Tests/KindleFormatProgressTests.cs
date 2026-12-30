using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;

namespace Libzora.Tests;

public sealed partial class KindleAnnotationSyncServiceTests
{
    private static readonly DateTimeOffset FormatTime = DateTimeOffset.FromUnixTimeMilliseconds(1_760_000_000_000);

    private static byte[] PdfPoint(int page, string? overridePoint = null)
    {
        var point = overridePoint ?? "AQEAAAAAAAAA:" + (((page - 1) << 16) + 2).ToString(CultureInfo.InvariantCulture);
        using var s = new MemoryStream();
        s.Write(Convert.FromHexString("00000000001AB1260200000000000000010100000003"));
        s.WriteByte(0xfe); s.Write("\0\0\u0003fpr\u0003"u8);
        s.Write([0, 0, (byte)point.Length]); s.Write(Encoding.ASCII.GetBytes(point));
        for (var i = 0; i < 2; i++) { s.WriteByte(2); s.Write(Enumerable.Repeat((byte)0xff, 8).ToArray()); }
        s.Write([3, 1, 3, 1, 0xff, 0xfe]); s.Write("\0\0\u0012page.history.store"u8);
        s.Write([1, 0, 0, 0, 0, 0xff, 0xfe]); s.Write("\0\0\u0003lpr\u0007\u0002\u0003"u8);
        s.Write([0, 0, (byte)point.Length]); s.Write(Encoding.ASCII.GetBytes(point));
        s.Write(Sidecar(1, FormatTime).AsSpan(^10));
        return s.ToArray();
    }

    private static byte[] MobiPoint(long offset, uint uid)
    {
        var descriptor = new byte[96];
        "DATA\0\0\0XEBAR"u8.CopyTo(descriptor);
        "EBVS\0\0\0\u0004"u8.CopyTo(descriptor.AsSpan(20));
        BinaryPrimitives.WriteUInt32BigEndian(descriptor.AsSpan(28), uid);
        var point = Encoding.ASCII.GetBytes(offset.ToString(CultureInfo.InvariantCulture) + ":25:1:"
            + Convert.ToBase64String(descriptor, Base64FormattingOptions.InsertLineBreaks));
        var data = Sidecar(0, FormatTime, 54_770, 501);
        return [.. data[..^14], 0, 0, (byte)point.Length, .. point, .. data[^10..]];
    }

    [Fact]
    public void SidecarsPreserveFormatAndRejectUnverifiedPdfAndMobiPoints()
    {
        var mbs = MobiPoint(11_899, 42);
        var mobi = Assert.IsType<KindleReadingSidecar>(KindleReadingSidecar.Parse(mbs, mobi: true));
        Assert.Equal(11_899, mobi.Position);
        Assert.Equal(42u, mobi.MobiId);
        Assert.Equal(54_770, mobi.Milliseconds);
        Assert.Equal(501, mobi.Words);
        Assert.Null(KindleReadingSidecar.Parse(mbs));
        var moved = mobi.ReplacePosition(mbs, 1, FormatTime.AddDays(1), true);
        Assert.Equal(1, KindleReadingSidecar.Parse(moved, mobi: true)!.Position);
        Assert.True(mbs.AsSpan(0, mobi.LengthOffset).SequenceEqual(moved.AsSpan(0, mobi.LengthOffset)));
        Assert.True(mbs.AsSpan(mobi.LengthOffset + 3 + 5, mbs.Length - mobi.LengthOffset - 18)
            .SequenceEqual(moved.AsSpan(mobi.LengthOffset + 4, moved.Length - mobi.LengthOffset - 14)));
        var plain = Sidecar(11, FormatTime);
        var unverified = KindleReadingSidecar.Parse(plain, mobi: true)!;
        Assert.True(unverified.ImportOnly);
        Assert.Throws<InvalidDataException>(() => unverified.ReplacePosition(plain, 1, FormatTime.AddDays(1), true));
        var yjf = PdfPoint(6);
        var pdf = Assert.IsType<KindleReadingSidecar>(KindleReadingSidecar.ParsePdf(yjf));
        Assert.Equal(6, pdf.Position);
        Assert.Equal(0, pdf.Milliseconds);
        Assert.Equal(0, pdf.Words);
        Assert.Throws<InvalidDataException>(() => pdf.ReplacePosition(yjf, 1, FormatTime.AddDays(1), true));
        Assert.Throws<InvalidDataException>(() => pdf.ReplacePosition(yjf, 1, FormatTime.AddDays(1), true, pdf.PdfLocator));
        var pdfUpdate = pdf.ReplacePosition(yjf, 1, FormatTime.AddDays(1), true, "AQIAAAAAAAAA");
        Assert.True(KindleReadingSidecar.IsPdfPositionUpdate(yjf, pdfUpdate));
        Assert.Equal(1, KindleReadingSidecar.ParsePdf(pdfUpdate)!.Position);
        pdfUpdate[37] ^= 1;
        Assert.False(KindleReadingSidecar.IsPdfPositionUpdate(yjf, pdfUpdate));
        Assert.Null(KindleReadingSidecar.Parse(yjf));
        Assert.Null(KindleReadingSidecar.ParsePdf(mbs));
        Assert.Null(KindleReadingSidecar.ParsePdf(PdfPoint(1, "AQEAAAAAAAAA:196717")));
        Assert.Null(KindleReadingSidecar.ParsePdf(PdfPoint(1, "AAAAAAAAAAAA:2")));
        Assert.Null(KindleReadingSidecar.ParsePdf(PdfPoint(1, "AQEAAAAAAAAA:4294967296")));
        for (var n = 0; n < yjf.Length; n++) Assert.Null(KindleReadingSidecar.ParsePdf(yjf.AsSpan(0, n)));
        for (var n = 0; n < mbs.Length; n++) Assert.Null(KindleReadingSidecar.Parse(mbs.AsSpan(0, n), mobi: true));
        mbs[^11] = (byte)'!';
        Assert.Null(KindleReadingSidecar.Parse(mbs, mobi: true));
    }

    [Fact]
    public void MobiChapterStartUsesVerifiedOpeningBlockButNotAnEarlierImage()
    {
        const string pageBreak = "<mbp:pagebreak/>";
        const string prefix = "<p>上一章</p>" + pageBreak;
        var raw = Raw(prefix + "<p><font><b>灯塔</b></font></p>");
        Assert.True(raw.TryFindBookmarkPosition("灯塔", null, null, out var start));
        Assert.Equal(Encoding.UTF8.GetByteCount(prefix), raw.MobiResumePoint(start));
        Assert.Equal(start + 3, raw.MobiResumePoint(start + 3));
        var image = Raw(prefix + "<p><img src='test.png'/>灯塔</p>");
        Assert.True(image.TryFindBookmarkPosition("灯塔", null, null, out var afterImage));
        Assert.Equal(afterImage, image.MobiResumePoint(afterImage));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeMobiRoundTripsPointAndOnlyImportsCounters(bool epub)
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Azw3", "native-legacy.mobi");
            var source = path;
            if (epub)
            {
                source = Path.Combine(root, "desktop.epub");
                await Azw3ReaderService.PrepareEpubAsync(path, source);
            }
            var (sync, reader, book, file, service) = await SetupFormatAsync(root, path, source);
            var device = new KindleDevice { VolumeSerial = "test-mobi" };
            var raw = await KindleBookTextService.ReadAsync(path);
            Assert.True(raw.TryFindRange("你好，世界。😀", null, null, out var start, out _));
            service.ReadingState = MobiPoint(start, raw.UniqueId ^ 1);
            Assert.False((await sync.AnalyzeReadingAsync(device, [book], service)).HasChanges);
            service.ReadingState = MobiPoint(start, raw.UniqueId);
            var preview = await sync.AnalyzeReadingAsync(device, [book], service);
            Assert.Equal(1, preview.Imported);
            var result = await sync.SynchronizeReadingAsync(device, [book], service, preview, []);
            Assert.Equal(54_770, result.Milliseconds);
            var local = Assert.IsType<ReaderProgressRow>(await reader.GetProgressAsync(file.Id));
            Assert.StartsWith("你好", local.ContentPosition!.AnchorQuote);
            Assert.Equal(new ReadingPace(501, 54_770, 501), await reader.GetReadingPaceAsync());
            Assert.Empty((await sync.AnalyzeReadingAsync(device, [book], service)).Books);
            var moved = new ReaderContentPosition { TextOffset = local.ContentPosition.TextOffset + 1 };
            await reader.SaveProgressAsync(local with { ContentPosition = moved, UpdatedAt = FormatTime.AddDays(1) });
            var changed = await sync.AnalyzeReadingAsync(device, [book], service);
            Assert.Equal(1, changed.Exported);
            var target = Assert.Single(changed.Books).ExportPosition;
            Assert.Equal(start + Encoding.UTF8.GetByteCount("你"), target);
            Assert.Equal(1, (await sync.SynchronizeReadingAsync(device, [book], service, changed, [])).Exported);
            Assert.Equal(1, service.PositionWrites);
            var written = KindleReadingSidecar.Parse(service.ReadingState, mobi: true)!;
            Assert.Equal(target, written.Position);
            Assert.Equal(raw.UniqueId, written.MobiId);
            Assert.Equal(54_770, written.Milliseconds);
            Assert.Equal(501, written.Words);
            Assert.Empty((await sync.AnalyzeReadingAsync(device, [book], service)).Books);
            Assert.Equal(new ReadingPace(501, 54_770, 501), await reader.GetReadingPaceAsync());
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task FileNamedMobiWithKf8StreamCannotUseLegacyOffsets()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var path = Path.Combine(root, "hybrid.mobi");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Azw3", "native-hybrid.azw3"), path);
            var (sync, _, book, _, service) = await SetupFormatAsync(root, path, path);
            var raw = await KindleBookTextService.ReadAsync(path);
            Assert.NotNull(raw.UnassembledText);
            service.ReadingState = MobiPoint(1, raw.UniqueId);
            var plan = await sync.AnalyzeReadingAsync(new KindleDevice { VolumeSerial = "hybrid" }, [book], service);
            Assert.Equal(1, plan.Skipped);
            Assert.False(plan.HasChanges);
            Assert.Equal(0, service.PositionWrites);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task PdfRequiresMatchingBytesAndValidPagesAndPreservesLocalChoice()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var pdf = PdfFixture.Write(root);
            var (sync, reader, book, file, service) = await SetupFormatAsync(root, pdf, pdf);
            var device = new KindleDevice { VolumeSerial = "test-pdf" };
            Task<KindleReadingPlan> Inspect() => sync.AnalyzeReadingAsync(device, [book], service);
            Task<KindleReadingPlan> Apply(KindleReadingPlan plan) => sync.SynchronizeReadingAsync(device, [book], service, plan, []);
            service.ReadingState = PdfPoint(2);
            Assert.False((await Inspect()).HasChanges);
            book.PdfSidecarId = Guid.NewGuid();
            service.ReadingState = PdfPoint(5);
            Assert.False((await Inspect()).HasChanges);
            service.ReadingState = PdfPoint(2);
            var first = await Apply(await Inspect());
            Assert.Equal(1, first.Imported);
            var pos = Assert.IsType<ReaderProgressRow>(await reader.GetProgressAsync(file.Id));
            Assert.Equal("pdf:page:2", pos.ChapterPath);
            Assert.Equal(1, pos.ChapterIndex);
            Assert.Equal(100d / 3, pos.ProgressPercent, 6);
            Assert.Equal(0, (await reader.GetReadingDashboardAsync()).TotalSeconds);
            await reader.SaveProgressAsync(pos with { ChapterPath = "pdf:page:3", ChapterIndex = 2, UpdatedAt = FormatTime.AddDays(1) });
            service.ReadingState = PdfPoint(4);
            var conflict = await Inspect();
            Assert.Equal(1, conflict.Conflicts);
            Assert.False(conflict.Books.Single().CanUseComputer);
            await Apply(Choose(conflict, KindleProgressChoice.UseComputer));
            Assert.Equal(2, (await reader.GetProgressAsync(file.Id))!.ChapterIndex);
            var change = Choose(conflict, KindleProgressChoice.UseKindle);
            book.PdfSidecarId = Guid.NewGuid();
            Assert.Equal(1, (await Apply(change)).Skipped);
            var newPreview = Choose(await Inspect(), KindleProgressChoice.UseKindle);
            var altered = await File.ReadAllBytesAsync(pdf);
            altered[^2] ^= 1;
            await File.WriteAllBytesAsync(pdf, altered);
            Assert.Equal(1, (await Apply(newPreview)).Skipped);
            Assert.Equal(2, (await reader.GetProgressAsync(file.Id))!.ChapterIndex);
            Assert.Equal(0, service.PositionWrites);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    private static KindleAnnotationRecord PageBookmark(Guid id, int page, string point, string? end = null)
    {
        var packed = ((page - 1) << 16) | 2;
        var identity = new KindleAnnotationBookIdentity($"{id:D}-PDOC-{id:D}-0", id.ToString("D"), id.ToString("D"));
        var payload = JsonSerializer.Serialize(new
        {
            type = "BOOKMARK", position_type = 0,
            start_position = new { longPosition = point, shortPosition = packed },
            end_position = new { longPosition = end ?? point, shortPosition = packed }
        });
        return new("native-page", identity, 2, KindleClippingType.Bookmark, packed, packed, 1, 1, "", payload);
    }

    [Fact]
    public void PdfOnlyUsesUnambiguousNativePageStartsFromTheSameDocument()
    {
        var id = Guid.NewGuid();
        const string target = "AQIAAAAAAAAA";
        const string other = "AQMAAAAAAAAA";
        var mark = PageBookmark(id, 4, target);
        string? Resolve(params KindleAnnotationRecord[] records) => KindleAnnotationSyncService.ResolvePdfLocator(
            new KindleAnnotationSnapshot("fixture", "", records), id, 4, "AQEAAAAAAAAA");
        Assert.Equal(target, Resolve(mark));
        Assert.Null(Resolve(PageBookmark(Guid.NewGuid(), 4, target)));
        Assert.Null(Resolve(PageBookmark(id, 3, target)));
        Assert.Null(Resolve(PageBookmark(id, 4, target, other)));
        Assert.Null(Resolve(PageBookmark(id, 4, "AQEAAAAAAAAA")));
        Assert.Null(Resolve(PageBookmark(id, 4, "invalid")));
        Assert.Null(Resolve(mark, PageBookmark(id, 4, other)));
        Assert.Null(Resolve(mark with { Dataset = 1, Type = KindleClippingType.Highlight }));
        Assert.Null(Resolve(mark with { SerializedPayload = "{}" }));
        Assert.Null(Resolve(mark with { SerializedPayload = mark.SerializedPayload.Replace("196610", "65538") }));
    }

    [Fact]
    public async Task ExactPdfCanWriteOnlyTheReviewedBookmarkAndNeverChangesNotesOrFurthestPosition()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var pdf = PdfFixture.Write(root);
            var (sync, reader, book, file, _) = await SetupFormatAsync(root, pdf, pdf);
            var device = new KindleDevice { VolumeSerial = "fixture" };
            var id = Guid.NewGuid();
            book.PdfSidecarId = id;
            var initial = PdfPoint(4);
            FakeKindleService Service(string locator) => new(new("fixture", "", [PageBookmark(id, 2, locator)]), pdf)
                { ReadingState = initial };
            var service = Service("AQIAAAAAAAAA");
            Task<KindleReadingPlan> Preview() => sync.AnalyzeReadingAsync(device, [book], service);
            Task<KindleReadingPlan> Apply(KindleReadingPlan p) => sync.SynchronizeReadingAsync(device, [book], service, p, []);
            Assert.Equal(1, (await Apply(await Preview())).Imported);
            var local = (await reader.GetProgressAsync(file.Id))!;
            await reader.SaveProgressAsync(local with { ChapterPath = "pdf:page:2", ChapterIndex = 1,
                ProgressPercent = 100d / 3, UpdatedAt = FormatTime.AddDays(1) });
            var reviewed = await Preview();
            Assert.Equal(1, reviewed.Exported);
            Assert.Equal(2, reviewed.Books.Single().ExportPosition);
            service = Service("AQMAAAAAAAAA");
            Assert.Equal(1, (await Apply(reviewed)).Skipped);
            Assert.Equal(0, service.PositionWrites);
            service = Service("AQIAAAAAAAAA");
            var result = await Apply(await Preview());
            Assert.Equal(1, result.Exported);
            Assert.Equal(1, service.PositionWrites);
            Assert.Equal(0, service.WriteCount);
            Assert.True(KindleReadingSidecar.IsPdfPositionUpdate(initial, service.ReadingState!));
            var written = KindleReadingSidecar.ParsePdf(service.ReadingState)!;
            Assert.Equal(2, written.Position);
            Assert.Equal("AQIAAAAAAAAA", written.PdfLocator);
            Assert.Empty((await Preview()).Books);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    private static async Task<(KindleAnnotationSyncService Sync, ReaderDataService Reader, KindleBook Book,
        BookFile File, FakeKindleService Service)> SetupFormatAsync(string root, string source, string local)
    {
        var paths = new AppPaths(Path.Combine(root, "app"));
        paths.EnsureDirectories();
        var library = new SqliteBookLibraryService(paths, new BookMetadataService());
        await library.InitializeAsync();
        await library.ImportAsync([local]);
        var book = Assert.Single(await library.SearchAsync());
        var file = Assert.Single(book.Files);
        var reader = new ReaderDataService(paths);
        await reader.InitializeAsync();
        var deviceBook = new KindleBook { Title = book.Title, Authors = book.Authors,
            Format = Path.GetExtension(source)[1..], RelativePath = "documents/" + Path.GetFileName(source),
            Sha256 = await Hashing.Sha256Async(source), Size = new FileInfo(source).Length };
        var service = new FakeKindleService(new("", "", []), source);
        return (new(paths, library, reader, new EpubBookContentService(reader)), reader, deviceBook, file, service);
    }
}
