using Libzora.Core;
using Libzora.Infrastructure;
using SkiaSharp;
using Xunit;

namespace Libzora.Tests;

public sealed class ReaderCachePrunerTests
{
    [Theory]
    [InlineData(ReaderCacheMode.Smart, 512, 16, 150, 5)]
    [InlineData(ReaderCacheMode.Compact, 256, 8, 75, 2)]
    [InlineData(ReaderCacheMode.Performance, 1024, 24, 300, 8)]
    [InlineData((ReaderCacheMode)99, 512, 16, 150, 5)]
    public void BudgetsUseBinaryMegabytesAndFallbackToSmart(ReaderCacheMode mode,
        int desktopMiB, int desktopBooks, int mobileMiB, int mobileBooks)
    {
        var desktop = ReaderCachePruner.DesktopBudget(mode);
        var mobile = ReaderCachePruner.MobileBudget(mode);
        Assert.Equal(desktopMiB * 1024L * 1024, desktop.MaximumBytes);
        Assert.Equal(desktopBooks, desktop.MaximumBooks);
        Assert.Equal(mobileMiB * 1024L * 1024, mobile.MaximumBytes);
        Assert.Equal(mobileBooks, mobile.MaximumBooks);
    }

    [Fact]
    public void IncompleteAndBusyEntriesSurviveOrphanAndZeroBudgetPasses()
    {
        using var fixture = new PrunerFixture();
        var hash = MakeHash('c');
        var dir = fixture.EpubDir(hash);
        var interrupted = fixture.WriteRelative($"data/reader-cache/{hash}/partial.xhtml", 5);
        var fresh = fixture.WriteRelative($"data/reader-cache/{MakeHash('a')}/chapter.xhtml", 10);
        var current = fixture.WriteRelative($"data/reader-cache/format-conversions/v4-azw3-{hash}.epub", 11);
        var temp = fixture.WriteRelative($"data/reader-cache/format-conversions/.v4-azw3-{hash}-{Guid.NewGuid():N}.tmp.epub", 12);
        var stale = DateTime.UtcNow.AddHours(-1);
        Directory.SetLastWriteTimeUtc(dir, stale);
        File.SetLastWriteTimeUtc(temp, stale);
        var options = new ReaderCachePruneOptions(0, 0, new HashSet<string>());
        using (ReaderCachePruner.Protect(dir))
        using (ReaderCachePruner.Protect(current))
        {
            using (ReaderCachePruner.Protect(dir)) { }
            var result = ReaderCachePruner.Prune(fixture.Paths, options);
            Assert.Equal(0, result.FreedBytes);
            Assert.True(File.Exists(interrupted));
            Assert.True(File.Exists(current));
            Assert.True(File.Exists(temp));
        }
        ReaderCachePruner.Prune(fixture.Paths, options);
        Assert.False(File.Exists(interrupted));
        Assert.False(File.Exists(current));
        Assert.False(File.Exists(temp));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void GeneratedEpubHashSurvivesSourceCatalogMismatchButStillCountsTowardsBudget()
    {
        using var fixture = new PrunerFixture();
        var hash = MakeHash('a');
        fixture.CreateExtractedBook(hash, bytes: 1000, ageMinutes: 120);
        var options = ReaderCachePruner.DesktopBudget(ReaderCacheMode.Smart) with
        {
            KnownBookHashes = new HashSet<string> { MakeHash('b') }, PruneUnknownExtractions = false
        };
        ReaderCachePruner.Prune(fixture.Paths, options);
        Assert.True(Directory.Exists(fixture.EpubDir(hash)));
        ReaderCachePruner.Prune(fixture.Paths, options with { MaximumBytes = 0 });
        Assert.False(Directory.Exists(fixture.EpubDir(hash)));
    }

    [Fact]
    public void OnlyManagedEntriesInActiveRegionAreRemoved()
    {
        using var fixture = new PrunerFixture();
        var hash = MakeHash('b');
        fixture.CreateExtractedBook(hash, bytes: 15, ageMinutes: 20);
        var regional = AccountRegionPaths.ForRegion(fixture.Paths, AccountRegion.International);
        var paths = new[]
        {
            fixture.WriteRelative($"regions/international/data/reader-cache/{hash}/chapter.xhtml", 10),
            fixture.WriteRelative("data/library/original.epub", 10),
            fixture.WriteRelative("data/dictionaries/dict.mdx", 10),
            fixture.WriteRelative("data/reader-cache/offline-audio/part.mp3", 10),
            fixture.WriteRelative("data/reader-cache/format-conversions/other.epub", 10),
            fixture.WriteRelative($"data/reader-cache/format-conversions/v1-other-{hash}.epub", 10),
            fixture.WriteRelative("data/reader-cache/format-conversions/other.ready", 10)
        };
        File.SetLastWriteTimeUtc(paths[^1], DateTime.UtcNow.AddDays(-2));
        ReaderCachePruner.Prune(fixture.Paths, new ReaderCachePruneOptions(0, 0));
        Assert.False(Directory.Exists(fixture.EpubDir(hash)));
        Assert.True(Directory.Exists(regional.ReaderCache));
        Assert.All(paths, path => Assert.True(File.Exists(path)));
    }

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
    public void PruneRefusesSymlinkInRegionalParent()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new PrunerFixture();
        using var external = new PrunerFixture();
        var hash = MakeHash('a');
        var linked = external.WriteRelative($"international/data/reader-cache/{hash}/chapter.xhtml", 20);
        Directory.CreateDirectory(fixture.Paths.Root);
        Directory.CreateSymbolicLink(Path.Combine(fixture.Paths.Root, "regions"), external.Paths.Root);
        var region = AccountRegionPaths.ForRegion(fixture.Paths, AccountRegion.International);
        var result = ReaderCachePruner.Prune(region, new ReaderCachePruneOptions(0, 0));
        Assert.True(result.SkippedUnsafeRoot);
        Assert.True(File.Exists(linked));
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
