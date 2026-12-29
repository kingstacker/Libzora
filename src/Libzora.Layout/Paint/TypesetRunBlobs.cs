using System.Runtime.CompilerServices;
using SkiaSharp;

namespace Libzora.Layout;

internal static class TypesetRunBlobs
{
    // A blob belongs to an immutable run. Weak keys let retired chapters go;
    // rotating two generations avoids flushing the visible page at capacity.
    // Never dispose an evicted blob while another canvas may be drawing it.
    private const int GenerationSize = 4096;
    private static readonly object Gate = new();
    private static ConditionalWeakTable<PlacedRun, SKTextBlob> _current = new(), _previous = new();
    private static int _insertions;

    public static SKTextBlob? Get(PlacedRun run, SKTypeface typeface, int count)
    {
        if (_current.TryGetValue(run, out var cached) || _previous.TryGetValue(run, out cached))
            return cached;
        var blob = Build(run, typeface, 0, count);
        if (blob is null) return null;
        lock (Gate)
        {
            if (_current.TryGetValue(run, out cached) || _previous.TryGetValue(run, out cached))
            {
                blob.Dispose();
                return cached;
            }
            if (_insertions == GenerationSize)
            {
                _previous = _current;
                _current = new();
                _insertions = 0;
            }
            _current.Add(run, blob);
            _insertions++;
        }
        return blob;
    }

    public static SKTextBlob? Build(PlacedRun run, SKTypeface typeface, int start, int count)
    {
        using var font = new SKFont(typeface, run.FontSize * run.Scale)
        {
            Subpixel = true,
            Edging = SKFontEdging.Antialias,
            Hinting = SKFontHinting.Slight,
        };
        using var builder = new SKTextBlobBuilder();
        var buffer = builder.AllocatePositionedRun(font, count);
        buffer.SetGlyphs(run.Glyphs.AsSpan(start, count));
#pragma warning disable CS0618 // SkiaSharp 3.119 has no non-obsolete accessor for positioned runs
        var positions = buffer.GetPositionSpan();
#pragma warning restore CS0618
        for (var i = 0; i < count; i++)
        {
            var index = start + i;
            positions[i] = new SKPoint(run.X[index], index < run.Y.Length ? run.Y[index] : 0f);
        }
        return builder.Build();
    }

    // Use exactly the hit-test geometry, including vertical and sideways text.
    public static IEnumerable<(int Start, int Count)> SelectedRanges(
        LayoutPage page, PlacedRun run, int count, List<SKRect> bands)
    {
        var start = -1;
        for (var i = 0; i < count; i++)
        {
            var rect = ChapterLayoutInteraction.GetGlyphRect(page, run, i);
            var selected = false;
            foreach (var band in bands)
            {
                if (!band.IntersectsWith(rect)) continue;
                selected = true;
                break;
            }
            if (selected)
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                yield return (start, i - start);
                start = -1;
            }
        }
        if (start >= 0) yield return (start, count - start);
    }
}
