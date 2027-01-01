using SkiaSharp;

namespace Libzora.Layout;

public sealed class TypesetPaintTheme
{
    public static readonly TypesetPaintTheme Paper = new()
    {
        Background = new SKColor(0xFF, 0xFF, 0xFF),
        Text = new SKColor(0x11, 0x11, 0x11),
        Muted = new SKColor(0x22, 0x22, 0x22),
        Selection = new SKColor(0x00, 0x00, 0x00),
        SelectionText = new SKColor(0xFF, 0xFF, 0xFF),
        Highlight = new SKColor(0xE8, 0xE8, 0xE4),
        SearchMark = new SKColor(0xD8, 0xD8, 0xD0),
        Rule = new SKColor(0x22, 0x22, 0x22, 0x3D),
    };

    public SKColor Background { get; init; }
    public SKColor Text { get; init; }
    public SKColor Muted { get; init; }
    public SKColor Selection { get; init; }
    public SKColor SelectionText { get; init; }
    public SKColor Highlight { get; init; }
    public SKColor SearchMark { get; init; }
    public SKColor Rule { get; init; }
}

public sealed record TypesetResumeMarker(
    SKRect AnchorRect,
    IReadOnlyList<SKRect>? HighlightBands = null,
    bool IsImage = false,
    string? Label = null);

/// <summary>
/// One painted page: overlay bands (selection/annotations/search), structural
/// decorations, images and finally glyph runs. Glyph ids come straight from
/// HarfBuzz shaping; Skia renders them with the same font file, so what is
/// measured is what is drawn.
/// </summary>
public sealed partial class TypesetPainter
{
    private readonly TypesetFontLibrary _fonts;
    private readonly TypesetPaintTheme _theme;
    private readonly Func<string, SKImage?>? _imageResolver;
    private readonly Func<SKCanvas, PlacedImage, SKPaint, bool>? _imagePainter;

    public TypesetPainter(
        TypesetFontLibrary fonts,
        TypesetPaintTheme? theme = null,
        Func<string, SKImage?>? imageResolver = null,
        Func<SKCanvas, PlacedImage, SKPaint, bool>? imagePainter = null)
    {
        _fonts = fonts;
        _theme = theme ?? TypesetPaintTheme.Paper;
        _imageResolver = imageResolver;
        _imagePainter = imagePainter;
    }

