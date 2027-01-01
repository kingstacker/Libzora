import SwiftUI
import UIKit

// MARK: - Shared Poster Subviews & Charts

struct ReportFramedSheet<Content: View>: View {
    @ViewBuilder let content: () -> Content

    var body: some View {
        content()
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .background(ReportPalette.paperSheet)
            .overlay {
                Rectangle().stroke(Color.black.opacity(0.22), lineWidth: 1)
            }
            .overlay {
                // Swiss corner registration ticks
                GeometryReader { geo in
                    let w = geo.size.width
                    let h = geo.size.height
                    Path { p in
                        let o: CGFloat = 4
                        let t: CGFloat = 7
                        p.move(to: CGPoint(x: -o, y: -o + t)); p.addLine(to: CGPoint(x: -o, y: -o)); p.addLine(to: CGPoint(x: -o + t, y: -o))
                        p.move(to: CGPoint(x: w + o - t, y: -o)); p.addLine(to: CGPoint(x: w + o, y: -o)); p.addLine(to: CGPoint(x: w + o, y: -o + t))
                        p.move(to: CGPoint(x: -o, y: h + o - t)); p.addLine(to: CGPoint(x: -o, y: h + o)); p.addLine(to: CGPoint(x: -o + t, y: h + o))
                        p.move(to: CGPoint(x: w + o - t, y: h + o)); p.addLine(to: CGPoint(x: w + o, y: h + o)); p.addLine(to: CGPoint(x: w + o, y: h + o - t))
                    }
                    .stroke(ReportPalette.inkPrimary, lineWidth: 1)
                }
            }
            .padding(.top, 34)
            .padding(.bottom, 32)
            .padding(.horizontal, 36)
            .background(ReportPalette.paperOuter)
    }
}

struct ReportHeroDurationView: View {
    let totalSeconds: Int64

    var body: some View {
        let totalMin = max(0, Int((Double(totalSeconds) / 60.0).rounded()))
        let h = totalMin / 60
        let m = totalMin % 60
        HStack(alignment: .firstTextBaseline, spacing: 0) {
            if h == 0 {
                Text("\(m)").font(ReportPalette.font(86)).foregroundStyle(ReportPalette.inkDeep)
                Text(L("分钟")).font(ReportPalette.font(15)).foregroundStyle(ReportPalette.inkSecondary).padding(.leading, 6)
            } else {
                Text("\(h)").font(ReportPalette.font(86)).foregroundStyle(ReportPalette.inkDeep)
                Text(L("小时")).font(ReportPalette.font(15)).foregroundStyle(ReportPalette.inkSecondary).padding(.leading, 5).padding(.trailing, 14)
                Text(String(format: "%02d", m)).font(ReportPalette.font(86)).foregroundStyle(ReportPalette.inkDeep)
                Text(L("分钟")).font(ReportPalette.font(15)).foregroundStyle(ReportPalette.inkSecondary).padding(.leading, 5)
            }
        }
        .lineLimit(1)
        .minimumScaleFactor(0.7)
    }
}

struct ReportLedgerRow: View {
    let label: String
    let value: String
    let unit: String
    let accent: Bool

    var body: some View {
        HStack(spacing: 0) {
            Text(label)
                .font(ReportPalette.font(13.5))
                .tracking(0.8)
                .foregroundStyle(ReportPalette.inkSecondary)
            Spacer(minLength: 8)
            HStack(alignment: .firstTextBaseline, spacing: 4) {
                Text(value)
                    .font(ReportPalette.font(32))
                    .foregroundStyle(accent ? ReportPalette.vermilion : ReportPalette.inkDeep)
                Text(unit)
                    .font(ReportPalette.font(12))
                    .foregroundStyle(ReportPalette.inkMuted)
            }
            .frame(width: 92, alignment: .leading)
        }
        .padding(.horizontal, 22)
        .frame(maxHeight: .infinity)
    }
}

struct ReportModeSplitBar: View {
    let readSeconds: Int64
    let listenSeconds: Int64
    let showListening: Bool
    let compactHours: Bool
    let companionLabel: (name: String, stage: String)?

