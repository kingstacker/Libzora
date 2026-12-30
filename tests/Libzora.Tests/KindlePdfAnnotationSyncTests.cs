using System.Reflection;
using System.Text;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;

namespace Libzora.Tests;

public sealed class KindlePdfAnnotationSyncTests : IAsyncLifetime
{
    private const long Time = 1_760_000_000_000;
    private static readonly Guid Id = Guid.NewGuid();
    private static readonly KindleAnnotationBookIdentity Identity = new($"{Id:D}-PDOC-{Id:D}-0", Id.ToString(), Id.ToString());
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly KindleDevice _device = new() { VolumeSerial = "test" };
    private readonly KindleBook _book = new() { RelativePath = "documents/book.pdf", Format = "pdf" };
    private readonly IKindleDeviceService _service = DispatchProxy.Create<IKindleDeviceService, Device>();
    private Device Fake => (Device)_service;
    private KindleAnnotationSyncService _sync = null!;
    private ReaderDataService _reader = null!;
    private BookFile _file = null!;
    private string _localPath = null!;

    public async Task InitializeAsync()
    {
        var paths = new AppPaths(Path.Combine(_root.FullName, "app"));
        paths.EnsureDirectories();
        Fake.Source = PdfFixture.Write(_root.FullName);
        var library = new SqliteBookLibraryService(paths, new BookMetadataService());
        await library.InitializeAsync();
        await library.ImportAsync([Fake.Source]);
        var book = Assert.Single(await library.SearchAsync());
        _file = Assert.Single(book.Files);
        _localPath = library.GetAbsoluteFilePath(_file);
        _book.Title = book.Title;
        _book.Authors = book.Authors;
        _book.Sha256 = _file.Sha256;
        _book.Size = _file.Size;
        _reader = new ReaderDataService(paths);
        await _reader.InitializeAsync();
        _sync = new(paths, library, _reader, new EpubBookContentService(_reader));
    }

    public Task DisposeAsync()
    {
        _root.Delete(true);
        return Task.CompletedTask;
    }

    private static KindleAnnotationRecord Record(string id, int dataset, long start, long end, string note = "", string? quote = null)
    {
        var payload = JsonSerializer.Serialize(new
        {
            start_position = new { longPosition = "AQEAAAAAAAAA", shortPosition = start },
            end_position = new { longPosition = "AQEAAAAAAAAA", shortPosition = end },
            json_metadata = JsonSerializer.Serialize(new { note_text = note, highlight_text = quote })
        });
        return new(id, Identity, dataset, dataset switch
        {
            1 => KindleClippingType.Highlight, 2 => KindleClippingType.Bookmark, _ => KindleClippingType.Note
        }, start, end, Time, Time + 1000, note, payload);
    }

    private static KindleAnnotationRecord Bookmark => Record("bookmark", 2, 196610, 196610);
    private static KindleAnnotationRecord Note => Record("note", 3, 196717, 196723, "第一行\n第二行");
    private Task<KindleAnnotationSyncPreview> Analyze() => _sync.AnalyzeAsync(_device, [_book], _service);
    private Task<KindleAnnotationSyncResult> Apply() => _sync.SynchronizeAsync(_device, [_book], _service);

    [Fact]
    public async Task ImportsScribePageBookmarkAndPageNoteOnceAndNeverInfersAHighlight()
    {
        Fake.Records = [Bookmark, Note, Record("highlight", 1, 196668, 196723), Bookmark with { AnnotationId = "same-page" }];
        var preview = await Analyze();
        var summary = Assert.Single(preview.Books);
        Assert.Equal(2, summary.DeviceCount);
        Assert.Equal(2, summary.DeviceBookmarkCount);
        Assert.Equal(1, summary.UnsupportedCount);
        Assert.Equal(2, summary.ChangesToComputer);
        Assert.Equal(1, summary.BookmarksToComputer);
        Assert.Equal(0, summary.ChangesToDevice);
        Assert.All(summary.DiffDetails!, item => Assert.Equal(KindleSyncDiffDirection.ToComputer, item.Direction));
        Assert.Contains(summary.DiffDetails!, item => item.Note == Note.NoteText && item.Excerpt.Contains('4'));
        Assert.Empty(await _reader.GetAnnotationsAsync(_file.Id));
        Assert.Empty(await _reader.GetBookmarksAsync(_file.Id));
        var result = await Apply();
        Assert.Equal(2, result.ChangesToComputer);
        Assert.Equal(1, result.BookmarksToComputer);
        Assert.Equal(1, result.UnsupportedCount);
        Assert.Equal(0, result.ChangesToDevice);
        var bookmark = Assert.Single(await _reader.GetBookmarksAsync(_file.Id));
        Assert.Equal("pdf:4", bookmark.ChapterPath);
        Assert.Equal(Bookmark.CreatedAt, bookmark.CreatedAt);
        var note = Assert.Single(await _reader.GetAnnotationsAsync(_file.Id));
        Assert.Equal("pdf:page:4", note.ChapterPath);
        Assert.Equal((0, 0), (note.StartOffset, note.EndOffset));
        Assert.False(ReaderPdfPointAnchor.TryParse(note.Fragment, out _, out _));
        Assert.Contains('4', note.SelectedText);
        Assert.Equal(Note.NoteText, note.Note);
        Assert.Equal(Note.CreatedAt, note.CreatedAt);
        Assert.Equal(Note.UpdatedAt, note.UpdatedAt);
        Assert.False((await Analyze()).HasChanges);
        Assert.Equal(0, (await Apply()).ChangesToComputer);
        Assert.Single(await _reader.GetAnnotationsAsync(_file.Id));
        Assert.Single(await _reader.GetBookmarksAsync(_file.Id));
    }

