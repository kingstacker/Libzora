using System.Collections.Concurrent;
using Avalonia.Platform;
using Libzora.Core;
using SkiaSharp;

namespace Libzora;

internal static partial class ReadingReportPosterRenderer
{
    private const float CompanionPawLine = 454f / 512f;
    private static readonly ConcurrentDictionary<string, SKBitmap?> CompanionBitmapCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Draws the user's Reading Companion in the Annual Report poster following
    /// the widget's 7-stage cumulative-time progression, harmonized into the
    /// E-Ink monochrome + vermilion red palette.
    /// </summary>
    private static void DrawCompanionScene(SKCanvas canvas, SKRect area, ReadingReportCompanion companion)
    {
        var role = ReadingCompanionCatalog.Parse(companion.Role);
        var stage = Math.Clamp(companion.StageIndex, 0, 6);
        var side = Math.Min(area.Width, area.Height);
        var ox = area.Left + (area.Width - side) * 0.5f;
        var oy = area.Top + (area.Height - side) * 0.5f;

        if (role.IsAnimal())
        {
            var portraitId = role.PortraitId(companion.Appearance);
            var bitmap = LoadCompanionBitmap(portraitId) ?? LoadCompanionBitmap(role.RawValue());
            if (bitmap is not null)
            {
                DrawAnimalCompanion(canvas, role, bitmap, stage, ox, oy, side);
                return;
            }
        }

        DrawBotanicalCompanion(canvas, role, stage, ox, oy, side);
    }

    private static void DrawAnimalCompanion(
        SKCanvas canvas,
        ReadingCompanionRole role,
        SKBitmap bitmap,
        int stage,
        float ox,
        float oy,
        float side)
    {
        var growth = (float)ReadingCompanionCatalog.GrowthScale(stage);
        var frameSize = side * growth;
        var fx = ox + (side - frameSize) * 0.5f;
        var fy = oy + side * CompanionPawLine * (1f - growth);
        var pawY = fy + frameSize * CompanionPawLine;

        // Subtle nest cushion for stage 0-1
        if (stage <= 1)
        {
            using var cushion = new SKPaint { Color = SKColor.Parse("#E3E2DD"), IsAntialias = true };
            canvas.DrawOval(fx + frameSize * 0.5f, pawY, frameSize * 0.40f, frameSize * 0.045f, cushion);
            using var dash = SKPathEffect.CreateDash([2.5f, 2f], 0);
            using var stitch = new SKPaint { Color = InkMuted, Style = SKPaintStyle.Stroke, StrokeWidth = 0.8f, PathEffect = dash, IsAntialias = true };
            canvas.DrawOval(fx + frameSize * 0.5f, pawY, frameSize * 0.31f, frameSize * 0.024f, stitch);
        }

        var tiltDeg = stage == 0 ? -2.5f : stage == 1 ? 1.8f : 0f;
        canvas.Save();
        if (tiltDeg != 0f)
        {
            canvas.Translate(fx + frameSize * 0.5f, pawY);
            canvas.RotateDegrees(tiltDeg);
            canvas.Translate(-(fx + frameSize * 0.5f), -pawY);
        }

        using (var imgPaint = new SKPaint { IsAntialias = true })
        {
            imgPaint.ImageFilter = SKImageFilter.CreateDropShadow(0, 2f, 2f, 2f, new SKColor(0, 0, 0, 20));
            using var img = SKImage.FromBitmap(bitmap);
            canvas.DrawImage(img, new SKRect(fx, fy, fx + frameSize, fy + frameSize), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), imgPaint);
        }

        // Cat ribbon collar + bow + vermilion star charm (stages 3..6)
        if (role == ReadingCompanionRole.Cat && stage >= 3)
        {
            DrawCatCollar(canvas, stage, fx, fy, frameSize);
        }

        canvas.Restore();

        // Floating milestone stars (stages 4 and 6)
        if (stage == 4 || stage == 6)
        {
            DrawFivePointStar(canvas, ox + side * 0.15f, oy + side * 0.25f, side * (stage == 6 ? 0.028f : 0.024f), Vermilion.WithAlpha(210));
            DrawFivePointStar(canvas, ox + side * 0.215f, oy + side * 0.19f, side * 0.015f, Vermilion.WithAlpha(148));
        }