    var body: some View {
        let effListen = showListening ? listenSeconds : 0
        let total = max(1, readSeconds + effListen)
        let ratio = min(1.0, max(0.0, Double(readSeconds) / Double(total)))
        let readPct = Int((ratio * 100).rounded())
        let listenPct = effListen > 0 ? max(0, 100 - readPct) : 0

        VStack(alignment: .leading, spacing: 8) {
            GeometryReader { geo in
                HStack(spacing: 1.5) {
                    if readSeconds + effListen == 0 {
                        Rectangle().fill(ReportPalette.inkListen)
                    } else if effListen == 0 {
                        Rectangle().fill(ReportPalette.inkBar)
                    } else {
                        Rectangle().fill(ReportPalette.inkBar).frame(width: max(2, geo.size.width * ratio - 1))
                        Rectangle().fill(ReportPalette.inkListen)
                    }
                }
            }
            .frame(height: 3.5)

            HStack(spacing: 16) {
                HStack(spacing: 6) {
                    Rectangle().fill(ReportPalette.inkBar).frame(width: 6.5, height: 6.5)
                    Text(L("阅读 {0}", compactHours ? ReportCopy.compactHoursWithUnit(readSeconds) : ReportCopy.hoursMinutes(readSeconds)))
                        .font(ReportPalette.font(11.5))
                        .foregroundStyle(ReportPalette.inkPrimary)
                    if effListen > 0 {
                        Text("\(readPct)%").font(ReportPalette.font(10)).foregroundStyle(ReportPalette.inkMuted)
                    }
                }
                if effListen > 0 {
                    HStack(spacing: 6) {
                        Rectangle().fill(ReportPalette.inkListen).frame(width: 6.5, height: 6.5)
                        Text(L("听书 {0}", compactHours ? ReportCopy.compactHoursWithUnit(effListen) : ReportCopy.hoursMinutes(effListen)))
                            .font(ReportPalette.font(11.5))
                            .foregroundStyle(ReportPalette.inkPrimary)
                        Text("\(listenPct)%").font(ReportPalette.font(10)).foregroundStyle(ReportPalette.inkMuted)
                    }
                }
                Spacer(minLength: 4)
                if let companionLabel {
                    HStack(spacing: 0) {
                        Text("\(companionLabel.name) · ")
                            .foregroundStyle(ReportPalette.inkMuted)
                        Text(companionLabel.stage)
                            .foregroundStyle(ReportPalette.vermilion)
                    }
                    .font(ReportPalette.font(11))
                    .padding(.trailing, 14)
                }
            }
        }
    }
}

struct ReportModeLegend: View {
    let showListening: Bool
    let trailing: String
    let accentTrailing: Bool

    var body: some View {
        HStack(spacing: 14) {
            HStack(spacing: 5) {
                Rectangle().fill(ReportPalette.inkBar).frame(width: 6.5, height: 6.5)
                Text(L("阅读"))
            }
            if showListening {
                HStack(spacing: 5) {
                    Rectangle().fill(ReportPalette.inkListen).frame(width: 6.5, height: 6.5)
                    Text(L("听书"))
                }
            }
            if !trailing.isEmpty {
                Text(trailing)
                    .foregroundStyle(accentTrailing ? ReportPalette.vermilion : ReportPalette.inkMuted)
            }
        }
        .font(ReportPalette.font(10.5))
        .foregroundStyle(ReportPalette.inkSecondary)
    }
}

struct ReportDailyCadenceChart: View {
    let snapshot: NativeReadingReportSnapshot

