import SwiftUI
import UIKit

/// E-Ink monochrome + surgical vermilion palette shared by all three iOS report posters.
enum ReportPalette {
    static let paperOuter = Color(red: 0.953, green: 0.953, blue: 0.945) // #F3F3F1
    static let paperSheet = Color(red: 0.961, green: 0.961, blue: 0.953) // #F5F5F3
    static let shelfBg = Color(red: 0.937, green: 0.937, blue: 0.929)    // #EFEFED
    static let inkDeep = Color(red: 0.067, green: 0.067, blue: 0.067)    // #111111
    static let inkPrimary = Color(red: 0.078, green: 0.078, blue: 0.078) // #141414
    static let inkBar = Color(red: 0.094, green: 0.094, blue: 0.094)     // #181818
    static let inkListen = Color(red: 0.773, green: 0.773, blue: 0.757)  // #C5C5C1
    static let inkSecondary = Color(red: 0.361, green: 0.361, blue: 0.349) // #5C5C59
    static let inkMuted = Color(red: 0.490, green: 0.490, blue: 0.475)   // #7D7D79
    static let vermilion = Color(red: 0.769, green: 0.196, blue: 0.169)  // #C4322B
    static let vermilionSoft = Color(red: 0.890, green: 0.655, blue: 0.635) // #E3A7A2
    static let hairline = Color.black.opacity(0.18)
    static let hairlineSubtle = Color.black.opacity(0.13)
    static let gridFaint = Color.black.opacity(0.055)

    static let heatmapRamp: [Color] = [
        Color(red: 0.898, green: 0.898, blue: 0.886), // #E5E5E2
        Color(red: 0.769, green: 0.769, blue: 0.753), // #C4C4C0
        Color(red: 0.557, green: 0.557, blue: 0.541), // #8E8E8A
        Color(red: 0.298, green: 0.298, blue: 0.286), // #4C4C49
        Color(red: 0.078, green: 0.078, blue: 0.078)  // #141414
    ]

    static func font(_ size: CGFloat) -> Font {
        .custom("KingHwaOldSong", size: size)
    }
}

struct NativeReadingReportCompanionDisplay {
    let role: ReadingCompanion
    let appearance: CompanionAppearance?
    let displayName: String
    let totalReadingSeconds: Int64
    let booksFinished: Int
    let annotationCount: Int
    let streakDays: Int
    let stageTitle: String
}

/// Root 720 x 960 logical poster view (rendered at 2x = 1440 x 1920 PNG).
struct NativeReadingReportPosterView: View {
    let snapshot: NativeReadingReportSnapshot
    let companion: NativeReadingReportCompanionDisplay?
    let coverLookup: [String: UIImage]

    var body: some View {
        ZStack {
            switch snapshot.options.template {
            case .brief:
                BriefReportPoster(snapshot: snapshot, coverLookup: coverLookup)
            case .shelf:
                ShelfReportPoster(snapshot: snapshot, coverLookup: coverLookup)
            case .annual:
                AnnualReportPoster(snapshot: snapshot, companion: companion)
            }
        }
        .frame(width: 720, height: 960)
        .clipped()
        .environment(\.colorScheme, .light)
    }
}

// MARK: - 01. Brief Poster (周度阅读简报)

private struct BriefReportPoster: View {
    let snapshot: NativeReadingReportSnapshot
    let coverLookup: [String: UIImage]

