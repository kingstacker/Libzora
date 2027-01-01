using System.Globalization;
using Libzora.Core;
using SkiaSharp;

namespace Libzora;

internal static partial class ReadingReportPosterRenderer
{
    // -------------------------------------------------------------------------
    // Charts & Shared Visual Primitives
    // -------------------------------------------------------------------------
    private static void DrawDailyCadenceChart(SKCanvas canvas, SKRect rect, ReadingReportSnapshot snapshot)
    {
        var points = snapshot.DailyPoints;
        if (points.Count == 0) return;

        var plotRight = rect.Right - 66f;
        var baseY = rect.Bottom - 26f;
        var topY = rect.Top + 18f;
        var chartH = Math.Max(40f, baseY - topY);

        var maxMinutes = Math.Max(10d, points.Max(p => p.TotalSeconds / 60d));
        var scaleMax = Math.Ceiling(maxMinutes / 20d) * 20d + 10d;
        var avgMinutes = points.Average(p => p.TotalSeconds / 60d);

        // Subtle horizontal guides
        for (var i = 1; i <= 3; i++)
        {
            var gy = baseY - chartH * (i / 3f);
            DrawLine(canvas, rect.Left, gy, rect.Right, gy, GridFaint);
        }

        // Average dashed hairline
        if (avgMinutes > 0)
        {
            var avgY = baseY - (float)(avgMinutes / scaleMax) * chartH;
            DrawDashedLine(canvas, rect.Left, avgY, plotRight + 6f, avgY, new SKColor(196, 50, 43, 108));
            DrawText(canvas, UiText.Get("日均 {0} 分", Math.Round(avgMinutes)), rect.Right, avgY + 3.5f, 9.5f, Vermilion, SKTextAlign.Right);
        }

        var peakSeconds = points.Max(p => p.TotalSeconds);
        var step = (plotRight - rect.Left) / points.Count;
        var barW = points.Count <= 7 ? 13f : Math.Clamp(step * 0.56f, 4f, 11f);
        var labelStride = points.Count <= 7 ? 1 : Math.Max(1, (int)Math.Ceiling(points.Count / 7d));

        for (var i = 0; i < points.Count; i++)
        {
            var pt = points[i];
            var cx = rect.Left + step * i + step * 0.5f;
            var totalMin = pt.TotalSeconds / 60d;
            var readMin = pt.ReadingSeconds / 60d;
            var totalH = totalMin > 0 ? Math.Max(2.5f, (float)(totalMin / scaleMax) * chartH) : 0f;
            var readH = readMin > 0 ? Math.Min(totalH, (float)(readMin / scaleMax) * chartH) : 0f;
            var isPeak = peakSeconds > 0 && pt.TotalSeconds == peakSeconds;

            if (points.Count <= 7)
                DrawLine(canvas, cx, topY, cx, baseY, new SKColor(17, 17, 17, 10));

            if (totalH > 0)
            {
                var listenColor = isPeak ? VermilionSoft : InkListen;
                var readColor = isPeak ? Vermilion : InkBar;
                var topBarY = baseY - totalH;
                DrawRoundRect(canvas, new SKRect(cx - barW * 0.5f, topBarY, cx + barW * 0.5f, baseY), 1.5f, listenColor);
                if (readH > 0)
                    DrawRect(canvas, new SKRect(cx - barW * 0.5f, baseY - readH, cx + barW * 0.5f, baseY), readColor);

                if (isPeak)
                {
                    DrawDiamond(canvas, cx, topBarY - 21f, 3f, Vermilion);
                }
                if (points.Count <= 7 || isPeak || i % labelStride == 0)
                {
                    var valText = Math.Max(1, Math.Round(totalMin)).ToString("0", CultureInfo.InvariantCulture);
                    DrawHaloText(canvas, valText, cx, topBarY - 7.5f, 10f, isPeak ? Vermilion : InkSecondary, PaperSheet);
                }
            }

            if (points.Count <= 7 || i % labelStride == 0 || i == points.Count - 1)
            {
                DrawLine(canvas, cx, baseY, cx, baseY + 4.5f, new SKColor(17, 17, 17, 86));
                var dayLbl = points.Count <= 7 ? FormatWeekdayShort(pt.Date.DayOfWeek) : pt.Date.ToString("MM/dd", CultureInfo.InvariantCulture);
                DrawText(canvas, dayLbl, cx, baseY + 20f, 11.5f, isPeak ? Vermilion : InkPrimary, SKTextAlign.Center);
            }
        }

        DrawLine(canvas, rect.Left, baseY, rect.Right, baseY, new SKColor(21, 21, 21, 96));
    }

