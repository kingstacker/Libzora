using SkiaSharp;

namespace Libzora.Layout;

internal static class TypesetResumeMarkerPainter
{
    private const string DefaultLabel = "上次阅读位置";

    public static SKColor TintColor(SKColor background) =>
        IsDark(background)
            ? new SKColor(0xF5, 0x9E, 0x0B, 42)
            : new SKColor(0xD9, 0x77, 0x06, 36);

    public static SKColor AccentColor(SKColor background) =>
        IsDark(background)
            ? new SKColor(0xF5, 0x9E, 0x0B, 238)
            : new SKColor(0xD9, 0x77, 0x06, 238);

    public static void PaintTint(SKCanvas canvas, TypesetResumeMarker marker, SKColor background)
    {
        // Plant the indicator cleanly at the position start rather than tinting
        // across the paragraph body; keep a subtle start-character anchor accent.
        if (marker.IsImage || marker.AnchorRect.Width <= 0 || marker.AnchorRect.Height <= 0)
        {
            return;
        }

        using var tint = new SKPaint
        {
            Color = TintColor(background),
            Style = SKPaintStyle.Fill,
            IsAntialias = true,
        };
        canvas.DrawRoundRect(marker.AnchorRect, 2.5f, 2.5f, tint);
    }

    public static void PaintIndicator(
        SKCanvas canvas,
        LayoutPage page,
        TypesetResumeMarker marker,
        SKColor background,
        TypesetFontLibrary? fonts = null)
    {
        var accent = AccentColor(background);
        var label = string.IsNullOrWhiteSpace(marker.Label) ? DefaultLabel : marker.Label.Trim();
        var anchor = marker.AnchorRect;
        if (anchor.Width <= 0 || anchor.Height <= 0)
        {
            return;
        }

        if (marker.IsImage)
        {
            var imgX = page.WritingMode == TypesetWritingMode.VerticalRl
                ? Math.Clamp(anchor.Right - 14f, 6f, Math.Max(6f, page.Width - 10f))
                : Math.Clamp(anchor.Left + 10f, 6f, Math.Max(6f, page.Width - 10f));
            var imgBaseY = Math.Clamp(anchor.Top + 26f, 22f, Math.Max(22f, page.Height - 4f));
            PaintPlantedFlag(canvas, page, imgX, Math.Max(4f, imgBaseY - 22f), imgBaseY, label, accent, background, fonts);
            return;
        }

        if (page.WritingMode == TypesetWritingMode.VerticalRl)
        {
            // Plant the flagpole at the top-start edge of the vertical column.
            var poleX = Math.Clamp(anchor.Right + 2.5f, 4f, Math.Max(4f, page.Width - 6f));
            var poleBottom = Math.Clamp(anchor.Bottom, 16f, Math.Max(16f, page.Height - 4f));
            var poleTop = Math.Clamp(anchor.Top - 16f, 3f, Math.Max(3f, poleBottom - 12f));
            PaintPlantedFlag(canvas, page, poleX, poleTop, poleBottom, label, accent, background, fonts);
            return;
        }

        // Horizontal text: plant the flagpole directly at the start of the anchor line.
        var hPoleX = Math.Clamp(anchor.Left - 3f, 3.5f, Math.Max(3.5f, page.Width - 6f));
        var hPoleBottom = Math.Clamp(anchor.Bottom, 14f, Math.Max(14f, page.Height - 3f));
        var hPoleTop = Math.Clamp(anchor.Top - 16f, 3f, Math.Max(3f, hPoleBottom - 14f));
        PaintPlantedFlag(canvas, page, hPoleX, hPoleTop, hPoleBottom, label, accent, background, fonts);
    }