    var body: some View {
        ZStack {
            ReportPalette.paperOuter
            ReportFramedSheet {
                VStack(spacing: 0) {
                    // Band 1: Masthead
                    HStack {
                        HStack(spacing: 9) {
                            Rectangle().fill(ReportPalette.vermilion).frame(width: 5.5, height: 5.5)
                            Text(ReportCopy.briefHeader(snapshot.options.period))
                                .font(ReportPalette.font(12))
                                .tracking(2.0)
                                .foregroundStyle(ReportPalette.inkSecondary)
                        }
                        Spacer()
                        Text(ReportCopy.periodBadge(snapshot))
                            .font(ReportPalette.font(11))
                            .foregroundStyle(ReportPalette.inkMuted)
                    }
                    .frame(height: 44)
                    .padding(.horizontal, 26)
                    .overlay(alignment: .bottom) { Rectangle().fill(ReportPalette.hairline).frame(height: 1) }

                    // Band 2: Hero Split
                    HStack(spacing: 0) {
                        VStack(alignment: .leading, spacing: 0) {
                            Text(snapshot.options.showListening && snapshot.listeningSeconds > 0
                                 ? ReportCopy.heroTitleWithAudio(snapshot.options.period)
                                 : ReportCopy.heroTitle(snapshot.options.period))
                                .font(ReportPalette.font(14.5))
                                .tracking(1.6)
                                .foregroundStyle(ReportPalette.inkSecondary)
                            Spacer(minLength: 10)
                            ReportHeroDurationView(totalSeconds: snapshot.totalSeconds)
                            Spacer(minLength: 12)
                            ReportModeSplitBar(
                                readSeconds: snapshot.readingSeconds,
                                listenSeconds: snapshot.listeningSeconds,
                                showListening: snapshot.options.showListening,
                                compactHours: false,
                                companionLabel: nil
                            )
                        }
                        .padding(.horizontal, 26)
                        .padding(.vertical, 24)
                        .frame(width: 396, height: 216, alignment: .leading)
                        .overlay(alignment: .trailing) { Rectangle().fill(ReportPalette.hairline).frame(width: 1) }

                        // Right 3-row ledger (first digit strictly aligned on one vertical column)
                        VStack(spacing: 0) {
                            ReportLedgerRow(
                                label: L("连续打卡"),
                                value: "\(snapshot.streakDays)",
                                unit: snapshot.options.period == .week ? L("/ {0} 天", snapshot.periodDayCount) : L("天"),
                                accent: snapshot.streakDays > 0
                            )
                            Rectangle().fill(ReportPalette.hairlineSubtle).frame(height: 1)
                            ReportLedgerRow(
                                label: L("日均时长"),
                                value: "\(max(0, Int((Double(snapshot.dailyAverageSeconds) / 60.0).rounded())))",
                                unit: L("分钟"),
                                accent: false
                            )
                            Rectangle().fill(ReportPalette.hairlineSubtle).frame(height: 1)
                            if snapshot.options.showAnnotations {
                                ReportLedgerRow(label: L("记录批注"), value: "\(snapshot.annotationCount)", unit: L("条"), accent: false)
                            } else {
                                ReportLedgerRow(label: L("活跃天数"), value: "\(snapshot.activeDays)", unit: L("天"), accent: false)
                            }
                        }
                        .frame(maxWidth: .infinity)
                        .frame(height: 216)
                    }
                    .overlay(alignment: .bottom) { Rectangle().fill(ReportPalette.hairline).frame(height: 1) }

                    // Band 3: Daily Cadence Chart
                    VStack(alignment: .leading, spacing: 10) {
                        HStack(alignment: .firstTextBaseline) {
                            Text(L("每日节奏"))
                                .font(ReportPalette.font(15))
                                .tracking(1.6)
                                .foregroundStyle(ReportPalette.inkPrimary)
                            Spacer()
                            ReportModeLegend(showListening: snapshot.options.showListening, trailing: L("单位：分钟"), accentTrailing: false)
                        }
                        ReportDailyCadenceChart(snapshot: snapshot)
                            .frame(height: 174)
                    }
                    .padding(.horizontal, 26)
                    .padding(.top, 20)
                    .padding(.bottom, 16)
                    .overlay(alignment: .bottom) { Rectangle().fill(ReportPalette.hairline).frame(height: 1) }

                    // Band 4: Featured Books (zero gray background box)
                    let featured = Array(snapshot.books.prefix(3))
                    if snapshot.options.showBooks && !featured.isEmpty {
                        VStack(alignment: .leading, spacing: 14) {
                            HStack(alignment: .firstTextBaseline) {
                                HStack(alignment: .firstTextBaseline, spacing: 10) {
                                    Text(L("近期在读"))
                                        .font(ReportPalette.font(15))
                                        .tracking(1.6)
                                        .foregroundStyle(ReportPalette.inkPrimary)
                                    Text(L("共 {0} 本", snapshot.booksCount))
                                        .font(ReportPalette.font(11))
                                        .foregroundStyle(ReportPalette.inkMuted)
                                }
                                Spacer()
                                Text(L("按投入时长"))
                                    .font(ReportPalette.font(11))
                                    .foregroundStyle(ReportPalette.inkMuted)
                            }
                            HStack(alignment: .top, spacing: 24) {
                                ForEach(Array(featured.enumerated()), id: \.element.id) { idx, book in
                                    VStack(alignment: .leading, spacing: 0) {
                                        VStack(spacing: 0) {
                                            ReportHardcoverBook(
                                                title: book.title,
                                                image: coverLookup[book.id],
                                                width: 104,
                                                height: 150
                                            )
                                            .padding(.top, 8)
                                            .padding(.bottom, 14)
                                            Rectangle().fill(ReportPalette.hairlineSubtle).frame(height: 1)
                                        }
                                        .frame(maxWidth: .infinity)

                                        HStack {
                                            Text(String(format: "%02d", idx + 1))
                                                .font(ReportPalette.font(10))
                                                .foregroundStyle(ReportPalette.vermilion)
                                            Spacer()
                                            Text(ReportCopy.bookDurationCompact(book, showListening: snapshot.options.showListening))
                                                .font(ReportPalette.font(9.5))
                                                .foregroundStyle(ReportPalette.inkSecondary)
                                                .lineLimit(1)
                                        }
                                        .padding(.top, 11)
                                        .padding(.bottom, 5)

                                        Text(book.title)
                                            .font(ReportPalette.font(13.5))
                                            .foregroundStyle(ReportPalette.inkPrimary)
                                            .lineLimit(1)

                                        Text(book.author.isEmpty ? L("Libzora 书库") : book.author)
                                            .font(ReportPalette.font(10.5))
                                            .foregroundStyle(ReportPalette.inkMuted)
                                            .lineLimit(1)
                                            .padding(.top, 2)
                                            .padding(.bottom, 9)

                                        HStack(spacing: 8) {
                                            GeometryReader { geo in
                                                ZStack(alignment: .leading) {
                                                    Rectangle().fill(Color.black.opacity(0.13))
                                                    Rectangle()
                                                        .fill(book.hasFinished ? ReportPalette.vermilion : ReportPalette.inkPrimary)
                                                        .frame(width: geo.size.width * min(1, max(0, book.progressPercent / 100)))
                                                }
                                            }
                                            .frame(height: 2)
                                            Text(book.hasFinished ? L("已读完") : "\(Int(book.progressPercent.rounded()))%")
                                                .font(ReportPalette.font(9.5))
                                                .foregroundStyle(book.hasFinished ? ReportPalette.vermilion : ReportPalette.inkMuted)
                                        }
                                    }
                                    .frame(maxWidth: .infinity, alignment: .leading)
                                }
                            }
                        }
                        .padding(.horizontal, 26)
                        .padding(.top, 20)
                        .padding(.bottom, 16)
                        .frame(maxHeight: .infinity, alignment: .top)
                    } else {
                        ReportPrivacySummaryBand(snapshot: snapshot)
                            .frame(maxWidth: .infinity, maxHeight: .infinity)
                    }

                    // Band 5: Footer Colophon
                    ReportColophonFooter(rightText: L("藏书纪事 · {0}", NativeReadingReportCalculator.utcCalendar.component(.year, from: snapshot.today)))
                        .padding(.horizontal, 26)
                        .frame(height: 50)
                        .overlay(alignment: .top) { Rectangle().fill(ReportPalette.hairline).frame(height: 1) }
                }
            }
            .padding(.top, 34)
            .padding(.bottom, 32)
            .padding(.horizontal, 36)
        }
    }
}

