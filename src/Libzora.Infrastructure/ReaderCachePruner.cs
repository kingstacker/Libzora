using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed record ReaderCachePruneOptions(
    long MaximumBytes,
    int MaximumBooks,
    IReadOnlySet<string>? KnownBookHashes = null,
    IReadOnlySet<string>? ProtectedBookHashes = null)
{
    // Desktop conversions extract under the generated EPUB hash, which is
    // different from the library's original file hash. LRU limits still apply.
    public bool PruneUnknownExtractions { get; init; } = true;
}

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
    public const long DefaultMobileMaximumBytes = 150L * 1024 * 1024;
    public const int DefaultMobileMaximumBooks = 5;
    public const long DefaultDesktopMaximumBytes = 512L * 1024 * 1024;
    public const int DefaultDesktopMaximumBooks = 16;
    private static readonly TimeSpan IncompleteEntryGrace = TimeSpan.FromMinutes(10);

    public static ReaderCachePruneOptions DesktopBudget(ReaderCacheMode mode) => mode switch
    {
        ReaderCacheMode.Compact => new(DefaultDesktopMaximumBytes / 2, DefaultDesktopMaximumBooks / 2),
        ReaderCacheMode.Performance => new(1024L * 1024 * 1024, 24),
        _ => new(DefaultDesktopMaximumBytes, DefaultDesktopMaximumBooks)
    };

    public static ReaderCachePruneOptions MobileBudget(ReaderCacheMode mode) => mode switch
    {
        ReaderCacheMode.Compact => new(DefaultMobileMaximumBytes / 2, DefaultMobileMaximumBooks / 2),
        ReaderCacheMode.Performance => new(300L * 1024 * 1024, 8),
        _ => new(DefaultMobileMaximumBytes, DefaultMobileMaximumBooks)
    };

    // Preparation can outlive its reader (progressive extraction), or run for a
    // plugin without a reader. Serialize the final deletion with registration,
    // never the potentially long size scan or the preparation itself.
    private static readonly Dictionary<string, int> ActivePaths = new(StringComparer.OrdinalIgnoreCase);

    internal static IDisposable Protect(string path)
    {
        lock (ActivePaths)
            ActivePaths[path] = ActivePaths.GetValueOrDefault(path) + 1;
        return new Preparation(path);
    }

    private sealed class Preparation(string path) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            lock (ActivePaths)
            {
                if (_disposed) return;
                _disposed = true;
                if (--ActivePaths[path] == 0) ActivePaths.Remove(path);
            }
        }
    }

    public static ReaderCachePruneResult Prune(
        AppPaths paths,
        ReaderCachePruneOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        if (HasUnsafeRoot(paths))
            return new ReaderCachePruneResult(0, 0, 0, SkippedUnsafeRoot: true);

        if (!Directory.Exists(paths.ReaderCache))
            return new ReaderCachePruneResult(0, 0, 0, SkippedUnsafeRoot: false);

        var known = NormalizeHashSet(options.KnownBookHashes);
        var protectedHashes = NormalizeHashSet(options.ProtectedBookHashes);
        var removedDirs = 0;
        var removedConversions = 0;
        long freedBytes = 0;

        var cacheRoot = Path.GetFullPath(paths.ReaderCache);
        var staleCutoff = DateTime.UtcNow - IncompleteEntryGrace;
        var epubCandidates = new List<CacheEntry>();
        foreach (var directory in SafeEnumerateDirectories(cacheRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsReparsePoint(directory)) continue;
            var name = Path.GetFileName(directory);
            if (!IsSha256Hex(name)) continue;

            var hash = name.ToLowerInvariant();
            lock (ActivePaths)
                if (ActivePaths.ContainsKey(directory)) continue;
            var marker = Path.Combine(directory, EpubReaderPreparationService.ExtractionReadyMarkerFileName);
            if (IsReparsePoint(marker)) continue;
            // An incomplete directory must also stay out of the orphan and LRU passes.
            if (!File.Exists(marker) && Directory.GetLastWriteTimeUtc(directory) >= staleCutoff) continue;
            var isProtected = protectedHashes is not null && protectedHashes.Contains(hash);
            var size = MeasureDirectoryBytes(directory, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var isOrphan = options.PruneUnknownExtractions && known is not null && !known.Contains(hash);
            var isStaleVersion = !isProtected && IsStaleEpubExtraction(marker, hash);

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
        var formatDir = Path.Combine(cacheRoot, "format-conversions");
        if (Directory.Exists(formatDir) && !IsReparsePoint(formatDir))
        {
            foreach (var file in SafeEnumerateFiles(formatDir))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsReparsePoint(file)) continue;
                var fileName = Path.GetFileName(file);
                var isReady = fileName.EndsWith(".ready", StringComparison.OrdinalIgnoreCase);
                var isTemp = fileName.EndsWith(".tmp.epub", StringComparison.OrdinalIgnoreCase);
                if (isReady) fileName = fileName[..^".ready".Length];
                if (isTemp)
                {
                    var stem = fileName[..^".tmp.epub".Length];
                    var separator = stem.LastIndexOf('-');
                    if (!stem.StartsWith('.') || separator <= 1 || !Guid.TryParseExact(stem[(separator + 1)..], "N", out _))
                        continue;
                    fileName = stem[1..separator] + ".epub";
                }

                var isCurrent = ReaderFormatCacheService.IsCurrentFormatConversionFileName(fileName, out var hash);
                if (hash is null) continue;
                var target = Path.Combine(formatDir, fileName);
                var isProtected = protectedHashes?.Contains(hash) == true;
                lock (ActivePaths)
                {
                    if (ActivePaths.ContainsKey(target)) continue;
                    if (isReady || isTemp)
                    {
                        if (!isProtected && (isTemp || !File.Exists(target)) && File.GetLastWriteTimeUtc(file) < staleCutoff
                            && TryDeleteFileSafe(file, out var bytes))
                        {
                            if (isTemp) removedConversions++;
                            freedBytes += bytes;
                        }
                        continue;
                    }
                }

                var sidecar = file + ".ready";
                if (IsReparsePoint(sidecar)) continue;
                var isOrphan = known is not null && !known.Contains(hash);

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

    // Manual cleanup also sees temporary files and sidecars. If any writer owns
    // this reader root, defer the deletion instead of guessing their filenames.
    internal static bool TryClearIdleFile(string readerRoot, FileInfo file)
    {
        lock (ActivePaths)
        {
            if (ActivePaths.Keys.Any(path => path.StartsWith(readerRoot, StringComparison.OrdinalIgnoreCase)))
                return false;
            file.Delete();
            return true;
        }
    }

    internal static bool HasUnsafeRoot(AppPaths paths)
    {
        // Check the intermediate regions/ directory as well as the active root.
        var installation = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.InstallationRoot));
        var current = new DirectoryInfo(paths.ReaderCache);
        while (current is not null)
        {
            if (IsReparsePoint(current.FullName)) return true;
            if (string.Equals(current.FullName, installation,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return false;
            current = current.Parent;
        }
        return true;
    }

    private static bool IsStaleEpubExtraction(string marker, string expectedHash)
    {
        if (!File.Exists(marker)) return true;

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
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return total;
    }

    private static long DeleteFileWithSidecar(string filePath, string? sidecarPath)
    {
        lock (ActivePaths)
        {
            if (ActivePaths.ContainsKey(filePath) || !TryDeleteFileSafe(filePath, out var bytes))
                return -1;
            if (!string.IsNullOrEmpty(sidecarPath) && TryDeleteFileSafe(sidecarPath, out var sidecarBytes))
                bytes += sidecarBytes;
            return bytes;
        }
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
            lock (ActivePaths)
            {
                if (ActivePaths.ContainsKey(path) || !Directory.Exists(path) || IsReparsePoint(path)) return false;
                Directory.Delete(path, recursive: true);
                return true;
            }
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