    private static void DrawAnnualHeatmap(SKCanvas canvas, SKRect rect, ReadingReportSnapshot snapshot)
    {
        var days = snapshot.HeatmapDays;
        if (days.Count == 0) return;

        // 52 columns x 7 rows
        const int cols = 52;
        const float cell = 9.2f;
        const float gap = 2.6f;
        const float step = cell + gap;
        var hmTop = rect.Top + 18f;

        // Month labels across top
        int[] monthCols = [0, 4, 8, 13, 17, 21, 26, 30, 35, 39, 43, 48];
        for (var m = 0; m < 12; m++)
        {
            var mx = rect.Left + monthCols[m] * step;
            DrawText(canvas, FormatMonthShort(m + 1), mx, rect.Top + 9f, 9f, InkMuted);
        }

        var positive = days.Where(d => d.TotalSeconds > 0).Select(d => d.TotalSeconds).OrderBy(v => v).ToArray();
        var q1 = positive.Length > 0 ? positive[(int)(positive.Length * 0.25)] : 600L;
        var q2 = positive.Length > 0 ? positive[(int)(positive.Length * 0.50)] : 1800L;
        var q3 = positive.Length > 0 ? positive[(int)(positive.Length * 0.78)] : 3600L;

        var firstMondayOffset = ((int)days[0].Date.DayOfWeek + 6) % 7;
        int? streakMinCol = null;
        int? streakMaxCol = null;

        for (var i = 0; i < days.Count; i++)
        {
            var slot = firstMondayOffset + i;
            var col = slot / 7;
            var row = slot % 7;
            if (col >= cols) break;

            var sec = days[i].TotalSeconds;
            var level = sec <= 0 ? 0 : sec <= q1 ? 1 : sec <= q2 ? 2 : sec <= q3 ? 3 : 4;
            var x = rect.Left + col * step;
            var y = hmTop + row * step;
            DrawRoundRect(canvas, new SKRect(x, y, x + cell, y + cell), 1.2f, HeatmapRamp[level]);

            if (snapshot.LongestStreakStart is { } st && snapshot.LongestStreakEnd is { } en
                && days[i].Date >= st && days[i].Date <= en)
            {
                streakMinCol = streakMinCol is null ? col : Math.Min(streakMinCol.Value, col);
                streakMaxCol = streakMaxCol is null ? col : Math.Max(streakMaxCol.Value, col);
            }
        }

        if (streakMinCol is { } c1 && streakMaxCol is { } c2 && snapshot.LongestStreakDays >= 3)
        {
            var sx1 = rect.Left + c1 * step;
            var sx2 = rect.Left + c2 * step + cell;
            var sy = hmTop + 7 * step + 3f;
            DrawLine(canvas, sx1, sy, sx2, sy, Vermilion, 1.5f);
            DrawCircle(canvas, sx1, sy, 1.8f, Vermilion);
            DrawCircle(canvas, sx2, sy, 1.8f, Vermilion);
        }
    }

