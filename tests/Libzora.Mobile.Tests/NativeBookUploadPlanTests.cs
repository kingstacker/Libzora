using Libzora.Core;
using Libzora.iOSHead;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed class NativeBookUploadPlanTests
{
    [Fact]
    public void SerialUploadWaitsForAllFormatsIncludingCloudHitsWithoutByteProgress()
    {
        var uploads = new IOSBookUploadProgress();
        var book = Guid.NewGuid();
        var first = new S3SyncFileProgress(S3SyncFileStage.Checked, 0, 3, "book.epub", 100, book, 100, 100)
            { BookUploadRatio = 0.25 };
        Assert.Equal((0.25, false), uploads.Update(first));
        Assert.Equal((1d, true), uploads.Update(first with { BookId = Guid.NewGuid(), BookUploadRatio = 1d }));
        Assert.Equal((0.99, false), uploads.Update(first with
        {
            FileName = "book.pdf", Stage = S3SyncFileStage.Uploading, BookUploadRatio = 0.99
        }));
        Assert.Equal((0.99, false), uploads.Update(first with { FileName = "book.pdf", BookUploadRatio = 0.99 }));
        Assert.Equal((1d, true), uploads.Update(new(S3SyncFileStage.Checked, 2, 3, BookId: book) { BookUploadRatio = 1d }));
        Assert.Null(uploads.Update(new(S3SyncFileStage.Checked, 3, 3)));
    }
}
