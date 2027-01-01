using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Tests;

public sealed class ReaderPdfPointAnchorTests
{
    [Theory]
    [InlineData(0.25, 0.75)]
    [InlineData(0, 1)]
    public void PointAnnotationAnchorsRoundTrip(double x, double y)
    {
        var encoded = ReaderPdfPointAnchor.Encode(x, y);

        Assert.True(ReaderPdfPointAnchor.TryParse(encoded, out var actualX, out var actualY));
        Assert.Equal(x, actualX, 12);
        Assert.Equal(y, actualY, 12);
    }

    [Fact]
    public void InterleavedColumnsAndPointNotesDoNotBlockUnusedText()
    {
        var column = new ReaderAnnotation { ChapterPath = "pdf:page:2", StartOffset = 1, EndOffset = 12,
            Fragment = PdfTextRanges.Encode([new(1, 4), new(9, 12)]) };
        var gap = new ReaderAnnotation { ChapterPath = "pdf:page:2", StartOffset = 4, EndOffset = 9 };
        Assert.False(PdfMarkup.Overlaps(column, gap));
        gap.EndOffset++;
        Assert.True(PdfMarkup.Overlaps(column, gap));
        gap.ChapterPath = "pdf:page:3";
        Assert.False(PdfMarkup.Overlaps(column, gap));
        Assert.False(PdfMarkup.Overlaps(column, new ReaderAnnotation { ChapterPath = column.ChapterPath,
            Fragment = ReaderPdfPointAnchor.Encode(.1, .4) }));
    }

    [Fact]
    public async Task CrossPageBatchIsAtomicAndExportsInNumericOrder()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var paths = new AppPaths(root);
            var reader = new ReaderDataService(paths);
            await reader.InitializeAsync();
            var source = new ReaderAnnotation { BookId = Guid.NewGuid(), BookFileId = Guid.NewGuid(), Note = "Comment" };
            var batch = PdfMarkup.Split(source, [new(10, [new(0, 3)], "Ten"), new(9, [new(5, 7), new(12, 14)], "Nine")]);
            var invalid = batch[1].Copy();
            invalid.Note = null!;
            await Assert.ThrowsAsync<InvalidOperationException>(() => reader.SaveAnnotationsAsync([batch[0], invalid]));
            Assert.Empty(await reader.GetAnnotationsAsync(source.BookFileId));
            await reader.SaveAnnotationsAsync(batch);
            var rows = await new ReaderDataService(paths).GetAnnotationsAsync(source.BookFileId);
            Assert.Equal(2, rows.Count);
            Assert.Equal(batch[0].Fragment, rows[0].Fragment);
            Assert.Equal("Comment", rows[0].Note);
            Assert.Empty(rows[1].Note);
            foreach (var text in new[] { ReaderAnnotationExport.BuildMarkdown("Book", "", rows),
                         ReaderAnnotationExport.BuildPlainText("Book", "", rows) })
                Assert.True(text.IndexOf("Nine", StringComparison.Ordinal) < text.IndexOf("Ten", StringComparison.Ordinal));
        }
        finally { TestHelpers.TryDelete(root); }
    }
}