    var body: some View {
        Canvas { ctx, size in
            let points = snapshot.dailyPoints
            guard !points.isEmpty else { return }
            let plotRight = size.width - 66
            let baseY = size.height - 26
            let topY: CGFloat = 18
            let chartH = max(40, baseY - topY)
            let maxMin = max(10.0, points.map { Double($0.totalSeconds) / 60.0 }.max() ?? 10.0)
            let scaleMax = ceil(maxMin / 20.0) * 20.0 + 10.0
            let avgMin = points.map { Double($0.totalSeconds) / 60.0 }.reduce(0, +) / Double(points.count)

            for i in 1...3 {
                let gy = baseY - chartH * CGFloat(i) / 3.0
                var line = Path(); line.move(to: CGPoint(x: 0, y: gy)); line.addLine(to: CGPoint(x: size.width, y: gy))
                ctx.stroke(line, with: .color(ReportPalette.gridFaint), lineWidth: 1)
            }

            if avgMin > 0 {
                let avgY = baseY - CGFloat(avgMin / scaleMax) * chartH
                var dash = Path(); dash.move(to: CGPoint(x: 0, y: avgY)); dash.addLine(to: CGPoint(x: plotRight + 6, y: avgY))
                ctx.stroke(dash, with: .color(ReportPalette.vermilion.opacity(0.42)), style: StrokeStyle(lineWidth: 1, dash: [2.5, 3.5]))
                let avgText = Text(L("日均 {0} 分", Int(avgMin.rounded()))).font(ReportPalette.font(9.5)).foregroundColor(ReportPalette.vermilion)
                ctx.draw(avgText, at: CGPoint(x: size.width, y: avgY), anchor: .trailing)
            }

            let peakSec = points.map(\.totalSeconds).max() ?? 0
            let step = plotRight / CGFloat(points.count)
            let barW: CGFloat = points.count <= 7 ? 13 : min(11, max(4, step * 0.56))
            let strideStep = points.count <= 7 ? 1 : max(1, Int(ceil(Double(points.count) / 7.0)))

            for (idx, pt) in points.enumerated() {
                let cx = step * CGFloat(idx) + step * 0.5
                let totalMin = Double(pt.totalSeconds) / 60.0
                let readMin = Double(pt.readingSeconds) / 60.0
                let totalH = totalMin > 0 ? max(2.5, CGFloat(totalMin / scaleMax) * chartH) : 0
                let readH = readMin > 0 ? min(totalH, CGFloat(readMin / scaleMax) * chartH) : 0
                let isPeak = peakSec > 0 && pt.totalSeconds == peakSec

                if totalH > 0 {
                    let topBarY = baseY - totalH
                    let fullRect = CGRect(x: cx - barW / 2, y: topBarY, width: barW, height: totalH)
                    ctx.fill(Path(roundedRect: fullRect, cornerRadius: 1.5), with: .color(isPeak ? ReportPalette.vermilionSoft : ReportPalette.inkListen))
                    if readH > 0 {
                        let readRect = CGRect(x: cx - barW / 2, y: baseY - readH, width: barW, height: readH)
                        ctx.fill(Path(readRect), with: .color(isPeak ? ReportPalette.vermilion : ReportPalette.inkBar))
                    }
                    if isPeak {
                        let dy = topBarY - 20
                        var diamond = Path()
                        diamond.move(to: CGPoint(x: cx, y: dy - 3))
                        diamond.addLine(to: CGPoint(x: cx + 3, y: dy))
                        diamond.addLine(to: CGPoint(x: cx, y: dy + 3))
                        diamond.addLine(to: CGPoint(x: cx - 3, y: dy))
                        diamond.closeSubpath()
                        ctx.fill(diamond, with: .color(ReportPalette.vermilion))
                    }
                    if points.count <= 7 || isPeak || idx % strideStep == 0 {
                        let val = Text("\(max(1, Int(totalMin.rounded())))")
                            .font(ReportPalette.font(10))
                            .foregroundColor(isPeak ? ReportPalette.vermilion : ReportPalette.inkSecondary)
                        ctx.draw(val, at: CGPoint(x: cx, y: topBarY - 10), anchor: .center)
                    }
                }
                if points.count <= 7 || idx % strideStep == 0 || idx == points.count - 1 {
                    let lbl = points.count <= 7 ? ReportCopy.weekdayShort(pt.date) : String(pt.dateKey.suffix(5))
                    let text = Text(lbl).font(ReportPalette.font(11.5)).foregroundColor(isPeak ? ReportPalette.vermilion : ReportPalette.inkPrimary)
                    ctx.draw(text, at: CGPoint(x: cx, y: baseY + 15), anchor: .center)
                }
            }

            var base = Path(); base.move(to: CGPoint(x: 0, y: baseY)); base.addLine(to: CGPoint(x: size.width, y: baseY))
            ctx.stroke(base, with: .color(ReportPalette.inkPrimary.opacity(0.38)), lineWidth: 1)
        }
    }
}