// MARK: - 02. Shelf Poster (月度阅读书墙)

private struct ShelfReportPoster: View {
    let snapshot: NativeReadingReportSnapshot
    let coverLookup: [String: UIImage]

    var body: some View {
        let books = Array(snapshot.books.prefix(9))
        let rows = stride(from: 0, to: books.count, by: 3).map { Array(books[$0..<min($0 + 3, books.count)]) }

        ZStack {
            ReportPalette.shelfBg
            RadialGradient(
                colors: [Color.white.opacity(0.45), Color.black.opacity(0.03)],
                center: .center,
                startRadius: 20,
                endRadius: 520
            )
            VStack(spacing: 0) {
                // Top micro bar
                HStack {
                    HStack(spacing: 8) {
                        Rectangle().fill(ReportPalette.vermilion).frame(width: 5, height: 5)
                        Text(L("阅读书墙"))
                            .font(ReportPalette.font(11))
                            .tracking(1.8)
                            .foregroundStyle(ReportPalette.inkSecondary)
                    }
                    Spacer()
                    Text(ReportCopy.shelfDateBadge(snapshot))
                        .font(ReportPalette.font(11))
                        .foregroundStyle(ReportPalette.inkMuted)
                }
                .padding(.bottom, 10)
                .overlay(alignment: .bottom) { Rectangle().fill(ReportPalette.hairline).frame(height: 1) }

                // Editorial Title Band
                HStack(alignment: .bottom) {
                    HStack(alignment: .bottom, spacing: 14) {
                        let heroNum = snapshot.options.period == .month
                            ? String(format: "%02d", NativeReadingReportCalculator.utcCalendar.component(.month, from: snapshot.periodStart))
                            : "\(snapshot.booksCount)"
                        Text(heroNum)
                            .font(ReportPalette.font(70))
                            .foregroundStyle(ReportPalette.inkDeep)
                            .lineLimit(1)
                            .offset(y: 6)
                        VStack(alignment: .leading, spacing: 4) {
                            Text(ReportCopy.shelfSubEyebrow(snapshot))
                                .font(ReportPalette.font(12))
                                .tracking(1.4)
                                .foregroundStyle(ReportPalette.inkMuted)
                            Text(ReportCopy.shelfTitle(snapshot))
                                .font(ReportPalette.font(29))
                                .tracking(1.8)
                                .foregroundStyle(ReportPalette.inkDeep)
                        }
                    }
                    Spacer()
                    HStack(spacing: 14) {
                        ShelfMiniStat(value: "\(snapshot.booksCount)", unit: L("本"), label: L("翻阅书目"), accent: false, showDivider: false)
                        ShelfMiniStat(value: "\(snapshot.booksFinishedCount)", unit: L("本"), label: L("完整读完"), accent: snapshot.booksFinishedCount > 0, showDivider: true)
                        ShelfMiniStat(value: ReportCopy.compactHoursNumber(snapshot.readingSeconds), unit: L("时"), label: L("阅读时长"), accent: false, showDivider: true)
                        if snapshot.options.showListening {
                            ShelfMiniStat(value: ReportCopy.compactHoursNumber(snapshot.listeningSeconds), unit: L("时"), label: L("听书时长"), accent: false, showDivider: true)
                        }
                    }
                    .padding(.bottom, 2)
                }
                .padding(.vertical, 18)
                .overlay(alignment: .bottom) { Rectangle().fill(ReportPalette.hairline).frame(height: 1) }

                // Book Wall
                if snapshot.options.showBooks && !rows.isEmpty {
                    VStack(spacing: 0) {
                        Spacer(minLength: 14)
                        ForEach(Array(rows.enumerated()), id: \.offset) { rIdx, rowBooks in
                            VStack(spacing: 0) {
                                HStack(alignment: .bottom, spacing: 28) {
                                    ForEach(Array(rowBooks.enumerated()), id: \.element.id) { cIdx, book in
                                        let num = rIdx * 3 + cIdx + 1
                                        VStack(spacing: 0) {
                                            ReportHardcoverBook(
                                                title: book.title,
                                                image: coverLookup[book.id],
                                                width: 112,
                                                height: 162
                                            )
                                            .padding(.bottom, 12)

                                            HStack(spacing: 5) {
                                                Text(String(format: "%02d", num))
                                                    .font(ReportPalette.font(9.5))
                                                    .foregroundStyle(ReportPalette.inkMuted)
                                                Text(book.title)
                                                    .font(ReportPalette.font(11.5))
                                                    .foregroundStyle(ReportPalette.inkPrimary)
                                                    .lineLimit(1)
                                                if snapshot.options.showListening && book.listeningSeconds > 0 {
                                                    Image(systemName: "headphones")
                                                        .font(.system(size: 9))
                                                        .foregroundStyle(ReportPalette.inkMuted)
                                                }
                                                if book.hasFinished {
                                                    Circle().fill(ReportPalette.vermilion).frame(width: 5, height: 5)
                                                } else {
                                                    Circle().stroke(ReportPalette.inkMuted, lineWidth: 1).frame(width: 5, height: 5)
                                                }
                                            }
                                            .padding(.top, 9)
                                        }
                                        .frame(maxWidth: .infinity)
                                    }
                                }
                                .overlay(alignment: .bottom) {
                                    Rectangle()
                                        .fill(LinearGradient(colors: [Color.black.opacity(0.04), Color.black.opacity(0.20), Color.black.opacity(0.20), Color.black.opacity(0.04)], startPoint: .leading, endPoint: .trailing))
                                        .frame(height: 1)
                                        .offset(y: -25)
                                }
                            }
                            if rIdx < rows.count - 1 {
                                Spacer(minLength: 14)
                            }
                        }
                        Spacer(minLength: 14)
                    }
                    .frame(maxHeight: .infinity)
                } else {
                    ReportPrivacySummaryBand(snapshot: snapshot)
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                }

                // Footer
                HStack {
                    ReportBrandLockup()
                    Spacer()
                    if snapshot.options.showBooks && !books.isEmpty {
                        let done = books.filter(\.hasFinished).count
                        let reading = books.count - done
                        HStack(spacing: 14) {
                            HStack(spacing: 5) {
                                Circle().fill(ReportPalette.vermilion).frame(width: 5, height: 5)
                                Text(L("已读完 {0} 本", done))
                            }
                            HStack(spacing: 5) {
                                Circle().stroke(ReportPalette.inkMuted, lineWidth: 1).frame(width: 5, height: 5)
                                Text(L("仍在读 {0} 本", reading))
                            }
                            if snapshot.options.showListening {
                                HStack(spacing: 4) {
                                    Image(systemName: "headphones").font(.system(size: 9))
                                    Text(L("含听书"))
                                }
                            }
                        }
                        .font(ReportPalette.font(10.5))
                        .foregroundStyle(ReportPalette.inkSecondary)
                    }
                    Spacer()
                    Text(ReportCopy.yearMonthNumeric(snapshot.today))
                        .font(ReportPalette.font(10.5))
                        .foregroundStyle(ReportPalette.inkMuted)
                }
                .padding(.top, 14)
                .overlay(alignment: .top) { Rectangle().fill(ReportPalette.hairline).frame(height: 1) }
            }
            .padding(.top, 34)
            .padding(.bottom, 30)
            .padding(.horizontal, 42)
        }
    }
}

