using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class TtsCacheManager
{
    private const int MaximumPreparedManifestBytes = 256 * 1024;
    private const int MaximumPreparedSegments = 3000;

    // Manifests only contain hashed audio filenames, never text or credentials.
    // They live beside ordinary files so both Clear Cache and book deletion
    // remove them. Missing/evicted audio immediately invalidates the status.
    public bool IsChapterPrepared(string book, string chapter, TtsOptions options, string revision = "")
    {
        var marker = PreparedMarkerPath(book, chapter, options, revision);
        try
        {
            if (!File.Exists(marker) || new FileInfo(marker).Length is <= 0 or > MaximumPreparedManifestBytes)
                return false;
            var names = File.ReadAllLines(marker);
            if (names.Length is <= 0 or > MaximumPreparedSegments) return false;
            var extension = "." + TtsOptions.Normalize(options).AudioFormat;
            return names.All(name => IsPreparedName(name, extension)
                && new FileInfo(Path.Combine(Path.GetDirectoryName(marker)!, name)).Length > 0);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public async Task MarkChapterPreparedAsync(string book, string chapter, TtsOptions options,
        IReadOnlyCollection<string> audioPaths, CancellationToken cancellationToken, string revision = "")
    {
        if (audioPaths.Count is <= 0 or > MaximumPreparedSegments)
            throw new InvalidOperationException("本章音频片段过多，无法缓存。");
        var marker = PreparedMarkerPath(book, chapter, options, revision);
        var folder = Path.GetDirectoryName(marker)!;
        var extension = "." + TtsOptions.Normalize(options).AudioFormat;
        var names = audioPaths.Distinct(StringComparer.Ordinal).Select(path =>
        {
            var name = Path.GetFileName(path);
            if (!string.Equals(Path.GetDirectoryName(path), folder, StringComparison.Ordinal)
                || !IsPreparedName(name, extension) || new FileInfo(path).Length <= 0)
                throw new IOException("部分缓存音频不可用。");
            return name;
        }).ToArray();

        var temporary = marker + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllLinesAsync(temporary, names, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, marker, overwrite: true);
        }
        finally { DeleteFileQuietly(temporary); }
    }

    private string PreparedMarkerPath(string book, string chapter, TtsOptions options, string revision)
    {
        var anchor = GetCachePath(book, chapter, "libzora-offline-chapter-v1:" + revision, options);
        return Path.ChangeExtension(anchor, ".chapter-ready");
    }

    private static bool IsPreparedName(string name, string extension)
        => name.Length == 64 + extension.Length
            && name.EndsWith(extension, StringComparison.Ordinal)
            && name.AsSpan(0, 64).IndexOfAnyExcept("0123456789abcdef") < 0;
}
