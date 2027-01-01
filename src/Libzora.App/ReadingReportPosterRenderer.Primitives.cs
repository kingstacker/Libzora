using System.Globalization;
using Libzora.Core;
using SkiaSharp;

namespace Libzora;

internal static partial class ReadingReportPosterRenderer
{
    // -------------------------------------------------------------------------
    // Typography & Drawing Helpers
    // -------------------------------------------------------------------------
    private static SKTypeface LoadBundledTypeface()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", "KingHwaOldSong-v3.0.ttf"),
            Path.Combine(Directory.GetCurrentDirectory(), "src", "Libzora.App", "Assets", "Fonts", "KingHwaOldSong-v3.0.ttf")
        };
        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                var loaded = SKTypeface.FromFile(path);
                if (loaded is not null) return loaded;
            }
        }
        return SKTypeface.FromFamilyName("Songti SC")
            ?? SKTypeface.FromFamilyName("Georgia")
            ?? SKTypeface.Default;
    }

    private static (SKPath Back, SKPath Front) BuildBrandMarkPaths()
    {
        var back = SKPath.ParseSvgPathData(
            "M 364.00,817.816 A 40.00,40.00 0 0 1 349.50,812.25 L 261.44,756.82 A 105.60,105.60 0 0 1 212.10,667.45 L 212.10,409.64 A 125.40,125.40 0 0 1 277.80,299.36 L 451.68,205.23 A 45.00,45.00 0 0 1 518.10,244.80 L 518.10,372.41 L 485.30,388.29 L 485.30,244.80 A 12.20,12.20 0 0 0 467.29,234.08 L 293.42,328.21 A 92.60,92.60 0 0 0 244.90,409.64 L 244.90,667.45 A 72.80,72.80 0 0 0 278.92,729.06 L 364.00,782.62 Z");
        var front = SKPath.ParseSvgPathData(
            "M 347.60,504.12 A 107.50,107.50 0 0 1 408.27,407.35 L 610.34,309.55 A 40.30,40.30 0 0 1 668.20,345.82 L 668.20,626.20 A 2.60,2.60 0 0 0 670.80,628.80 L 794.17,628.80 A 37.90,37.90 0 0 1 829.33,680.85 L 812.84,721.83 A 154.10,154.10 0 0 1 669.88,818.40 L 370.81,818.40 A 40.00,40.00 0 0 1 347.60,810.977 Z M 380.40,785.60 L 669.88,785.60 A 121.30,121.30 0 0 0 782.41,709.58 L 798.90,668.60 A 5.10,5.10 0 0 0 794.17,661.60 L 670.80,661.60 A 35.40,35.40 0 0 1 635.40,626.20 L 635.40,345.82 A 7.50,7.50 0 0 0 624.63,339.07 L 422.56,436.88 A 74.70,74.70 0 0 0 380.40,504.12 Z");
        back.FillType = SKPathFillType.EvenOdd;
        front.FillType = SKPathFillType.EvenOdd;
        return (back, front);
    }

    private static SKFont CreateFont(float size) => new(BundledTypeface.Value, size) { Edging = SKFontEdging.SubpixelAntialias, Subpixel = true };

    private static float MeasureText(string text, float size, float letterSpacing = 0f)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        using var font = CreateFont(size);
        var baseWidth = font.MeasureText(text);
        return letterSpacing > 0 && text.Length > 1 ? baseWidth + letterSpacing * (text.Length - 1) : baseWidth;
    }

    private static void DrawText(
        SKCanvas canvas,
        string text,
        float x,
        float y,
        float size,
        SKColor color,
        SKTextAlign align = SKTextAlign.Left,
        float letterSpacing = 0f)
    {
        if (string.IsNullOrEmpty(text)) return;
        using var font = CreateFont(size);
        using var paint = new SKPaint { Color = color, IsAntialias = true };

        if (letterSpacing <= 0.01f || text.Length <= 1)
        {
            canvas.DrawText(text, x, y, align, font, paint);
            return;
        }

        var totalW = MeasureText(text, size, letterSpacing);
        var curX = align switch
        {
            SKTextAlign.Center => x - totalW * 0.5f,
            SKTextAlign.Right => x - totalW,
            _ => x
        };
        foreach (var ch in text)
        {
            var s = ch.ToString();
            canvas.DrawText(s, curX, y, SKTextAlign.Left, font, paint);
            curX += font.MeasureText(s) + letterSpacing;
        }
    }

    private static void DrawHaloText(SKCanvas canvas, string text, float x, float y, float size, SKColor color, SKColor haloColor)
    {
        using var font = CreateFont(size);
        using var halo = new SKPaint { Color = haloColor, Style = SKPaintStyle.Stroke, StrokeWidth = 4f, StrokeJoin = SKStrokeJoin.Round, IsAntialias = true };
        using var fill = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawText(text, x, y, SKTextAlign.Center, font, halo);
        canvas.DrawText(text, x, y, SKTextAlign.Center, font, fill);
    }

    private static void DrawEllipsizedText(SKCanvas canvas, string text, float x, float y, float maxWidth, float size, SKColor color)
    {
        DrawText(canvas, Ellipsize(text, maxWidth, size), x, y, size, color);
    }

    private static string Ellipsize(string text, float maxWidth, float size)
    {
        if (string.IsNullOrEmpty(text) || MeasureText(text, size) <= maxWidth) return text;
        const string ellipsis = "…";
        for (var len = text.Length - 1; len > 0; len--)
        {
            var candidate = text[..len] + ellipsis;
            if (MeasureText(candidate, size) <= maxWidth) return candidate;
        }
        return ellipsis;
    }

    private static void DrawLine(SKCanvas canvas, float x1, float y1, float x2, float y2, SKColor color, float width = 1f)
    {
        using var paint = new SKPaint { Color = color, StrokeWidth = width, IsAntialias = true };
        canvas.DrawLine(x1, y1, x2, y2, paint);
    }

    private static void DrawDashedLine(SKCanvas canvas, float x1, float y1, float x2, float y2, SKColor color)
    {
        using var effect = SKPathEffect.CreateDash([2.5f, 3.5f], 0);
        using var paint = new SKPaint { Color = color, StrokeWidth = 1f, PathEffect = effect, IsAntialias = true };
        canvas.DrawLine(x1, y1, x2, y2, paint);
    }

    private static void DrawRect(SKCanvas canvas, SKRect rect, SKColor color)
    {
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawRect(rect, paint);
    }

    private static void DrawRoundRect(SKCanvas canvas, SKRect rect, float radius, SKColor color)
    {
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawRoundRect(rect, radius, radius, paint);
    }

    private static void DrawRedSquare(SKCanvas canvas, float x, float y, float size) =>
        DrawRect(canvas, new SKRect(x, y, x + size, y + size), Vermilion);

    private static void DrawCircle(SKCanvas canvas, float cx, float cy, float r, SKColor color)
    {
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawCircle(cx, cy, r, paint);
    }

    private static void DrawDiamond(SKCanvas canvas, float cx, float cy, float r, SKColor color)
    {
        using var path = new SKPath();
        path.MoveTo(cx, cy - r);
        path.LineTo(cx + r, cy);
        path.LineTo(cx, cy + r);
        path.LineTo(cx - r, cy);
        path.Close();
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawPath(path, paint);
    }

    // -------------------------------------------------------------------------
    // Localized Copy Formatters
    // -------------------------------------------------------------------------
    private static string PeriodBriefHeader(ReadingReportPeriod period) => period switch
    {
        ReadingReportPeriod.Week => UiText.Get("周度阅读简报"),
        ReadingReportPeriod.Month => UiText.Get("月度阅读简报"),
        ReadingReportPeriod.Year => UiText.Get("年度阅读简报"),
        _ => UiText.Get("累计阅读简报")
    };

    private static string PeriodHeroTitle(ReadingReportPeriod period) => period switch
    {
        ReadingReportPeriod.Week => UiText.Get("本周阅读时长"),
        ReadingReportPeriod.Month => UiText.Get("本月阅读时长"),
        ReadingReportPeriod.Year => UiText.Get("今年阅读时长"),
        _ => UiText.Get("累计阅读时长")
    };

    private static string PeriodHeroTitleWithAudio(ReadingReportPeriod period) => period switch
    {
        ReadingReportPeriod.Week => UiText.Get("本周阅读与听书"),
        ReadingReportPeriod.Month => UiText.Get("本月阅读与听书"),
        ReadingReportPeriod.Year => UiText.Get("今年阅读与听书"),
        _ => UiText.Get("累计阅读与听书")
    };

    private static string FormatPeriodBadge(ReadingReportSnapshot snapshot)
    {
        if (snapshot.Options.Period == ReadingReportPeriod.Week)
        {
            var week = ISOWeek.GetWeekOfYear(snapshot.PeriodStart.ToDateTime(TimeOnly.MinValue));
            return UiText.Get("第 {0} 周 · {1}", week, $"{snapshot.PeriodStart:yyyy.MM.dd} — {snapshot.PeriodEnd:MM.dd}");
        }
        return $"{snapshot.PeriodStart:yyyy.MM.dd} — {snapshot.PeriodEnd:MM.dd}";
    }

    private static string FormatShelfDateBadge(ReadingReportSnapshot snapshot) => snapshot.Options.Period switch
    {
        ReadingReportPeriod.Month => UiText.Get("{0} 年 {1} 月", snapshot.PeriodStart.Year, snapshot.PeriodStart.Month),
        ReadingReportPeriod.Year => UiText.Get("{0} 年", snapshot.PeriodStart.Year),
        ReadingReportPeriod.Week => $"{snapshot.PeriodStart:yyyy.MM.dd} — {snapshot.PeriodEnd:MM.dd}",
        _ => UiText.Get("全部藏书")
    };

    private static string FormatShelfSubEyebrow(ReadingReportSnapshot snapshot)
    {
        if (UiText.IsEnglish)
            return snapshot.PeriodStart.ToString("MMMM, yyyy", CultureInfo.InvariantCulture);
        var season = snapshot.PeriodStart.Month switch
        {
            >= 3 and <= 5 => UiText.Get("春"),
            >= 6 and <= 8 => UiText.Get("夏"),
            >= 9 and <= 11 => UiText.Get("秋"),
            _ => UiText.Get("冬")
        };
        return $"{FormatChineseYearDigits(snapshot.PeriodStart.Year)}年 · {season}";
    }

    private static string FormatShelfTitle(ReadingReportSnapshot snapshot) => snapshot.Options.Period switch
    {
        ReadingReportPeriod.Week => UiText.Get("本周书单"),
        ReadingReportPeriod.Month => FormatChineseMonthBooklist(snapshot.PeriodStart.Month),
        ReadingReportPeriod.Year => UiText.Get("{0} 年度书单", snapshot.PeriodStart.Year),
        _ => UiText.Get("藏书书墙")
    };

    private static string FormatChineseMonthBooklist(int month)
    {
        if (UiText.IsEnglish)
            return $"{CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(month)} Shelf";
        string[] cnMonths = ["一", "二", "三", "四", "五", "六", "七", "八", "九", "十", "十一", "十二"];
        var name = cnMonths[Math.Clamp(month - 1, 0, 11)];
        return UiText.Get("{0}月书单", name);
    }

    private static string FormatAnnualLead(ReadingReportSnapshot snapshot)
    {
        if (UiText.IsEnglish)
            return $"In {snapshot.PeriodStart.Year}, time spent with books";
        return UiText.Get("{0}年，我在字句间度过了", FormatChineseYearDigits(snapshot.PeriodStart.Year));
    }

    private static string FormatChineseYearDigits(int year)
    {
        const string digits = "〇一二三四五六七八九";
        var s = year.ToString("0000", CultureInfo.InvariantCulture);
        return string.Concat(s.Select(ch => ch is >= '0' and <= '9' ? digits[ch - '0'] : ch));
    }

    private static string FormatWeekdayShort(DayOfWeek dow) => dow switch
    {
        DayOfWeek.Monday => UiText.Get("周一"),
        DayOfWeek.Tuesday => UiText.Get("周二"),
        DayOfWeek.Wednesday => UiText.Get("周三"),
        DayOfWeek.Thursday => UiText.Get("周四"),
        DayOfWeek.Friday => UiText.Get("周五"),
        DayOfWeek.Saturday => UiText.Get("周六"),
        _ => UiText.Get("周日")
    };

    private static string FormatMonthShort(int month) => UiText.IsEnglish
        ? CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedMonthName(Math.Clamp(month, 1, 12))
        : UiText.Get("{0}月", month);

    private static string FormatHoursMinutes(long seconds)
    {
        var totalMin = Math.Max(0, (long)Math.Round(seconds / 60d));
        var h = totalMin / 60;
        var m = totalMin % 60;
        if (h == 0) return UiText.Get("{0} 分钟", m);
        if (m == 0) return UiText.Get("{0} 小时", h);
        return UiText.Get("{0} 小时 {1} 分", h, m);
    }

    private static string FormatCompactHoursNumber(long seconds)
    {
        var hours = seconds / 3600d;
        if (hours >= 10) return Math.Round(hours).ToString("0", CultureInfo.InvariantCulture);
        return hours.ToString("0.#", CultureInfo.InvariantCulture);
    }

    private static string FormatCompactHoursWithUnit(long seconds) =>
        UiText.Get("{0} 小时", FormatCompactHoursNumber(seconds));

    private static string FormatBookDurationCompact(ReadingReportBookItem book, bool showListening)
    {
        static string ShortHm(long sec)
        {
            var m = Math.Max(0, (long)Math.Round(sec / 60d));
            var h = m / 60;
            var rem = m % 60;
            if (h == 0) return UiText.Get("{0}分", rem);
            return UiText.Get("{0}时{1}分", h, rem.ToString("00", CultureInfo.InvariantCulture));
        }

        if (showListening && book.ListeningSeconds > 0 && book.ReadingSeconds > 0)
            return UiText.Get("读 {0} · 听 {1}", ShortHm(book.ReadingSeconds), ShortHm(book.ListeningSeconds));
        if (showListening && book.ListeningSeconds > 0)
            return UiText.Get("听 {0}", ShortHm(book.ListeningSeconds));
        return UiText.Get("读 {0}", ShortHm(book.ReadingSeconds));
    }

    private static (string Val, string Unit, string Label, bool Accent) FormatWordsStat(long totalWords)
    {
        if (totalWords >= 10_000 && !UiText.IsEnglish)
        {
            var wan = totalWords / 10_000d;
            var text = wan >= 10 ? Math.Round(wan).ToString("0", CultureInfo.InvariantCulture) : wan.ToString("0.#", CultureInfo.InvariantCulture);
            return (text, UiText.Get("万"), UiText.Get("阅读字数"), false);
        }
        if (totalWords >= 1_000 && UiText.IsEnglish)
        {
            return ($"{totalWords / 1000d:0.#}", "k", UiText.Get("阅读字数"), false);
        }
        return (totalWords.ToString(CultureInfo.InvariantCulture), UiText.Get("字"), UiText.Get("阅读字数"), false);
    }
}
