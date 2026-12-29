using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed class ReaderPageEstimateTests
{
    [Fact]
    public void BackgroundEstimateUsesKnownChapterAndSkipsAuxiliaryDocuments()
    {
        var root = Directory.CreateTempSubdirectory("reader-counts-");
        try
        {
            var paths = new[] { "current", "notes", "next", "unprepared" }
                .Select(name => Path.Combine(root.FullName, name)).ToArray();
            File.WriteAllBytes(paths[0], new byte[2048]);
            File.WriteAllBytes(paths[2], new byte[3072]);
            var document = new EpubReaderDocument(root.FullName, paths, [], []) { AuxiliaryChapters = [paths[1]] };
            var counts = MainWindow.BuildCheapReaderPageCounts(document, (paths[0], 2), CancellationToken.None);
            Assert.Equal([2, 0, 3, 1], counts);
            Assert.Throws<OperationCanceledException>(() =>
                MainWindow.BuildCheapReaderPageCounts(document, null, new CancellationToken(canceled: true)));
        }
        finally { root.Delete(recursive: true); }
    }
}