    [Theory]
    [InlineData("")]
    [InlineData("电脑修改")]
    public async Task AcceptsNewerDeviceEditOnlyWhileLocalNoteIsUnchanged(string localText)
    {
        Fake.Records = [Note];
        await Apply();
        var original = Assert.Single(await _reader.GetAnnotationsAsync(_file.Id));
        Fake.Records = [Note with { NoteText = "新笔记", ModifiedTime = Time + 2000 }];
        Assert.True(Assert.Single(Assert.Single((await Analyze()).Books).DiffDetails!).IsNoteUpdate);
        Assert.Equal(1, (await Apply()).ChangesToComputer);
        var edited = Assert.Single(await _reader.GetAnnotationsAsync(_file.Id));
        Assert.Equal(original.Id, edited.Id);
        Assert.Equal("新笔记", edited.Note);
        Assert.Equal(Time + 2000, edited.UpdatedAt.ToUnixTimeMilliseconds());
        edited.Note = localText;
        await _reader.SaveAnnotationAsync(edited);
        Fake.Records = [Note with { NoteText = "设备又更新了", ModifiedTime = Time + 3000 }];
        var result = await Apply();
        Assert.Equal(1, result.UnsupportedCount);
        Assert.Equal(0, result.ChangesToComputer);
        Assert.Equal(localText, Assert.Single(await _reader.GetAnnotationsAsync(_file.Id)).Note);
    }

    [Fact]
    public async Task RejectsEditBetweenPlanningAndWriting()
    {
        Fake.Records = [Note];
        await Apply();
        var local = Assert.Single(await _reader.GetAnnotationsAsync(_file.Id));
        local.Note = "并发修改";
        Fake.Records = [Note with { NoteText = "设备修改", ModifiedTime = Time + 2000 }];
        var progress = new BeforeImport(() => _reader.SaveAnnotationAsync(local).GetAwaiter().GetResult());
        var result = await _sync.SynchronizeAsync(_device, [_book], _service, progress: progress);
        Assert.Equal(0, result.BooksSynchronized);
        Assert.Equal(1, result.UnsupportedCount);
        Assert.Equal(local.Note, Assert.Single(await _reader.GetAnnotationsAsync(_file.Id)).Note);
    }

    [Fact]
    public async Task AcceptsOnlyUniqueExplicitPageQuotesAndUsesPdfiumOffsets()
    {
        const string unique = "Select this text for a note.";
        Fake.Records = [Record("one", 1, 65620, 65632, quote: unique),
            Record("ambiguous", 1, 65636, 65640, quote: "this text"),
            Record("wrong-page", 1, 196668, 196723, quote: unique),
            Record("only-note-text", 1, 65540, 65550, note: "Chapter Two")];
        var result = await Apply();
        Assert.Equal(3, result.UnsupportedCount);
        var item = Assert.Single(await _reader.GetAnnotationsAsync(_file.Id));
        Assert.Equal("pdf:page:2", item.ChapterPath);
        using var pdf = new PdfDocumentService(_localPath);
        var page = pdf.ReadPageText(2);
        Assert.Equal(unique, page[item.StartOffset..item.EndOffset]);
        Assert.Equal(0, (await Apply()).ChangesToComputer);
    }

    [Fact]
    public async Task NeverExportsPdfItemsThroughAnAzw3WithTheSameTitle()
    {
        Fake.Records = [Note, Bookmark];
        Assert.Equal(2, (await Apply()).ChangesToComputer);
        Fake.Records = [];
        Fake.Source = ""; // Any attempt to export the AZW3 to look for matching text fails the test.
        _book.RelativePath = "documents/namesake.azw3";
        _book.Format = "azw3";
        _book.Sha256 = "";
        var preview = await Analyze();
        Assert.Equal(1, preview.ComparedBookCount);
        Assert.Empty(preview.Books);
        Assert.Equal(0, (await Apply()).ChangesToDevice);
    }