struct ReportAnnualHeatmapView: View {
    let snapshot: NativeReadingReportSnapshot

    var body: some View {
        Canvas { ctx, size in
            let days = snapshot.heatmapDays
            guard !days.isEmpty else { return }
            let cols = 52
            let cell: CGFloat = 9.2
            let gap: CGFloat = 2.6
            let step = cell + gap
            let hmTop: CGFloat = 18

            let monthCols = [0, 4, 8, 13, 17, 21, 26, 30, 35, 39, 43, 48]
            for (m, col) in monthCols.enumerated() {
                let lbl = Text(ReportCopy.monthShort(m + 1)).font(ReportPalette.font(9)).foregroundColor(ReportPalette.inkMuted)
                ctx.draw(lbl, at: CGPoint(x: CGFloat(col) * step, y: 6), anchor: .leading)
            }

            let positive = days.map(\.totalSeconds).filter { $0 > 0 }.sorted()
            let q1 = positive.isEmpty ? 600 : positive[positive.count * 25 / 100]
            let q2 = positive.isEmpty ? 1800 : positive[positive.count * 50 / 100]
            let q3 = positive.isEmpty ? 3600 : positive[positive.count * 78 / 100]

            let firstWeekday = NativeReadingReportCalculator.utcCalendar.component(.weekday, from: days[0].date)
            let mondayOffset = (firstWeekday + 5) % 7
            var minCol: Int?
            var maxCol: Int?

            for (i, day) in days.enumerated() {
                let slot = mondayOffset + i
                let col = slot / 7
                let row = slot % 7
                if col >= cols { break }
                let level = day.totalSeconds <= 0 ? 0 : (day.totalSeconds <= q1 ? 1 : (day.totalSeconds <= q2 ? 2 : (day.totalSeconds <= q3 ? 3 : 4)))
                let rect = CGRect(x: CGFloat(col) * step, y: hmTop + CGFloat(row) * step, width: cell, height: cell)
                ctx.fill(Path(roundedRect: rect, cornerRadius: 1.2), with: .color(ReportPalette.heatmapRamp[level]))

                if let st = snapshot.longestStreakStart, let en = snapshot.longestStreakEnd, day.date >= st && day.date <= en {
                    minCol = minCol.map { min($0, col) } ?? col
                    maxCol = maxCol.map { max($0, col) } ?? col
                }
            }

            if let c1 = minCol, let c2 = maxCol, snapshot.longestStreakDays >= 3 {
                let sx1 = CGFloat(c1) * step
                let sx2 = CGFloat(c2) * step + cell
                let sy = hmTop + 7 * step + 3
                var line = Path(); line.move(to: CGPoint(x: sx1, y: sy)); line.addLine(to: CGPoint(x: sx2, y: sy))
                ctx.stroke(line, with: .color(ReportPalette.vermilion), lineWidth: 1.5)
                ctx.fill(Path(ellipseIn: CGRect(x: sx1 - 1.8, y: sy - 1.8, width: 3.6, height: 3.6)), with: .color(ReportPalette.vermilion))
                ctx.fill(Path(ellipseIn: CGRect(x: sx2 - 1.8, y: sy - 1.8, width: 3.6, height: 3.6)), with: .color(ReportPalette.vermilion))
            }
        }
    }
}

struct ReportMonthlyRhythmChart: View {
    let snapshot: NativeReadingReportSnapshot

