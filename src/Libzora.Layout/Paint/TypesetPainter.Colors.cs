using SkiaSharp;

namespace Libzora.Layout;

public sealed partial class TypesetPainter
{
    private void PaintPublisherBoxes(SKCanvas canvas, LayoutPage page, bool dark)
    {
        if (page.Decorations.Count == 0) return;
        using var paint = new SKPaint();
        // Block slices are recorded after their lines. Paint in CSS layer order.
        foreach (var item in page.Decorations)
        {
            if (item.Kind != DecorationKind.BlockBackground || item.Fill is not { } fill) continue;
            paint.Color = PublisherFill(fill, dark);
            canvas.DrawRect(item.Rect, paint);
        }
        foreach (var item in page.Decorations)
        {
            if (item.Kind == DecorationKind.InlineBackground && item.Fill is { } fill)
                paint.Color = PublisherFill(fill, dark);
            else if (item.Kind is DecorationKind.BlockBorder or DecorationKind.BlockquoteBar)
                paint.Color = item.Fill is { Alpha: > 0 } edge ? ReadableInk(_theme.Background, edge, 3f)
                    : item.Fill ?? _theme.Muted;
            else continue;
            canvas.DrawRect(item.Rect, paint);
        }
    }

    private static SKColor PublisherFill(SKColor fill, bool dark)
    {
        if (!dark) return fill;
        fill.ToHsl(out var hue, out var saturation, out var lightness);
        // Keep the publisher's hue while limiting the glare of light paper bands.
        return SKColor.FromHsl(hue, saturation, Math.Clamp(lightness, 12f, 22f), fill.Alpha);
    }

    private SKColor PublisherInk(TypesetInlineStyle style, TypesetWritingMode mode, bool dark)
    {
        var ink = style.InlineInk ?? style.BlockInk;
        var paper = _theme.Background;
        if (mode == TypesetWritingMode.HorizontalTb)
        {
            if (style.BlockBackground is { } block) paper = Over(PublisherFill(block, dark), paper);
            if (style.InlineBackground is { } inline) paper = Over(PublisherFill(inline, dark), paper);
        }
        if (ink is null && paper == _theme.Background) return _theme.Text;
        return ReadableInk(paper, ink is { Alpha: > 0 } color ? color : _theme.Text, 4.5f);
    }

    private static SKColor Over(SKColor foreground, SKColor background)
    {
        if (foreground.Alpha == 255) return foreground;
        var alpha = foreground.Alpha;
        byte Channel(byte a, byte b) => (byte)((a * alpha + b * (255 - alpha) + 127) / 255);
        return new SKColor(Channel(foreground.Red, background.Red), Channel(foreground.Green, background.Green),
            Channel(foreground.Blue, background.Blue));
    }

    private static readonly float[] LinearChannels = Enumerable.Range(0, 256).Select(i =>
    {
        var c = i / 255f;
        return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }).ToArray();

    private static SKColor ReadableInk(SKColor paper, SKColor ink, float minimum)
    {
        static float Luminance(SKColor c) => 0.2126f * LinearChannels[c.Red]
            + 0.7152f * LinearChannels[c.Green] + 0.0722f * LinearChannels[c.Blue];
        var background = Luminance(paper) + 0.05f;
        bool Readable(SKColor c)
        {
            var foreground = Luminance(Over(c, paper)) + 0.05f;
            return Math.Max(background, foreground) >= minimum * Math.Min(background, foreground);
        }
        if (Readable(ink)) return ink;
        ink.ToHsl(out var hue, out var saturation, out var lightness);
        var end = background < 0.22913f ? 100f : 0f; // Equal black/white contrast at sqrt(.05 * 1.05).
        var best = end == 100f ? SKColors.White : SKColors.Black;
        for (var i = 0; i < 8; i++)
        {
            var mid = (lightness + end) / 2f;
            var candidate = SKColor.FromHsl(hue, saturation, mid);
            if (Readable(candidate))
            {
                best = candidate;
                end = mid;
            }
            else lightness = mid;
        }
        return best;
    }
}
