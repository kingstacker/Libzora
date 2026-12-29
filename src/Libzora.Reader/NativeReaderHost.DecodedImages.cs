using Libzora.Core;
using Libzora.Layout;
using SkiaSharp;

namespace Libzora;

public sealed partial class NativeReaderHost
{
    private long DecodedImageBudget => ImageBudget(ReadingCacheMode, _settings.MangaMode, UseCachedScrollRendering || OperatingSystem.IsIOS());

    internal static long ImageBudget(ReaderCacheMode mode, bool manga, bool ios)
    {
        var desktop = mode switch
        {
            ReaderCacheMode.Performance => 128,
            ReaderCacheMode.Compact => manga ? 48 : 24,
            _ => manga ? 96 : 48,
        };
        return desktop * MiB / (ios ? 2 : 1);
    }

    // SourceCrop is normalized against the *whole* scan. In particular, the
    // last sliver of a long webtoon needs the same resolution as its first page.
    internal static int ImageDimension(PlacedImage image, double scale)
    {
        var width = image.Rect.Width;
        var height = image.Rect.Height;
        if (Math.Abs(image.RotationDegrees - 90f) < 0.01f) (width, height) = (height, width);
        if (image.SourceCrop is { Width: > 0, Height: > 0 } crop)
        {
            width /= crop.Width;
            height /= crop.Height;
        }
        var edge = Math.Max(width, height) * scale;
        if (!(edge > 0) || !double.IsFinite(edge)) return ImageDecodeMaxDimension;
        // Round up to stable steps so minor zoom and window changes do not
        // repeatedly reopen a scan. The byte limit is applied with its real aspect.
        var step = edge <= 512 ? 64 : edge <= 2048 ? 128 : 512;
        return (int)Math.Min(32768, Math.Ceiling(edge / step) * step);
    }

    private static readonly Dictionary<string, SKSizeI> ImageSources = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, List<SKImage>> RetiredImages = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, PendingDecode> PendingImageDecodes = new(StringComparer.OrdinalIgnoreCase);
    private static long _decodedImageBytes;
    private static long _imageCacheBudget = ImageBudget(ReaderCacheMode.Smart, false, OperatingSystem.IsIOS());
    private static long _imageCacheEpoch;
    internal static long ImageCacheEpoch => Interlocked.Read(ref _imageCacheEpoch);

    private sealed class PendingDecode(string path, int dimension, long budget, long epoch,
        bool neighbour, CancellationToken token)
    {
        public bool Foreground;
        public long Epoch { get; } = epoch;
        public bool MayHaveSkipped => neighbour || token.IsCancellationRequested;
        public Lazy<SKImage?> Result { get; } = new(() => DecodeAndCacheImage(path, dimension, budget, epoch, neighbour, token));
    }

    // The table preview renderer also pins all paths, but has no placement
    // information. Keep its high-resolution default and the shared byte cap.
    private static SKImage? ResolveImage(string path)
    {
        var budget = Interlocked.Read(ref _imageCacheBudget);
        return ResolveDecodedImage(path, ImageDecodeMaxDimension,
            budget > 0 ? budget : ImageBudget(ReaderCacheMode.Smart, false, OperatingSystem.IsIOS()));
    }

    private static bool WarmPaginatedImage(PlacedImage image, double scale, long budget, long epoch, CancellationToken token)
    {
        using var pin = PinImages([image.Path]);
        return ResolveDecodedImage(image.Path, ImageDimension(image, scale), budget,
            warmEpoch: epoch, neighbour: true, token: token) is not null;
    }

    private static bool HasImageLocked(string path, int dimension, long budget)
    {
        if (!ImageCache.TryGetValue(path, out var entry)) return false;
        var target = FitImageInfo(ImageSources[path], dimension, budget / 2);
        return entry.Image.Width >= target.Width && entry.Image.Height >= target.Height
            && ImageBytes(entry.Image) <= budget;
    }

