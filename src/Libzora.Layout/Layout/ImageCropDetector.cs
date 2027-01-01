using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using SkiaSharp;

namespace Libzora.Layout;

/// <summary>
/// Detects tight non-white content bounds on scanned pages and comic images
/// so outer scan borders can be trimmed without re-encoding image files.
/// </summary>
public static class ImageCropDetector
{
    private const int MaxCachedEntries = 512;
    private const int PreviewDecodeMaxDimension = 400;
    private const int MaxNativePreviewPixels = 1024 * 1024;
    private const int MaxEncodedBytes = 256 * 1024 * 1024;
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, SKRect?> Cache = new(StringComparer.Ordinal);
    private static readonly Queue<string> InsertionOrder = new();
    // A foreground compose can catch up to its own neighbor prefetch. Serialize
    // matching keys without retaining a lock or an unfinished task per image.
    private static readonly SemaphoreSlim[] DecodeGates = Enumerable.Range(0, 32)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>
    /// Detects the tight non-white content bounds of a BGRA8888 pixel buffer
    /// as a normalized 0..1 rectangle with comfortable breathing padding.
    /// Returns null when margins are negligible or the page is blank/full-bleed.
    /// </summary>
    public static SKRect? DetectNormalizedCropBox(byte[] pixels, int width, int height, double padding = 0.025)
        => DetectPixels(pixels, width, height, padding, compositeWhite: false);

    private static SKRect? DetectPixels(ReadOnlySpan<byte> pixels, int width, int height, double padding, bool compositeWhite)
    {
        if (width < 16 || height < 16 || (long)width * height > pixels.Length / 4 || !double.IsFinite(padding)) return null;
        var step = width >= 400 ? 2 : 1;
        var rows = new int[(height + step - 1) / step];
        // PDF callers supply opaque BGRX; only premultiplied image previews carry alpha.
        static bool IsInk(ReadOnlySpan<byte> pixels, int i, bool compositeWhite)
        {
            var threshold = compositeWhite ? pixels[i + 3] - 13 : 242;
            return pixels[i] < threshold || pixels[i + 1] < threshold || pixels[i + 2] < threshold;
        }
        long totalInk = 0;
        for (var y = 0; y < height; y += step)
        {
            var rowOffset = y * width * 4;
            var rowIndex = y / step;
            for (var x = 0; x < width; x += step)
            {
                var idx = rowOffset + x * 4;
                if (!IsInk(pixels, idx, compositeWhite))
                    continue;
                rows[rowIndex]++;
                totalInk++;
            }
        }
        if (totalInk == 0) return null;
        var (firstRow, lastRow) = TrimOuterIslands(rows, totalInk);
        if (firstRow < 0) return null;

        var columns = new int[(width + step - 1) / step];
        long bandInk = 0;
        var inset = Math.Max(1, (int)Math.Round(rows.Length * 0.02));
        var bandFirst = Math.Max(firstRow, inset);
        var bandLast = Math.Min(lastRow, rows.Length - 1 - inset);
        if (bandFirst > bandLast) { bandFirst = firstRow; bandLast = lastRow; }
        for (var y = bandFirst * step; y <= bandLast * step && y < height; y += step)
        {
            var rowOffset = y * width * 4;
            for (var x = 0; x < width; x += step)
            {
                var idx = rowOffset + x * 4;
                if (IsInk(pixels, idx, compositeWhite))
                {
                    columns[x / step]++;
                    bandInk++;
                }
            }
        }
        var (firstColumn, lastColumn) = TrimOuterIslands(columns, bandInk);
        if (firstColumn < 0) return null;

        var left = firstColumn * step / (double)width;
        var top = firstRow * step / (double)height;
        var right = Math.Min(1, (lastColumn * step + step) / (double)width);
        var bottom = Math.Min(1, (lastRow * step + step) / (double)height);

        var pad = Math.Clamp(padding, 0, 0.05);
        left = Math.Clamp(left - pad, 0, 0.30);
        top = Math.Clamp(top - pad, 0, 0.30);
        right = Math.Clamp(right + pad, 0.70, 1.0);
        bottom = Math.Clamp(bottom + pad, 0.70, 1.0);

        var cropW = right - left;
        var cropH = bottom - top;
        if (cropW >= 0.96 && cropH >= 0.96) return null;
        if (cropW < 0.40 || cropH < 0.40) return null;
        return new SKRect((float)left, (float)top, (float)right, (float)bottom);
    }

