namespace Libzora.Infrastructure;

public sealed record StorageCategoryUsage(string Key, long Bytes, int FileCount);

public sealed record StorageUsageSnapshot(
    IReadOnlyList<StorageCategoryUsage> Categories,
    long ClearableCacheBytes,
    bool IsIncomplete)
{
    public long TotalBytes => Categories.Sum(category => category.Bytes);
}

/// <summary>Measures the active region's data without traversing links or installation files.</summary>
public sealed class StorageUsageService(AppPaths paths, string? ttsCacheRoot = null)
{
    private static readonly string[] Keys = ["books", "dictionaries", "fonts", "cache", "covers", "conversions", "audio", "backupsTrash", "other"];
    private readonly string? _audio = string.IsNullOrWhiteSpace(ttsCacheRoot) ? null : Path.GetFullPath(ttsCacheRoot);
    private readonly string _staging = Path.Combine(paths.ReaderCache, "import-staging");
    private readonly string _conversions = Path.Combine(paths.ReaderCache, "format-conversions");

    // Audio can be shared by multiple offline chapters. Only the dedicated
    // listening controls can decide when the last reference has been removed.
    private bool IsAudio(string path) => _audio is not null && IsUnder(path, _audio);
    private bool IsClearable(string path) => !IsAudio(path) && !IsUnder(path, _staging)
        && (IsUnder(path, paths.ReaderCache) || IsUnder(path, paths.Logs));
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public StorageUsageSnapshot Measure(CancellationToken cancellationToken = default)
    {
        var totals = Keys.ToDictionary(key => key, _ => (Bytes: 0L, Files: 0));
        long clearable = 0;
        var incomplete = false;

        Scan(paths.Data, file =>
        {
            var relative = Path.GetRelativePath(paths.Data, file.FullName);
            var part = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            var key = part switch
            {
                "library" => "books",
                "dictionaries" => "dictionaries",
                "fonts" => "fonts",
                "covers" or "reading-material-covers" => "covers",
                "reader-cache" when IsUnder(file.FullName, _conversions) => "conversions",
                "reader-cache" when IsUnder(file.FullName, _staging) => "other",
                "reader-cache" or "logs" => "cache",
                "trash" => "backupsTrash",
                _ => "other"
            };
            Add(IsAudio(file.FullName) ? "audio" : key, file);
            if (IsClearable(file.FullName)) clearable += file.Length;
        }, () => incomplete = true, cancellationToken);

        Scan(paths.Backups, file => Add("backupsTrash", file), () => incomplete = true, cancellationToken);
        foreach (var directory in new[] { paths.BrowserData, paths.Plugins, paths.PluginData })
            Scan(directory, file => Add("other", file), () => incomplete = true, cancellationToken);

        if (_audio is not null && !IsUnder(_audio, paths.Data)
            && !string.Equals(Path.TrimEndingDirectorySeparator(_audio), Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.Data)), PathComparison))
            Scan(_audio, file => Add("audio", file), () => incomplete = true, cancellationToken);

        return new StorageUsageSnapshot(
            Keys.Select(key => new StorageCategoryUsage(key, totals[key].Bytes, totals[key].Files)).ToArray(),
            clearable, incomplete);

        void Add(string key, FileInfo file)
        {
            var current = totals[key];
            totals[key] = (current.Bytes + file.Length, current.Files + 1);
        }
    }

    /// <summary>Deletes only reader cache and logs; active import staging and links are preserved.</summary>
    public bool ClearCache(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ReaderCachePruner.HasUnsafeRoot(paths)) return false;
        var readerRoot = Path.GetFullPath(paths.ReaderCache) + Path.DirectorySeparatorChar;
        var incomplete = false;
        foreach (var directory in new[] { paths.ReaderCache, paths.Logs })
        {
            Scan(directory, file =>
            {
                if (!IsClearable(file.FullName)) return;
                if (!ReaderCachePruner.TryClearIdleFile(readerRoot, file)) incomplete = true;
            }, () => incomplete = true, cancellationToken);
        }
        return !incomplete;
    }

    private static bool IsUnder(string path, string root) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, PathComparison);

    private static void Scan(string root, Action<FileInfo> visit, Action onError, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(root)) return;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) { onError(); continue; }
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var attributes = File.GetAttributes(path);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) { onError(); continue; }
                        if ((attributes & FileAttributes.Directory) != 0) pending.Push(path);
                        else visit(new FileInfo(path));
                    }
                    catch (IOException) { onError(); }
                    catch (UnauthorizedAccessException) { onError(); }
                }
            }
            catch (IOException) { onError(); }
            catch (UnauthorizedAccessException) { onError(); }
        }
    }
}