    var body: some View {
        Canvas { ctx, size in
            let months = snapshot.monthlyPoints
            guard !months.isEmpty else { return }
            let plotRight = size.width - 64
            let baseY = size.height - 22
            let topY: CGFloat = 14
            let chartH = max(36, baseY - topY)
            let maxH = max(4.0, months.map { Double($0.totalSeconds) / 3600.0 }.max() ?? 4.0)
            let scaleMax = ceil(maxH / 5.0) * 5.0 + 3.0
            let avgH = months.map { Double($0.totalSeconds) / 3600.0 }.reduce(0, +) / Double(months.count)

            for i in 1...3 {
                let gy = baseY - chartH * CGFloat(i) / 3.0
                var g = Path(); g.move(to: CGPoint(x: 0, y: gy)); g.addLine(to: CGPoint(x: size.width, y: gy))
                ctx.stroke(g, with: .color(ReportPalette.gridFaint), lineWidth: 1)
            }

            if avgH > 0 {
                let avgY = baseY - CGFloat(avgH / scaleMax) * chartH
                var dash = Path(); dash.move(to: CGPoint(x: 0, y: avgY)); dash.addLine(to: CGPoint(x: plotRight + 6, y: avgY))
                ctx.stroke(dash, with: .color(ReportPalette.vermilion.opacity(0.42)), style: StrokeStyle(lineWidth: 1, dash: [2.5, 3.5]))
                let lbl = Text(L("月均 {0} 时", Int(avgH.rounded()))).font(ReportPalette.font(9)).foregroundColor(ReportPalette.vermilion)
                ctx.draw(lbl, at: CGPoint(x: size.width, y: avgY), anchor: .trailing)
            }

            let peakSec = months.map(\.totalSeconds).max() ?? 0
            let step = plotRight / CGFloat(months.count)
            let barW: CGFloat = 11.5

            for (i, m) in months.enumerated() {
                let cx = step * CGFloat(i) + step * 0.5
                let totalVal = Double(m.totalSeconds) / 3600.0
                let readVal = Double(m.readingSeconds) / 3600.0
                let totalPx = totalVal > 0 ? max(2.5, CGFloat(totalVal / scaleMax) * chartH) : 0
                let readPx = readVal > 0 ? min(totalPx, CGFloat(readVal / scaleMax) * chartH) : 0
                let isPeak = peakSec > 0 && m.totalSeconds == peakSec

                if totalPx > 0 {
                    let topBarY = baseY - totalPx
                    ctx.fill(Path(roundedRect: CGRect(x: cx - barW / 2, y: topBarY, width: barW, height: totalPx), cornerRadius: 1.4),
                             with: .color(isPeak ? ReportPalette.vermilionSoft : ReportPalette.inkListen))
                    if readPx > 0 {
                        ctx.fill(Path(CGRect(x: cx - barW / 2, y: baseY - readPx, width: barW, height: readPx)),
                                 with: .color(isPeak ? ReportPalette.vermilion : ReportPalette.inkBar))
                    }
                    let txt = totalVal >= 1 ? "\(Int(totalVal.rounded()))" : "<1"
                    ctx.draw(Text(txt).font(ReportPalette.font(9.5)).foregroundColor(isPeak ? ReportPalette.vermilion : ReportPalette.inkSecondary),
                             at: CGPoint(x: cx, y: topBarY - 9), anchor: .center)
                }
                ctx.draw(Text(ReportCopy.monthShort(m.month)).font(ReportPalette.font(10.5)).foregroundColor(isPeak ? ReportPalette.vermilion : ReportPalette.inkPrimary),
                         at: CGPoint(x: cx, y: baseY + 13), anchor: .center)
            }

            var base = Path(); base.move(to: CGPoint(x: 0, y: baseY)); base.addLine(to: CGPoint(x: size.width, y: baseY))
            ctx.stroke(base, with: .color(ReportPalette.inkPrimary.opacity(0.38)), lineWidth: 1)
        }
    }
}

struct ReportHardcoverBook: View {
    let title: String
    let image: UIImage?
    let width: CGFloat
    let height: CGFloat

    var body: some View {
        ZStack {
            if let image {
                Image(uiImage: image)
                    .resizable()
                    .scaledToFill()
                    .frame(width: width, height: height, alignment: .top)
                    .clipped()
            } else {
                ZStack {
                    Color(red: 0.918, green: 0.918, blue: 0.902)
                    Rectangle()
                        .stroke(ReportPalette.hairline, lineWidth: 0.8)
                        .padding(10)
                    Text(title)
                        .font(ReportPalette.font(11.5))
                        .foregroundStyle(ReportPalette.inkPrimary)
                        .multilineTextAlignment(.center)
                        .lineLimit(3)
                        .padding(14)
                }
                .frame(width: width, height: height)
            }

            // Hardcover left spine crease
            LinearGradient(
                stops: [
                    .init(color: Color.black.opacity(0.22), location: 0.0),
                    .init(color: Color.white.opacity(0.24), location: 0.026),
                    .init(color: Color.black.opacity(0.10), location: 0.044),
                    .init(color: Color.clear, location: 0.12)
                ],
                startPoint: .leading,
                endPoint: .trailing
            )
        }
        .frame(width: width, height: height)
        .clipShape(RoundedRectangle(cornerRadius: 2))
        .overlay(RoundedRectangle(cornerRadius: 2).stroke(Color.black.opacity(0.15), lineWidth: 0.6))
        .shadow(color: Color.black.opacity(0.22), radius: 10, x: -2, y: 10)
        .shadow(color: Color.black.opacity(0.12), radius: 3, x: 0, y: 3)
    }
}

