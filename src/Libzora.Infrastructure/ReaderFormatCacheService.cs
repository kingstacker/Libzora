using Libzora.Core;
using System.IO.Compression;
using System.Xml.Linq;

namespace Libzora.Infrastructure;

public sealed record ReaderFormatCacheResult(string EpubPath, string CacheKey, bool CacheHit);

/// <summary>
/// Keeps converted AZW3/MOBI/TXT resources as deterministic EPUBs for repeated opens.
/// </summary>
public sealed class ReaderFormatCacheService
{
    private const string CacheVersion = "v6";
    private const string Azw3CacheVersion = "v4";
    private const string TxtCacheVersion = "v3";
    private readonly string _cacheDirectory;
    private readonly SemaphoreSlim _conversionGate = new(1, 1);

    public ReaderFormatCacheService(AppPaths paths, IBookFormatConverter converter)
    {
        _cacheDirectory = Path.Combine(paths.ReaderCache, "format-conversions");
    }

    public async Task<ReaderFormatCacheResult> PrepareEpubAsync(
        string sourcePath,
        string sourceHash,
        string sourceFormat,
        CancellationToken cancellationToken = default)
    {
        var cacheKey = NormalizeHash(sourceHash);
        var format = sourceFormat.Trim().TrimStart('.').ToLowerInvariant();
        if (format is not ("azw3" or "mobi" or "txt"))
            throw new NotSupportedException($"不支持为 {sourceFormat} 创建阅读缓存。");
        var cacheVersion = format switch
        {
            "azw3" => Azw3CacheVersion,
            "txt" => TxtCacheVersion,
            _ => CacheVersion
        };

        Directory.CreateDirectory(_cacheDirectory);
        var destination = Path.GetFullPath(Path.Combine(_cacheDirectory, $"{cacheVersion}-{format}-{cacheKey}.epub"));
        var readyMarker = destination + ".ready";
        EnsureContainedPath(destination);
        using var protection = ReaderCachePruner.Protect(destination);
        if (IsFastReadyUsable(destination, readyMarker))
        {
            TouchReadyMarker(readyMarker);
            return new ReaderFormatCacheResult(destination, cacheKey, CacheHit: true);
        }
        if (IsUsable(destination))
        {
            TryWriteReadyMarker(destination, readyMarker);
            return new ReaderFormatCacheResult(destination, cacheKey, CacheHit: true);
        }

        await _conversionGate.WaitAsync(cancellationToken);
        try
        {
            if (IsFastReadyUsable(destination, readyMarker))
            {
                TouchReadyMarker(readyMarker);
                return new ReaderFormatCacheResult(destination, cacheKey, CacheHit: true);
            }
            if (IsUsable(destination))
            {
                TryWriteReadyMarker(destination, readyMarker);
                return new ReaderFormatCacheResult(destination, cacheKey, CacheHit: true);
            }

            if (File.Exists(destination)) File.Delete(destination);
            if (File.Exists(readyMarker)) TryDeleteQuietly(readyMarker);
            var temporary = Path.Combine(
                _cacheDirectory,
                $".{cacheVersion}-{format}-{cacheKey}-{Guid.NewGuid():N}.tmp.epub");
            EnsureContainedPath(temporary);
            try
            {
                if (format == "txt")
                    await TxtToEpubService.ConvertWithRulesAsync(sourcePath, temporary, TxtImportRules.Default, cancellationToken);
                else
                    await Azw3ReaderService.PrepareEpubAsync(sourcePath, temporary, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsUsable(temporary))
                    throw new InvalidDataException("格式转换未生成有效的 EPUB 阅读缓存，请重试。");
                File.Move(temporary, destination, overwrite: false);
                TryWriteReadyMarker(destination, readyMarker);
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch { }
            }

            return new ReaderFormatCacheResult(destination, cacheKey, CacheHit: false);
        }
        finally
        {
            _conversionGate.Release();
        }
    }

    internal static bool IsCurrentFormatConversionFileName(string fileName, out string? sha256)
    {
        sha256 = null;
        if (!fileName.EndsWith(".epub", StringComparison.OrdinalIgnoreCase))
            return false;
        var stem = fileName[..^".epub".Length];
        var parts = stem.Split('-', 3);
        if (parts.Length != 3 || parts[2].Length != 64 || !parts[2].All(Uri.IsHexDigit))
            return false;
        if (parts[0].Length < 2 || parts[0][0] != 'v' || !parts[0].Skip(1).All(char.IsAsciiDigit))
            return false;
        var expectedVersion = parts[1].ToLowerInvariant() switch
        {
            "azw3" => Azw3CacheVersion,
            "txt" => TxtCacheVersion,
            "mobi" => CacheVersion,
            _ => null
        };
        if (expectedVersion is null) return false;
        sha256 = parts[2].ToLowerInvariant();
        return string.Equals(parts[0], expectedVersion, StringComparison.Ordinal);
    }

    private static void TouchReadyMarker(string readyMarker)
    {
        try
        {
            if (!File.Exists(readyMarker)) return;
            var now = DateTime.UtcNow;
            if (now - File.GetLastWriteTimeUtc(readyMarker) >= TimeSpan.FromMinutes(5))
                File.SetLastWriteTimeUtc(readyMarker, now);
        }
        catch { }
    }

    private static string NormalizeHash(string hash)
    {
        var normalized = string.Concat(hash.Where(Uri.IsHexDigit)).ToLowerInvariant();
        if (normalized.Length != 64)
            throw new InvalidDataException("书籍校验值无效。");
        return normalized;
    }

    private static bool IsFastReadyUsable(string path, string readyMarker)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || !File.Exists(readyMarker))
                return false;
            var marker = File.ReadAllText(readyMarker);
            return string.Equals(
                marker,
                $"{info.Length}\n{info.LastWriteTimeUtc.Ticks}",
                StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static void TryWriteReadyMarker(string path, string readyMarker)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && info.Length > 0)
                File.WriteAllText(readyMarker, $"{info.Length}\n{info.LastWriteTimeUtc.Ticks}");
        }
        catch { }
    }

    private static void TryDeleteQuietly(string path)
    {
        try { File.Delete(path); }
        catch { }
    }

    private static bool IsUsable(string path)
    {
        try
        {
            if (new FileInfo(path) is not { Exists: true, Length: > 0 }) return false;
            using var archive = ZipFile.OpenRead(path);
            var container = archive.GetEntry("META-INF/container.xml");
            if (container is null) return false;
            using var stream = container.Open();
            var packagePath = XDocument.Load(stream).Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "rootfile")?.Attribute("full-path")?.Value;
            var package = string.IsNullOrWhiteSpace(packagePath) ? null : archive.GetEntry(packagePath);
            if (package is null) return false;
            using var packageStream = package.Open();
            return XDocument.Load(packageStream).Descendants().Any(e => e.Name.LocalName == "itemref");
        }
        catch { return false; }
    }

    private void EnsureContainedPath(string path)
    {
        var root = Path.GetFullPath(_cacheDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("阅读转换缓存路径无效。");
    }
}
