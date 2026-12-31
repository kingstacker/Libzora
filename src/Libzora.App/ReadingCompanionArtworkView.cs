using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform;

namespace Libzora;

/// <summary>
/// Renders Reading Companion artwork in the desktop settings picker:
/// animal companions reuse the shared widget PNG illustrations, while tree and
/// Four-Gentlemen botanicals render crisp vector bookplates.
/// </summary>
public sealed class ReadingCompanionArtworkView : Control
{
    public static readonly StyledProperty<string?> CompanionIdProperty =
        AvaloniaProperty.Register<ReadingCompanionArtworkView, string?>(nameof(CompanionId));

    public static readonly StyledProperty<string?> AppearanceIdProperty =
        AvaloniaProperty.Register<ReadingCompanionArtworkView, string?>(nameof(AppearanceId));

    public static readonly StyledProperty<int> StageIndexProperty =
        AvaloniaProperty.Register<ReadingCompanionArtworkView, int>(nameof(StageIndex), defaultValue: 6);

    public static readonly StyledProperty<bool> ShowGrowthDetailsProperty =
        AvaloniaProperty.Register<ReadingCompanionArtworkView, bool>(nameof(ShowGrowthDetails), defaultValue: false);

    private const double AnimalPawLine = 454.0 / 512.0;
    private static readonly ConcurrentDictionary<string, Bitmap?> AnimalBitmapCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<Color, ImmutableSolidColorBrush> BrushCache = new();
    private static readonly ConcurrentDictionary<(Color Color, double Thickness), ImmutablePen> PenCache = new();
    private static readonly ConcurrentDictionary<string, Geometry> GeometryCache = new(StringComparer.Ordinal);

    static ReadingCompanionArtworkView()
    {
        AffectsRender<ReadingCompanionArtworkView>(
            CompanionIdProperty, AppearanceIdProperty, StageIndexProperty, ShowGrowthDetailsProperty);
    }

    public string? CompanionId
    {
        get => GetValue(CompanionIdProperty);
        set => SetValue(CompanionIdProperty, value);
    }

    public string? AppearanceId
    {
        get => GetValue(AppearanceIdProperty);
        set => SetValue(AppearanceIdProperty, value);
    }

    public int StageIndex
    {
        get => GetValue(StageIndexProperty);
        set => SetValue(StageIndexProperty, value);
    }

    public bool ShowGrowthDetails
    {
        get => GetValue(ShowGrowthDetailsProperty);
        set => SetValue(ShowGrowthDetailsProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var role = ReadingCompanionCatalog.Parse(CompanionId);
        var side = Math.Min(Bounds.Width, Bounds.Height);
        var offsetX = (Bounds.Width - side) * 0.5;
        var offsetY = (Bounds.Height - side) * 0.5;
        var stage = Math.Clamp(StageIndex, 0, 6);

        if (role.IsAnimal())
        {
            var portrait = role.PortraitId(AppearanceId);
            var bitmap = LoadAnimalBitmap(portrait);
            if (bitmap is null && portrait != role.RawValue()) bitmap = LoadAnimalBitmap(role.RawValue());
            if (bitmap is not null)
            {
                if (!ShowGrowthDetails)
                {
                    var inset = side * 0.04;
                    var target = new Rect(offsetX + inset, offsetY + inset, side - inset * 2, side - inset * 2);
                    context.DrawImage(bitmap, target);
                    return;
                }

                DrawAnimalWithGrowth(context, role, bitmap, stage, offsetX, offsetY, side);
                return;
            }
        }

        var scale = side / 64.0;
        var transform = Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offsetX, offsetY);
        using (context.PushTransform(transform))
        {
            DrawGround(context);
            var plantScale = ShowGrowthDetails ? ReadingCompanionCatalog.GrowthScale(stage) : 1.0;
            var plantTransform = Matrix.CreateTranslation(-32, -55.5)
                * Matrix.CreateScale(plantScale, plantScale)
                * Matrix.CreateTranslation(32, 55.5);
            using (context.PushTransform(plantTransform))
            {
                switch (role)
                {
                    case ReadingCompanionRole.Plum: DrawPlum(context); break;
                    case ReadingCompanionRole.Orchid: DrawOrchid(context); break;
                    case ReadingCompanionRole.Bamboo: DrawBamboo(context); break;
                    case ReadingCompanionRole.Chrysanthemum: DrawChrysanthemum(context); break;
                    default: DrawTree(context); break;
                }
            }
        }
    }