    public void Paint(
        SKCanvas canvas,
        LayoutPage page,
        IReadOnlyList<SKRect>? selectionBands = null,
        IReadOnlyList<SKRect>? highlightBands = null,
        IReadOnlyList<SKRect>? searchBands = null,
        IReadOnlyList<TypesetAnnotationOverlay>? annotationOverlays = null,
        bool showVerticalDebugBoxes = false,
        IReadOnlyList<SKRect>? focusedSearchBands = null,
        bool paintBackground = true,
        TypesetResumeMarker? resumeMarker = null,
        bool cullOffscreenImages = false)
    {
        if (paintBackground)
        {
            using var background = new SKPaint { Color = _theme.Background, Style = SKPaintStyle.Fill };
            canvas.DrawRect(0, 0, page.Width, page.Height, background);
        }

        // Publisher fills belong below annotations, search hits and selection.
        var darkPaper = IsDarkBackground(_theme.Background);
        PaintPublisherBoxes(canvas, page, darkPaper);

        if (resumeMarker is not null)
        {
            TypesetResumeMarkerPainter.PaintTint(canvas, resumeMarker, _theme.Background);
        }

        if (highlightBands is not null)
        {
            using var highlight = new SKPaint { Color = _theme.Highlight, Style = SKPaintStyle.Fill };
            foreach (var band in highlightBands)
            {
                canvas.DrawRect(band, highlight);
            }
        }

        if (searchBands is not null)
        {
            // Secondary search hits stay on the muted paper-tone band with
            // ordinary text so the focused hit stands out.
            using var mark = new SKPaint { Color = _theme.SearchMark, Style = SKPaintStyle.Fill };
            foreach (var band in searchBands)
            {
                canvas.DrawRect(band, mark);
            }
        }

        if (focusedSearchBands is not null)
        {
            // The focused search hit (Ctrl+F current match, or every hit of a
            // whole-book result jump when no focus exists) uses the same
            // black-white inversion as the selection: an ink band whose
            // glyphs repaint in the paper colour, so the keyword stays
            // findable in dense vertical body text.
            using var mark = new SKPaint { Color = _theme.Selection, Style = SKPaintStyle.Fill };
            foreach (var band in focusedSearchBands)
            {
                canvas.DrawRect(band, mark);
            }
        }

        var markerBands = PaintAnnotationMarkers(canvas, annotationOverlays);

        using var rulePaint = new SKPaint { Color = _theme.Rule, Style = SKPaintStyle.Fill, IsAntialias = true };
        foreach (var decoration in page.Decorations)
        {
            switch (decoration.Kind)
            {
                case DecorationKind.BlockBackground:
                case DecorationKind.InlineBackground:
                case DecorationKind.BlockBorder:
                case DecorationKind.BlockquoteBar:
                    continue;
                default:
                    canvas.DrawRect(decoration.Rect, rulePaint);
                    break;
            }
        }

        foreach (var image in page.Images)
        {
            // The layout slice can include panels below/above the viewport.
            // Check after the caller has translated the canvas, before a
            // synchronous resolver can decode an image the user cannot see.
            if (cullOffscreenImages && canvas.QuickReject(image.Rect)) continue;
            if (_imagePainter is not null)
            {
                // Keep host-specific image effects isolated from text and the
                // next panel. A cache miss still uses the normal placeholder.
                using var paint = new SKPaint();
                using var dim = darkPaper ? SKColorFilter.CreateColorMatrix(DarkModeImageDimMatrix) : null;
                paint.ColorFilter = dim;
                if (_imagePainter(canvas, image, paint)) continue;
            }
            var skImage = _imageResolver?.Invoke(image.Path);
            if (skImage is not null)
            {
                DrawPlacedImage(canvas, skImage, image, IsDarkBackground(_theme.Background));
            }
            else
            {
                using var placeholder = new SKPaint
                {
                    Color = _theme.Highlight,
                    Style = SKPaintStyle.Fill,
                };
                canvas.DrawRect(image.Rect, placeholder);
            }
        }

        // Selection, the focused search hit and black annotation markers are
        // painted between the text background and the glyphs with inverted
        // glyph color, matching the WebKit reader's black-on-white inverted
        // selection.
        var inversionBands = new List<SKRect>();
        if (selectionBands is { Count: > 0 })
        {
            inversionBands.AddRange(selectionBands);
        }

        if (focusedSearchBands is { Count: > 0 })
        {
            inversionBands.AddRange(focusedSearchBands);
        }

        if (markerBands.Count > 0)
        {
            inversionBands.InsertRange(0, markerBands);
        }

        if (inversionBands.Count == 0)
        {
            inversionBands = null;
        }

        if (selectionBands is { Count: > 0 } bands)
        {
            using var selection = new SKPaint { Color = _theme.Selection, Style = SKPaintStyle.Fill };
            foreach (var band in bands)
            {
                canvas.DrawRect(band, selection);
            }
        }
        using var textFill = new SKPaint
        {
            Color = _theme.Text,
            Style = SKPaintStyle.Fill,
            IsAntialias = true,
        };
        using var textInverted = new SKPaint
        {
            Color = _theme.SelectionText,
            Style = SKPaintStyle.Fill,
            IsAntialias = true,
        };

        List<SKRect>? neutralBands = null;
        if (highlightBands is { Count: > 0 } || searchBands is { Count: > 0 })
        {
            neutralBands = new List<SKRect>();
            if (highlightBands != null) neutralBands.AddRange(highlightBands);
            if (searchBands != null) neutralBands.AddRange(searchBands);
        }

        foreach (var run in page.Runs)
        {
            var glyphCount = Math.Min(run.Glyphs.Length, run.X.Length);
            if (glyphCount == 0)
            {
                continue;
            }

            var typeface = _fonts.GetTypeface(run.FontPath);
            if (typeface is null)
            {
                continue;
            }

            var blob = TypesetRunBlobs.Get(run, typeface, glyphCount);
            if (blob is null)
            {
                continue;
            }

            var hasRealBold = typeface.FontWeight >= 600;
            var hasRealItalic = typeface.FontSlant != SKFontStyleSlant.Upright;
            var syntheticBold = run.SyntheticBold || (run.Style.Bold && !hasRealBold);
            var syntheticItalic = run.Style.Italic && !hasRealItalic;
            textFill.Color = PublisherInk(run.Style, page.WritingMode, darkPaper);
            DrawPlacedBlob(canvas, run, blob, textFill, syntheticBold, syntheticItalic, run.FontSize * run.Scale);

            // Opaque search and highlight bands cover publisher fills. Restore
            // ordinary theme ink there before applying selection inversion.
            if (neutralBands != null && textFill.Color != _theme.Text)
            {
                textFill.Color = _theme.Text;
                RepaintBands(neutralBands, textFill);
            }
            if (inversionBands != null) RepaintBands(inversionBands, textInverted);

            void RepaintBands(List<SKRect> areas, SKPaint paint)
            {
                foreach (var (start, count) in TypesetRunBlobs.SelectedRanges(page, run, glyphCount, areas))
                {
                    using var subset = count == glyphCount ? null : TypesetRunBlobs.Build(run, typeface, start, count);
                    if (count == glyphCount || subset is not null)
                        DrawPlacedBlob(canvas, run, subset ?? blob, paint, syntheticBold, syntheticItalic, run.FontSize * run.Scale);
                }
            }
        }

        // Annotation lines are deliberately painted after the glyphs. A
        // pre-glyph line can be completely hidden by a descender when the
        // font's ink extends beyond the approximate character rectangle.
        PaintAnnotationUnderlines(canvas, page, annotationOverlays);
        if (annotationOverlays is not null)
            foreach (var overlay in annotationOverlays)
                if (overlay.NoteIcon is { } icon) DrawNoteIcon(canvas, icon, _theme.Text);
        if (resumeMarker is not null)
        {
            TypesetResumeMarkerPainter.PaintIndicator(canvas, page, resumeMarker, _theme.Background, _fonts);
        }

        if (showVerticalDebugBoxes && page.WritingMode == TypesetWritingMode.VerticalRl)
        {
            PaintDebugBoxes(canvas, page);
        }
    }