    private static void DrawMonthlyRhythmChart(SKCanvas canvas, SKRect rect, ReadingReportSnapshot snapshot)
    {
        var months = snapshot.MonthlyPoints;
        if (months.Count == 0) return;

        var plotRight = rect.Right - 64f;
        var baseY = rect.Bottom - 22f;
        var topY = rect.Top + 14f;
        var chartH = Math.Max(36f, baseY - topY);

        var maxHours = Math.Max(4d, months.Max(m => m.TotalSeconds / 3600d));
        var scaleMax = Math.Ceiling(maxHours / 5d) * 5d + 3d;
        var avgHours = months.Average(m => m.TotalSeconds / 3600d);

        for (var i = 1; i <= 3; i++)
        {
            var gy = baseY - chartH * (i / 3f);
            DrawLine(canvas, rect.Left, gy, rect.Right, gy, GridFaint);
        }

        if (avgHours > 0)
        {
            var avgY = baseY - (float)(avgHours / scaleMax) * chartH;
            DrawDashedLine(canvas, rect.Left, avgY, plotRight + 6f, avgY, new SKColor(196, 50, 43, 108));
            DrawText(canvas, UiText.Get("月均 {0} 时", Math.Round(avgHours)), rect.Right, avgY + 3.5f, 9f, Vermilion, SKTextAlign.Right);
        }

        var peakSeconds = months.Max(m => m.TotalSeconds);
        var step = (plotRight - rect.Left) / months.Count;
        const float barW = 11.5f;

        for (var i = 0; i < months.Count; i++)
        {
            var m = months[i];
            var cx = rect.Left + step * i + step * 0.5f;
            var totalHVal = m.TotalSeconds / 3600d;
            var readHVal = m.ReadingSeconds / 3600d;
            var totalPx = totalHVal > 0 ? Math.Max(2.5f, (float)(totalHVal / scaleMax) * chartH) : 0f;
            var readPx = readHVal > 0 ? Math.Min(totalPx, (float)(readHVal / scaleMax) * chartH) : 0f;
            var isPeak = peakSeconds > 0 && m.TotalSeconds == peakSeconds;

            if (totalPx > 0)
            {
                var topBarY = baseY - totalPx;
                DrawRoundRect(canvas, new SKRect(cx - barW * 0.5f, topBarY, cx + barW * 0.5f, baseY), 1.4f, isPeak ? VermilionSoft : InkListen);
                if (readPx > 0)
                    DrawRect(canvas, new SKRect(cx - barW * 0.5f, baseY - readPx, cx + barW * 0.5f, baseY), isPeak ? Vermilion : InkBar);

                var label = totalHVal >= 1 ? Math.Round(totalHVal).ToString("0", CultureInfo.InvariantCulture) : "<1";
                DrawHaloText(canvas, label, cx, topBarY - 6f, 9.5f, isPeak ? Vermilion : InkSecondary, PaperSheet);
            }

            DrawText(canvas, FormatMonthShort(m.Month), cx, baseY + 18f, 10.5f, isPeak ? Vermilion : InkPrimary, SKTextAlign.Center);
        }

        DrawLine(canvas, rect.Left, baseY, rect.Right, baseY, new SKColor(17, 17, 17, 96));
    }

