using Libzora.Infrastructure;
using SkiaSharp;
using Xunit;

namespace Libzora.Tests;

public sealed class ReaderCachePrunerTests
{
    [Fact]
    public void PruneRemovesOrphansStaleVersionsAndEnforcesBookAndByteLimits()
    {
        using var fixture = new PrunerFixture();
        var activeOld = MakeHash('1');
        var activeMid = MakeHash('2');
        var activeNew = MakeHash('3');
        var orphan = MakeHash('4');
        var stale = MakeHash('5');
        var protectedOld = MakeHash('6');

        fixture.CreateExtractedBook(protectedOld, bytes: 1000, ageMinutes: 600);
        fixture.CreateExtractedBook(activeOld, bytes: 1000, ageMinutes: 500);
        fixture.CreateExtractedBook(activeMid, bytes: 1000, ageMinutes: 200);
        fixture.CreateExtractedBook(activeNew, bytes: 1000, ageMinutes: 10);
        fixture.CreateExtractedBook(orphan, bytes: 1000, ageMinutes: 5);
        fixture.CreateExtractedBook(stale, bytes: 1000, ageMinutes: 5, version: "1");
        var importStaging = fixture.WriteRelative("data/reader-cache/import-staging/pending.epub", 500);
        var staleConversion = fixture.WriteRelative($"data/reader-cache/format-conversions/v1-azw3-{activeNew}.epub", 400);
        var currentConversion = fixture.WriteRelative($"data/reader-cache/format-conversions/v4-azw3-{activeNew}.epub", 400);
        var orphanConversion = fixture.WriteRelative($"data/reader-cache/format-conversions/v4-azw3-{orphan}.epub", 400);

        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            activeOld, activeMid, activeNew, stale, protectedOld
        };
        var protectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { protectedOld };

        var result = ReaderCachePruner.Prune(
            fixture.Paths,
            new ReaderCachePruneOptions(
                MaximumBytes: 3000,
                MaximumBooks: 3,
                KnownBookHashes: known,
                ProtectedBookHashes: protectedSet));

        Assert.False(result.SkippedUnsafeRoot);
        Assert.False(Directory.Exists(fixture.EpubDir(orphan)));
        Assert.False(Directory.Exists(fixture.EpubDir(stale)));
        Assert.False(Directory.Exists(fixture.EpubDir(activeOld)));
        Assert.True(Directory.Exists(fixture.EpubDir(protectedOld)));
        Assert.True(Directory.Exists(fixture.EpubDir(activeNew)));
        Assert.True(File.Exists(importStaging));
        Assert.False(File.Exists(staleConversion));
        Assert.False(File.Exists(orphanConversion));
        Assert.True(File.Exists(currentConversion));
        Assert.True(result.RemovedEpubDirectories >= 3);
        Assert.Equal(2, result.RemovedFormatConversions);
        Assert.True(result.FreedBytes > 0);
    }

    [Fact]
    public void PruneRefusesSymlinkedReaderCacheRoot()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new PrunerFixture();
        using var external = new PrunerFixture();
        var hash = MakeHash('a');
        external.CreateExtractedBook(hash, bytes: 200, ageMinutes: 100);
        Directory.CreateDirectory(fixture.Paths.Data);
        Directory.CreateSymbolicLink(fixture.Paths.ReaderCache, external.Paths.ReaderCache);

        var result = ReaderCachePruner.Prune(
            fixture.Paths,
            new ReaderCachePruneOptions(MaximumBytes: 0, MaximumBooks: 0));

        Assert.True(result.SkippedUnsafeRoot);
        Assert.True(Directory.Exists(external.EpubDir(hash)));
    }

    [Fact]
    public void OptimizeImportedCoverCompressesOversizedImagesAndPreservesSmallOnes()
    {
        var smallBytes = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var (smallOut, smallExt) = SqliteBookLibraryService.OptimizeImportedCover(smallBytes, ".png");
        Assert.Same(smallBytes, smallOut);
        Assert.Equal(".png", smallExt);

        using var bitmap = new SKBitmap(1600, 2400);
        var rng = new Random(42);
        var pixels = new SKColor[1600 * 2400];
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = new SKColor(
                (byte)rng.Next(256),
                (byte)rng.Next(256),
                (byte)rng.Next(256));
        }
        bitmap.Pixels = pixels;
        using var image = SKImage.FromBitmap(bitmap);
        using var pngData = image.Encode(SKEncodedImageFormat.Png, 100);
        var original = pngData.ToArray();
        Assert.True(original.Length > 256 * 1024);

        var (optimized, ext) = SqliteBookLibraryService.OptimizeImportedCover(original, ".png");
        Assert.Equal(".jpg", ext);
        Assert.True(optimized.Length < original.Length / 2);
        using var decoded = SKBitmap.Decode(optimized);
        Assert.NotNull(decoded);
        Assert.True(Math.Max(decoded!.Width, decoded.Height) <= 960);
    }

    private static string MakeHash(char c) => new(c, 64);

    private sealed class PrunerFixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "libzora-pruner-tests", Guid.NewGuid().ToString("N"));
        public AppPaths Paths => new(_root);

        public string EpubDir(string hash) => Path.Combine(Paths.ReaderCache, hash);

        public void CreateExtractedBook(string hash, int bytes, int ageMinutes, string? version = null)
        {
            var dir = EpubDir(hash);
            Directory.CreateDirectory(dir);
            var marker = Path.Combine(dir, EpubReaderPreparationService.ExtractionReadyMarkerFileName);
            File.WriteAllText(marker, $"{hash}\n{version ?? EpubReaderPreparationService.CurrentExtractionFormatVersion}");
            var payload = Path.Combine(dir, "chapter.xhtml");
            File.WriteAllBytes(payload, new byte[bytes]);
            var access = Path.Combine(dir, EpubReaderPreparationService.LastAccessMarkerFileName);
            File.WriteAllBytes(access, []);
            File.SetLastWriteTimeUtc(access, DateTime.UtcNow.AddMinutes(-ageMinutes));
        }

        public string WriteRelative(string relativePath, int size)
        {
            var path = Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[size]);
            return path;
        }

        public void Dispose()
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
    }
}
