using System.Runtime.CompilerServices;
using Libzora.Layout;
using SkiaSharp;

namespace Libzora.Reader;

/// <summary>Scrubber previews use the same resource boundary as normal chapter rendering.</summary>
public static class MangaThumbnail
{
    // Scrubbing can generate dozens of requests a second. Only one decoder may be in
    // flight; superseded requests can leave the queue without allocating any pixels.
    private static readonly SemaphoreSlim Gate = new(1, 1);
    // The weak key shares the bounded chapter cache's lifetime. Do not reopen
    // every image header for each pointer move in a long multi-panel chapter.
    private static readonly ConditionalWeakTable<ChapterContent, double[]> StripWeights = new();
    private static readonly LinkedList<(string Path, long Stamp, long Size, int Bands, int Band, byte[] Data)> Recent = new();

    public static async Task<byte[]?> LoadAsync(string chapterPath, double fraction, CancellationToken cancellationToken, bool webtoon = false)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Load(chapterPath, fraction, cancellationToken, webtoon), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or System.Xml.XmlException or NotSupportedException)
        {
            return null;
        }
        finally { Gate.Release(); }
    }

    private static byte[]? Load(string chapterPath, double fraction, CancellationToken token, bool webtoon)
    {
        if (string.IsNullOrWhiteSpace(chapterPath) || !File.Exists(chapterPath)) return null;
        var chapter = NativeReaderChapterContentCache.Shared.Load(chapterPath, false, null, token);
        var panels = chapter.Blocks.SelectMany(block => block.Items)
            .Where(item => item.Kind == InlineKind.Image && !item.Ghost && !string.IsNullOrEmpty(item.ImagePath)).ToArray();
        if (panels.Length == 0) return null;
        fraction = double.IsFinite(fraction) ? Math.Clamp(fraction, 0, 1) : 0;
        // Page seeks round in the [0, count - 1] coordinate system. In a strip,
        // equal-width panels occupy space in proportion to their aspect ratios.
        var index = (int)Math.Round(fraction * (panels.Length - 1));
        var band = 0;
        var bands = 1;
        if (webtoon)
        {
            if (!StripWeights.TryGetValue(chapter, out var weights))
            {
                weights = new double[panels.Length];
                for (var i = 0; i < panels.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    using var codec = SKCodec.Create(panels[i].ImagePath!);
                    if (codec is not null && codec.Info.Width > 0)
                        weights[i] = codec.Info.Height / (double)codec.Info.Width;
                }
                if (weights.All(weight => weight > 0)) StripWeights.Add(chapter, weights);
            }
            var total = weights.Sum();
            if (total <= 0) return null;
            var offset = total * fraction;
            for (var i = 0; i < weights.Length; i++)
            {
                if (weights[i] <= 0) continue;
                index = i;
                bands = Math.Clamp((int)Math.Floor(weights[i] / 1.5), 1, 256);
                band = Math.Clamp((int)(offset / weights[i] * bands), 0, bands - 1);
                if (offset < weights[i]) break;
                offset -= weights[i];
            }
        }
        var file = new FileInfo(panels[index].ImagePath!);
        if (!file.Exists) return null;
        var stamp = file.LastWriteTimeUtc.Ticks;
        var size = file.Length;
        token.ThrowIfCancellationRequested();
        for (var node = Recent.First; node is not null; node = node.Next)
        {
            var entry = node.Value;
            if (entry.Path != file.FullName || entry.Stamp != stamp || entry.Size != size || entry.Band != band || entry.Bands != bands) continue;
            Recent.Remove(node);
            Recent.AddFirst(node);
            return entry.Data;
        }

        using var bitmap = bands == 1 ? NativeReaderImageDecoder.Decode(file.FullName, 300, token)
            : NativeReaderImageDecoder.DecodeBand(file.FullName, band / (float)bands, (band + 1f) / bands,
                180, 60_000, token, out _);
        if (bitmap is null) return null;
        token.ThrowIfCancellationRequested();
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        if (data is null) return null;
        var png = data.ToArray();
        token.ThrowIfCancellationRequested();
        Recent.AddFirst((file.FullName, stamp, size, bands, band, png));
        if (Recent.Count > 8) Recent.RemoveLast();
        return png;
    }
}