    private static void DrawModeSplitBar(
        SKCanvas canvas,
        float x,
        float y,
        float width,
        long readSec,
        long listenSec,
        bool showListening,
        bool compactHoursOnly = false,
        ReadingReportCompanion? companion = null)
    {
        var total = Math.Max(1L, readSec + (showListening ? listenSec : 0L));
        var readRatio = showListening ? Math.Clamp(readSec / (double)total, 0d, 1d) : 1d;
        var readPct = (int)Math.Round(readRatio * 100);
        var listenPct = showListening && listenSec > 0 ? Math.Max(0, 100 - readPct) : 0;

        if (readSec + listenSec == 0)
        {
            DrawRect(canvas, new SKRect(x, y, x + width, y + 3.5f), InkListen);
        }
        else if (!showListening || listenSec == 0)
        {
            DrawRect(canvas, new SKRect(x, y, x + width, y + 3.5f), InkBar);
        }
        else
        {
            var rw = (float)(width * readRatio);
            if (rw > 1f) DrawRect(canvas, new SKRect(x, y, x + rw - 1f, y + 3.5f), InkBar);
            DrawRect(canvas, new SKRect(x + rw + 1f, y, x + width, y + 3.5f), InkListen);
        }

        var ly = y + 20f;
        var readText = compactHoursOnly ? FormatCompactHoursWithUnit(readSec) : FormatHoursMinutes(readSec);
        DrawRect(canvas, new SKRect(x, ly - 7f, x + 6.5f, ly - 0.5f), InkBar);
        var readLabel = UiText.Get("阅读 {0}", readText);
        DrawText(canvas, readLabel, x + 12f, ly, 11.5f, InkPrimary);
        var curX = x + 12f + MeasureText(readLabel, 11.5f) + 5f;
        if (showListening && listenSec > 0)
        {
            var pctStr = $"{readPct}%";
            DrawText(canvas, pctStr, curX, ly, 10f, InkMuted);
            curX += MeasureText(pctStr, 10f) + 18f;

            var listenText = compactHoursOnly ? FormatCompactHoursWithUnit(listenSec) : FormatHoursMinutes(listenSec);
            DrawRect(canvas, new SKRect(curX, ly - 7f, curX + 6.5f, ly - 0.5f), InkListen);
            var listenLabel = UiText.Get("听书 {0}", listenText);
            DrawText(canvas, listenLabel, curX + 12f, ly, 11.5f, InkPrimary);
            DrawText(canvas, $"{listenPct}%", curX + 12f + MeasureText(listenLabel, 11.5f) + 5f, ly, 10f, InkMuted);
        }

        if (companion is not null)
        {
            var stageText = companion.StageTitle;
            var namePrefix = $"{companion.DisplayName} · ";
            var stageW = MeasureText(stageText, 11f);
            var rightEdge = x + width - 14f;
            DrawText(canvas, stageText, rightEdge, ly, 11f, Vermilion, SKTextAlign.Right);
            DrawText(canvas, namePrefix, rightEdge - stageW, ly, 11f, InkMuted, SKTextAlign.Right);
        }
    }