struct ReportPrivacySummaryBand: View {
    let snapshot: NativeReadingReportSnapshot

    var body: some View {
        VStack(spacing: 10) {
            Text(L("共翻阅 {0} 本书 · 读完 {1} 本", snapshot.booksCount, snapshot.booksFinishedCount))
                .font(ReportPalette.font(15))
                .tracking(1.2)
                .foregroundStyle(ReportPalette.inkPrimary)
            if !snapshot.options.showBooks {
                Text(L("已开启隐私模式 · 隐藏书封与书名"))
                    .font(ReportPalette.font(11.5))
                    .foregroundStyle(ReportPalette.inkMuted)
            }
        }
    }
}

struct ReportVerticalStamp: View {
    let year: Int

    var body: some View {
        if NativeLocalization.language == "en-US" {
            HStack(spacing: 10) {
                Rectangle().fill(ReportPalette.hairline).frame(width: 1, height: 150)
                Text("\(year) · ANNUAL LOG")
                    .font(ReportPalette.font(9.5))
                    .tracking(1.6)
                    .foregroundStyle(ReportPalette.inkMuted)
                    .rotationEffect(.degrees(90))
                    .fixedSize()
                    .frame(width: 14, height: 150)
            }
        } else {
            let yearChars = Array(ReportCopy.chineseYearDigits(year))
            let stampChars = Array(L("岁末读书纪录"))
            HStack(alignment: .top, spacing: 11) {
                VStack(spacing: 4) {
                    ForEach(Array(yearChars.enumerated()), id: \.offset) { _, ch in
                        Text(String(ch)).font(ReportPalette.font(12)).foregroundStyle(ReportPalette.vermilion)
                    }
                }
                Rectangle().fill(ReportPalette.hairline).frame(width: 1, height: 162)
                VStack(spacing: 7) {
                    ForEach(Array(stampChars.enumerated()), id: \.offset) { _, ch in
                        Text(String(ch)).font(ReportPalette.font(12.5)).foregroundStyle(ReportPalette.inkMuted)
                    }
                }
            }
        }
    }
}

struct ReportColophonFooter: View {
    let rightText: String

    var body: some View {
        HStack {
            ReportBrandLockup()
            Spacer()
            Text(rightText)
                .font(ReportPalette.font(10.5))
                .tracking(0.8)
                .foregroundStyle(ReportPalette.inkMuted)
        }
    }
}

struct ReportBrandLockup: View {
    var body: some View {
        HStack(spacing: 9) {
            if let icon = UIImage(named: "AppIcon") ?? Bundle.main.url(forResource: "AppIcon", withExtension: "png").flatMap({ UIImage(contentsOfFile: $0.path) }) {
                Image(uiImage: icon)
                    .resizable()
                    .scaledToFit()
                    .frame(width: 18, height: 18)
                    .clipShape(RoundedRectangle(cornerRadius: 4))
            } else {
                Image(systemName: "book.closed")
                    .font(.system(size: 14, weight: .medium))
                    .foregroundStyle(ReportPalette.inkPrimary)
            }
            Text("Libzora")
                .font(ReportPalette.font(16))
                .foregroundStyle(ReportPalette.inkPrimary)
        }
    }
}

// MARK: - Localized Poster Copy Helpers

enum ReportCopy {
    static var isEnglish: Bool { NativeLocalization.language == "en-US" }

    static func briefHeader(_ period: NativeReadingReportPeriod) -> String {
        switch period {
        case .week: return L("周度阅读简报")
        case .month: return L("月度阅读简报")
        case .year: return L("年度阅读简报")
        case .all: return L("累计阅读简报")
        }
    }