        if (stage <= 0) return;

        // Ground milestone prop beside paws (matching WidgetModels.milestoneGroundFrame)
        var propW = side * 0.245f;
        var center = Math.Max(0.15f, 0.5f - (0.21f + 0.14f * growth));
        var px = ox + side * center - propW * 0.5f;
        var py = oy + side * CompanionPawLine - propW * 0.82f;
        DrawAnimalMilestoneProp(canvas, stage, px, py, propW);
    }

    private static void DrawCatCollar(SKCanvas canvas, int stage, float fx, float fy, float size)
    {
        var isScholar = stage >= 6;
        var isStarred = stage >= 4;
        var primary = isScholar ? SKColor.Parse("#2B2C30") : isStarred ? Vermilion : SKColor.Parse("#4A4A48");
        var shade = isScholar ? SKColor.Parse("#1A1B1E") : isStarred ? SKColor.Parse("#9A241E") : SKColor.Parse("#343432");
        var cx = fx + size * 0.458f;
        var cy = fy + size * 0.434f;
        var span = size * 0.22f;
        var loopW = span * 0.24f;
        var loopH = size * 0.034f;

        using (var band = new SKPath())
        {
            band.MoveTo(cx - span * 0.34f, fy + size * 0.406f);
            band.QuadTo(cx, cy + size * 0.012f, cx + span * 0.34f, fy + size * 0.406f);
            using var bandPaint = new SKPaint { Color = shade, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(1.2f, size * 0.018f), StrokeCap = SKStrokeCap.Round, IsAntialias = true };
            canvas.DrawPath(band, bandPaint);
        }

        using var loopPaint = new SKPaint { Color = primary, IsAntialias = true };
        canvas.DrawOval(cx - loopW * 0.55f, cy, loopW * 0.56f, loopH * 0.54f, loopPaint);
        canvas.DrawOval(cx + loopW * 0.55f, cy, loopW * 0.56f, loopH * 0.54f, loopPaint);

        if (isStarred)
        {
            DrawFivePointStar(canvas, cx, cy + size * 0.002f, size * 0.023f, isScholar ? Vermilion : SKColor.Parse("#F5F5F3"));
            DrawCircle(canvas, cx, cy + size * 0.002f, size * 0.0055f, SKColor.Parse("#F8E7E5"));
        }
        else
        {
            DrawCircle(canvas, cx, cy, size * 0.013f, shade);
        }
    }

    private static void DrawAnimalMilestoneProp(SKCanvas canvas, int stage, float px, float py, float propW)
    {
        var s = propW / 100f;
        canvas.Save();
        canvas.Translate(px, py);
        canvas.Scale(s, s);

        using (var sh = new SKPaint { Color = new SKColor(0, 0, 0, 30), IsAntialias = true })
            canvas.DrawOval(50, 83, 39, 6.5f, sh);

        void ClosedBook(float y, float w, float h, SKColor cover, SKColor spine, float dx = 0f)
        {
            var x = 50f - w * 0.5f + dx;
            DrawRoundRect(canvas, new SKRect(x, y, x + w, y + h), 3.5f, cover);
            DrawRoundRect(canvas, new SKRect(x + 8, y + h * 0.25f, x + w - 5, y + h * 0.75f), 1.6f, SKColor.Parse("#F4F3EE"));
            DrawRoundRect(canvas, new SKRect(x + 2, y + 2, x + 8, y + h - 2), 1.8f, spine);
        }

        switch (stage)
        {
            case 1:
                ClosedBook(66, 62, 16, SKColor.Parse("#4C4C49"), SKColor.Parse("#2B2B29"));
                DrawRect(canvas, new SKRect(61, 74, 68, 85), Vermilion);
                break;
            case 2:
            case 3:
                var lift = stage == 3 ? 13f : 0f;
                if (stage == 3)
                    ClosedBook(67, 70, 15, SKColor.Parse("#4C4C49"), SKColor.Parse("#2B2B29"), -1);
                DrawRoundRect(canvas, new SKRect(12, 65 - lift, 88, 82 - lift), 4f, Vermilion);
                DrawRoundRect(canvas, new SKRect(17, 66 - lift, 49, 79 - lift), 2f, SKColor.Parse("#F7F5F0"));
                DrawRoundRect(canvas, new SKRect(51, 66 - lift, 83, 79 - lift), 2f, SKColor.Parse("#EFECE5"));
                break;
            case 4:
                ClosedBook(66, 70, 16, SKColor.Parse("#2A2B2E"), SKColor.Parse("#18191B"), -1);
                ClosedBook(52, 62, 15, Vermilion, SKColor.Parse("#9A241E"), 3);
                break;
            case 5:
                ClosedBook(67, 72, 15, SKColor.Parse("#2A2B2E"), SKColor.Parse("#18191B"), -1);
                ClosedBook(53, 66, 15, SKColor.Parse("#636569"), SKColor.Parse("#46484C"), 2);
                ClosedBook(40, 58, 14, Vermilion, SKColor.Parse("#9A241E"), -2);
                // Delicate spectacles on top of stack
                using (var rim = new SKPaint { Color = InkPrimary, Style = SKPaintStyle.Stroke, StrokeWidth = 2.6f, StrokeCap = SKStrokeCap.Round, IsAntialias = true })
                {
                    canvas.DrawOval(37, 33.5f, 10, 6.5f, rim);
                    canvas.DrawOval(61, 33.5f, 10, 6.5f, rim);
                    canvas.DrawLine(47, 33, 51, 33, rim);
                    canvas.DrawLine(27, 32, 21, 38, rim);
                    canvas.DrawLine(71, 32, 77, 38, rim);
                }
                break;
            default: // stage 6: graduate (藏书博士)
                ClosedBook(67, 72, 15, SKColor.Parse("#2A2B2E"), SKColor.Parse("#18191B"), -1);
                ClosedBook(53, 66, 15, SKColor.Parse("#636569"), SKColor.Parse("#46484C"), 2);
                ClosedBook(40, 58, 14, Vermilion, SKColor.Parse("#9A241E"), -1);
                // Scholar mortarboard + vermilion tassel
                DrawRoundRect(canvas, new SKRect(34, 28, 66, 41), 4f, SKColor.Parse("#2B2D33"));
                using (var board = new SKPath())
                {
                    board.MoveTo(50, 16);
                    board.LineTo(80, 26);
                    board.LineTo(50, 34);
                    board.LineTo(20, 26);
                    board.Close();
                    using var capPaint = new SKPaint { Color = SKColor.Parse("#363940"), IsAntialias = true };
                    canvas.DrawPath(board, capPaint);
                }
                using (var tassel = new SKPath())
                {
                    tassel.MoveTo(50, 25);
                    tassel.QuadTo(65, 24, 75, 31);
                    tassel.LineTo(75, 46);
                    using var tp = new SKPaint { Color = Vermilion, Style = SKPaintStyle.Stroke, StrokeWidth = 2.6f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
                    canvas.DrawPath(tassel, tp);
                }
                DrawCircle(canvas, 50, 25, 2.6f, Vermilion);
                using (var bob = new SKPaint { Color = Vermilion, IsAntialias = true })
                    canvas.DrawOval(75, 48, 3.2f, 4.4f, bob);
                break;
        }

        canvas.Restore();
    }

    private static void DrawBotanicalCompanion(SKCanvas canvas, ReadingCompanionRole role, int stage, float ox, float oy, float side)
    {
        var growth = (float)ReadingCompanionCatalog.GrowthScale(stage);
        var baseScale = side / 64f;

        canvas.Save();
        canvas.Translate(ox, oy);
        canvas.Scale(baseScale, baseScale);

        // Anchor scale to ground baseline (32, 56)
        canvas.Translate(32, 56);
        canvas.Scale(growth, growth);
        canvas.Translate(-32, -56);

        var inkDark = SKColor.Parse("#20201E");
        var inkMid = SKColor.Parse("#5A5A56");
        var inkLight = SKColor.Parse("#A4A49E");

        switch (role)
        {
            case ReadingCompanionRole.Bamboo:
                // Elegant ink-wash bamboo culms growing taller with stage
                using (var culm = new SKPaint { Color = inkDark, Style = SKPaintStyle.Stroke, StrokeWidth = 2.4f, StrokeCap = SKStrokeCap.Round, IsAntialias = true })
                {
                    canvas.DrawLine(28, 55, 26, 14, culm);
                    if (stage >= 2) canvas.DrawLine(37, 55, 39, 20, culm);
                    if (stage >= 4) canvas.DrawLine(21, 55, 19, 28, culm);
                }
                // Nodes + ink leaves
                for (var n = 0; n < 4; n++)
                {
                    var ny = 46 - n * 9;
                    DrawLine(canvas, 24.5f, ny, 28.5f, ny, inkMid, 1.2f);
                    if (stage >= 2) DrawLine(canvas, 35.5f, ny + 3, 40f, ny + 3, inkMid, 1.2f);
                }
                DrawLeafBlade(canvas, 27, 24, 15, 19, inkDark);
                DrawLeafBlade(canvas, 27, 24, 17, 13, inkMid);
                if (stage >= 3)
                {
                    DrawLeafBlade(canvas, 38, 28, 50, 23, inkDark);
                    DrawLeafBlade(canvas, 38, 28, 48, 17, inkMid);
                }
                if (stage >= 5) DrawCircle(canvas, 44, 17, 1.6f, Vermilion);
                break;

            case ReadingCompanionRole.Plum:
                // Gnarled plum branch + vermilion blossoms (more blooms at higher stages)
                using (var branch = new SKPath())
                {
                    branch.MoveTo(30, 56);
                    branch.QuadTo(28, 40, 20, 30);
                    branch.MoveTo(28, 42);
                    branch.QuadTo(38, 32, 46, 22);
                    branch.MoveTo(34, 34);
                    branch.QuadTo(32, 24, 36, 14);
                    using var bp = new SKPaint { Color = inkDark, Style = SKPaintStyle.Stroke, StrokeWidth = 2.4f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
                    canvas.DrawPath(branch, bp);
                }
                (float X, float Y, float R)[] blossoms =
                [
                    (20, 29, 3.0f), (45, 22, 3.2f), (36, 15, 2.8f),
                    (26, 22, 2.5f), (39, 30, 2.6f), (15, 34, 2.2f)
                ];
                var count = Math.Clamp(stage + 1, 1, blossoms.Length);
                for (var i = 0; i < count; i++)
                    DrawCircle(canvas, blossoms[i].X, blossoms[i].Y, blossoms[i].R, i % 2 == 0 ? Vermilion : VermilionSoft);
                break;

            case ReadingCompanionRole.Orchid:
                using (var blade = new SKPath())
                {
                    blade.MoveTo(32, 55); blade.QuadTo(16, 40, 12, 24);
                    blade.MoveTo(32, 55); blade.QuadTo(22, 34, 26, 14);
                    blade.MoveTo(32, 55); blade.QuadTo(44, 36, 52, 22);
                    blade.MoveTo(32, 55); blade.QuadTo(40, 42, 48, 34);
                    using var op = new SKPaint { Color = inkDark, Style = SKPaintStyle.Stroke, StrokeWidth = 1.9f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
                    canvas.DrawPath(blade, op);
                }
                if (stage >= 2) DrawCircle(canvas, 28, 22, 2.6f, Vermilion);
                if (stage >= 4) DrawCircle(canvas, 35, 17, 2.8f, Vermilion);
                if (stage >= 5) DrawCircle(canvas, 22, 27, 2.2f, VermilionSoft);
                break;

            case ReadingCompanionRole.Chrysanthemum:
                using (var stem = new SKPaint { Color = inkDark, Style = SKPaintStyle.Stroke, StrokeWidth = 2f, StrokeCap = SKStrokeCap.Round, IsAntialias = true })
                {
                    canvas.DrawLine(32, 55, 32, 25, stem);
                    if (stage >= 3) canvas.DrawLine(32, 44, 20, 32, stem);
                    if (stage >= 4) canvas.DrawLine(32, 40, 44, 28, stem);
                }
                DrawChrysanthemumBloom(canvas, 32, 22, 7.5f, inkDark, Vermilion);
                if (stage >= 3) DrawChrysanthemumBloom(canvas, 20, 30, 5.2f, inkMid, VermilionSoft);
                if (stage >= 5) DrawChrysanthemumBloom(canvas, 44, 26, 5.6f, inkMid, Vermilion);
                break;

            default: // Tree (小树苗 -> 参天古木)
                using (var trunk = new SKPath())
                {
                    trunk.MoveTo(32, 56);
                    trunk.QuadTo(31, 44, 32, 30);
                    trunk.MoveTo(32, 42); trunk.LineTo(22, 32);
                    trunk.MoveTo(32, 38); trunk.LineTo(42, 28);
                    using var tp = new SKPaint { Color = inkDark, Style = SKPaintStyle.Stroke, StrokeWidth = 2.8f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
                    canvas.DrawPath(trunk, tp);
                }
                DrawCircle(canvas, 32, 23, 10.5f, inkDark);
                DrawCircle(canvas, 22, 29, 7.5f, inkMid);
                DrawCircle(canvas, 42, 27, 8f, inkMid);
                if (stage >= 4) DrawCircle(canvas, 32, 16, 7f, inkLight);
                // Ripe reading fruits at mature stages
                if (stage >= 4) DrawCircle(canvas, 26, 24, 1.8f, Vermilion);
                if (stage >= 5) DrawCircle(canvas, 38, 22, 1.8f, Vermilion);
                if (stage >= 6) DrawCircle(canvas, 32, 28, 2.0f, Vermilion);
                break;
        }

        canvas.Restore();
    }

    private static void DrawLeafBlade(SKCanvas canvas, float x1, float y1, float x2, float y2, SKColor color)
    {
        using var p = new SKPath();
        var mx = (x1 + x2) * 0.5f;
        var my = (y1 + y2) * 0.5f;
        p.MoveTo(x1, y1);
        p.QuadTo(mx - 2f, my - 3f, x2, y2);
        p.QuadTo(mx + 2f, my + 2f, x1, y1);
        p.Close();
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawPath(p, paint);
    }

    private static void DrawChrysanthemumBloom(SKCanvas canvas, float cx, float cy, float r, SKColor petalColor, SKColor centerColor)
    {
        using var petal = new SKPaint { Color = petalColor, Style = SKPaintStyle.Stroke, StrokeWidth = 1.4f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
        for (var i = 0; i < 12; i++)
        {
            var a = i * MathF.PI / 6f;
            canvas.DrawLine(cx + MathF.Cos(a) * 2.2f, cy + MathF.Sin(a) * 2.2f,
                cx + MathF.Cos(a) * r, cy + MathF.Sin(a) * r, petal);
        }
        DrawCircle(canvas, cx, cy, 2.4f, centerColor);
    }

    private static void DrawFivePointStar(SKCanvas canvas, float cx, float cy, float radius, SKColor color)
    {
        using var path = new SKPath();
        for (var i = 0; i < 10; i++)
        {
            var angle = i * MathF.PI / 5f - MathF.PI * 0.5f;
            var r = i % 2 == 0 ? radius : radius * 0.45f;
            var x = cx + MathF.Cos(angle) * r;
            var y = cy + MathF.Sin(angle) * r;
            if (i == 0) path.MoveTo(x, y);
            else path.LineTo(x, y);
        }
        path.Close();
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawPath(path, paint);
    }

    private static SKBitmap? LoadCompanionBitmap(string portraitId)
    {
        return CompanionBitmapCache.GetOrAdd(portraitId, static key =>
        {
            try
            {
                var uri = new Uri($"avares://Libzora.App/Assets/ReadingCompanions/{key}.png");
                if (AssetLoader.Exists(uri))
                {
                    using var stream = AssetLoader.Open(uri);
                    return SKBitmap.Decode(stream);
                }
            }
            catch
            {
            }

            // Fallback to source tree path during headless unit tests without Avalonia app bootstrap
            var devPath = Path.Combine(AppContext.BaseDirectory, "Assets", "ReadingCompanions", $"{key}.png");
            if (File.Exists(devPath))
            {
                using var stream = File.OpenRead(devPath);
                return SKBitmap.Decode(stream);
            }
            return null;
        });
    }
}