    private static void PaintPlantedFlag(
        SKCanvas canvas,
        LayoutPage page,
        float poleX,
        float poleTop,
        float poleBottom,
        string label,
        SKColor accent,
        SKColor background,
        TypesetFontLibrary? fonts)
    {
        const float poleWidth = 2f;
        const float badgeHeight = 16f;
        const float flagIconWidth = 8.5f;
        const float flagIconHeight = 8.5f;
        const float horizontalPad = 5.5f;
        const float iconGap = 3.5f;

        using var fill = new SKPaint
        {
            Color = accent,
            Style = SKPaintStyle.Fill,
            IsAntialias = true,
        };
        using var halo = new SKPaint
        {
            Color = background.WithAlpha(215),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1f,
            IsAntialias = true,
        };

        // 1. Flagpole planted down to the start baseline with a tiny base dot.
        var poleRect = new SKRect(poleX - poleWidth * 0.5f, poleTop, poleX + poleWidth * 0.5f, poleBottom);
        canvas.DrawRoundRect(poleRect, 1f, 1f, fill);
        canvas.DrawCircle(poleX, poleBottom, 2.2f, fill);

        // 2. Measure the "上次阅读位置" label using a font that covers its glyphs.
        using var font = ResolveLabelFont(page, label, fonts);
        var textWidth = font.MeasureText(label);
        var badgeWidth = horizontalPad + flagIconWidth + iconGap + textWidth + horizontalPad;
        var badgeTop = Math.Clamp(poleTop - 1f, 2f, Math.Max(2f, page.Height - badgeHeight - 2f));
        var preferredLeft = poleX - poleWidth * 0.5f;
        var badgeLeft = preferredLeft + badgeWidth <= page.Width - 4f
            ? Math.Max(3f, preferredLeft)
            : Math.Max(3f, Math.Min(page.Width - badgeWidth - 4f, poleX - badgeWidth + poleWidth * 0.5f));
        var badgeRect = new SKRect(badgeLeft, badgeTop, badgeLeft + badgeWidth, badgeTop + badgeHeight);

        // Draw pill/flag banner attached to the pole.
        canvas.DrawRoundRect(badgeRect, 4.5f, 4.5f, fill);
        canvas.DrawRoundRect(badgeRect, 4.5f, 4.5f, halo);

        var foreground = IsDark(accent) ? SKColors.White : new SKColor(0x1C, 0x19, 0x17, 255);
        using var fgPaint = new SKPaint
        {
            Color = foreground,
            Style = SKPaintStyle.Fill,
            IsAntialias = true,
        };
        using var fgStroke = new SKPaint
        {
            Color = foreground,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.2f,
            StrokeCap = SKStrokeCap.Round,
            IsAntialias = true,
        };

        // 3. Crisp planted flag glyph inside the banner (pole + pennant).
        var iconLeft = badgeRect.Left + horizontalPad;
        var iconTop = badgeRect.MidY - flagIconHeight * 0.5f;
        canvas.DrawLine(iconLeft + 1f, iconTop, iconLeft + 1f, iconTop + flagIconHeight, fgStroke);
        using var pennant = new SKPath();
        pennant.MoveTo(iconLeft + 1.4f, iconTop + 0.3f);
        pennant.LineTo(iconLeft + flagIconWidth, iconTop + 2.6f);
        pennant.LineTo(iconLeft + 1.4f, iconTop + 5.2f);
        pennant.Close();
        canvas.DrawPath(pennant, fgPaint);

        // 4. Label text ("上次阅读位置").
        var metrics = font.Metrics;
        var baselineY = badgeRect.MidY - (metrics.Ascent + metrics.Descent) * 0.5f;
        canvas.DrawText(label, iconLeft + flagIconWidth + iconGap, baselineY, SKTextAlign.Left, font, fgPaint);
    }

    private static SKFont ResolveLabelFont(LayoutPage page, string label, TypesetFontLibrary? fonts)
    {
        SKTypeface? typeface = null;
        var sampleChar = label.FirstOrDefault(ch => !char.IsWhiteSpace(ch));
        if (fonts is not null)
        {
            foreach (var run in page.Runs)
            {
                if (string.IsNullOrWhiteSpace(run.FontPath)) continue;
                var candidate = fonts.GetTypeface(run.FontPath);
                if (sampleChar == default || candidate.ContainsGlyph(sampleChar))
                {
                    typeface = candidate;
                    break;
                }
            }
        }
        if (typeface is null && sampleChar != default)
        {
            typeface = SKFontManager.Default.MatchCharacter(sampleChar);
        }
        return new SKFont(typeface ?? SKTypeface.Default, 9.5f)
        {
            Subpixel = true,
            Edging = SKFontEdging.Antialias,
        };
    }

    private static bool IsDark(SKColor color) =>
        (0.299f * color.Red + 0.587f * color.Green + 0.114f * color.Blue) < 128f;
}
