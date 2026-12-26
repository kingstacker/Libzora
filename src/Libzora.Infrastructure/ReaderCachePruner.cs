namespace Libzora.Infrastructure;

public sealed record ReaderCachePruneOptions(
    long MaximumBytes,
    int MaximumBooks,
    IReadOnlySet<string>? KnownBookHashes = null,
    IReadOnlySet<string>? ProtectedBookHashes = null);

public sealed record ReaderCachePruneResult(
    int RemovedEpubDirectories,
    int RemovedFormatConversions,
    long FreedBytes,
    bool SkippedUnsafeRoot);

/// <summary>
/// Enforces a bounded LRU disk budget over <c>data/reader-cache</c> (both extracted
/// EPUB directories and <c>format-conversions</c>) while removing stale schema versions
/// and orphaned entries for deleted books. Never follows symlinks or touches
/// <c>import-staging</c> or currently protected books.
/// </summary>
public static class ReaderCachePruner
{
    public const long DefaultMobileMaximumBytes = 300L * 1024 * 1024;
    public const int DefaultMobileMaximumBooks = 8;
    public const long DefaultDesktopMaximumBytes = 1024L * 1024 * 1024;
    public const int DefaultDesktopMaximumBooks = 24;
    private static readonly TimeSpan StaleTempConversionAge = TimeSpan.FromMinutes(10);

    public static ReaderCachePruneResult Prune(
        AppPaths paths,
        ReaderCachePruneOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        if (IsReparsePoint(paths.Root) || IsReparsePoint(paths.Data) || IsReparsePoint(paths.ReaderCache))
            return new ReaderCachePruneResult(0, 0, 0, SkippedUnsafeRoot: true);

        if (!Directory.Exists(paths.ReaderCache))
            return new ReaderCachePruneResult(0, 0, 0, SkippedUnsafeRoot: false);

        var known = NormalizeHashSet(options.KnownBookHashes);
        var protectedHashes = NormalizeHashSet(options.ProtectedBookHashes);
        var removedDirs = 0;
        var removedConversions = 0;
        long freedBytes = 0;

        var epubCandidates = new List<CacheEntry>();
        foreach (var directory in SafeEnumerateDirectories(paths.ReaderCache))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsReparsePoint(directory)) continue;
            var name = Path.GetFileName(directory);
            if (!IsSha256Hex(name)) continue;

            var hash = name.ToLowerInvariant();
            var isProtected = protectedHashes is not null && protectedHashes.Contains(hash);
            var size = MeasureDirectoryBytes(directory, cancellationToken);
            var isOrphan = known is not null && !known.Contains(hash);
            var isStaleVersion = !isProtected && IsStaleEpubExtraction(directory, hash);

            if (!isProtected && (isOrphan || isStaleVersion))
            {
                if (TryDeleteDirectorySafe(directory))
                {
                    removedDirs++;
                    freedBytes += size;
                }
                continue;
            }