    private static void DrawAnimalWithGrowth(
        DrawingContext ctx,
        ReadingCompanionRole role,
        Bitmap bitmap,
        int stage,
        double offsetX,
        double offsetY,
        double side)
    {
        var growth = ReadingCompanionCatalog.GrowthScale(stage);
        var inner = side * 0.96;
        var originX = offsetX + (side - inner) * 0.5;
        var originY = offsetY + (side - inner) * 0.5;
        var frameSize = inner * growth;
        var frameX = originX + (inner - frameSize) * 0.5;
        var frameY = originY + inner * AnimalPawLine * (1.0 - growth);
        var pawY = frameY + frameSize * AnimalPawLine;

        // Ground shadow and baseline anchored beneath the paws
        ctx.DrawEllipse(Brush(Color.FromArgb(46, 0x97, 0x88, 0x72)), null,
            new Point(frameX + frameSize * 0.5, pawY - frameSize * 0.002),
            frameSize * 0.42, frameSize * 0.018);
        ctx.DrawLine(Pen(Color.FromArgb(140, 0x86, 0x7E, 0x64), Math.Max(0.75, frameSize * 0.006)),
            new Point(frameX + frameSize * 0.07, pawY),
            new Point(frameX + frameSize * 0.93, pawY));

        if (stage <= 1)
        {
            ctx.DrawEllipse(Brush(Color.FromArgb(205, 0xE6, 0xD7, 0xBC)), null,
                new Point(frameX + frameSize * 0.5, pawY + frameSize * 0.002),
                frameSize * 0.40, frameSize * 0.046);
            ctx.DrawEllipse(null, Pen(Color.FromArgb(110, 0xB8, 0x9F, 0x7B), Math.Max(0.7, frameSize * 0.008)),
                new Point(frameX + frameSize * 0.5, pawY),
                frameSize * 0.32, frameSize * 0.026);
        }

        var tiltDegrees = stage == 0 ? -2.5 : stage == 1 ? 1.8 : 0.0;
        var tiltMatrix = tiltDegrees == 0.0
            ? Matrix.Identity
            : Matrix.CreateTranslation(-(frameX + frameSize * 0.5), -pawY)
              * Matrix.CreateRotation(tiltDegrees * Math.PI / 180.0)
              * Matrix.CreateTranslation(frameX + frameSize * 0.5, pawY);

        using (ctx.PushTransform(tiltMatrix))
        {
            ctx.DrawImage(bitmap, new Rect(frameX, frameY, frameSize, frameSize));
            if (role == ReadingCompanionRole.Cat && stage >= 3)
            {
                DrawCatMilestoneCollar(ctx, stage, frameX, frameY, frameSize);
            }
        }

        DrawAnimalMilestoneProps(ctx, stage, growth, originX, originY, inner);
    }

    private static void DrawCatMilestoneCollar(DrawingContext ctx, int stage, double fx, double fy, double size)
    {
        var isScholar = stage >= 6;
        var isStarred = stage >= 4;
        var primary = isScholar ? Color.FromRgb(0x4E, 0x61, 0x78)
            : isStarred ? Color.FromRgb(0xB8, 0x62, 0x50)
            : Color.FromRgb(0x6E, 0x8B, 0x63);
        var shade = isScholar ? Color.FromRgb(0x38, 0x48, 0x5C)
            : isStarred ? Color.FromRgb(0x94, 0x48, 0x3A)
            : Color.FromRgb(0x55, 0x70, 0x4C);
        var cx = fx + size * 0.458;
        var cy = fy + size * 0.434;
        var span = size * 0.22;
        var loopW = span * 0.24;
        var loopH = size * 0.034;

        ctx.DrawLine(Pen(shade, Math.Max(1.0, size * 0.018)),
            new Point(cx - span * 0.34, fy + size * 0.406),
            new Point(cx + span * 0.34, fy + size * 0.406));
        ctx.DrawEllipse(Brush(primary), null, new Point(cx - loopW * 0.55, cy), loopW * 0.55, loopH * 0.52);
        ctx.DrawEllipse(Brush(primary), null, new Point(cx + loopW * 0.55, cy), loopW * 0.55, loopH * 0.52);
        if (isStarred)
        {
            DrawStar(ctx, cx, cy + size * 0.002, size * 0.023, Color.FromRgb(0xF0, 0xC5, 0x65));
        }
        else
        {
            ctx.DrawEllipse(Brush(shade), null, new Point(cx, cy), size * 0.013, size * 0.013);
        }
    }