    /// <summary>
    /// Computes and caches the normalized content crop rectangle for an on-disk
    /// image by decoding a small preview bitmap.
    /// </summary>
    public static SKRect? GetCachedImageCropBox(string path, float padding = 0.008f,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path) || !float.IsFinite(padding)) return null;
        padding = Math.Clamp(padding, 0, 0.05f);
        try
        {
            using var stream = File.OpenRead(path);
            var length = stream.Length;
            if (length is < 16 or > MaxEncodedBytes) return null;
            var modified = File.GetLastWriteTimeUtc(path);
            var key = Fingerprint(stream, padding, cancellationToken);
            var gate = DecodeGates[key[0] % DecodeGates.Length];
            gate.Wait(cancellationToken);
            try
            {
                lock (CacheLock)
                    if (Cache.TryGetValue(key, out var cached)) return cached;
                var diskPath = CachePath(stream.Name, key);
                if (!TryReadCrop(diskPath, out var crop))
                {
                    using var bitmap = DecodePreview(stream, cancellationToken);
                    if (bitmap is null) return null; // Never cache cancellation, decode errors or incomplete input.
                    cancellationToken.ThrowIfCancellationRequested();
                    crop = DetectPixels(bitmap.GetPixelSpan(), bitmap.Width, bitmap.Height, padding, compositeWhite: true);
                    var file = new FileInfo(path);
                    if (!file.Exists || file.Length != length || file.LastWriteTimeUtc != modified) return null;
                    WriteCrop(diskPath, crop);
                }
                lock (CacheLock)
                {
                    if (Cache.Count >= MaxCachedEntries) Cache.Remove(InsertionOrder.Dequeue());
                    InsertionOrder.Enqueue(key);
                    Cache[key] = crop;
                }
                return crop;
            }
            finally { gate.Release(); }
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            return null;
        }
    }

    // A new extraction can have exactly the same path, length and timestamp as an old
    // one. Hash the encoded file (not pixels), and decode from the same open handle.
    private static string Fingerprint(FileStream stream, float padding, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            for (long left = stream.Length; left > 0;)
            {
                token.ThrowIfCancellationRequested();
                var count = (int)Math.Min(buffer.Length, left);
                stream.ReadExactly(buffer, 0, count);
                hash.AppendData(buffer, 0, count);
                left -= count;
            }
            stream.Position = 0;
            BinaryPrimitives.WriteSingleLittleEndian(buffer, padding);
            hash.AppendData(buffer, 0, 4);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static SKBitmap? DecodePreview(FileStream stream, CancellationToken token)
    {
        Span<byte> signature = stackalloc byte[8];
        stream.ReadExactly(signature);
        stream.Position = 0;
        if (signature[0] == 0x89 && signature[1..].SequenceEqual("PNG\r\n\u001a\n"u8))
            return SampledPngDecoder.Decode(stream, PreviewDecodeMaxDimension, 0, 0, 0, 0, token);

        using var codec = SKCodec.Create(stream);
        if (codec is null) return null;
        var source = codec.Info;
        if (source.Width < 16 || source.Height < 16 || (long)source.Width * source.Height > 128 * 1024 * 1024) return null;
        var scale = Math.Min(1f, PreviewDecodeMaxDimension / (float)Math.Max(source.Width, source.Height));
        var size = codec.GetScaledDimensions(scale);
        if (size.Width < 16 || size.Height < 16 || (long)size.Width * size.Height > MaxNativePreviewPixels) return null;
        var target = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(target);
        try
        {
            if (codec.GetPixels(target, bitmap.GetPixels()) != SKCodecResult.Success) return null;
            var result = bitmap;
            bitmap = null;
            return result;
        }
        finally { bitmap?.Dispose(); }
    }

    // Persist only inside a prepared book's disposable reader cache. Never create
    // directories, follow cache links or write beside arbitrary source documents.
    private static string? CachePath(string path, string key)
    {
        for (var directory = new FileInfo(path).Directory; directory is not null; directory = directory.Parent)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            if (directory.Name.Length == 64 && directory.Name.All(Uri.IsHexDigit)
                && directory.Parent is { Name: "reader-cache" } parent && !parent.Attributes.HasFlag(FileAttributes.ReparsePoint)
                && File.Exists(Path.Combine(directory.FullName, ".libzora-extracted")))
                return Path.Combine(directory.FullName, $".libzora-crop-v1-{key}");
        }
        return null;
    }

    private static bool TryReadCrop(string? path, out SKRect? crop)
    {
        crop = null;
        if (path is null) return false;
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length != 16 || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            using var reader = new BinaryReader(File.OpenRead(path));
            var rect = new SKRect(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            if (rect == default) return true; // Valid blank/full-bleed page.
            if (rect.Left is not (>= 0 and <= .30f) || rect.Top is not (>= 0 and <= .30f)
                || rect.Right is not (>= .70f and <= 1) || rect.Bottom is not (>= .70f and <= 1)
                || rect.Width >= .96f && rect.Height >= .96f) return false;
            crop = rect;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void WriteCrop(string? path, SKRect? crop)
    {
        if (path is null) return;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var writer = new BinaryWriter(new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
            {
                var rect = crop.GetValueOrDefault();
                writer.Write(rect.Left);
                writer.Write(rect.Top);
                writer.Write(rect.Right);
                writer.Write(rect.Bottom);
            }
            File.Move(temp, path, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }

    private static (int First, int Last) TrimOuterIslands(int[] counts, long totalInk)
    {
        var first = 0;
        var last = counts.Length - 1;
        while (first < last && counts[first] == 0) first++;
        while (last > first && counts[last] == 0) last--;
        if (counts[first] == 0) return (-1, -1);

        var gapMin = Math.Max(3, (int)Math.Round(counts.Length * 0.03));
        var islandLimit = Math.Max(4, totalInk / 100);
        while (first < last)
        {
            var groupEnd = first;
            while (groupEnd <= last && counts[groupEnd] > 0) groupEnd++;
            var gapEnd = groupEnd;
            while (gapEnd <= last && counts[gapEnd] == 0) gapEnd++;
            if (gapEnd > last) break;
            long islandInk = 0;
            for (var index = first; index < groupEnd; index++) islandInk += counts[index];
            if (gapEnd - groupEnd < gapMin || islandInk > islandLimit) break;
            first = gapEnd;
        }
        while (last > first)
        {
            var groupStart = last;
            while (groupStart >= first && counts[groupStart] > 0) groupStart--;
            var gapStart = groupStart;
            while (gapStart >= first && counts[gapStart] == 0) gapStart--;
            if (gapStart < first) break;
            long islandInk = 0;
            for (var index = groupStart + 1; index <= last; index++) islandInk += counts[index];
            if (groupStart - gapStart < gapMin || islandInk > islandLimit) break;
            last = gapStart;
        }
        return (first, last);
    }
}
