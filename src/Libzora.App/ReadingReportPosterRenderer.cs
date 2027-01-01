using System.Globalization;
using Avalonia.Platform;
using Libzora.Core;
using SkiaSharp;

namespace Libzora;

/// <summary>
/// Renders the three E-Ink monochrome + vermilion red reading report posters
/// (Brief, Shelf, Annual) at 1440 x 1920 px using SkiaSharp and the bundled
/// KingHwaOldSong typeface.
/// </summary>
internal static partial class ReadingReportPosterRenderer
{
    internal const int OutputWidth = 1440;
    internal const int OutputHeight = 1920;
    private const float LogicalWidth = 720f;
    private const float LogicalHeight = 960f;
    private const float RenderScale = 2f;

    // E-Ink daylight monochrome palette + surgical vermilion accent
    private static readonly SKColor PaperOuter = SKColor.Parse("#F3F3F1");
    private static readonly SKColor PaperSheet = SKColor.Parse("#F5F5F3");
    private static readonly SKColor ShelfBg = SKColor.Parse("#EFEFED");
    private static readonly SKColor InkPrimary = SKColor.Parse("#141414");
    private static readonly SKColor InkDeep = SKColor.Parse("#111111");
    private static readonly SKColor InkBar = SKColor.Parse("#181818");
    private static readonly SKColor InkListen = SKColor.Parse("#C5C5C1");
    private static readonly SKColor InkSecondary = SKColor.Parse("#5C5C59");
    private static readonly SKColor InkMuted = SKColor.Parse("#7D7D79");
    private static readonly SKColor Vermilion = SKColor.Parse("#C4322B");
    private static readonly SKColor VermilionSoft = SKColor.Parse("#E3A7A2");
    private static readonly SKColor HairlineStrong = new(20, 20, 20, 56);
    private static readonly SKColor Hairline = new(20, 20, 20, 46);
    private static readonly SKColor HairlineSubtle = new(20, 20, 20, 32);
    private static readonly SKColor GridFaint = new(17, 17, 17, 15);

    private static readonly SKColor[] HeatmapRamp =
    [
        SKColor.Parse("#E5E5E2"),
        SKColor.Parse("#C4C4C0"),
        SKColor.Parse("#8E8E8A"),
        SKColor.Parse("#4C4C49"),
        SKColor.Parse("#141414")
    ];

    private static readonly Lazy<SKTypeface> BundledTypeface = new(LoadBundledTypeface);
    private static readonly Lazy<(SKPath Back, SKPath Front)> BrandMarkPaths = new(BuildBrandMarkPaths);

