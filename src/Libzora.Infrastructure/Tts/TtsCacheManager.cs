using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>
/// Stores generated audio under the user's cache directory alongside a local
/// SQLite metadata index (<c>tts-cache.db</c>) tracking LRU access, generation
/// status, playback checkpoints, and local cache/prefetch telemetry.
/// </summary>
public sealed partial class TtsCacheManager
{
    public const long DefaultMaximumBytes = 2L * 1024 * 1024 * 1024;
    private static readonly string[] CacheAudioExtensions = [".mp3", ".wav", ".ogg", ".opus"];
    private static readonly TimeSpan StaleTempFileAge = TimeSpan.FromMinutes(10);

    private readonly string _temporaryRoot;
    private readonly long _maximumBytes;
    private readonly SemaphoreSlim _capacityGate = new(1, 1);
    private readonly TtsCacheMetadataStore _metadata;
    private readonly object _pinGate = new();
    private readonly Dictionary<string, int> _pinnedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _knownCachedPaths = new(StringComparer.OrdinalIgnoreCase);

    public TtsCacheManager(
        string? cacheRoot = null,
        long maximumBytes = DefaultMaximumBytes)
    {
        if (maximumBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        CacheRoot = Path.GetFullPath(
            string.IsNullOrWhiteSpace(cacheRoot)
                ? ResolveDefaultCacheRoot()
                : cacheRoot);
        _temporaryRoot = Path.GetFullPath(Path.GetTempPath());
        _maximumBytes = maximumBytes;
        _metadata = new TtsCacheMetadataStore(CacheRoot);
    }

    public string CacheRoot { get; }
    public long MaximumBytes => _maximumBytes;
    public string MetadataDatabasePath => _metadata.DatabasePath;

    public string GetCacheKey(string text, TtsOptions options)
    {
        ArgumentNullException.ThrowIfNull(text);
        var normalized = TtsOptions.Normalize(options);
        var rateKey = normalized.SpeedHandledLocally
            ? "0"
            : normalized.RatePercent.ToString(CultureInfo.InvariantCulture);
        var canonical = string.Join(
            "\u001f",
            text,
            normalized.Provider,
            normalized.Model,
            normalized.Voice,
            normalized.Language,
            normalized.AudioFormat,
            normalized.SampleRate.ToString(CultureInfo.InvariantCulture),
            rateKey,
            normalized.PitchHz.ToString(CultureInfo.InvariantCulture),
            normalized.VolumePercent.ToString(CultureInfo.InvariantCulture));
        // Older Fish audio ignored Language even though it was already in the
        // key. Do not replay those potentially mispronounced files after the
        // request starts using language-guided normalization. Other providers'
        // keys stay unchanged; old Fish files remain subject to normal LRU.
        if (normalized.Provider == FishAudioTtsEngine.ProviderId)
            canonical += "\u001ffish-language-normalization-v1";
        return Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(canonical)))
            .ToLowerInvariant();
    }

    public string GetCachePath(
        string bookKey,
        string chapterKey,
        string text,
        TtsOptions options)
    {
        var bookDirectory = Path.Combine(
            CacheRoot,
            "book_" + ShortHash(bookKey));
        var chapterDirectory = Path.Combine(
            bookDirectory,
            "chapter_" + ShortHash(chapterKey));
        var extension = TtsOptions.Normalize(options).AudioFormat;
        return Path.Combine(
            chapterDirectory,
            GetCacheKey(text, options) + "." + extension);
    }

    public IDisposable PinFile(string? audioPath)
    {
        if (string.IsNullOrWhiteSpace(audioPath)) return EmptyDisposable.Instance;
        var full = Path.GetFullPath(audioPath);
        lock (_pinGate)
        {
            _pinnedPaths.TryGetValue(full, out var count);
            _pinnedPaths[full] = count + 1;
        }
        return new PinHandle(this, full);
    }

    public bool IsPinned(string? audioPath)
    {
        if (string.IsNullOrWhiteSpace(audioPath)) return false;
        var full = Path.GetFullPath(audioPath);
        lock (_pinGate)
        {
            return _pinnedPaths.TryGetValue(full, out var count) && count > 0;
        }
    }

    private void UnpinFile(string fullPath)
    {
        lock (_pinGate)
        {
            if (!_pinnedPaths.TryGetValue(fullPath, out var count)) return;
            if (count <= 1) _pinnedPaths.Remove(fullPath);
            else _pinnedPaths[fullPath] = count - 1;
        }
    }

    public Task<string?> FindAsync(
        string bookKey,
        string chapterKey,
        string text,
        TtsOptions options,
        CancellationToken cancellationToken = default)
        => FindAsync(bookKey, chapterKey, text, options, recordMetricHit: false, cancellationToken);

    public async Task<string?> FindAsync(
        string bookKey,
        string chapterKey,
        string text,
        TtsOptions options,
        bool recordMetricHit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = TtsOptions.Normalize(options);
        var cacheKey = GetCacheKey(text, normalized);
        var path = GetCachePath(bookKey, chapterKey, text, normalized);
        var fullPath = Path.GetFullPath(path);

        if (!File.Exists(path))
        {
            if (UntrackKnownCachedPath(fullPath))
                await TryDeleteStaleMetadataAsync(cacheKey, bookKey, chapterKey, cancellationToken).ConfigureAwait(false);
            return null;
        }

        try
        {
            var info = new FileInfo(path);
            if (info.Length <= 0)
            {
                if (UntrackKnownCachedPath(fullPath))
                    await TryDeleteStaleMetadataAsync(cacheKey, bookKey, chapterKey, cancellationToken).ConfigureAwait(false);
                return null;
            }

            var wasKnown = TrackKnownCachedPath(fullPath);
            if (wasKnown)
            {
                await _metadata.TouchAsync(cacheKey, bookKey, chapterKey, recordMetricHit, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                var now = DateTimeOffset.UtcNow;
                var created = info.CreationTimeUtc == DateTime.MinValue
                    ? now
                    : new DateTimeOffset(info.CreationTimeUtc, TimeSpan.Zero);
                await _metadata.TouchOrBackfillHitAsync(
                    BuildEntry(cacheKey, bookKey, chapterKey, path, normalized, text.Length, info.Length,
                        TtsCacheEntryStatus.Ready, created, now),
                    recordMetricHit,
                    cancellationToken).ConfigureAwait(false);
            }

            Touch(path);
            return path;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public async Task<TtsCacheEntryMetadata?> TryGetMetadataAsync(
        string bookKey,
        string chapterKey,
        string text,
        TtsOptions options,
        CancellationToken cancellationToken = default)
    {
        var cacheKey = GetCacheKey(text, options);
        return await _metadata.TryGetEntryAsync(cacheKey, bookKey, chapterKey, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task MarkGeneratingAsync(string bookKey, string chapterKey, string text, TtsOptions options, CancellationToken cancellationToken = default)
        => MarkEntryStatusAsync(bookKey, chapterKey, text, options, TtsCacheEntryStatus.Generating, cancellationToken: cancellationToken);

    public Task MarkFailedAsync(string bookKey, string chapterKey, string text, TtsOptions options, CancellationToken cancellationToken = default)
        => MarkEntryStatusAsync(bookKey, chapterKey, text, options, TtsCacheEntryStatus.Failed, cancellationToken: cancellationToken);

    public Task RecordFailureResultAsync(string bookKey, string chapterKey, string text, TtsOptions options, CancellationToken cancellationToken = default)
        => MarkEntryStatusAsync(bookKey, chapterKey, text, options, TtsCacheEntryStatus.Failed, requestsDelta: 1, failuresDelta: 1, cancellationToken: cancellationToken);

    private Task MarkEntryStatusAsync(
        string bookKey,
        string chapterKey,
        string text,
        TtsOptions options,
        TtsCacheEntryStatus status,
        long requestsDelta = 0,
        long failuresDelta = 0,
        CancellationToken cancellationToken = default)
    {
        var normalized = TtsOptions.Normalize(options);
        var cacheKey = GetCacheKey(text, normalized);
        var path = GetCachePath(bookKey, chapterKey, text, normalized);
        var now = DateTimeOffset.UtcNow;
        var entry = BuildEntry(cacheKey, bookKey, chapterKey, path, normalized, text.Length, 0, status, now, now);
        return _metadata.UpsertEntryAndRecordMetricsAsync(
            entry,
            totalRequestsDelta: requestsDelta,
            downloadFailuresDelta: failuresDelta,
            skipIfAlreadyReady: status == TtsCacheEntryStatus.Generating,
            cancellationToken: cancellationToken);
    }

    private sealed record TimingFile(string AudioHash, TtsTimingMarker[] Markers, TtsTimingMarker[]? WordMarkers = null);

    public async Task<IReadOnlyList<TtsTimingMarker>?> ReadTimingAsync(
        string audioPath, CancellationToken cancellationToken = default)
        => (await ReadTimingDataAsync(audioPath, cancellationToken).ConfigureAwait(false)).SentenceMarkers;

    public async Task<(IReadOnlyList<TtsTimingMarker>? SentenceMarkers, IReadOnlyList<TtsTimingMarker>? WordMarkers)> ReadTimingDataAsync(
        string audioPath, CancellationToken cancellationToken = default)
    {
        try
        {
            var metadataPath = audioPath + ".timing.json";
            if (!File.Exists(metadataPath)) return (null, null);
            await using var metadata = File.OpenRead(metadataPath);
            var timing = await JsonSerializer.DeserializeAsync<TimingFile>(metadata, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (timing is null
                || (timing.Markers is not { Length: > 0 } && timing.WordMarkers is not { Length: > 0 }))
            {
                return (null, null);
            }
            await using var audio = File.OpenRead(audioPath);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(audio, cancellationToken).ConfigureAwait(false));
            if (!string.Equals(hash, timing.AudioHash, StringComparison.Ordinal))
                return (null, null);
            return (
                timing.Markers is { Length: > 0 } ? timing.Markers : null,
                timing.WordMarkers is { Length: > 0 } ? timing.WordMarkers : null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return (null, null); }
    }

    public Task WriteTimingAsync(string audioPath, string sourcePath,
        IReadOnlyList<TtsTimingMarker>? markers, CancellationToken cancellationToken = default)
        => WriteTimingAsync(audioPath, sourcePath, markers, null, cancellationToken);

    public async Task WriteTimingAsync(string audioPath, string sourcePath,
        IReadOnlyList<TtsTimingMarker>? markers, IReadOnlyList<TtsTimingMarker>? wordMarkers,
        CancellationToken cancellationToken = default)
    {
        if (markers is not { Count: > 0 } && wordMarkers is not { Count: > 0 }) return;
        var temporaryPath = audioPath + ".timing.tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using var source = File.OpenRead(sourcePath);
            var sourceHash = Convert.ToHexString(await SHA256.HashDataAsync(source, cancellationToken).ConfigureAwait(false));
            await using var audio = File.OpenRead(audioPath);
            var audioHash = Convert.ToHexString(await SHA256.HashDataAsync(audio, cancellationToken).ConfigureAwait(false));
            if (!string.Equals(sourceHash, audioHash, StringComparison.Ordinal)) return;
            await using (var metadata = File.Create(temporaryPath))
                await JsonSerializer.SerializeAsync(
                    metadata,
                    new TimingFile(
                        audioHash,
                        markers?.ToArray() ?? [],
                        wordMarkers is { Count: > 0 } ? wordMarkers.ToArray() : null),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, audioPath + ".timing.json", overwrite: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { /* Timing is optional; a cache error must not break audio playback. */ }
        finally { DeleteFileQuietly(temporaryPath); }
    }

    /// <summary>
    /// Copies a verified non-empty engine result into a temporary file, atomically
    /// renames it into the cache, records SQLite metadata, and enforces LRU capacity
    /// while preserving actively pinned files.
    /// </summary>
    public Task<string> WriteAsync(
        string bookKey,
        string chapterKey,
        string text,
        TtsOptions options,
        string sourcePath,
        CancellationToken cancellationToken = default)
        => WriteAsync(bookKey, chapterKey, text, options, sourcePath, recordSynthesisAsPrefetch: null, cancellationToken);

    public async Task<string> WriteAsync(
        string bookKey,
        string chapterKey,
        string text,
        TtsOptions options,
        string sourcePath,
        bool? recordSynthesisAsPrefetch,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("TTS 音频文件不存在。", sourcePath);

        var normalized = TtsOptions.Normalize(options);
        var cacheKey = GetCacheKey(text, normalized);
        var destination = GetCachePath(bookKey, chapterKey, text, normalized);
        var reqDelta = recordSynthesisAsPrefetch.HasValue ? 1L : 0L;
        var charsDelta = recordSynthesisAsPrefetch.HasValue ? Math.Max(0, text.Length) : 0L;
        var prefetchDelta = recordSynthesisAsPrefetch == true ? 1L : 0L;

        if (File.Exists(destination))
        {
            try
            {
                var existingInfo = new FileInfo(destination);
                if (existingInfo.Length > 0)
                {
                    var now = DateTimeOffset.UtcNow;
                    TrackKnownCachedPath(destination);
                    await _metadata.UpsertEntryAndRecordMetricsAsync(
                        BuildEntry(cacheKey, bookKey, chapterKey, destination, normalized, text.Length, existingInfo.Length,
                            TtsCacheEntryStatus.Ready, now, now),
                        totalRequestsDelta: reqDelta,
                        generatedCharactersDelta: charsDelta,
                        prefetchSuccessesDelta: prefetchDelta,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    Touch(destination);
                    return destination;
                }
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }

        var directory = Path.GetDirectoryName(destination);
        if (string.IsNullOrWhiteSpace(directory))
            throw new InvalidOperationException("TTS 缓存目录无效。");
        Directory.CreateDirectory(directory);

        var temporaryPath = destination + $".tmp-{Guid.NewGuid():N}";
        long expectedLength;
        long writtenLength;
        try
        {
            await using (var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                expectedLength = input.Length;
                if (expectedLength <= 0)
                    throw new InvalidDataException("TTS 音频文件为空。");
                await input.CopyToAsync(output, 81920, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                writtenLength = output.Length;
            }

            if (writtenLength <= 0 || writtenLength != expectedLength)
                throw new IOException("TTS 音频写入不完整。");

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, destination, overwrite: true);
            Touch(destination);
            TrackKnownCachedPath(destination);

            var now = DateTimeOffset.UtcNow;
            await _metadata.UpsertEntryAndRecordMetricsAsync(
                BuildEntry(cacheKey, bookKey, chapterKey, destination, normalized, text.Length, writtenLength,
                    TtsCacheEntryStatus.Ready, now, now),
                totalRequestsDelta: reqDelta,
                generatedCharactersDelta: charsDelta,
                prefetchSuccessesDelta: prefetchDelta,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            await EnforceCapacityAsync(destination, cancellationToken).ConfigureAwait(false);
            return destination;
        }
        catch
        {
            DeleteFileQuietly(temporaryPath);
            throw;
        }
    }

    public async Task DeleteBookAsync(
        string bookKey,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = Path.Combine(CacheRoot, "book_" + ShortHash(bookKey));
        if (Directory.Exists(path))
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsPinned(file))
                {
                    UntrackKnownCachedPath(file);
                    DeleteFileQuietly(file);
                }
            }
            foreach (var dir in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories)
                         .OrderByDescending(d => d.Length)
                         .Append(path)
                         .ToArray())
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir, recursive: false);
                }
                catch { }
            }
        }
        await _metadata.DeleteBookAsync(bookKey, cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearAllAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Directory.Exists(CacheRoot))
        {
            foreach (var bookDir in Directory.EnumerateDirectories(CacheRoot, "book_*", SearchOption.TopDirectoryOnly).ToArray())
            {
                foreach (var path in Directory.EnumerateFiles(bookDir, "*", SearchOption.AllDirectories).ToArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsPinned(path))
                    {
                        UntrackKnownCachedPath(path);
                        DeleteFileQuietly(path);
                    }
                }
                foreach (var dir in Directory.EnumerateDirectories(bookDir, "*", SearchOption.AllDirectories)
                             .OrderByDescending(d => d.Length)
                             .Append(bookDir)
                             .ToArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        if (!Directory.EnumerateFileSystemEntries(dir).Any())
                            Directory.Delete(dir, recursive: false);
                    }
                    catch { }
                }
            }
        }
        await _metadata.ClearEntriesAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<TtsCacheStatistics> GetStatisticsAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(CacheRoot))
            return Task.FromResult(new TtsCacheStatistics(0, 0));

        var fileCount = 0;
        long totalBytes = 0;
        foreach (var bookDirectory in Directory.EnumerateDirectories(
                     CacheRoot,
                     "book_*",
                     SearchOption.TopDirectoryOnly))
        {
            foreach (var path in EnumerateCacheFiles(bookDirectory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var length = new FileInfo(path).Length;
                    if (length <= 0) continue;
                    fileCount++;
                    totalBytes += length;
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }

        return Task.FromResult(new TtsCacheStatistics(fileCount, totalBytes));
    }

    public Task RecordRequestAsync(bool cacheHit, CancellationToken cancellationToken = default)
        => _metadata.IncrementMetricsAsync(
            totalRequestsDelta: 1,
            cacheHitsDelta: cacheHit ? 1 : 0,
            cancellationToken: cancellationToken);

    public Task RecordSynthesisSuccessAsync(int textLength, bool isPrefetch, CancellationToken cancellationToken = default)
        => _metadata.IncrementMetricsAsync(
            generatedCharactersDelta: Math.Max(0, textLength),
            prefetchSuccessesDelta: isPrefetch ? 1 : 0,
            cancellationToken: cancellationToken);

    public Task RecordDownloadFailureAsync(CancellationToken cancellationToken = default)
        => _metadata.IncrementMetricsAsync(
            downloadFailuresDelta: 1,
            cancellationToken: cancellationToken);

    public Task RecordCancelledBySeekAsync(int count = 1, CancellationToken cancellationToken = default)
        => count <= 0
            ? Task.CompletedTask
            : _metadata.IncrementMetricsAsync(cancelledBySeekDelta: count, cancellationToken: cancellationToken);

    public async Task<TtsCacheMetricsSnapshot> GetMetricsAsync(CancellationToken cancellationToken = default)
    {
        var stats = await GetStatisticsAsync(cancellationToken).ConfigureAwait(false);
        return await _metadata.GetMetricsAsync(stats.FileCount, stats.TotalBytes, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task ResetMetricsAsync(CancellationToken cancellationToken = default)
        => _metadata.ResetMetricsAsync(cancellationToken);

    public Task SavePlaybackCheckpointAsync(
        TtsPlaybackCheckpoint checkpoint,
        CancellationToken cancellationToken = default)
        => _metadata.SaveCheckpointAsync(checkpoint, cancellationToken);

    public Task<TtsPlaybackCheckpoint?> GetPlaybackCheckpointAsync(
        string? bookKey = null,
        CancellationToken cancellationToken = default)
        => _metadata.GetCheckpointAsync(bookKey, cancellationToken);

    /// <summary>
    /// Deletes only files below the process temp directory. Cached files are
    /// never accepted here, which makes cancellation cleanup safe.
    /// </summary>
    public void DeleteTemporaryFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var candidate = Path.GetFullPath(path);
            var relative = Path.GetRelativePath(_temporaryRoot, candidate);
            if (relative == ".."
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || Path.IsPathRooted(relative))
            {
                return;
            }

            DeleteFileQuietly(candidate);
        }
        catch { }
    }

    private async Task EnforceCapacityAsync(
        string protectedPath,
        CancellationToken cancellationToken)
    {
        await _capacityGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(CacheRoot)) return;

            var diskFiles = new Dictionary<string, (long Length, DateTime LastAccessUtc)>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = 0;
            foreach (var path in EnumerateCacheFiles(CacheRoot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var full = Path.GetFullPath(path);
                    var info = new FileInfo(full);
                    if (info.Length <= 0) continue;
                    diskFiles[full] = (info.Length, info.LastAccessTimeUtc);
                    totalBytes += info.Length;
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }

            CleanupStaleTemporaryFiles();

            if (totalBytes <= _maximumBytes) return;
            var keep = Path.GetFullPath(protectedPath);

            var orderedCandidates = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var dbCandidates = await _metadata.GetLruEvictionCandidatesAsync(cancellationToken).ConfigureAwait(false);
            foreach (var entry in dbCandidates)
            {
                var full = Path.GetFullPath(Path.Combine(CacheRoot, entry.RelativePath));
                if (diskFiles.ContainsKey(full) && seen.Add(full))
                    orderedCandidates.Add(full);
            }

            foreach (var untracked in diskFiles
                         .Where(pair => !seen.Contains(pair.Key))
                         .OrderBy(pair => pair.Value.LastAccessUtc)
                         .ThenBy(pair => pair.Key, StringComparer.Ordinal))
            {
                orderedCandidates.Add(untracked.Key);
            }

            foreach (var candidate in orderedCandidates)
            {
                if (string.Equals(candidate, keep, StringComparison.OrdinalIgnoreCase) || IsPinned(candidate))
                    continue;
                if (!diskFiles.TryGetValue(candidate, out var details)) continue;

                UntrackKnownCachedPath(candidate);
                DeleteFileQuietly(candidate);
                DeleteFileQuietly(candidate + ".timing.json");
                await _metadata.DeleteEntryByRelativePathAsync(
                    Path.GetRelativePath(CacheRoot, candidate),
                    cancellationToken).ConfigureAwait(false);

                totalBytes -= details.Length;
                if (totalBytes <= _maximumBytes) break;
            }
        }
        finally
        {
            _capacityGate.Release();
        }
    }

    private void CleanupStaleTemporaryFiles()
    {
        try
        {
            var cutoff = DateTime.UtcNow - StaleTempFileAge;
            foreach (var tmp in Directory.EnumerateFiles(CacheRoot, "*.tmp-*", SearchOption.AllDirectories))
            {
                try
                {
                    if (new FileInfo(tmp).LastWriteTimeUtc < cutoff)
                        DeleteFileQuietly(tmp);
                }
                catch { }
            }
        }
        catch { }
    }

    private async Task TryDeleteStaleMetadataAsync(
        string cacheKey,
        string bookKey,
        string chapterKey,
        CancellationToken cancellationToken)
    {
        try
        {
            await _metadata.DeleteEntryAsync(cacheKey, bookKey, chapterKey, cancellationToken).ConfigureAwait(false);
        }
        catch { }
    }

    private static IEnumerable<string> EnumerateCacheFiles(string root)
    {
        if (!Directory.Exists(root)) yield break;
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (CacheAudioExtensions.Contains(
                    Path.GetExtension(path),
                    StringComparer.OrdinalIgnoreCase))
            {
                yield return path;
            }
        }
    }

    private static void Touch(string path)
    {
        try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); }
        catch
        {
            // Cache access metadata is best effort and must never block playback.
        }
    }

    private static string ResolveDefaultCacheRoot()
    {
        string? baseDirectory;
        if (OperatingSystem.IsWindows())
        {
            baseDirectory = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);
        }
        else if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS())
        {
            // macOS/iOS convention: disposable caches live in Library/Caches.
            var home = Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile);
            baseDirectory = string.IsNullOrWhiteSpace(home)
                ? null
                : Path.Combine(home, "Library", "Caches");
        }
        else
        {
            baseDirectory = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
            if (string.IsNullOrWhiteSpace(baseDirectory)
                || !Path.IsPathRooted(baseDirectory))
            {
                var home = Environment.GetFolderPath(
                    Environment.SpecialFolder.UserProfile);
                baseDirectory = Path.Combine(home, ".cache");
            }
        }

        if (string.IsNullOrWhiteSpace(baseDirectory))
            baseDirectory = AppContext.BaseDirectory;
        return Path.Combine(baseDirectory, "Libzora", "tts");
    }

    private static string ShortHash(string value)
    {
        var hash = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(value ?? string.Empty)))
            .ToLowerInvariant();
        return hash[..16];
    }

    private static void DeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private TtsCacheEntryMetadata BuildEntry(
        string cacheKey,
        string bookKey,
        string chapterKey,
        string fullPath,
        TtsOptions normalized,
        int textLength,
        long fileSize,
        TtsCacheEntryStatus status,
        DateTimeOffset createdAt,
        DateTimeOffset lastAccessedAt)
        => new(
            CacheKey: cacheKey,
            BookKey: bookKey,
            ChapterKey: chapterKey,
            RelativePath: Path.GetRelativePath(CacheRoot, fullPath),
            Provider: normalized.Provider,
            Model: normalized.Model,
            Voice: normalized.Voice,
            Language: normalized.Language,
            AudioFormat: normalized.AudioFormat,
            TextLength: textLength,
            FileSize: fileSize,
            Status: status,
            CreatedAtUtc: createdAt,
            LastAccessedAtUtc: lastAccessedAt);

    private bool TrackKnownCachedPath(string path)
    {
        var full = Path.GetFullPath(path);
        lock (_pinGate) return !_knownCachedPaths.Add(full);
    }

    private bool UntrackKnownCachedPath(string path)
    {
        var full = Path.GetFullPath(path);
        lock (_pinGate) return _knownCachedPaths.Remove(full);
    }

    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class PinHandle(TtsCacheManager owner, string fullPath) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.UnpinFile(fullPath);
        }
    }
}