    private static void DrawAnimalMilestoneProps(
        DrawingContext ctx,
        int stage,
        double growth,
        double ox,
        double oy,
        double inner)
    {
        if (stage == 4 || stage == 6)
        {
            var glow = Color.FromArgb(205, 0xE8, 0xB9, 0x55);
            DrawStar(ctx, ox + inner * 0.16, oy + inner * 0.25, inner * (stage == 6 ? 0.028 : 0.024), glow);
            DrawStar(ctx, ox + inner * 0.22, oy + inner * 0.19, inner * 0.014, Color.FromArgb(160, 0xE8, 0xB9, 0x55));
        }
        if (stage <= 0) return;

        var propWidth = inner * 0.22;
        var center = Math.Max(0.15, 0.5 - (0.21 + 0.14 * growth));
        var px = ox + inner * center - propWidth * 0.5;
        var py = oy + inner * AnimalPawLine - propWidth * 0.82;
        var scale = propWidth / 100.0;

        using (ctx.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(px, py)))
        {
            void ClosedBook(double y, double width, double height, Color cover, Color spine, double dx = 0)
            {
                var x = 50 - width * 0.5 + dx;
                ctx.DrawRectangle(Brush(cover), null, new Rect(x, y, width, height), 4.5, 4.5);
                ctx.DrawRectangle(Brush(Color.FromRgb(0xF5, 0xEC, 0xD7)), null,
                    new Rect(x + 8, y + height * 0.26, width - 13, height * 0.48), 2, 2);
                ctx.DrawRectangle(Brush(spine), null, new Rect(x + 2, y + 2, 6, height - 4), 2, 2);
            }

            ctx.DrawEllipse(Brush(Color.FromArgb(55, 0x5E, 0x4B, 0x3E)), null, new Point(50, 81), 38, 7);

            switch (stage)
            {
                case 1:
                    ClosedBook(66, 62, 16, Color.FromRgb(0x7E, 0x9C, 0x6B), Color.FromRgb(0x5A, 0x76, 0x4A));
                    ctx.DrawRectangle(Brush(Color.FromRgb(0xC9, 0x66, 0x52)), null, new Rect(61, 74, 7, 11));
                    break;
                case 2:
                case 3:
                    var lift = stage == 3 ? 13.0 : 0.0;
                    if (stage == 3)
                        ClosedBook(67, 70, 15, Color.FromRgb(0x79, 0x96, 0x67), Color.FromRgb(0x57, 0x72, 0x48), -1);
                    ctx.DrawRectangle(Brush(Color.FromRgb(0xB8, 0x66, 0x52)), null, new Rect(12, 65 - lift, 76, 17), 4, 4);
                    ctx.DrawRectangle(Brush(Color.FromRgb(0xFB, 0xF4, 0xE4)), null, new Rect(16, 64 - lift, 34, 15), 2, 2);
                    ctx.DrawRectangle(Brush(Color.FromRgb(0xF3, 0xE9, 0xD2)), null, new Rect(50, 64 - lift, 34, 15), 2, 2);
                    ctx.DrawLine(Pen(Color.FromRgb(0xBD, 0xA9, 0x8B), 2), new Point(50, 64 - lift), new Point(50, 79 - lift));
                    break;
                case 4:
                    ClosedBook(66, 70, 16, Color.FromRgb(0x79, 0x96, 0x67), Color.FromRgb(0x57, 0x72, 0x48), -1);
                    ClosedBook(52, 62, 15, Color.FromRgb(0xDF, 0xAC, 0x58), Color.FromRgb(0xB8, 0x82, 0x33), 3);
                    break;
                case 5:
                    ClosedBook(67, 72, 15, Color.FromRgb(0x5B, 0x73, 0x8A), Color.FromRgb(0x41, 0x56, 0x6B), -1);
                    ClosedBook(53, 66, 15, Color.FromRgb(0x79, 0x96, 0x67), Color.FromRgb(0x57, 0x72, 0x48), 2);
                    ClosedBook(40, 58, 14, Color.FromRgb(0xC6, 0x6B, 0x56), Color.FromRgb(0x9E, 0x4B, 0x3B), -2);
                    var goldPen = Pen(Color.FromRgb(0xD8, 0xA2, 0x43), 2.6);
                    var lensFill = Brush(Color.FromArgb(90, 0xFF, 0xFD, 0xF5));
                    ctx.DrawEllipse(lensFill, goldPen, new Point(37, 33.5), 10, 6.5);
                    ctx.DrawEllipse(lensFill, goldPen, new Point(61, 33.5), 10, 6.5);
                    ctx.DrawLine(goldPen, new Point(47, 33), new Point(51, 33));
                    break;
                default:
                    ClosedBook(67, 72, 15, Color.FromRgb(0x5B, 0x73, 0x8A), Color.FromRgb(0x41, 0x56, 0x6B), -1);
                    ClosedBook(53, 66, 15, Color.FromRgb(0x79, 0x96, 0x67), Color.FromRgb(0x57, 0x72, 0x48), 2);
                    ClosedBook(40, 58, 14, Color.FromRgb(0xC6, 0x6B, 0x56), Color.FromRgb(0x9E, 0x4B, 0x3B), -1);
                    ctx.DrawRectangle(Brush(Color.FromRgb(0x3B, 0x49, 0x5E)), null, new Rect(34, 28, 32, 13), 4, 4);
                    ctx.DrawGeometry(Brush(Color.FromRgb(0x4E, 0x60, 0x78)), null,
                        Geo("scholar-cap", "M 50,16 L 80,26 L 50,34 L 20,26 Z"));
                    ctx.DrawLine(Pen(Color.FromRgb(0xEB, 0xB9, 0x54), 2.5), new Point(50, 25), new Point(75, 31));
                    ctx.DrawLine(Pen(Color.FromRgb(0xEB, 0xB9, 0x54), 2.5), new Point(75, 31), new Point(75, 46));
                    ctx.DrawEllipse(Brush(Color.FromRgb(0xEB, 0xB9, 0x54)), null, new Point(75, 47), 3.2, 4.2);
                    break;
            }
        }
    }

    private static void DrawStar(DrawingContext ctx, double cx, double cy, double radius, Color color)
    {
        var geometry = new StreamGeometry();
        using (var gc = geometry.Open())
        {
            for (var i = 0; i < 10; i++)
            {
                var angle = i * Math.PI / 5.0 - Math.PI / 2.0;
                var r = i % 2 == 0 ? radius : radius * 0.46;
                var pt = new Point(cx + Math.Cos(angle) * r, cy + Math.Sin(angle) * r);
                if (i == 0) gc.BeginFigure(pt, true);
                else gc.LineTo(pt);
            }
            gc.EndFigure(true);
        }
        ctx.DrawGeometry(Brush(color), null, geometry);
    }

    private static Bitmap? LoadAnimalBitmap(string id) =>
        AnimalBitmapCache.GetOrAdd(id, static key =>
        {
            try
            {
                var uri = new Uri($"avares://Libzora.App/Assets/ReadingCompanions/{key}.png");
                if (!AssetLoader.Exists(uri)) return null;
                using var stream = AssetLoader.Open(uri);
                return new Bitmap(stream);
            }
            catch
            {
                return null;
            }
        });

    private static void DrawGround(DrawingContext ctx)
    {
        ctx.DrawEllipse(Brush(Color.FromArgb(46, 0x9A, 0x84, 0x65)), null, new Point(32, 55.5), 18, 2.5);
        ctx.DrawGeometry(null, Pen(Color.FromArgb(110, 0x86, 0x7E, 0x64), 0.9),
            Geo("ground", "M 16,55.5 Q 32,53.8 48,55.5"));
    }

    private static void DrawTree(DrawingContext ctx)
    {
        var trunk = Color.FromRgb(0x52, 0x3D, 0x2F);
        var leafDark = Color.FromRgb(0x4E, 0x6E, 0x45);
        var leafMid = Color.FromRgb(0x6D, 0x8F, 0x58);
        var leafLight = Color.FromRgb(0x8D, 0xAA, 0x6A);
        var fruit = Color.FromRgb(0xCA, 0x58, 0x3A);

        ctx.DrawGeometry(Brush(trunk), null, Geo("tree-trunk",
            "M 29.5,55.2 Q 30.8,44 30.5,33 L 33.5,33 Q 33.2,44 34.5,55.2 Z"));
        ctx.DrawGeometry(null, Pen(trunk, 2.0), Geo("tree-boughs",
            "M 32,37 Q 25,31 20,27 M 32,35 Q 39,29 44,25 M 32,32 L 32,20"));

        ctx.DrawEllipse(Brush(leafDark), null, new Point(22, 27), 10.5, 9.0);
        ctx.DrawEllipse(Brush(leafDark), null, new Point(42, 26), 10.0, 8.8);
        ctx.DrawEllipse(Brush(leafMid), null, new Point(32, 20), 12.5, 11.0);
        ctx.DrawEllipse(Brush(leafLight), null, new Point(28, 17), 7.5, 6.2);
        ctx.DrawEllipse(Brush(leafLight), null, new Point(39, 22), 6.2, 5.2);

        ctx.DrawEllipse(Brush(fruit), null, new Point(22, 28), 2.1, 2.1);
        ctx.DrawEllipse(Brush(fruit), null, new Point(36, 17), 2.0, 2.0);
        ctx.DrawEllipse(Brush(fruit), null, new Point(42, 27), 2.1, 2.1);
    }

    private static void DrawPlum(DrawingContext ctx)
    {
        var wood = Color.FromRgb(0x50, 0x39, 0x2C);
        var petal = Color.FromRgb(0xD8, 0x79, 0x72);
        var petalHi = Color.FromRgb(0xE8, 0x9C, 0x94);
        var center = Color.FromRgb(0xB8, 0x5A, 0x55);

        ctx.DrawGeometry(null, Pen(wood, 3.0), Geo("plum-trunk", "M 30,55.5 C 35,43 34,27 46,12"));
        ctx.DrawGeometry(null, Pen(wood, 2.1), Geo("plum-b1", "M 33,44 Q 24,42 20,36"));
        ctx.DrawGeometry(null, Pen(wood, 1.8), Geo("plum-b2", "M 35,34 Q 44,31 49,26"));
        ctx.DrawGeometry(null, Pen(wood, 1.6), Geo("plum-b3", "M 38,24 Q 32,20 31,15"));

        ctx.DrawGeometry(null, Pen(wood, 1.4), Geo("plum-left",
            "M 20,36 Q 14,28 16,17 M 16,28 Q 11,27 8,23 M 15.6,23 Q 22,18 22,12"));
        ctx.DrawGeometry(null, Pen(wood, 1.5), Geo("plum-right", "M 33,44 Q 46,42 53,36"));

        DrawPlumFlower(ctx, 24, 38, 5.2, petal, petalHi, center);
        DrawPlumFlower(ctx, 41, 26, 6.8, petal, petalHi, center);
        DrawPlumFlower(ctx, 32, 16, 4.4, petal, petalHi, center);
        DrawPlumFlower(ctx, 16, 26, 4.8, petal, petalHi, center);
        DrawPlumFlower(ctx, 21, 16, 3.1, petal, petalHi, center);
        DrawPlumFlower(ctx, 10, 25, 2.4, petal, petalHi, center);
        DrawPlumFlower(ctx, 43, 41, 3.6, petal, petalHi, center);
        DrawPlumFlower(ctx, 33, 33, 2.7, petal, petalHi, center);
        ctx.DrawEllipse(Brush(petal), null, new Point(16, 17), 1.7, 1.7);
        ctx.DrawEllipse(Brush(petal), null, new Point(53, 36), 1.9, 1.9);
        ctx.DrawEllipse(Brush(petal), null, new Point(46, 12), 2.2, 2.2);
        ctx.DrawEllipse(Brush(petal), null, new Point(49, 26), 2.3, 2.3);
    }

    private static void DrawPlumFlower(DrawingContext ctx, double cx, double cy, double r, Color petal, Color hi, Color center)
    {
        for (var i = 0; i < 5; i++)
        {
            var angle = -Math.PI / 2 + i * 2 * Math.PI / 5;
            var px = cx + Math.Cos(angle) * r * 0.56;
            var py = cy + Math.Sin(angle) * r * 0.56;
            ctx.DrawEllipse(Brush(i % 2 == 0 ? petal : hi), null, new Point(px, py), r * 0.46, r * 0.46);
        }
        ctx.DrawEllipse(Brush(center), null, new Point(cx, cy), r * 0.28, r * 0.28);
    }

    private static void DrawOrchid(DrawingContext ctx)
    {
        var green = Color.FromRgb(0x54, 0x67, 0x37);
        var sage = Color.FromRgb(0x74, 0x8D, 0x50);
        var blush = Color.FromRgb(0xDF, 0xB4, 0xB3);
        var throat = Color.FromRgb(0xA9, 0x49, 0x66);

        ctx.DrawGeometry(null, Pen(green, 2.4), Geo("orc-l1", "M 32,55.5 Q 24,33 12,38"));
        ctx.DrawGeometry(null, Pen(sage, 2.3), Geo("orc-l2", "M 32,55.5 Q 34,25 16,24"));
        ctx.DrawGeometry(null, Pen(sage, 2.3), Geo("orc-l3", "M 32,55.5 Q 40,34 51,38"));
        ctx.DrawGeometry(null, Pen(green, 2.4), Geo("orc-l4", "M 32,55.5 Q 45,39 54,49"));
        ctx.DrawGeometry(null, Pen(green, 1.5), Geo("orc-spike", "M 32,55.5 C 30,38 33,24 42,13"));

        DrawOrchidBlossom(ctx, 42, 14, 5.8, blush, throat);
        DrawOrchidBlossom(ctx, 40, 24, 4.8, blush, throat);
    }

    private static void DrawOrchidBlossom(DrawingContext ctx, double cx, double cy, double r, Color blush, Color throat)
    {
        for (var i = 0; i < 5; i++)
        {
            var angle = -Math.PI / 2 + i * 2 * Math.PI / 5;
            var px = cx + Math.Cos(angle) * r * 0.65;
            var py = cy + Math.Sin(angle) * r * 0.65;
            ctx.DrawEllipse(Brush(blush), null, new Point(px, py), r * 0.45, r * 0.30);
        }
        ctx.DrawEllipse(Brush(throat), null, new Point(cx, cy + r * 0.12), r * 0.32, r * 0.28);
    }

    private static void DrawBamboo(DrawingContext ctx)
    {
        var stalk = Color.FromRgb(0x87, 0x98, 0x52);
        var node = Color.FromRgb(0x54, 0x67, 0x37);
        var leaf = Color.FromRgb(0x69, 0x82, 0x47);

        ctx.DrawGeometry(null, Pen(stalk, 3.2), Geo("bam-1", "M 29,55.5 L 33,12"));
        ctx.DrawGeometry(null, Pen(Color.FromRgb(0x74, 0x8D, 0x50), 2.3), Geo("bam-2", "M 38,55.5 L 42,20"));
        ctx.DrawGeometry(null, Pen(Color.FromRgb(0x74, 0x8D, 0x50), 2.0), Geo("bam-3", "M 23,55.5 L 20,27"));

        foreach (var y in new[] { 45.0, 35.0, 25.0, 17.0 })
            ctx.DrawLine(Pen(node, 1.2), new Point(28.0 + (55 - y) * 0.09, y), new Point(32.5 + (55 - y) * 0.09, y));

        ctx.DrawGeometry(Brush(leaf), null, Geo("bam-lf1", "M 31,26 Q 42,20 50,24 Q 40,29 31,26 Z"));
        ctx.DrawGeometry(Brush(leaf), null, Geo("bam-lf2", "M 31,26 Q 43,27 48,34 Q 38,32 31,26 Z"));
        ctx.DrawGeometry(Brush(node), null, Geo("bam-lf3", "M 32,18 Q 20,12 13,17 Q 22,22 32,18 Z"));
        ctx.DrawGeometry(Brush(leaf), null, Geo("bam-lf4", "M 30,36 Q 19,31 14,37 Q 22,40 30,36 Z"));
    }

    private static void DrawChrysanthemum(DrawingContext ctx)
    {
        var green = Color.FromRgb(0x54, 0x67, 0x37);
        var sage = Color.FromRgb(0x74, 0x8D, 0x50);
        ctx.DrawGeometry(null, Pen(green, 2.3), Geo("mum-stem", "M 32,55.5 Q 30,41 32,18"));
        ctx.DrawGeometry(null, Pen(green, 1.5), Geo("mum-sides",
            "M 32,54 Q 17,46 13,30 M 32,53 Q 46,48 50,33"));
        ctx.DrawGeometry(Brush(green), null, Geo("mum-lf1", "M 31,47 Q 21,41 16,46 Q 23,51 31,47 Z"));
        ctx.DrawGeometry(Brush(sage), null, Geo("mum-lf2", "M 31,42 Q 41,36 47,41 Q 40,46 31,42 Z"));
        ctx.DrawGeometry(Brush(sage), null, Geo("mum-lf3", "M 19,43 Q 12,38 6,41 Q 12,45 19,43 Z"));
        ctx.DrawGeometry(Brush(green), null, Geo("mum-lf4", "M 43,47 Q 50,42 57,45 Q 51,50 43,47 Z"));

        DrawChrysanthemumFlower(ctx, 32, 18, 0.88);
        DrawChrysanthemumFlower(ctx, 13, 30, 0.53);
        DrawChrysanthemumFlower(ctx, 50, 33, 0.62);
    }

    private static void DrawChrysanthemumFlower(DrawingContext ctx, double x, double y, double scale)
    {
        using var transform = ctx.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(x, y));
        var outer = Pen(Color.FromRgb(0xDF, 0xA9, 0x49), 2.6);
        var inner = Pen(Color.FromRgb(0xEE, 0xC4, 0x6B), 2.2);
        for (var i = 0; i < 14; i++)
        {
            var angle = i * 2 * Math.PI / 14;
            ctx.DrawLine(outer, default, new Point(Math.Cos(angle) * 13, Math.Sin(angle) * 13));
        }
        for (var i = 0; i < 10; i++)
        {
            var angle = (i + 0.5) * 2 * Math.PI / 10;
            ctx.DrawLine(inner, default, new Point(Math.Cos(angle) * 8.5, Math.Sin(angle) * 8.5));
        }
        ctx.DrawEllipse(Brush(Color.FromRgb(0xC9, 0x8A, 0x2E)), null, default, 3.6, 3.6);
    }

    private static ImmutableSolidColorBrush Brush(Color color) =>
        BrushCache.GetOrAdd(color, static c => new ImmutableSolidColorBrush(c));

    private static ImmutablePen Pen(Color color, double thickness) =>
        PenCache.GetOrAdd((color, thickness), static key => new ImmutablePen(
            new ImmutableSolidColorBrush(key.Color), key.Thickness,
            lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round));

    private static Geometry Geo(string key, string data) =>
        GeometryCache.GetOrAdd(key, _ => Geometry.Parse(data));
}