    private static void PaintDebugBoxes(SKCanvas canvas, LayoutPage page)
    {
        using var hanCell = CreateDebugPaint(new SKColor(22, 163, 74, 220));
        using var compatibilityCell = CreateDebugPaint(new SKColor(220, 38, 38, 225));
        using var glyph = CreateDebugPaint(new SKColor(37, 99, 235, 225));

        foreach (var box in page.DebugBoxes)
        {
            if (box.Rect.Width <= 0f || box.Rect.Height <= 0f)
            {
                continue;
            }

            var paint = box.Kind switch
            {
                TypesetDebugBoxKind.CompatibilityCell => compatibilityCell,
                TypesetDebugBoxKind.Glyph => glyph,
                _ => hanCell,
            };
            canvas.DrawRect(box.Rect, paint);
        }
    }

    private static SKPaint CreateDebugPaint(SKColor color) => new()
    {
        Color = color,
        Style = SKPaintStyle.Stroke,
        StrokeWidth = 1f,
        IsAntialias = true,
    };

    private List<SKRect> PaintAnnotationMarkers(
        SKCanvas canvas,
        IReadOnlyList<TypesetAnnotationOverlay>? overlays)
    {
        var bands = new List<SKRect>();
        if (overlays is not { Count: > 0 })
        {
            return bands;
        }

        // Black retains the original ink/paper inversion. Colored markers
        // use translucent backgrounds and leave the theme's text color intact.
        using var marker = new SKPaint
        {
            Style = SKPaintStyle.Fill,
            IsAntialias = true,
        };
        foreach (var overlay in overlays)
        {
            if (NormalizeAnnotationStyle(overlay.Style) != "marker")
            {
                continue;
            }

            var inverted = overlay.Color == SKColors.Black;
            marker.Color = inverted ? _theme.Selection : overlay.Color.WithAlpha(80);
            foreach (var band in overlay.Bands)
            {
                if (band.Width > 0 && band.Height > 0)
                {
                    canvas.DrawRect(band, marker);
                    if (inverted) bands.Add(band);
                }
            }
        }

        return bands;
    }

