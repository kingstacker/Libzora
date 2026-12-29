using Libzora.Layout;
using SkiaSharp;

namespace Libzora;

/// <summary>Worker-only decoding for manga sheets, strip slices and thumbnails.</summary>
public static class NativeReaderImageDecoder
{
    internal const int MaximumPixels = 16_000_000;
    private const int MaximumEdge = 8192;

    /// <summary>Returns a caller-owned bitmap, never larger than the requested long edge.</summary>
    public static SKBitmap? Decode(string path, int maxDimension, CancellationToken cancellationToken = default)
        => maxDimension < 1 ? null : DecodeCore(path, 0, 1, maxDimension, MaximumPixels, true,
            cancellationToken, out _);

    // Band is in normalized source coordinates. The returned range includes
    // partially covered edge rows so adjacent slices share the same boundary.
    internal static SKBitmap? DecodeBand(string path, float top, float bottom, int pixelWidth, int maxPixels,
        CancellationToken token, out SKRect decodedRange)
        => DecodeCore(path, top, bottom, pixelWidth, maxPixels, false, token, out decodedRange);

    private static SKBitmap? DecodeCore(string path, float top, float bottom, int requested, int maxPixels,
        bool fitLongEdge, CancellationToken token, out SKRect decodedRange)
    {
        decodedRange = default;
        token.ThrowIfCancellationRequested();
        if (!(top >= 0 && top < bottom && bottom <= 1) || requested <= 0 || maxPixels <= 0) return null;
        try
        {
            using var stream = File.OpenRead(path);
            using var codec = SKCodec.Create(stream);
            if (codec is null) return null;
            var source = codec.Info;
            if (source.Width is <= 0 or > 65535 || source.Height is <= 0 or > 1_000_000
                || (long)source.Width * source.Height > 256_000_000) return null;
            var first = Math.Clamp((int)Math.Floor(top * (double)source.Height), 0, source.Height - 1);
            var end = Math.Clamp((int)Math.Ceiling(bottom * (double)source.Height), first + 1, source.Height);
            var rows = end - first;
            decodedRange = new SKRect(0, first / (float)source.Height, 1, end / (float)source.Height);
            var longer = Math.Max(source.Width, rows);
            var scale = Math.Min(1, requested / (double)(fitLongEdge ? longer : source.Width));
            scale = Math.Min(scale, MaximumEdge / (double)longer);
            scale = Math.Min(scale, Math.Sqrt(Math.Min(maxPixels, MaximumPixels) / ((double)source.Width * rows)));
            var width = Math.Max(1, (int)Math.Floor(source.Width * scale + 1e-7));
            var height = Math.Max(1, (int)Math.Floor(rows * scale + 1e-7));
            var target = Bgra(width, height);
            token.ThrowIfCancellationRequested();

            if (codec.EncodedFormat == SKEncodedImageFormat.Png)
            {
                // SKCodec.GetScaledDimensions returns the original PNG size. Never
                // allocate that buffer for a reduced or partial decode.
                if (source.Width != width || source.Height != height)
                {
                    var png = SampledPngDecoder.TryDecode(path, width, height, first, end, token);
                    if (png is not null) return png;
                    // Unsupported PNG variants may use the bounded fallback below.
                }
            }
            else if (codec.EncodedFormat == SKEncodedImageFormat.Jpeg)
            {
                // Round up to a native JPEG sample, not down to a blurry nearest
                // sample. Only the requested scanlines survive in the cache.
                var size = codec.GetScaledDimensions((float)(Math.Ceiling(scale * 8) / 8));
                var info = Bgra(size.Width, size.Height);
                if (size.Width > 0 && size.Height > 0 && codec.StartScanlineDecode(info) == SKCodecResult.Success)
                {
                    var y0 = Math.Clamp((int)Math.Floor(top * (double)size.Height), 0, size.Height - 1);
                    var y1 = Math.Clamp((int)Math.Ceiling(bottom * (double)size.Height), y0 + 1, size.Height);
                    decodedRange = new SKRect(0, y0 / (float)size.Height, 1, y1 / (float)size.Height);
                    return ReadJpegBand(codec, info, y0, y1, target, token);
                }
            }

            // Other codecs (notably WebP) may support arbitrary native scaling.
            // Decode a bounded full frame and map the original crop at draw time.
            var fullSize = codec.GetScaledDimensions((float)scale);
            if (fullSize.Width <= 0 || fullSize.Height <= 0
                || (long)fullSize.Width * fullSize.Height > MaximumPixels) return null;
            token.ThrowIfCancellationRequested();
            var full = new SKBitmap(Bgra(fullSize.Width, fullSize.Height));
            try
            {
                if (codec.GetPixels(full.Info, full.GetPixels()) != SKCodecResult.Success) return null;
                token.ThrowIfCancellationRequested();
                if (first == 0 && end == source.Height && full.Width == width && full.Height == height)
                {
                    var result = full;
                    full = null;
                    return result;
                }
                var src = new SKRect(0, decodedRange.Top * full.Height, full.Width, decodedRange.Bottom * full.Height);
                var output = new SKBitmap(target);
                using var canvas = new SKCanvas(output);
                canvas.DrawBitmap(full, src, new SKRect(0, 0, width, height));
                return output;
            }
            finally { full?.Dispose(); }
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            return null;
        }
    }

    private static SKImageInfo Bgra(int width, int height) =>
        new(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);

    private static SKBitmap? ReadJpegBand(SKCodec codec, SKImageInfo info, int first, int end,
        SKImageInfo target, CancellationToken token)
    {
        for (var skipped = 0; skipped < first; skipped += 256)
        {
            token.ThrowIfCancellationRequested();
            if (!codec.SkipScanlines(Math.Min(first - skipped, 256))) return null;
        }
        var rows = end - first;
        var output = new SKBitmap(target);
        try
        {
            if (rows == target.Height && info.Width == target.Width)
            {
                for (var y = 0; y < rows; y += 128)
                {
                    token.ThrowIfCancellationRequested();
                    var count = Math.Min(128, rows - y);
                    if (codec.GetScanlines(output.GetPixels() + y * output.RowBytes, count, output.RowBytes) != count)
                        return null;
                }
            }
            else
            {
                // Subsampling bottoms out at 1/8. Resample the residual in
                // bounded stripes, even for extremely tall thumbnail sources.
                var stripeRows = Math.Clamp(1_048_576 / info.RowBytes, 1, 256);
                using var stripe = new SKBitmap(Bgra(info.Width, stripeRows));
                using var canvas = new SKCanvas(output);
                for (var y = 0; y < rows; y += stripeRows)
                {
                    token.ThrowIfCancellationRequested();
                    var count = Math.Min(stripeRows, rows - y);
                    if (codec.GetScanlines(stripe.GetPixels(), count, stripe.RowBytes) != count) return null;
                    using var image = SKImage.FromBitmap(stripe);
                    canvas.DrawImage(image, new SKRect(0, 0, info.Width, count),
                        new SKRect(0, target.Height * (y / (float)rows), target.Width, target.Height * ((y + count) / (float)rows)),
                        new SKSamplingOptions(SKFilterMode.Linear));
                }
            }
            var result = output;
            output = null;
            return result;
        }
        finally { output?.Dispose(); }
    }
}