    static func heroTitle(_ period: NativeReadingReportPeriod) -> String {
        switch period {
        case .week: return L("本周阅读时长")
        case .month: return L("本月阅读时长")
        case .year: return L("今年阅读时长")
        case .all: return L("累计阅读时长")
        }
    }

    static func heroTitleWithAudio(_ period: NativeReadingReportPeriod) -> String {
        switch period {
        case .week: return L("本周阅读与听书")
        case .month: return L("本月阅读与听书")
        case .year: return L("今年阅读与听书")
        case .all: return L("累计阅读与听书")
        }
    }

    static func periodBadge(_ snapshot: NativeReadingReportSnapshot) -> String {
        let cal = NativeReadingReportCalculator.utcCalendar
        if snapshot.options.period == .week {
            let week = cal.component(.weekOfYear, from: snapshot.periodStart)
            return L("第 {0} 周 · {1}", week, dateRangeSpan(snapshot.periodStart, snapshot.periodEnd))
        }
        return dateRangeSpan(snapshot.periodStart, snapshot.periodEnd)
    }

    static func dateRangeSpan(_ start: Date, _ end: Date) -> String {
        let cal = NativeReadingReportCalculator.utcCalendar
        let s = cal.dateComponents([.year, .month, .day], from: start)
        let e = cal.dateComponents([.month, .day], from: end)
        return String(format: "%04d.%02d.%02d — %02d.%02d", s.year ?? 2026, s.month ?? 1, s.day ?? 1, e.month ?? 12, e.day ?? 31)
    }

    static func yearMonthNumeric(_ date: Date) -> String {
        let c = NativeReadingReportCalculator.utcCalendar.dateComponents([.year, .month], from: date)
        return String(format: "%04d.%02d", c.year ?? 2026, c.month ?? 1)
    }

    static func shelfDateBadge(_ snapshot: NativeReadingReportSnapshot) -> String {
        let cal = NativeReadingReportCalculator.utcCalendar
        let y = cal.component(.year, from: snapshot.periodStart)
        let m = cal.component(.month, from: snapshot.periodStart)
        switch snapshot.options.period {
        case .month: return L("{0} 年 {1} 月", y, m)
        case .year: return L("{0} 年", y)
        case .week: return dateRangeSpan(snapshot.periodStart, snapshot.periodEnd)
        case .all: return L("全部藏书")
        }
    }

    static func shelfSubEyebrow(_ snapshot: NativeReadingReportSnapshot) -> String {
        let cal = NativeReadingReportCalculator.utcCalendar
        let y = cal.component(.year, from: snapshot.periodStart)
        let m = cal.component(.month, from: snapshot.periodStart)
        if isEnglish {
            let names = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"]
            return "\(names[max(0, min(11, m - 1))]), \(y)"
        }
        let season: String
        switch m {
        case 3...5: season = L("春")
        case 6...8: season = L("夏")
        case 9...11: season = L("秋")
        default: season = L("冬")
        }
        return L("{0}年 · {1}", chineseYearDigits(y), season)
    }

    static func shelfTitle(_ snapshot: NativeReadingReportSnapshot) -> String {
        let cal = NativeReadingReportCalculator.utcCalendar
        let y = cal.component(.year, from: snapshot.periodStart)
        let m = cal.component(.month, from: snapshot.periodStart)
        switch snapshot.options.period {
        case .week: return L("本周书单")
        case .month:
            if isEnglish {
                let names = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"]
                return "\(names[max(0, min(11, m - 1))]) Shelf"
            }
            let cn = [
                "\u{4E00}", "\u{4E8C}", "\u{4E09}", "\u{56DB}", "\u{4E94}", "\u{516D}",
                "\u{4E03}", "\u{516B}", "\u{4E5D}", "\u{5341}", "\u{5341}\u{4E00}", "\u{5341}\u{4E8C}"
            ]
            return L("{0}月书单", cn[max(0, min(11, m - 1))])
        case .year: return L("{0} 年度书单", y)
        case .all: return L("藏书书墙")
        }
    }

    static func annualLead(_ year: Int) -> String {
        if isEnglish { return "In \(year), time spent with books" }
        return L("{0}年，我在字句间度过了", chineseYearDigits(year))
    }