    private static void DrawFramedSheet(SKCanvas canvas, SKRect sheet)
    {
        DrawRect(canvas, sheet, PaperSheet);
        using var border = new SKPaint { Color = HairlineStrong, Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
        canvas.DrawRect(sheet, border);

        // Corner registration ticks
        const float o = 4f;
        const float t = 7f;
        DrawLine(canvas, sheet.Left - o, sheet.Top - o, sheet.Left - o + t, sheet.Top - o, InkPrimary);
        DrawLine(canvas, sheet.Left - o, sheet.Top - o, sheet.Left - o, sheet.Top - o + t, InkPrimary);
        DrawLine(canvas, sheet.Right + o, sheet.Top - o, sheet.Right + o - t, sheet.Top - o, InkPrimary);
        DrawLine(canvas, sheet.Right + o, sheet.Top - o, sheet.Right + o, sheet.Top - o + t, InkPrimary);
        DrawLine(canvas, sheet.Left - o, sheet.Bottom + o, sheet.Left - o + t, sheet.Bottom + o, InkPrimary);
        DrawLine(canvas, sheet.Left - o, sheet.Bottom + o, sheet.Left - o, sheet.Bottom + o - t, InkPrimary);
        DrawLine(canvas, sheet.Right + o, sheet.Bottom + o, sheet.Right + o - t, sheet.Bottom + o, InkPrimary);
        DrawLine(canvas, sheet.Right + o, sheet.Bottom + o, sheet.Right + o, sheet.Bottom + o - t, InkPrimary);
    }

    private static void DrawLedgerRow(
        SKCanvas canvas,
        float rowTop,
        float rowHeight,
        float labelX,
        float valueX,
        string label,
        string number,
        string unit,
        bool accentNumber)
    {
        var midY = rowTop + rowHeight * 0.5f + 5f;
        DrawText(canvas, label, labelX, midY, 13.5f, InkSecondary, letterSpacing: 0.9f);
        DrawText(canvas, number, valueX, midY + 4f, 32f, accentNumber ? Vermilion : InkDeep);
        var nw = MeasureText(number, 32f);
        DrawText(canvas, unit, valueX + nw + 4f, midY + 3f, 12f, InkMuted);
    }

    private static void DrawHeroDuration(SKCanvas canvas, long totalSeconds, float x, float baselineY, float numSize, float unitSize)
    {
        var totalMinutes = Math.Max(0, (long)Math.Round(totalSeconds / 60d));
        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;

        if (hours == 0)
        {
            var mStr = minutes.ToString(CultureInfo.InvariantCulture);
            DrawText(canvas, mStr, x, baselineY, numSize, InkDeep);
            DrawText(canvas, UiText.Get("分钟"), x + MeasureText(mStr, numSize) + 6, baselineY, unitSize, InkSecondary);
            return;
        }

        var hStr = hours.ToString(CultureInfo.InvariantCulture);
        var mPad = minutes.ToString("00", CultureInfo.InvariantCulture);
        DrawText(canvas, hStr, x, baselineY, numSize, InkDeep);
        var cx = x + MeasureText(hStr, numSize) + 5;
        var hUnit = UiText.Get("小时");
        DrawText(canvas, hUnit, cx, baselineY, unitSize, InkSecondary);
        cx += MeasureText(hUnit, unitSize) + 14;
        DrawText(canvas, mPad, cx, baselineY, numSize, InkDeep);
        cx += MeasureText(mPad, numSize) + 5;
        DrawText(canvas, UiText.Get("分钟"), cx, baselineY, unitSize, InkSecondary);
    }

    private static void DrawHardcoverBook(SKCanvas canvas, SKRect rect, string title, string? coverPath, string? dataRoot)
    {
        // Multi-layer realistic drop shadow
        using (var sh = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 56), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 9f) })
        {
            canvas.DrawRoundRect(new SKRect(rect.Left - 2, rect.Top + 10, rect.Right, rect.Bottom + 6), 2.5f, 2.5f, sh);
        }
        using (var sh2 = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 34), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 3f) })
        {
            canvas.DrawRoundRect(new SKRect(rect.Left, rect.Top + 3, rect.Right, rect.Bottom + 2), 2.5f, 2.5f, sh2);
        }

        var rrect = new SKRoundRect(rect, 2f, 2f);
        canvas.Save();
        canvas.ClipRoundRect(rrect, antialias: true);

        using var bitmap = TryLoadCoverBitmap(coverPath, dataRoot);
        if (bitmap is not null)
        {
            // Aspect-fill anchored toward top so Chinese cover titles stay intact
            var scale = Math.Max(rect.Width / bitmap.Width, rect.Height / bitmap.Height);
            var drawW = bitmap.Width * scale;
            var drawH = bitmap.Height * scale;
            var dx = rect.Left + (rect.Width - drawW) * 0.5f;
            var dy = rect.Top;
            using var img = SKImage.FromBitmap(bitmap);
            canvas.DrawImage(img, new SKRect(dx, dy, dx + drawW, dy + drawH), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }
        else
        {
            // Minimalist E-Ink bookplate placeholder when cover file is unavailable
            DrawRect(canvas, rect, SKColor.Parse("#EAEAE6"));
            var inner = new SKRect(rect.Left + 10, rect.Top + 12, rect.Right - 10, rect.Bottom - 12);
            using var framePaint = new SKPaint { Color = Hairline, Style = SKPaintStyle.Stroke, StrokeWidth = 0.8f, IsAntialias = true };
            canvas.DrawRect(inner, framePaint);
            DrawWrappedTitleInPlaceholder(canvas, title, inner);
        }

        // Subtle left hardcover spine groove
        using (var spine = new SKPaint())
        {
            spine.Shader = SKShader.CreateLinearGradient(
                new SKPoint(rect.Left, rect.Top),
                new SKPoint(rect.Left + rect.Width * 0.13f, rect.Top),
                [new SKColor(0, 0, 0, 56), new SKColor(255, 255, 255, 62), new SKColor(0, 0, 0, 26), SKColors.Transparent],
                [0f, 0.22f, 0.40f, 1f],
                SKShaderTileMode.Clamp);
            canvas.DrawRect(rect, spine);
        }

        canvas.Restore();

        // Razor-clean 0.6px outer edge so white covers never dissolve into white E-Ink paper
        using var edge = new SKPaint { Color = new SKColor(0, 0, 0, 38), Style = SKPaintStyle.Stroke, StrokeWidth = 0.6f, IsAntialias = true };
        canvas.DrawRoundRect(rrect, edge);
    }

    private static void DrawWrappedTitleInPlaceholder(SKCanvas canvas, string title, SKRect box)
    {
        var chars = string.IsNullOrWhiteSpace(title) ? "—" : title.Trim();
        var line1 = chars.Length > 7 ? chars[..7] : chars;
        var line2 = chars.Length > 7 ? (chars.Length > 14 ? chars[7..13] + "…" : chars[7..]) : string.Empty;
        var y = box.MidY - (string.IsNullOrEmpty(line2) ? 0 : 8);
        DrawText(canvas, line1, box.MidX, y, 11.5f, InkPrimary, SKTextAlign.Center);
        if (!string.IsNullOrEmpty(line2))
            DrawText(canvas, line2, box.MidX, y + 17, 11.5f, InkPrimary, SKTextAlign.Center);
    }

    private static SKBitmap? TryLoadCoverBitmap(string? coverPath, string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(coverPath)) return null;
        try
        {
            var resolved = Path.IsPathRooted(coverPath)
                ? coverPath
                : string.IsNullOrWhiteSpace(dataRoot) ? coverPath : Path.Combine(dataRoot, coverPath);
            if (!File.Exists(resolved)) return null;
            using var stream = File.OpenRead(resolved);
            return SKBitmap.Decode(stream);
        }
        catch
        {
            return null;
        }
    }

    private static void DrawShelfLedge(SKCanvas canvas, float left, float right, float y)
    {
        using var ledge = new SKPaint { StrokeWidth = 1f, IsAntialias = true };
        ledge.Shader = SKShader.CreateLinearGradient(
            new SKPoint(left, y),
            new SKPoint(right, y),
            [new SKColor(17, 17, 17, 10), new SKColor(17, 17, 17, 50), new SKColor(17, 17, 17, 50), new SKColor(17, 17, 17, 10)],
            [0f, 0.1f, 0.9f, 1f],
            SKShaderTileMode.Clamp);
        canvas.DrawLine(left, y, right, y, ledge);
        DrawLine(canvas, left + 20, y + 1, right - 20, y + 1, new SKColor(255, 255, 255, 130));
    }

    private static void DrawShelfBookCaption(
        SKCanvas canvas,
        float centerX,
        float y,
        float maxWidth,
        string index,
        string title,
        bool finished,
        bool hasAudio)
    {
        var idxW = MeasureText(index, 9.5f);
        var audioW = hasAudio ? 13f : 0f;
        var dotW = 10f;
        var availTitleW = Math.Max(40f, maxWidth - idxW - audioW - dotW - 10f);
        var trimmed = Ellipsize(title, availTitleW, 11.5f);
        var titleW = MeasureText(trimmed, 11.5f);
        var totalW = idxW + 5f + titleW + audioW + dotW;

        var x = centerX - totalW * 0.5f;
        DrawText(canvas, index, x, y, 9.5f, InkMuted);
        x += idxW + 5f;
        DrawText(canvas, trimmed, x, y, 11.5f, InkPrimary);
        x += titleW + 5f;

        if (hasAudio)
        {
            DrawHeadphoneIcon(canvas, x, y - 8.5f, 9.5f, InkMuted);
            x += 13f;
        }

        if (finished)
        {
            DrawCircle(canvas, x + 2.5f, y - 3.5f, 2.5f, Vermilion);
        }
        else
        {
            using var ring = new SKPaint { Color = InkMuted, Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
            canvas.DrawCircle(x + 2.5f, y - 3.5f, 2.3f, ring);
        }
    }

    private static void DrawShelfLegend(SKCanvas canvas, float centerX, float y, string doneText, string readingText, string audioText)
    {
        var w1 = 10f + MeasureText(doneText, 10.5f);
        var w2 = 10f + MeasureText(readingText, 10.5f);
        var w3 = string.IsNullOrEmpty(audioText) ? 0f : 14f + MeasureText(audioText, 10.5f);
        var total = w1 + 14f + w2 + (w3 > 0 ? 14f + w3 : 0f);
        var x = centerX - total * 0.5f;

        DrawCircle(canvas, x + 2.5f, y - 3.5f, 2.5f, Vermilion);
        DrawText(canvas, doneText, x + 9f, y, 10.5f, InkSecondary);
        x += w1 + 14f;

        using (var ring = new SKPaint { Color = InkMuted, Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true })
            canvas.DrawCircle(x + 2.5f, y - 3.5f, 2.3f, ring);
        DrawText(canvas, readingText, x + 9f, y, 10.5f, InkSecondary);

        if (w3 > 0)
        {
            x += w2 + 14f;
            DrawHeadphoneIcon(canvas, x, y - 8.5f, 9.5f, InkSecondary);
            DrawText(canvas, audioText, x + 13f, y, 10.5f, InkSecondary);
        }
    }

    private static void DrawPrivacySummaryBand(SKCanvas canvas, SKRect area, ReadingReportSnapshot snapshot)
    {
        var midY = area.MidY;
        var summary = UiText.Get("共翻阅 {0} 本书 · 读完 {1} 本", snapshot.BooksCount, snapshot.BooksFinishedCount);
        DrawText(canvas, summary, area.MidX, midY - 6f, 15f, InkPrimary, SKTextAlign.Center, letterSpacing: 1.2f);
        var hint = UiText.Get("已开启隐私模式 · 隐藏书封与书名");
        DrawText(canvas, hint, area.MidX, midY + 20f, 11.5f, InkMuted, SKTextAlign.Center, letterSpacing: 0.8f);
    }

    private static void DrawModeLegendRight(
        SKCanvas canvas,
        float rightX,
        float y,
        bool showListening,
        string trailingText,
        bool accentRight = false)
    {
        var x = rightX;
        if (!string.IsNullOrEmpty(trailingText))
        {
            DrawText(canvas, trailingText, x, y, 10.5f, accentRight ? Vermilion : InkMuted, SKTextAlign.Right);
            x -= MeasureText(trailingText, 10.5f) + 16f;
        }
        if (showListening)
        {
            var listenLbl = UiText.Get("听书");
            DrawText(canvas, listenLbl, x, y, 10.5f, InkSecondary, SKTextAlign.Right);
            x -= MeasureText(listenLbl, 10.5f) + 5f;
            DrawRect(canvas, new SKRect(x - 6.5f, y - 7f, x, y - 0.5f), InkListen);
            x -= 20f;
        }
        var readLbl = UiText.Get("阅读");
        DrawText(canvas, readLbl, x, y, 10.5f, InkSecondary, SKTextAlign.Right);
        x -= MeasureText(readLbl, 10.5f) + 5f;
        DrawRect(canvas, new SKRect(x - 6.5f, y - 7f, x, y - 0.5f), InkBar);
    }

    private static void DrawHeatmapScaleLegend(SKCanvas canvas, float rightX, float y)
    {
        var moreLbl = UiText.Get("多");
        var lessLbl = UiText.Get("少");
        var x = rightX;
        DrawText(canvas, moreLbl, x, y, 10f, InkMuted, SKTextAlign.Right);
        x -= MeasureText(moreLbl, 10f) + 6f;

        for (var i = HeatmapRamp.Length - 1; i >= 0; i--)
        {
            DrawRoundRect(canvas, new SKRect(x - 8f, y - 8f, x, y), 1.2f, HeatmapRamp[i]);
            x -= 12f;
        }

        DrawText(canvas, lessLbl, x - 2f, y, 10f, InkMuted, SKTextAlign.Right);
    }

    private static void DrawVerticalColophonStamp(SKCanvas canvas, float rightX, float topY, int year)
    {
        var text = UiText.Get("岁末读书纪录");
        if (UiText.IsEnglish)
        {
            // Clean rotated vertical stamp for English locale
            canvas.Save();
            canvas.Translate(rightX - 6, topY + 76);
            canvas.RotateDegrees(90);
            DrawText(canvas, $"{year} · ANNUAL LOG", 0, 0, 9.5f, InkMuted, SKTextAlign.Center, letterSpacing: 1.6f);
            canvas.Restore();
            DrawLine(canvas, rightX - 20, topY, rightX - 20, topY + 154, Hairline);
            return;
        }

        // Traditional vertical CJK colophon stamp
        var colRightX = rightX - 8f;
        for (var i = 0; i < text.Length; i++)
        {
            DrawText(canvas, text[i].ToString(), colRightX, topY + 16 + i * 22f, 12.5f, InkMuted, SKTextAlign.Center);
        }
        var ruleX = colRightX - 16f;
        DrawLine(canvas, ruleX, topY, ruleX, topY + 160f, Hairline);

        var yearChars = FormatChineseYearDigits(year);
        var yearX = ruleX - 14f;
        for (var i = 0; i < yearChars.Length; i++)
        {
            DrawText(canvas, yearChars[i].ToString(), yearX, topY + 16 + i * 17f, 12f, Vermilion, SKTextAlign.Center);
        }
    }

    private static void DrawColophon(SKCanvas canvas, float leftX, float rightX, float midY, string rightLabel)
    {
        DrawBrandLockup(canvas, leftX, midY);
        DrawText(canvas, rightLabel, rightX, midY + 4f, 10.5f, InkMuted, SKTextAlign.Right, letterSpacing: 0.8f);
    }

    private static void DrawBrandLockup(SKCanvas canvas, float leftX, float midY)
    {
        var (back, front) = BrandMarkPaths.Value;
        const float markSize = 18f;
        var scale = markSize / 650f;
        canvas.Save();
        canvas.Translate(leftX, midY - markSize * 0.5f);
        canvas.Scale(scale, scale);
        canvas.Translate(-195f, -190f);
        using (var paint = new SKPaint { Color = InkPrimary, IsAntialias = true, Style = SKPaintStyle.Fill })
        {
            canvas.DrawPath(back, paint);
            canvas.DrawPath(front, paint);
        }
        canvas.Restore();
        DrawText(canvas, "Libzora", leftX + markSize + 9f, midY + 5f, 16f, InkPrimary);
    }

    private static void DrawHeadphoneIcon(SKCanvas canvas, float x, float y, float size, SKColor color)
    {
        var s = size / 16f;
        canvas.Save();
        canvas.Translate(x, y);
        canvas.Scale(s, s);
        using var stroke = new SKPaint { Color = color, Style = SKPaintStyle.Stroke, StrokeWidth = 1.4f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
        using var fill = new SKPaint { Color = color, Style = SKPaintStyle.Fill, IsAntialias = true };
        canvas.DrawArc(new SKRect(2.5f, 2.5f, 13.5f, 13.5f), 180, 180, false, stroke);
        canvas.DrawLine(2.5f, 8f, 2.5f, 9.5f, stroke);
        canvas.DrawLine(13.5f, 8f, 13.5f, 9.5f, stroke);
        canvas.DrawRoundRect(new SKRect(2f, 8.8f, 4.5f, 13.2f), 1.1f, 1.1f, fill);
        canvas.DrawRoundRect(new SKRect(11.5f, 8.8f, 14f, 13.2f), 1.1f, 1.1f, fill);
        canvas.Restore();
    }

    private static void DrawEInkGrain(SKCanvas canvas)
    {
        // Subtle deterministic matte electrophoretic paper micro-texture
        using var paint = new SKPaint { Color = new SKColor(0, 0, 0, 6), IsAntialias = false };
        uint seed = 0x9E3779B9;
        for (var i = 0; i < 4200; i++)
        {
            seed ^= seed << 13;
            seed ^= seed >> 17;
            seed ^= seed << 5;
            var px = (seed & 0xFFFF) % 720;
            var py = ((seed >> 16) & 0xFFFF) % 960;
            canvas.DrawPoint(px, py, paint);
        }
    }
}