private struct ShelfMiniStat: View {
    let value: String
    let unit: String
    let label: String
    let accent: Bool
    let showDivider: Bool

    var body: some View {
        VStack(alignment: .trailing, spacing: 5) {
            HStack(alignment: .firstTextBaseline, spacing: 2) {
                Text(value)
                    .font(ReportPalette.font(24))
                    .foregroundStyle(accent ? ReportPalette.vermilion : ReportPalette.inkDeep)
                Text(unit)
                    .font(ReportPalette.font(11))
                    .foregroundStyle(ReportPalette.inkMuted)
            }
            Text(label)
                .font(ReportPalette.font(10.5))
                .foregroundStyle(ReportPalette.inkMuted)
        }
        .padding(.leading, showDivider ? 14 : 0)
        .overlay(alignment: .leading) {
            if showDivider {
                Rectangle().fill(ReportPalette.hairlineSubtle).frame(width: 1)
            }
        }
    }
}

// MARK: - 03. Annual Poster (年度阅读档案 + 成长型阅读伙伴)

private struct AnnualReportPoster: View {
    let snapshot: NativeReadingReportSnapshot
    let companion: NativeReadingReportCompanionDisplay?

    var body: some View {
        let year = NativeReadingReportCalculator.utcCalendar.component(.year, from: snapshot.periodStart)
        ZStack {
            ReportPalette.paperOuter
            ReportFramedSheet {
                VStack(spacing: 0) {
                    // Masthead
                    HStack {
                        HStack(spacing: 8) {
                            Rectangle().fill(ReportPalette.vermilion).frame(width: 5.5, height: 5.5)
                            Text(L("年度阅读档案"))
                                .font(ReportPalette.font(11.5))
                                .tracking(1.6)
                                .foregroundStyle(ReportPalette.inkSecondary)
                        }
                        Spacer()
                        Text(ReportCopy.dateRangeSpan(snapshot.periodStart, snapshot.periodEnd))
                            .font(ReportPalette.font(11))
                            .foregroundStyle(ReportPalette.inkMuted)
                    }
                    .frame(height: 44)
                    .padding(.horizontal, 24)
                    .overlay(alignment: .bottom) { Rectangle().fill(ReportPalette.hairline).frame(height: 1) }

                    // Hero + Reading Companion (aligned to widget 7-stage growth!) + Vertical Colophon
                    HStack(alignment: .top, spacing: 0) {
                        ZStack(alignment: .bottomTrailing) {
                            VStack(alignment: .leading, spacing: 0) {
                                Text(ReportCopy.annualLead(year))
                                    .font(ReportPalette.font(15))
                                    .tracking(1.5)
                                    .foregroundStyle(ReportPalette.inkSecondary)
                                HStack(alignment: .bottom, spacing: 14) {
                                    Text(ReportCopy.compactHoursNumber(snapshot.totalSeconds))
                                        .font(ReportPalette.font(116))
                                        .foregroundStyle(ReportPalette.inkDeep)
                                        .lineLimit(1)
                                        .offset(y: 10)
                                    VStack(alignment: .leading, spacing: 5) {
                                        Text(L("小时"))
                                            .font(ReportPalette.font(20))
                                            .tracking(1.4)
                                            .foregroundStyle(ReportPalette.vermilion)
                                        Text(snapshot.options.showListening ? L("阅读与听书总计") : L("年度阅读总计"))
                                            .font(ReportPalette.font(10.5))
                                            .foregroundStyle(ReportPalette.inkMuted)
                                    }
                                    .padding(.bottom, 6)
                                }
                                .padding(.top, 8)
                                Spacer(minLength: 14)
                                ReportModeSplitBar(
                                    readSeconds: snapshot.readingSeconds,
                                    listenSeconds: snapshot.listeningSeconds,
                                    showListening: snapshot.options.showListening,
                                    compactHours: true,
                                    companionLabel: companion.map { ($0.displayName, $0.stageTitle) }
                                )
                            }
                            .frame(width: 504, alignment: .leading)

                            if let companion {
                                ReportCompanionStageView(companion: companion)
                                    .frame(width: 148, height: 148)
                                    .offset(x: -6, y: -14)
                            }
                        }
                        Spacer(minLength: 12)
                        ReportVerticalStamp(year: year)
                    }
                    .padding(.horizontal, 24)
                    .padding(.vertical, 24)
                    .frame(height: 232)
                    .overlay(alignment: .bottom) { Rectangle().fill(ReportPalette.hairline).frame(height: 1) }

                    // 4-Column Ledger
                    HStack(spacing: 0) {
                        AnnualLedgerCell(value: "\(snapshot.activeDays)", unit: L("天"), label: L("活跃天数"), accent: false, showDivider: false)
                        AnnualLedgerCell(value: "\(snapshot.booksFinishedCount)", unit: L("本"), label: L("年度读完"), accent: false, showDivider: true)
                        AnnualLedgerCell(value: "\(snapshot.longestStreakDays)", unit: L("天"), label: L("最长连续"), accent: snapshot.longestStreakDays > 0, showDivider: true)
                        if snapshot.options.showWords {
                            let w = ReportCopy.wordsStat(snapshot.totalWords)
                            AnnualLedgerCell(value: w.val, unit: w.unit, label: L("阅读字数"), accent: false, showDivider: true)
                        } else {
                            AnnualLedgerCell(value: "\(snapshot.annotationCount)", unit: L("条"), label: L("记录批注"), accent: false, showDivider: true)
                        }
                    }
                    .frame(height: 78)
                    .overlay(alignment: .bottom) { Rectangle().fill(ReportPalette.hairline).frame(height: 1) }

                    // 365-Day Heatmap
                    VStack(alignment: .leading, spacing: 10) {
                        HStack(alignment: .firstTextBaseline) {
                            Text(L("全年足迹"))
                                .font(ReportPalette.font(14.5))
                                .tracking(1.5)
                                .foregroundStyle(ReportPalette.inkPrimary)
                            Spacer()
                            HStack(spacing: 4) {
                                Text(L("少")).font(ReportPalette.font(10)).foregroundStyle(ReportPalette.inkMuted)
                                ForEach(0..<ReportPalette.heatmapRamp.count, id: \.self) { idx in
                                    RoundedRectangle(cornerRadius: 1.2)
                                        .fill(ReportPalette.heatmapRamp[idx])
                                        .frame(width: 8, height: 8)
                                }
                                Text(L("多")).font(ReportPalette.font(10)).foregroundStyle(ReportPalette.inkMuted)
                            }
                        }
                        ReportAnnualHeatmapView(snapshot: snapshot)
                            .frame(height: 108)
                        HStack {
                            Text(ReportCopy.streakFoot(snapshot))
                                .font(ReportPalette.font(11.5))
                                .foregroundStyle(ReportPalette.inkSecondary)
                            Spacer()
                            if snapshot.singleDayMaxSeconds > 0 {
                                Text(L("单日最长 {0}", ReportCopy.hoursMinutes(snapshot.singleDayMaxSeconds)))
                                    .font(ReportPalette.font(11.5))
                                    .foregroundStyle(ReportPalette.inkSecondary)
                            }
                        }
                    }
                    .padding(.horizontal, 24)
                    .padding(.vertical, 18)
                    .overlay(alignment: .bottom) { Rectangle().fill(ReportPalette.hairline).frame(height: 1) }

                    // 12-Month Stacked Rhythm
                    VStack(alignment: .leading, spacing: 10) {
                        HStack(alignment: .firstTextBaseline) {
                            Text(L("月度节律"))
                                .font(ReportPalette.font(14.5))
                                .tracking(1.5)
                                .foregroundStyle(ReportPalette.inkPrimary)
                            Spacer()
                            let peak = snapshot.monthlyPoints.max(by: { $0.totalSeconds < $1.totalSeconds })
                            let peakNote = (peak?.totalSeconds ?? 0) > 0
                                ? L("峰值 · {0}月 {1}", peak!.month, ReportCopy.compactHoursWithUnit(peak!.totalSeconds))
                                : ""
                            ReportModeLegend(showListening: snapshot.options.showListening, trailing: peakNote, accentTrailing: true)
                        }
                        ReportMonthlyRhythmChart(snapshot: snapshot)
                            .frame(height: 132)
                    }
                    .padding(.horizontal, 24)
                    .frame(maxHeight: .infinity)

                    // Quiet Persona Strip
                    HStack {
                        HStack(spacing: 20) {
                            if let prh = snapshot.peakReadingHour {
                                Text(L("阅读高峰 {0} – {1}", String(format: "%02d:00", prh), String(format: "%02d:00", (prh + 1) % 24)))
                            }
                            if snapshot.options.showListening, let plh = snapshot.peakListeningHour {
                                Text(L("听书高峰 {0} – {1}", String(format: "%02d:00", plh), String(format: "%02d:00", (plh + 1) % 24)))
                            } else if snapshot.peakReadingHour == nil {
                                Text(L("全年共翻阅 {0} 本书", snapshot.booksCount))
                            }
                        }
                        .font(ReportPalette.font(11))
                        .foregroundStyle(ReportPalette.inkSecondary)
                        Spacer()
                        HStack(spacing: 6) {
                            Circle().fill(ReportPalette.vermilion).frame(width: 5, height: 5)
                            Text(snapshot.options.showBooks ? L("年度藏书志") : L("隐匿书目版"))
                                .font(ReportPalette.font(11.5))
                                .foregroundStyle(ReportPalette.inkSecondary)
                        }
                    }
                    .padding(.horizontal, 24)
                    .frame(height: 42)
                    .overlay(alignment: .top) { Rectangle().fill(ReportPalette.hairlineSubtle).frame(height: 1) }

                    // Footer Colophon
                    ReportColophonFooter(rightText: L("年度藏书志 · {0}", year))
                        .padding(.horizontal, 24)
                        .frame(height: 50)
                        .overlay(alignment: .top) { Rectangle().fill(ReportPalette.hairline).frame(height: 1) }
                }
            }
            .padding(.top, 34)
            .padding(.bottom, 32)
            .padding(.horizontal, 36)
        }
    }
}