    static func chineseYearDigits(_ year: Int) -> String {
        let scalars: [UnicodeScalar] = [
            UnicodeScalar(0x3007)!, UnicodeScalar(0x4E00)!, UnicodeScalar(0x4E8C)!, UnicodeScalar(0x4E09)!,
            UnicodeScalar(0x56DB)!, UnicodeScalar(0x4E94)!, UnicodeScalar(0x516D)!, UnicodeScalar(0x4E03)!,
            UnicodeScalar(0x516B)!, UnicodeScalar(0x4E5D)!
        ]
        return String(String(format: "%04d", year).map { ch in
            if let v = ch.wholeNumberValue, v >= 0, v < 10 { return Character(scalars[v]) }
            return ch
        })
    }

    static func weekdayShort(_ date: Date) -> String {
        let w = NativeReadingReportCalculator.utcCalendar.component(.weekday, from: date)
        switch w {
        case 2: return L("周一")
        case 3: return L("周二")
        case 4: return L("周三")
        case 5: return L("周四")
        case 6: return L("周五")
        case 7: return L("周六")
        default: return L("周日")
        }
    }

    static func monthShort(_ month: Int) -> String {
        if isEnglish {
            let abbr = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"]
            return abbr[max(0, min(11, month - 1))]
        }
        return L("{0}月", month)
    }

    static func hoursMinutes(_ seconds: Int64) -> String {
        let totalMin = max(0, Int((Double(seconds) / 60.0).rounded()))
        let h = totalMin / 60
        let m = totalMin % 60
        if h == 0 { return L("{0} 分钟", m) }
        if m == 0 { return L("{0} 小时", h) }
        return L("{0} 小时 {1} 分", h, m)
    }

    static func compactHoursNumber(_ seconds: Int64) -> String {
        let hours = Double(seconds) / 3600.0
        if hours >= 10 { return String(format: "%.0f", hours.rounded()) }
        let rounded = (hours * 10).rounded() / 10
        return rounded.truncatingRemainder(dividingBy: 1) == 0
            ? String(format: "%.0f", rounded)
            : String(format: "%.1f", rounded)
    }

    static func compactHoursWithUnit(_ seconds: Int64) -> String {
        L("{0} 小时", compactHoursNumber(seconds))
    }

    static func bookDurationCompact(_ book: NativeReadingReportBook, showListening: Bool) -> String {
        func shortHm(_ sec: Int64) -> String {
            let m = max(0, Int((Double(sec) / 60.0).rounded()))
            let h = m / 60
            let rem = m % 60
            if h == 0 { return L("{0}分", rem) }
            return L("{0}时{1}分", h, String(format: "%02d", rem))
        }
        if showListening && book.listeningSeconds > 0 && book.readingSeconds > 0 {
            return L("读 {0} · 听 {1}", shortHm(book.readingSeconds), shortHm(book.listeningSeconds))
        }
        if showListening && book.listeningSeconds > 0 {
            return L("听 {0}", shortHm(book.listeningSeconds))
        }
        return L("读 {0}", shortHm(book.readingSeconds))
    }

    static func wordsStat(_ words: Int64) -> (val: String, unit: String) {
        if words >= 10_000 && !isEnglish {
            let wan = Double(words) / 10_000.0
            let str = wan >= 10 ? String(format: "%.0f", wan.rounded()) : String(format: "%.1f", wan)
            return (str, L("万"))
        }
        if words >= 1_000 && isEnglish {
            return (String(format: "%.1f", Double(words) / 1000.0), "k")
        }
        return ("\(words)", L("字"))
    }

    static func streakFoot(_ snapshot: NativeReadingReportSnapshot) -> String {
        if snapshot.longestStreakDays > 0, let st = snapshot.longestStreakStart, let en = snapshot.longestStreakEnd {
            let cal = NativeReadingReportCalculator.utcCalendar
            return L("{0}月至{1}月创下 {2} 天最长连续纪录", cal.component(.month, from: st), cal.component(.month, from: en), snapshot.longestStreakDays)
        }
        return L("全年共 {0} 天保持阅读习惯", snapshot.activeDays)
    }
}