            var lastAccess = ReadEpubLastAccessUtc(directory);
            epubCandidates.Add(new CacheEntry(
                Kind: CacheEntryKind.EpubDirectory,
                Path: directory,
                SidecarPath: null,
                Hash: hash,
                Bytes: size,
                LastAccessUtc: lastAccess,
                Protected: isProtected));
        }

        var conversionCandidates = new List<CacheEntry>();
        var formatDir = Path.Combine(paths.ReaderCache, "format-conversions");
        if (Directory.Exists(formatDir) && !IsReparsePoint(formatDir))
        {
            var staleCutoff = DateTime.UtcNow - StaleTempConversionAge;
            foreach (var file in SafeEnumerateFiles(formatDir))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsReparsePoint(file)) continue;
                var fileName = Path.GetFileName(file);
                if (fileName.EndsWith(".ready", StringComparison.OrdinalIgnoreCase))
                {
                    var target = file[..^".ready".Length];
                    if (!File.Exists(target))
                        TryDeleteFileSafe(file, out _);
                    continue;
                }

                if (fileName.EndsWith(".tmp.epub", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        if (info.LastWriteTimeUtc < staleCutoff && TryDeleteFileSafe(file, out var tmpLen))
                        {
                            removedConversions++;
                            freedBytes += tmpLen;
                        }
                    }
                    catch { }
                    continue;
                }

                if (!fileName.EndsWith(".epub", StringComparison.OrdinalIgnoreCase))
                    continue;

                var sidecar = file + ".ready";
                var isCurrent = ReaderFormatCacheService.IsCurrentFormatConversionFileName(fileName, out var hash);
                var isProtected = hash is not null && protectedHashes is not null && protectedHashes.Contains(hash);
                var isOrphan = hash is not null && known is not null && !known.Contains(hash);

                if (!isProtected && (!isCurrent || isOrphan))
                {
                    var deletedBytes = DeleteFileWithSidecar(file, sidecar);
                    if (deletedBytes >= 0)
                    {
                        removedConversions++;
                        freedBytes += deletedBytes;
                    }
                    continue;
                }

                var size = SafeFileLength(file) + SafeFileLength(sidecar);
                var lastAccess = ReadConversionLastAccessUtc(file, sidecar);
                conversionCandidates.Add(new CacheEntry(
                    Kind: CacheEntryKind.FormatConversion,
                    Path: file,
                    SidecarPath: sidecar,
                    Hash: hash ?? string.Empty,
                    Bytes: size,
                    LastAccessUtc: lastAccess,
                    Protected: isProtected));
            }
        }

        // First enforce the EPUB extracted-book count cap (oldest non-protected first).
        if (options.MaximumBooks >= 0 && epubCandidates.Count > options.MaximumBooks)
        {
            var byAge = epubCandidates
                .Where(entry => !entry.Protected)
                .OrderBy(entry => entry.LastAccessUtc)
                .ThenBy(entry => entry.Hash, StringComparer.Ordinal)
                .ToList();
            var remainingBooks = epubCandidates.Count;
            foreach (var entry in byAge)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (remainingBooks <= options.MaximumBooks) break;
                if (TryDeleteDirectorySafe(entry.Path))
                {
                    removedDirs++;
                    freedBytes += entry.Bytes;
                    epubCandidates.Remove(entry);
                    remainingBooks--;
                }
            }
        }

        // Then enforce the combined disk byte cap across EPUB directories and format conversions.
        if (options.MaximumBytes >= 0)
        {
            var allRemaining = new List<CacheEntry>(epubCandidates.Count + conversionCandidates.Count);
            allRemaining.AddRange(epubCandidates);
            allRemaining.AddRange(conversionCandidates);
            var totalBytes = allRemaining.Sum(entry => entry.Bytes);

            if (totalBytes > options.MaximumBytes)
            {
                var evictable = allRemaining
                    .Where(entry => !entry.Protected)
                    .OrderBy(entry => entry.LastAccessUtc)
                    .ThenBy(entry => entry.Kind) // Evict extracted EPUB dirs before format conversions of equal age.
                    .ThenBy(entry => entry.Hash, StringComparer.Ordinal)
                    .ToList();

                foreach (var entry in evictable)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (totalBytes <= options.MaximumBytes) break;
                    if (entry.Kind == CacheEntryKind.EpubDirectory)
                    {
                        if (TryDeleteDirectorySafe(entry.Path))
                        {
                            removedDirs++;
                            freedBytes += entry.Bytes;
                            totalBytes -= entry.Bytes;
                        }
                    }
                    else
                    {
                        var deletedBytes = DeleteFileWithSidecar(entry.Path, entry.SidecarPath);
                        if (deletedBytes >= 0)
                        {
                            removedConversions++;
                            freedBytes += deletedBytes;
                            totalBytes -= entry.Bytes;
                        }
                    }
                }
            }
        }

        return new ReaderCachePruneResult(removedDirs, removedConversions, freedBytes, SkippedUnsafeRoot: false);
    }

    private enum CacheEntryKind
    {
        EpubDirectory = 0,
        FormatConversion = 1
    }

    private sealed record CacheEntry(
        CacheEntryKind Kind,
        string Path,
        string? SidecarPath,
        string Hash,
        long Bytes,
        DateTime LastAccessUtc,
        bool Protected);

    private static HashSet<string>? NormalizeHashSet(IReadOnlySet<string>? hashes)
    {
        if (hashes is null) return null;
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in hashes)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var cleaned = string.Concat(raw.Where(Uri.IsHexDigit)).ToLowerInvariant();
            if (cleaned.Length == 64) result.Add(cleaned);
        }
        return result;
    }

    private static bool IsSha256Hex(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool IsStaleEpubExtraction(string directory, string expectedHash)
    {
        var marker = Path.Combine(directory, EpubReaderPreparationService.ExtractionReadyMarkerFileName);
        if (!File.Exists(marker))
        {
            // Incomplete or interrupted extraction older than 10 minutes can be reclaimed.
            try
            {
                return Directory.GetLastWriteTimeUtc(directory) < DateTime.UtcNow - StaleTempConversionAge;
            }
            catch { return false; }
        }

        try
        {
            var text = File.ReadAllText(marker);
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return lines.Length < 2
                || !string.Equals(lines[0], expectedHash, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(lines[1], EpubReaderPreparationService.CurrentExtractionFormatVersion, StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static DateTime ReadEpubLastAccessUtc(string directory)
    {
        string[] markers =
        [
            Path.Combine(directory, EpubReaderPreparationService.LastAccessMarkerFileName),
            Path.Combine(directory, EpubReaderPreparationService.ReaderIndexMarkerFileName),
            Path.Combine(directory, EpubReaderPreparationService.ExtractionReadyMarkerFileName)
        ];
        foreach (var marker in markers)
        {
            try
            {
                if (File.Exists(marker))
                    return File.GetLastWriteTimeUtc(marker);
            }
            catch { }
        }

        try { return Directory.GetLastWriteTimeUtc(directory); }
        catch { return DateTime.MinValue; }
    }

    private static DateTime ReadConversionLastAccessUtc(string epubPath, string readyMarkerPath)
    {
        try
        {
            if (File.Exists(readyMarkerPath))
                return File.GetLastWriteTimeUtc(readyMarkerPath);
        }
        catch { }

        try { return File.GetLastWriteTimeUtc(epubPath); }
        catch { return DateTime.MinValue; }
    }

    private static long MeasureDirectoryBytes(string root, CancellationToken cancellationToken)
    {
        long total = 0;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var dir))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsReparsePoint(dir)) continue;
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var attrs = File.GetAttributes(entry);
                        if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                        if ((attrs & FileAttributes.Directory) != 0) pending.Push(entry);
                        else total += new FileInfo(entry).Length;
                    }
                    catch { }
                }
            }
            catch { }
        }
        return total;
    }

    private static long DeleteFileWithSidecar(string filePath, string? sidecarPath)
    {
        if (!TryDeleteFileSafe(filePath, out var bytes))
            return -1;
        if (!string.IsNullOrEmpty(sidecarPath) && TryDeleteFileSafe(sidecarPath, out var sidecarBytes))
            bytes += sidecarBytes;
        return bytes;
    }

    private static bool TryDeleteFileSafe(string path, out long deletedBytes)
    {
        deletedBytes = 0;
        try
        {
            if (!File.Exists(path) || IsReparsePoint(path)) return false;
            deletedBytes = new FileInfo(path).Length;
            File.Delete(path);
            return true;
        }
        catch { return false; }
    }

    private static bool TryDeleteDirectorySafe(string path)
    {
        try
        {
            if (!Directory.Exists(path) || IsReparsePoint(path)) return false;
            Directory.Delete(path, recursive: true);
            return true;
        }
        catch { return false; }
    }

    private static long SafeFileLength(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch { return 0; }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            if (!Directory.Exists(path) && !File.Exists(path)) return false;
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch { return true; }
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string path)
    {
        try { return Directory.EnumerateDirectories(path).ToArray(); }
        catch { return []; }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string path)
    {
        try { return Directory.EnumerateFiles(path).ToArray(); }
        catch { return []; }
    }
}