private struct AnnualLedgerCell: View {
    let value: String
    let unit: String
    let label: String
    let accent: Bool
    let showDivider: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 5) {
            HStack(alignment: .firstTextBaseline, spacing: 4) {
                Text(value)
                    .font(ReportPalette.font(30))
                    .foregroundStyle(accent ? ReportPalette.vermilion : ReportPalette.inkDeep)
                Text(unit)
                    .font(ReportPalette.font(11.5))
                    .foregroundStyle(ReportPalette.inkMuted)
            }
            Text(label)
                .font(ReportPalette.font(11))
                .foregroundStyle(ReportPalette.inkMuted)
        }
        .padding(.leading, 22)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
        .overlay(alignment: .leading) {
            if showDivider { Rectangle().fill(ReportPalette.hairlineSubtle).frame(width: 1) }
        }
    }
}

/// Renders the exact live widget Reading Companion scene driven by cumulative reading seconds,
/// softly desaturated into E-Ink ink harmony for the annual report poster.
struct ReportCompanionStageView: View {
    let companion: NativeReadingReportCompanionDisplay

    var body: some View {
        let profile = KkReadingTreeProfile(
            totalSeconds: companion.totalReadingSeconds,
            todaySeconds: 0,
            streakDays: companion.streakDays,
            booksFinished: companion.booksFinished,
            annotationCount: companion.annotationCount,
            atmosphere: KkTreeAtmosphere(season: .winter, festival: .none, enabled: false)
        )
        KkReadingTreeCanvas(profile: profile, companion: companion.role, appearance: companion.appearance)
            .saturation(companion.role.isAnimal ? 0.55 : 0.35)
            .contrast(1.04)
    }
}