    private static void PaintAnnotationUnderlines(
        SKCanvas canvas,
        LayoutPage page,
        IReadOnlyList<TypesetAnnotationOverlay>? overlays)
    {
        if (overlays is not { Count: > 0 })
        {
            return;
        }

        foreach (var overlay in overlays)
        {
            var style = NormalizeAnnotationStyle(overlay.Style);
            if (style == "marker")
            {
                continue;
            }

            foreach (var band in overlay.Bands)
            {
                if (band.Width <= 0 || band.Height <= 0)
                {
                    continue;
                }

                if (page.WritingMode == TypesetWritingMode.VerticalRl)
                {
                    DrawVerticalUnderline(canvas, band, overlay.Color, style);
                }
                else
                {
                    DrawHorizontalUnderline(canvas, band, overlay.Color, style);
                }
            }
        }
    }

    private static void DrawNoteIcon(SKCanvas canvas, SKRect bounds, SKColor ink)
    {
        using var pen = new SKPaint { Color = ink, Style = SKPaintStyle.Stroke, IsAntialias = true,
            StrokeWidth = 1.35f, StrokeJoin = SKStrokeJoin.Round, StrokeCap = SKStrokeCap.Round };
        using var bubble = new SKPath();
        bubble.MoveTo(3, 1);
        bubble.LineTo(9, 1);
        bubble.QuadTo(11, 1, 11, 3);
        bubble.LineTo(11, 7);
        bubble.QuadTo(11, 9, 9, 9);
        bubble.LineTo(6, 9);
        bubble.LineTo(3, 11);
        bubble.LineTo(3, 9);
        bubble.QuadTo(1, 9, 1, 7);
        bubble.LineTo(1, 3);
        bubble.QuadTo(1, 1, 3, 1);
        bubble.Close();
        canvas.Save();
        canvas.Translate(bounds.Left, bounds.Top);
        canvas.Scale(bounds.Width / 12, bounds.Height / 12);
        canvas.DrawPath(bubble, pen);
        canvas.DrawLine(4, 5, 8, 5, pen);
        canvas.Restore();
    }

    private static void DrawHorizontalUnderline(SKCanvas canvas, SKRect band, SKColor color, string style)
    {
        // GetGlyphRect includes a small descender allowance. Put the line at
        // the lower edge of that allowance; painting after the glyphs keeps it
        // visible even for fonts with unusually deep descenders.
        var thickness = Math.Clamp(band.Height * 0.055f, 1.5f, 1.8f);
        var y = band.Bottom + Math.Clamp(band.Height * 0.025f, 0.7f, 1.5f);
        var paint = CreateUnderlinePaint(color, thickness);
        switch (style)
        {
            case "double":
            {
                var gap = Math.Max(1.5f, thickness * 0.9f);
                canvas.DrawLine(band.Left, y, band.Right, y, paint);
                canvas.DrawLine(band.Left, y + thickness + gap, band.Right, y + thickness + gap, paint);
                break;
            }
            case "dashed":
                DrawDashedHorizontal(canvas, band.Left, band.Right, y, paint);
                break;
            case "dotted":
                DrawDottedHorizontal(canvas, band.Left, band.Right, y, color, thickness);
                break;
            case "wavy":
                DrawWavyHorizontal(canvas, band.Left, band.Right, y, paint, band.Height);
                break;
            default:
                canvas.DrawLine(band.Left, y, band.Right, y, paint);
                break;
        }

        paint.Dispose();
    }

    private static void DrawVerticalUnderline(SKCanvas canvas, SKRect band, SKColor color, string style)
    {
        var thickness = Math.Clamp(band.Width * 0.055f, 1.5f, 1.8f);
        // Match the native vertical composer’s underline side: the line sits
        // immediately to the left of the upright glyph column.
        var x = band.Left - Math.Clamp(band.Width * 0.08f, 1.5f, 3.0f);
        var paint = CreateUnderlinePaint(color, thickness);
        switch (style)
        {
            case "double":
            {
                var gap = Math.Max(1.5f, thickness * 0.9f);
                canvas.DrawLine(x, band.Top, x, band.Bottom, paint);
                canvas.DrawLine(x - thickness - gap, band.Top, x - thickness - gap, band.Bottom, paint);
                break;
            }
            case "dashed":
                DrawDashedVertical(canvas, x, band.Top, band.Bottom, paint);
                break;
            case "dotted":
                DrawDottedVertical(canvas, x, band.Top, band.Bottom, color, thickness);
                break;
            case "wavy":
                DrawWavyVertical(canvas, x, band.Top, band.Bottom, paint, band.Width);
                break;
            default:
                canvas.DrawLine(x, band.Top, x, band.Bottom, paint);
                break;
        }

        paint.Dispose();
    }