    // Always called with a path pin. A foreground draw can adopt a warm decode
    // even when navigation cancelled the initiating worker. No IO under the lock.
    internal static SKImage? ResolveDecodedImage(string path, int dimension, long budget,
        bool cachedOnly = false, long? warmEpoch = null, bool neighbour = false, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var foreground = warmEpoch is null && !cachedOnly;
        while (true)
        {
            PendingDecode pending;
            bool joined;
            lock (ImageCacheLock)
            {
                if (token.IsCancellationRequested || warmEpoch is { } epoch && epoch != _imageCacheEpoch) return null;
                if (!cachedOnly) _imageCacheBudget = budget;
                if (HasImageLocked(path, dimension, budget))
                {
                    var image = ImageCache[path].Image;
                    if (foreground) ImageCache[path] = (image, ++_imageCacheTick);
                    return image;
                }
                if (cachedOnly) return null;
                joined = PendingImageDecodes.TryGetValue(path, out pending!);
                if (!joined)
                    PendingImageDecodes[path] = pending = new(path, dimension, budget, _imageCacheEpoch, neighbour, token);
                pending.Foreground |= foreground;
            }
            SKImage? decoded;
            try { decoded = pending.Result.Value; }
            finally
            {
                lock (ImageCacheLock)
                    if (PendingImageDecodes.GetValueOrDefault(path) == pending)
                        PendingImageDecodes.Remove(path);
            }
            if (!foreground || !joined) return decoded;
            // A neighbour may have declined this scan, or been requested at a
            // lower resolution. Recheck before starting one foreground upgrade.
            lock (ImageCacheLock)
            {
                if (decoded is not null && pending.Epoch != _imageCacheEpoch) return decoded;
                if (decoded is null && pending.Epoch == _imageCacheEpoch && !pending.MayHaveSkipped) return null;
                if (HasImageLocked(path, dimension, budget)) return ImageCache[path].Image;
            }
        }
    }

    private static SKImage? DecodeAndCacheImage(string path, int dimension, long budget, long epoch,
        bool neighbour, CancellationToken token)
    {
        using var bitmap = DecodeBitmap(path, dimension, budget / 2, neighbour, out var source);
        if (bitmap is null) return null;
        // Skia shares the immutable pixels; disposing the bitmap does not copy
        // or invalidate an image currently borrowed by the painter.
        bitmap.SetImmutable();
        lock (ImageCacheLock)
        {
            var foreground = PendingImageDecodes[path].Foreground;
            if (!foreground && (token.IsCancellationRequested || epoch != _imageCacheEpoch)) return null;
            var image = SKImage.FromBitmap(bitmap);
            if (image is null) return null;
            _decodedImageBytes += ImageBytes(image);
            if (epoch != _imageCacheEpoch)
            {
                // A trim overtook an active paint. Let it finish without
                // repopulating a suspended reader's cache.
                RetireLocked(path, image);
                return image;
            }
            if (ImageCache.TryGetValue(path, out var previous)) RetireLocked(path, previous.Image);
            ImageCache[path] = (image, ++_imageCacheTick);
            ImageSources[path] = source;
            TrimImageCacheLocked();
            return image;
        }
    }

    // Pins belong to paths, not cache slots. A zoom upgrade may replace a slot
    // while another canvas still draws its previous image. Account for both
    // generations until the final path pin is released.
    private static void RetireLocked(string path, SKImage image)
    {
        if (!RetiredImages.TryGetValue(path, out var images)) RetiredImages[path] = images = [];
        images.Add(image);
    }

    private static long ImageBytes(SKImage image) => (long)image.Width * image.Height * 4;

    private static void ReleaseImageLocked(SKImage image)
    {
        _decodedImageBytes -= ImageBytes(image);
        image.Dispose();
    }

    internal static void TrimDecodedImages(long targetBytes)
    {
        lock (ImageCacheLock)
        {
            Interlocked.Increment(ref _imageCacheEpoch);
            _imageCacheBudget = Math.Max(0, targetBytes);
            TrimImageCacheLocked();
        }
    }

    private static void TrimImageCacheLocked()
    {
        while (ImageCache.Count > ImageCacheCapacity || _decodedImageBytes > _imageCacheBudget)
        {
            string? oldestKey = null;
            var oldestUse = long.MaxValue;
            foreach (var entry in ImageCache)
            {
                if (ImagePins.ContainsKey(entry.Key) || entry.Value.UsedAt >= oldestUse) continue;
                oldestUse = entry.Value.UsedAt;
                oldestKey = entry.Key;
            }
            if (oldestKey is null || !ImageCache.Remove(oldestKey, out var stale)) break;
            ImageSources.Remove(oldestKey);
            ReleaseImageLocked(stale.Image);
        }
    }

    internal static IDisposable PinImages(IEnumerable<string> paths)
    {
        var pinned = paths.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        lock (ImageCacheLock)
            foreach (var path in pinned) ImagePins[path] = ImagePins.GetValueOrDefault(path) + 1;
        return new ImagePin(pinned);
    }

    private sealed class ImagePin(string[] paths) : IDisposable
    {
        private string[]? _paths = paths;

        public void Dispose()
        {
            var released = Interlocked.Exchange(ref _paths, null);
            if (released is null) return;
            lock (ImageCacheLock)
            {
                foreach (var path in released)
                {
                    if (--ImagePins[path] > 0) continue;
                    ImagePins.Remove(path);
                    if (RetiredImages.Remove(path, out var images))
                        foreach (var image in images) ReleaseImageLocked(image);
                }
                TrimImageCacheLocked();
            }
        }
    }
}