    internal static byte[] RenderPng(ReadingReportSnapshot snapshot, string? dataRoot = null)
    {
        using var surface = SKSurface.Create(new SKImageInfo(OutputWidth, OutputHeight, SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Save();
        canvas.Scale(RenderScale, RenderScale);
        DrawPoster(canvas, snapshot, dataRoot);
        canvas.Restore();
        using var image = surface.Snapshot();
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static void DrawPoster(SKCanvas canvas, ReadingReportSnapshot snapshot, string? dataRoot)
    {
        switch (snapshot.Options.Template)
        {
            case ReadingReportTemplate.Shelf:
                DrawShelfPoster(canvas, snapshot, dataRoot);
                break;
            case ReadingReportTemplate.Annual:
                DrawAnnualPoster(canvas, snapshot);
                break;
            default:
                DrawBriefPoster(canvas, snapshot, dataRoot);
                break;
        }
        DrawEInkGrain(canvas);
    }

    // -------------------------------------------------------------------------
    // 01. Brief Poster (阅读简报)
    // -------------------------------------------------------------------------
    private static void DrawBriefPoster(SKCanvas canvas, ReadingReportSnapshot snapshot, string? dataRoot)
    {
        canvas.Clear(PaperOuter);
        var sheet = new SKRect(36, 34, LogicalWidth - 36, LogicalHeight - 32);
        DrawFramedSheet(canvas, sheet);

        // Band 1: Masthead
        var mastBottom = sheet.Top + 44;
        DrawRedSquare(canvas, sheet.Left + 26, sheet.Top + 19, 5.5f);
        DrawText(canvas, PeriodBriefHeader(snapshot.Options.Period), sheet.Left + 40, sheet.Top + 26, 12f, InkSecondary, letterSpacing: 1.8f);
        DrawText(canvas, FormatPeriodBadge(snapshot), sheet.Right - 26, sheet.Top + 26, 11f, InkMuted, SKTextAlign.Right);
        DrawLine(canvas, sheet.Left, mastBottom, sheet.Right, mastBottom, Hairline);

        // Band 2: Hero Split
        var heroBottom = mastBottom + 216;
        var splitX = sheet.Left + sheet.Width * 0.612f;
        DrawLine(canvas, splitX, mastBottom, splitX, heroBottom, Hairline);
        DrawLine(canvas, sheet.Left, heroBottom, sheet.Right, heroBottom, Hairline);

        var heroLeft = sheet.Left + 26;
        var heroTitle = snapshot.Options.ShowListening && snapshot.ListeningSeconds > 0
            ? PeriodHeroTitleWithAudio(snapshot.Options.Period)
            : PeriodHeroTitle(snapshot.Options.Period);
        DrawText(canvas, heroTitle, heroLeft, mastBottom + 38, 14.5f, InkSecondary, letterSpacing: 1.6f);

        DrawHeroDuration(canvas, snapshot.TotalSeconds, heroLeft, mastBottom + 134, 86f, 15f);

        // Seamless two-tone reading/listening split bar
        var barY = mastBottom + 162;
        var barW = splitX - heroLeft - 26;
        DrawModeSplitBar(canvas, heroLeft, barY, barW, snapshot.ReadingSeconds, snapshot.ListeningSeconds, snapshot.Options.ShowListening);

        // Right 3-row ledger (strictly left-aligned first digit column!)
        var rowH = (heroBottom - mastBottom) / 3f;
        var labelX = splitX + 22;
        var valueX = splitX + (sheet.Right - splitX) - 108;

        var streakVal = snapshot.StreakDays.ToString(CultureInfo.InvariantCulture);
        var streakUnit = snapshot.Options.Period == ReadingReportPeriod.Week
            ? UiText.Get("/ {0} 天", snapshot.PeriodDayCount)
            : UiText.Get("天");
        DrawLedgerRow(canvas, mastBottom, rowH, labelX, valueX, UiText.Get("连续打卡"), streakVal, streakUnit, accentNumber: snapshot.StreakDays > 0);
        DrawLine(canvas, splitX, mastBottom + rowH, sheet.Right, mastBottom + rowH, HairlineSubtle);

        var avgMinutes = Math.Max(0, (long)Math.Round(snapshot.DailyAverageSeconds / 60d));
        DrawLedgerRow(canvas, mastBottom + rowH, rowH, labelX, valueX, UiText.Get("日均时长"),
            avgMinutes.ToString(CultureInfo.InvariantCulture), UiText.Get("分钟"), accentNumber: false);
        DrawLine(canvas, splitX, mastBottom + rowH * 2, sheet.Right, mastBottom + rowH * 2, HairlineSubtle);

        if (snapshot.Options.ShowAnnotations)
        {
            DrawLedgerRow(canvas, mastBottom + rowH * 2, rowH, labelX, valueX, UiText.Get("记录批注"),
                snapshot.AnnotationCount.ToString(CultureInfo.InvariantCulture), UiText.Get("条"), accentNumber: false);
        }
        else
        {
            DrawLedgerRow(canvas, mastBottom + rowH * 2, rowH, labelX, valueX, UiText.Get("活跃天数"),
                snapshot.ActiveDays.ToString(CultureInfo.InvariantCulture), UiText.Get("天"), accentNumber: false);
        }

        // Band 3: Daily Cadence Chart
        var cadenceTop = heroBottom;
        var cadenceBottom = cadenceTop + 236;
        DrawLine(canvas, sheet.Left, cadenceBottom, sheet.Right, cadenceBottom, Hairline);

        DrawText(canvas, UiText.Get("每日节奏"), sheet.Left + 26, cadenceTop + 34, 15f, InkPrimary, letterSpacing: 1.5f);
        DrawModeLegendRight(canvas, sheet.Right - 26, cadenceTop + 34, snapshot.Options.ShowListening, UiText.Get("单位：分钟"));

        var chartRect = new SKRect(sheet.Left + 26, cadenceTop + 56, sheet.Right - 26, cadenceBottom - 16);
        DrawDailyCadenceChart(canvas, chartRect, snapshot);

        // Band 4: Featured Books (up to 3) or privacy-clean summary
        var booksTop = cadenceBottom;
        var footerTop = sheet.Bottom - 50;
        DrawLine(canvas, sheet.Left, footerTop, sheet.Right, footerTop, Hairline);

        var featured = snapshot.Books.Take(3).ToArray();
        if (snapshot.Options.ShowBooks && featured.Length > 0)
        {
            DrawText(canvas, UiText.Get("近期在读"), sheet.Left + 26, booksTop + 34, 15f, InkPrimary, letterSpacing: 1.5f);
            DrawText(canvas, UiText.Get("共 {0} 本", snapshot.BooksCount), sheet.Left + 106, booksTop + 34, 11f, InkMuted);
            DrawText(canvas, UiText.Get("按投入时长"), sheet.Right - 26, booksTop + 34, 11f, InkMuted, SKTextAlign.Right);

            var gridLeft = sheet.Left + 26;
            var gridWidth = sheet.Width - 52;
            const float gap = 24f;
            var colW = (gridWidth - gap * 2) / 3f;
            var shelfLineY = booksTop + 224;

            for (var i = 0; i < featured.Length; i++)
            {
                var book = featured[i];
                var colX = gridLeft + i * (colW + gap);
                var coverW = 104f;
                var coverH = 150f;
                var coverX = colX + (colW - coverW) * 0.5f;
                var coverY = shelfLineY - 14 - coverH;

                DrawHardcoverBook(canvas, new SKRect(coverX, coverY, coverX + coverW, coverY + coverH), book.Title, book.CoverPath, dataRoot);
                DrawLine(canvas, colX, shelfLineY, colX + colW, shelfLineY, HairlineSubtle);

                var metaTop = shelfLineY + 18;
                DrawText(canvas, (i + 1).ToString("00", CultureInfo.InvariantCulture), colX, metaTop, 10f, Vermilion);
                DrawText(canvas, FormatBookDurationCompact(book, snapshot.Options.ShowListening), colX + colW, metaTop, 9.5f, InkSecondary, SKTextAlign.Right);

                DrawEllipsizedText(canvas, book.Title, colX, metaTop + 20, colW, 13.5f, InkPrimary);
                var authorText = string.IsNullOrWhiteSpace(book.Author) ? UiText.Get("Libzora 书库") : book.Author;
                DrawEllipsizedText(canvas, authorText, colX, metaTop + 37, colW, 10.5f, InkMuted);

                // Progress hairline
                var progY = metaTop + 53;
                var progLabel = book.HasFinished
                    ? UiText.Get("已读完")
                    : $"{Math.Round(book.ProgressPercent):0}%";
                var labelW = MeasureText(progLabel, 9.5f) + 8f;
                var trackW = Math.Max(30f, colW - labelW);
                DrawRect(canvas, new SKRect(colX, progY - 2, colX + trackW, progY), new SKColor(17, 17, 17, 34));
                var fillW = trackW * (float)Math.Clamp(book.ProgressPercent / 100d, 0d, 1d);
                if (fillW > 0.5f)
                    DrawRect(canvas, new SKRect(colX, progY - 2, colX + fillW, progY), book.HasFinished ? Vermilion : InkPrimary);
                DrawText(canvas, progLabel, colX + colW, progY + 2.5f, 9.5f, book.HasFinished ? Vermilion : InkMuted, SKTextAlign.Right);
            }
        }
        else
        {
            DrawPrivacySummaryBand(canvas, new SKRect(sheet.Left + 26, booksTop + 24, sheet.Right - 26, footerTop - 20), snapshot);
        }

        // Band 5: Footer Colophon
        DrawColophon(canvas, sheet.Left + 26, sheet.Right - 26, footerTop + 25,
            UiText.Get("藏书纪事 · {0}", snapshot.Today.Year));
    }

    // -------------------------------------------------------------------------
    // 02. Shelf Poster (月度/周期阅读书墙)
    // -------------------------------------------------------------------------
    private static void DrawShelfPoster(SKCanvas canvas, ReadingReportSnapshot snapshot, string? dataRoot)
    {
        canvas.Clear(ShelfBg);
        using (var vigPaint = new SKPaint())
        {
            vigPaint.Shader = SKShader.CreateRadialGradient(
                new SKPoint(LogicalWidth * 0.5f, LogicalHeight * 0.48f),
                LogicalHeight * 0.58f,
                [new SKColor(255, 255, 255, 118), new SKColor(215, 215, 212, 52)],
                SKShaderTileMode.Clamp);
            canvas.DrawRect(0, 0, LogicalWidth, LogicalHeight, vigPaint);
        }

        const float padX = 42f;
        const float left = padX;
        const float right = LogicalWidth - padX;

        // Top micro bar
        const float microY = 48f;
        DrawRedSquare(canvas, left, microY - 7f, 5f);
        DrawText(canvas, UiText.Get("阅读书墙"), left + 13, microY, 11f, InkSecondary, letterSpacing: 1.8f);
        DrawText(canvas, FormatShelfDateBadge(snapshot), right, microY, 11f, InkMuted, SKTextAlign.Right);
        DrawLine(canvas, left, microY + 12, right, microY + 12, Hairline);

        // Editorial Title Band
        const float titleBottom = 172f;
        var heroNum = snapshot.Options.Period == ReadingReportPeriod.Month
            ? snapshot.PeriodStart.Month.ToString("00", CultureInfo.InvariantCulture)
            : snapshot.BooksCount.ToString(CultureInfo.InvariantCulture);
        DrawText(canvas, heroNum, left, 148, 70f, InkDeep);
        var numWidth = MeasureText(heroNum, 70f);
        DrawText(canvas, FormatShelfSubEyebrow(snapshot), left + numWidth + 14, 108, 12f, InkMuted, letterSpacing: 1.4f);
        DrawText(canvas, FormatShelfTitle(snapshot), left + numWidth + 14, 145, 29f, InkDeep, letterSpacing: 1.8f);

        // Right 4-stat mini ledger
        var stats = new List<(string Val, string Unit, string Label, bool Accent)>
        {
            (snapshot.BooksCount.ToString(CultureInfo.InvariantCulture), UiText.Get("本"), UiText.Get("翻阅书目"), false),
            (snapshot.BooksFinishedCount.ToString(CultureInfo.InvariantCulture), UiText.Get("本"), UiText.Get("完整读完"), snapshot.BooksFinishedCount > 0),
            (FormatCompactHoursNumber(snapshot.ReadingSeconds), UiText.Get("时"), UiText.Get("阅读时长"), false)
        };
        if (snapshot.Options.ShowListening)
        {
            stats.Add((FormatCompactHoursNumber(snapshot.ListeningSeconds), UiText.Get("时"), UiText.Get("听书时长"), false));
        }

        var statSlotW = stats.Count == 4 ? 76f : 86f;
        var statStartX = right - statSlotW * stats.Count;
        for (var i = 0; i < stats.Count; i++)
        {
            var sx = statStartX + i * statSlotW;
            if (i > 0) DrawLine(canvas, sx, 104, sx, 152, HairlineSubtle);
            var cellRight = sx + statSlotW - (i == stats.Count - 1 ? 0 : 12);
            var (val, unit, lbl, accent) = stats[i];
            var unitW = MeasureText(unit, 10.5f);
            DrawText(canvas, unit, cellRight, 132, 10.5f, InkMuted, SKTextAlign.Right);
            DrawText(canvas, val, cellRight - unitW - 2.5f, 132, 23f, accent ? Vermilion : InkDeep, SKTextAlign.Right);
            DrawText(canvas, lbl, cellRight, 150, 10.5f, InkMuted, SKTextAlign.Right);
        }

        DrawLine(canvas, left, titleBottom, right, titleBottom, Hairline);

        // 3x3 Gallery Book Wall
        const float footerTop = LogicalHeight - 76f;
        var books = snapshot.Books.Take(9).ToArray();
        if (snapshot.Options.ShowBooks && books.Length > 0)
        {
            var wallTop = titleBottom + 24f;
            var wallH = footerTop - wallTop - 12f;
            var rows = books.Length <= 3 ? 1 : books.Length <= 6 ? 2 : 3;
            var rowH = wallH / 3f;
            var startY = rows < 3 ? wallTop + (wallH - rowH * rows) * 0.42f : wallTop;
            var colW = (right - left - 56f) / 3f;

            for (var r = 0; r < rows; r++)
            {
                var rowBooks = books.Skip(r * 3).Take(3).ToArray();
                var rowTopY = startY + r * rowH;
                var coverW = 112f;
                var coverH = 162f;
                var ledgeY = rowTopY + coverH + 12f;

                DrawShelfLedge(canvas, left, right, ledgeY);

                var rowOffset = rowBooks.Length < 3 ? (3 - rowBooks.Length) * (colW + 28f) * 0.5f : 0f;
                for (var c = 0; c < rowBooks.Length; c++)
                {
                    var book = rowBooks[c];
                    var slotX = left + rowOffset + c * (colW + 28f);
                    var cx = slotX + colW * 0.5f;
                    var bx = cx - coverW * 0.5f;
                    var by = rowTopY;

                    // Soft ground contact shadow
                    using (var sh = new SKPaint { IsAntialias = true })
                    {
                        sh.Shader = SKShader.CreateRadialGradient(
                            new SKPoint(cx, ledgeY - 2),
                            coverW * 0.48f,
                            [new SKColor(0, 0, 0, 62), SKColors.Transparent],
                            SKShaderTileMode.Clamp);
                        canvas.DrawOval(cx, ledgeY - 2, coverW * 0.46f, 3.2f, sh);
                    }

                    DrawHardcoverBook(canvas, new SKRect(bx, by, bx + coverW, by + coverH), book.Title, book.CoverPath, dataRoot);

                    // Centered catalog caption: "01 书名 [🎧] ●"
                    var idxStr = (r * 3 + c + 1).ToString("00", CultureInfo.InvariantCulture);
                    var hasAudio = snapshot.Options.ShowListening && book.ListeningSeconds > 0;
                    DrawShelfBookCaption(canvas, cx, ledgeY + 21f, colW, idxStr, book.Title, book.HasFinished, hasAudio);
                }
            }
        }
        else
        {
            DrawPrivacySummaryBand(canvas, new SKRect(left, titleBottom + 40, right, footerTop - 40), snapshot);
        }

        // Footer Colophon + legend
        DrawLine(canvas, left, footerTop, right, footerTop, Hairline);
        var footMidY = footerTop + 28f;
        DrawBrandLockup(canvas, left, footMidY);

        if (snapshot.Options.ShowBooks && books.Length > 0)
        {
            var finishedInWall = books.Count(b => b.HasFinished);
            var readingInWall = books.Length - finishedInWall;
            var centerX = LogicalWidth * 0.5f;
            var doneText = UiText.Get("已读完 {0} 本", finishedInWall);
            var readText = UiText.Get("仍在读 {0} 本", readingInWall);
            var audioText = snapshot.Options.ShowListening ? UiText.Get("含听书") : string.Empty;
            DrawShelfLegend(canvas, centerX, footMidY + 4f, doneText, readText, audioText);
        }

        DrawText(canvas, snapshot.Today.ToString("yyyy.MM", CultureInfo.InvariantCulture), right, footMidY + 4f, 10.5f, InkMuted, SKTextAlign.Right);
    }

    // -------------------------------------------------------------------------
    // 03. Annual Poster (年度阅读档案 + 随阅读时长成长的阅读伙伴)
    // -------------------------------------------------------------------------
    private static void DrawAnnualPoster(SKCanvas canvas, ReadingReportSnapshot snapshot)
    {
        canvas.Clear(PaperOuter);
        var sheet = new SKRect(36, 34, LogicalWidth - 36, LogicalHeight - 32);
        DrawFramedSheet(canvas, sheet);

        // Masthead
        var mastBottom = sheet.Top + 44;
        DrawRedSquare(canvas, sheet.Left + 24, sheet.Top + 19, 5.5f);
        DrawText(canvas, UiText.Get("年度阅读档案"), sheet.Left + 38, sheet.Top + 26, 11.5f, InkSecondary, letterSpacing: 1.6f);
        var dateSpan = $"{snapshot.PeriodStart:yyyy.MM.dd} — {snapshot.PeriodEnd:MM.dd}";
        DrawText(canvas, dateSpan, sheet.Right - 24, sheet.Top + 26, 11f, InkMuted, SKTextAlign.Right);
        DrawLine(canvas, sheet.Left, mastBottom, sheet.Right, mastBottom, Hairline);

        // Hero + Reading Companion + Vertical Colophon Stamp
        var heroBottom = mastBottom + 230;
        var heroLeft = sheet.Left + 24;
        DrawText(canvas, FormatAnnualLead(snapshot), heroLeft, mastBottom + 40, 15f, InkSecondary, letterSpacing: 1.5f);

        var totalHours = snapshot.TotalSeconds / 3600d;
        var bigHourText = totalHours >= 10
            ? Math.Round(totalHours).ToString("0", CultureInfo.InvariantCulture)
            : totalHours.ToString("0.#", CultureInfo.InvariantCulture);
        DrawText(canvas, bigHourText, heroLeft, mastBottom + 148, 116f, InkDeep);
        var bigW = MeasureText(bigHourText, 116f);
        DrawText(canvas, UiText.Get("小时"), heroLeft + bigW + 12, mastBottom + 146, 20f, Vermilion, letterSpacing: 1.4f);
        DrawText(canvas, snapshot.Options.ShowListening ? UiText.Get("阅读与听书总计") : UiText.Get("年度阅读总计"),
            heroLeft + bigW + 12, mastBottom + 165, 10.5f, InkMuted);

        // Vertical colophon stamp on far right
        DrawVerticalColophonStamp(canvas, sheet.Right - 24, mastBottom + 26, snapshot.PeriodStart.Year);

        // Reading Companion positioned right above the right portion of the split bar
        var barW = 504f;
        var barY = mastBottom + 188;
        if (snapshot.Companion is { } companion)
        {
            var compSize = 152f;
            var compRect = new SKRect(heroLeft + barW - compSize - 4, barY - compSize + 18, heroLeft + barW - 4, barY + 18);
            DrawCompanionScene(canvas, compRect, companion);
        }

        // Seamless two-tone split bar + labels + companion stage title
        DrawModeSplitBar(canvas, heroLeft, barY, barW, snapshot.ReadingSeconds, snapshot.ListeningSeconds,
            snapshot.Options.ShowListening, compactHoursOnly: true, companion: snapshot.Companion);

        DrawLine(canvas, sheet.Left, heroBottom, sheet.Right, heroBottom, Hairline);

        // 4-Column Stat Ledger
        var ledgerBottom = heroBottom + 78;
        var cellW = sheet.Width / 4f;
        var ledgerItems = new (string Val, string Unit, string Label, bool Accent)[]
        {
            (snapshot.ActiveDays.ToString(CultureInfo.InvariantCulture), UiText.Get("天"), UiText.Get("活跃天数"), false),
            (snapshot.BooksFinishedCount.ToString(CultureInfo.InvariantCulture), UiText.Get("本"), UiText.Get("年度读完"), false),
            (snapshot.LongestStreakDays.ToString(CultureInfo.InvariantCulture), UiText.Get("天"), UiText.Get("最长连续"), snapshot.LongestStreakDays > 0),
            snapshot.Options.ShowWords
                ? FormatWordsStat(snapshot.TotalWords)
                : (snapshot.AnnotationCount.ToString(CultureInfo.InvariantCulture), UiText.Get("条"), UiText.Get("记录批注"), false)
        };
        for (var i = 0; i < 4; i++)
        {
            var cx = sheet.Left + i * cellW;
            if (i > 0) DrawLine(canvas, cx, heroBottom, cx, ledgerBottom, HairlineSubtle);
            var (val, unit, label, accent) = ledgerItems[i];
            var tx = cx + 22;
            DrawText(canvas, val, tx, heroBottom + 42, 30f, accent ? Vermilion : InkDeep);
            var vw = MeasureText(val, 30f);
            DrawText(canvas, unit, tx + vw + 4, heroBottom + 42, 11.5f, InkMuted);
            DrawText(canvas, label, tx, heroBottom + 61, 11f, InkMuted);
        }
        DrawLine(canvas, sheet.Left, ledgerBottom, sheet.Right, ledgerBottom, Hairline);

        // 365-Day E-Ink Grayscale Heatmap Matrix
        var hmTop = ledgerBottom;
        var hmBottom = hmTop + 186;
        DrawText(canvas, UiText.Get("全年足迹"), sheet.Left + 24, hmTop + 32, 14.5f, InkPrimary, letterSpacing: 1.5f);
        DrawHeatmapScaleLegend(canvas, sheet.Right - 24, hmTop + 32);
        DrawAnnualHeatmap(canvas, new SKRect(sheet.Left + 24, hmTop + 48, sheet.Right - 24, hmTop + 152), snapshot);

        var streakFoot = snapshot.LongestStreakDays > 0 && snapshot.LongestStreakStart is { } st && snapshot.LongestStreakEnd is { } en
            ? UiText.Get("{0}月至{1}月创下 {2} 天最长连续纪录", st.Month, en.Month, snapshot.LongestStreakDays)
            : UiText.Get("全年共 {0} 天保持阅读习惯", snapshot.ActiveDays);
        DrawText(canvas, streakFoot, sheet.Left + 24, hmBottom - 16, 11.5f, InkSecondary);
        if (snapshot.SingleDayMaxSeconds > 0)
        {
            DrawText(canvas, UiText.Get("单日最长 {0}", FormatHoursMinutes(snapshot.SingleDayMaxSeconds)),
                sheet.Right - 24, hmBottom - 16, 11.5f, InkSecondary, SKTextAlign.Right);
        }
        DrawLine(canvas, sheet.Left, hmBottom, sheet.Right, hmBottom, Hairline);

        // 12-Month Stacked Rhythm Chart
        var footerTop = sheet.Bottom - 50;
        var personaTop = footerTop - 42;
        DrawText(canvas, UiText.Get("月度节律"), sheet.Left + 24, hmBottom + 32, 14.5f, InkPrimary, letterSpacing: 1.5f);

        var peakMonth = snapshot.MonthlyPoints.OrderByDescending(m => m.TotalSeconds).FirstOrDefault();
        var peakNote = peakMonth is { TotalSeconds: > 0 }
            ? UiText.Get("峰值 · {0}月 {1}", peakMonth.Month, FormatCompactHoursWithUnit(peakMonth.TotalSeconds))
            : string.Empty;
        DrawModeLegendRight(canvas, sheet.Right - 24, hmBottom + 32, snapshot.Options.ShowListening, peakNote, accentRight: true);

        DrawMonthlyRhythmChart(canvas, new SKRect(sheet.Left + 24, hmBottom + 54, sheet.Right - 24, personaTop - 14), snapshot);

        // Quiet Persona Strip (open hairline row, zero gray box)
        DrawLine(canvas, sheet.Left, personaTop, sheet.Right, personaTop, HairlineSubtle);
        var personaMidY = personaTop + 25f;
        var px = sheet.Left + 24;
        if (snapshot.PeakReadingHour is { } prh)
        {
            var t = UiText.Get("阅读高峰 {0} – {1}", $"{prh:00}:00", $"{(prh + 1) % 24:00}:00");
            DrawText(canvas, t, px, personaMidY, 11f, InkSecondary);
            px += MeasureText(t, 11f) + 22f;
        }
        if (snapshot.Options.ShowListening && snapshot.PeakListeningHour is { } plh)
        {
            var t = UiText.Get("听书高峰 {0} – {1}", $"{plh:00}:00", $"{(plh + 1) % 24:00}:00");
            DrawText(canvas, t, px, personaMidY, 11f, InkSecondary);
        }
        else if (snapshot.PeakReadingHour is null)
        {
            DrawText(canvas, UiText.Get("全年共翻阅 {0} 本书", snapshot.BooksCount), px, personaMidY, 11f, InkSecondary);
        }

        var modeBadge = snapshot.Options.ShowBooks ? UiText.Get("年度藏书志") : UiText.Get("隐匿书目版");
        var badgeW = MeasureText(modeBadge, 11.5f);
        DrawCircle(canvas, sheet.Right - 24 - badgeW - 9, personaMidY - 3.5f, 2.5f, Vermilion);
        DrawText(canvas, modeBadge, sheet.Right - 24, personaMidY, 11.5f, InkSecondary, SKTextAlign.Right);

        // Footer Colophon
        DrawLine(canvas, sheet.Left, footerTop, sheet.Right, footerTop, Hairline);
        DrawColophon(canvas, sheet.Left + 24, sheet.Right - 24, footerTop + 25,
            UiText.Get("年度藏书志 · {0}", snapshot.PeriodStart.Year));
    }
}