    private static SKPaint CreateUnderlinePaint(SKColor color, float thickness) => new()
    {
        Color = color,
        Style = SKPaintStyle.Stroke,
        StrokeWidth = thickness,
        StrokeCap = SKStrokeCap.Round,
        IsAntialias = true,
    };

    private static void DrawDashedHorizontal(SKCanvas canvas, float left, float right, float y, SKPaint paint)
    {
        const float dash = 6f;
        const float gap = 4f;
        for (var x = left; x < right; x += dash + gap)
        {
            canvas.DrawLine(x, y, Math.Min(right, x + dash), y, paint);
        }
    }

    private static void DrawDashedVertical(SKCanvas canvas, float x, float top, float bottom, SKPaint paint)
    {
        const float dash = 6f;
        const float gap = 4f;
        for (var y = top; y < bottom; y += dash + gap)
        {
            canvas.DrawLine(x, y, x, Math.Min(bottom, y + dash), paint);
        }
    }

    private static void DrawDottedHorizontal(
        SKCanvas canvas,
        float left,
        float right,
        float y,
        SKColor color,
        float thickness)
    {
        using var paint = new SKPaint
        {
            Color = color,
            Style = SKPaintStyle.Fill,
            IsAntialias = true,
        };
        var radius = Math.Max(0.8f, thickness * 0.7f);
        var spacing = Math.Max(3.5f, radius * 3.8f);
        for (var x = left + radius; x <= right - radius + 0.01f; x += spacing)
        {
            canvas.DrawCircle(x, y, radius, paint);
        }
    }

    private static void DrawDottedVertical(
        SKCanvas canvas,
        float x,
        float top,
        float bottom,
        SKColor color,
        float thickness)
    {
        using var paint = new SKPaint
        {
            Color = color,
            Style = SKPaintStyle.Fill,
            IsAntialias = true,
        };
        var radius = Math.Max(0.8f, thickness * 0.7f);
        var spacing = Math.Max(3.5f, radius * 3.8f);
        for (var y = top + radius; y <= bottom - radius + 0.01f; y += spacing)
        {
            canvas.DrawCircle(x, y, radius, paint);
        }
    }

    private static void DrawWavyHorizontal(
        SKCanvas canvas,
        float left,
        float right,
        float y,
        SKPaint paint,
        float bandHeight)
    {
        var amplitude = Math.Clamp(bandHeight * 0.07f, 0.9f, 1.8f);
        const float wavelength = 8f;
        const float step = 1.5f;
        using var path = new SKPath();
        path.MoveTo(left, y);
        for (var x = left + step; x < right; x += step)
        {
            var phase = (x - left) / wavelength * MathF.PI * 2f;
            path.LineTo(x, y + MathF.Sin(phase) * amplitude);
        }

        var endPhase = (right - left) / wavelength * MathF.PI * 2f;
        path.LineTo(right, y + MathF.Sin(endPhase) * amplitude);
        canvas.DrawPath(path, paint);
    }

    private static void DrawWavyVertical(
        SKCanvas canvas,
        float x,
        float top,
        float bottom,
        SKPaint paint,
        float bandWidth)
    {
        var amplitude = Math.Clamp(bandWidth * 0.07f, 0.9f, 1.8f);
        const float wavelength = 8f;
        const float step = 1.5f;
        using var path = new SKPath();
        path.MoveTo(x, top);
        for (var y = top + step; y < bottom; y += step)
        {
            var phase = (y - top) / wavelength * MathF.PI * 2f;
            path.LineTo(x + MathF.Sin(phase) * amplitude, y);
        }

        var endPhase = (bottom - top) / wavelength * MathF.PI * 2f;
        path.LineTo(x + MathF.Sin(endPhase) * amplitude, bottom);
        canvas.DrawPath(path, paint);
    }