    [Fact]
    public async Task RespectsExistingBookmarksAndSeparateNotesAndCountsLocalOnlyItems()
    {
        foreach (var page in new[] { 2, 4 })
            await _reader.SaveBookmarkAsync(new ReaderBookmark
            {
                BookId = _file.BookId, BookFileId = _file.Id, ChapterPath = $"pdf:page:{page}", Title = "本地书签"
            });
        await _reader.SaveAnnotationAsync(new ReaderAnnotation
        {
            BookId = _file.BookId, BookFileId = _file.Id, ChapterPath = "pdf:page:4", Note = "本地页面笔记"
        });
        Fake.Records = [Bookmark, Note, Note with { AnnotationId = "duplicated-copy" },
            Note with { AnnotationId = "another", CreatedTime = Time + 1 }];
        var result = await Apply();
        Assert.Equal(2, result.ChangesToComputer);
        Assert.Equal(0, result.BookmarksToComputer);
        Assert.Equal(2, result.UnsupportedCount);
        Assert.Equal(2, (await _reader.GetBookmarksAsync(_file.Id)).Count);
        Assert.Equal(3, (await _reader.GetAnnotationsAsync(_file.Id)).Count);
        var repeat = await Apply();
        Assert.Equal(0, repeat.ChangesToComputer);
        Assert.Equal(2, repeat.UnsupportedCount);
    }

    [Fact]
    public async Task UnrelatedIdsInvalidPagesCrossPageNotesAndEmptyTextAreNeverImported()
    {
        Fake.Records = [Bookmark with { Book = Identity with { Guid = null } },
            Note with { Book = Identity with { Asin = Guid.NewGuid().ToString() } },
            Note with { AnnotationId = "wrong-book", Book = Identity with { BookId = "other" } },
            Bookmark with { AnnotationId = "short-position-mismatch", Start = 2, End = 2 },
            Record("cross", 3, 65535, 65536, "跨页"), Record("blank", 3, 100, 110, " "),
            Record("outside", 2, 262146, 262146), Record("bad-marker", 2, 196611, 196611),
            Record("overflow", 3, long.MaxValue, long.MaxValue, "越界"),
            Record("duplicate", 3, 10, 12, "甲"), Record("duplicate", 3, 10, 12, "乙")];
        var result = await Apply();
        Assert.Equal(Fake.Records.Length, result.UnsupportedCount);
        Assert.Equal(0, result.ChangesToComputer);
        Assert.Empty(await _reader.GetAnnotationsAsync(_file.Id));
        Assert.Empty(await _reader.GetBookmarksAsync(_file.Id));
    }

    [Theory]
    [InlineData("stale-sidecar")]
    [InlineData("state-invalid")]
    [InlineData("state-outside")]
    [InlineData("device-replaced")]
    [InlineData("local-replaced")]
    public async Task RequiresLiveIdentityValidStateAndVerifiedFileContents(string reason)
    {
        Fake.Records = [Bookmark, Note];
        Assert.True((await Analyze()).HasChanges);
        switch (reason)
        {
            case "stale-sidecar": Fake.SetIdentity = false; break;
            case "state-invalid": Fake.State = [1, 2]; break;
            case "state-outside": Fake.State = PdfState(262146); break;
            default:
                var path = reason == "device-replaced" ? Fake.Source : _localPath;
                var bytes = await File.ReadAllBytesAsync(path);
                bytes[^1] ^= 1;
                await File.WriteAllBytesAsync(path, bytes);
                break;
        }
        var result = await Apply();
        Assert.True(Assert.Single(result.SkippedBooks!).IsPdf);
        Assert.Equal(0, result.ChangesToComputer);
        Assert.Empty(await _reader.GetAnnotationsAsync(_file.Id));
        Assert.Empty(await _reader.GetBookmarksAsync(_file.Id));
    }

    private static byte[] PdfState(int position)
    {
        var point = Encoding.ASCII.GetBytes($"AQEAAAAAAAAA:{position}");
        return [.. Convert.FromHexString("00000000001AB1260200000000000000010100000003"),
            0xfe, .. "\0\0\u0003fpr\u0003"u8, .. new byte[24], 0xff,
            0xfe, .. "\0\0\u0012page.history.store"u8, 1, 0, 0, 0, 0, 0xff,
            0xfe, .. "\0\0\u0003lpr\u0007\u0002\u0003"u8, 0, 0, (byte)point.Length, .. point, 2, .. new byte[8], 0xff];
    }

    private sealed class BeforeImport(Action action) : IProgress<KindleAnnotationSyncProgress>
    {
        public void Report(KindleAnnotationSyncProgress value)
        {
            if (value.Stage == KindleAnnotationSyncStage.ImportingToComputer && value.Completed == 0) action();
        }
    }

    public class Device : DispatchProxy
    {
        public string Source { get; set; } = "";
        public KindleAnnotationRecord[] Records { get; set; } = [];
        public byte[] State { get; set; } = PdfState(196610);
        public bool SetIdentity { get; set; } = true;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case nameof(IKindleDeviceService.ReadAnnotationSnapshotAsync):
                    return Task.FromResult(new KindleAnnotationSnapshot("fixture", "", Records));
                case nameof(IKindleDeviceService.ReadReadingStateAsync):
                    if (SetIdentity) ((KindleBook)args![1]!).PdfSidecarId = Id;
                    return Task.FromResult(State);
                case nameof(IKindleDeviceService.ExportBookAsync):
                    var path = Path.Combine((string)args![2]!, "book.pdf");
                    File.Copy(Source, path);
                    return Task.FromResult(path);
                default: throw new Xunit.Sdk.XunitException($"Unexpected device operation {method.Name}");
            }
        }
    }
}