    private static string NormalizeAnnotationStyle(string? style) =>
        style?.Trim().ToLowerInvariant() switch
        {
            "double" => "double",
            "dashed" => "dashed",
            "dotted" => "dotted",
            "wavy" => "wavy",
            "marker" => "marker",
            _ => "solid",
        };

    private static bool IsDarkBackground(SKColor color)
    {
        var luminance = (0.2126f * color.Red + 0.7152f * color.Green + 0.0722f * color.Blue) / 255f;
        return luminance < 0.25f;
    }

    private static readonly float[] DarkModeImageDimMatrix =
    [
        0.84f, 0f,    0f,    0f, 0f,
        0f,    0.84f, 0f,    0f, 0f,
        0f,    0f,    0.84f, 0f, 0f,
        0f,    0f,    0f,    1f, 0f,
    ];

    private static void DrawPlacedImage(SKCanvas canvas, SKImage image, PlacedImage placed, bool darkBackground)
    {
        using var paint = darkBackground
            ? new SKPaint
            {
                IsAntialias = true,
                ColorFilter = SKColorFilter.CreateColorMatrix(DarkModeImageDimMatrix),
            }
            : null;
        var srcRect = placed.SourceCrop is { } crop
            ? new SKRect(
                crop.Left * image.Width,
                crop.Top * image.Height,
                crop.Right * image.Width,
                crop.Bottom * image.Height)
            : new SKRect(0f, 0f, image.Width, image.Height);
        if (Math.Abs(placed.RotationDegrees - 90f) < 0.01f)
        {
            // Rect is the final, rotated bounding box. Draw the source image
            // in its original orientation, then rotate it clockwise around the
            // box's top-right corner so vertical formulas follow the same
            // sideways convention as Latin runs.
            canvas.Save();
            canvas.Translate(placed.Rect.Right, placed.Rect.Top);
            canvas.RotateDegrees(90f);
            canvas.DrawImage(
                image,
                srcRect,
                new SKRect(0f, 0f, placed.Rect.Height, placed.Rect.Width),
                paint);
            canvas.Restore();
            return;
        }

        canvas.DrawImage(image, srcRect, placed.Rect, paint);
    }

    private static void DrawPlacedBlob(
        SKCanvas canvas,
        PlacedRun run,
        SKTextBlob blob,
        SKPaint fill,
        bool syntheticBold,
        bool syntheticItalic,
        float fontSize)
    {
        if (run.Sideways)
        {
            canvas.Save();
            canvas.Translate(run.OriginX, run.OriginY);
            canvas.RotateDegrees(90);
            if (syntheticItalic)
            {
                canvas.Skew(-0.22f, 0f);
            }

            DrawRun(canvas, blob, fill, syntheticBold, fontSize);
            canvas.Restore();
            return;
        }

        if (run.OriginX != 0f || run.OriginY != 0f)
        {
            canvas.Save();
            canvas.Translate(run.OriginX, run.OriginY);
            if (syntheticItalic)
            {
                canvas.Skew(-0.22f, 0f);
            }

            DrawRun(canvas, blob, fill, syntheticBold, fontSize);
            canvas.Restore();
            return;
        }

        if (syntheticItalic)
        {
            canvas.Save();
            canvas.Skew(-0.22f, 0f);
            DrawRun(canvas, blob, fill, syntheticBold, fontSize);
            canvas.Restore();
            return;
        }

        DrawRun(canvas, blob, fill, syntheticBold, fontSize);
    }

    private static void DrawRun(
        SKCanvas canvas,
        SKTextBlob blob,
        SKPaint fill,
        bool syntheticBold,
        float fontSize)
    {
        if (syntheticBold)
        {
            using var bold = new SKPaint
            {
                Color = fill.Color,
                Style = SKPaintStyle.StrokeAndFill,
                StrokeWidth = MathF.Max(0.6f, fontSize * 0.028f),
                StrokeJoin = SKStrokeJoin.Round,
                IsAntialias = true,
            };
            canvas.DrawText(blob, 0f, 0f, bold);
            return;
        }

        canvas.DrawText(blob, 0f, 0f, fill);
    }
}
