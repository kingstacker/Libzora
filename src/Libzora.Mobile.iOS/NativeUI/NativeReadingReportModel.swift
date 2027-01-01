import Foundation

enum NativeReadingReportTemplate: Int, CaseIterable, Equatable {
    case brief = 0
    case shelf = 1
    case annual = 2
}

enum NativeReadingReportPeriod: Int, CaseIterable, Equatable {
    case week = 0
    case month = 1
    case year = 2
    case all = 3
}

struct NativeReadingReportOptions: Equatable {
    var template: NativeReadingReportTemplate = .brief
    var period: NativeReadingReportPeriod = .week
    var showBooks: Bool = true
    var showListening: Bool = true
    var showWords: Bool = true
    var showAnnotations: Bool = true
}

struct NativeReadingReportDayPoint: Identifiable, Equatable {
    let dateKey: String
    let date: Date
    let totalSeconds: Int64
    let readingSeconds: Int64
    let listeningSeconds: Int64
    var id: String { dateKey }
}

struct NativeReadingReportMonthPoint: Identifiable, Equatable {
    let year: Int
    let month: Int
    let totalSeconds: Int64
    let readingSeconds: Int64
    let listeningSeconds: Int64
    var id: Int { year * 100 + month }
}

struct NativeReadingReportBook: Identifiable, Equatable {
    let id: String
    let title: String
    let author: String
    let coverPath: String?
    let progressPercent: Double
    let totalSeconds: Int64
    let readingSeconds: Int64
    let listeningSeconds: Int64
    let hasFinished: Bool
}

struct NativeReadingReportInputDay: Equatable {
    let date: String
    let activeSeconds: Int64
    let listeningSeconds: Int64
}

struct NativeReadingReportInputBook: Equatable {
    let id: String
    let title: String
    let author: String
    let coverPath: String?
    let progressPercent: Double
    let cumulativeSeconds: Int64
    let listeningSeconds: Int64
    let hasFinished: Bool
    let updatedAt: String?
}

struct NativeReadingReportInput: Equatable {
    let todayKey: String
    let totalSeconds: Int64
    let listeningSeconds: Int64
    let totalWords: Int64
    let booksStarted: Int
    let booksFinished: Int
    let annotationCount: Int
    let bookmarkCount: Int
    let streakDays: Int
    let peakReadingHour: Int?
    let peakListeningHour: Int?
    let dailyReading: [NativeReadingReportInputDay]
    let books: [NativeReadingReportInputBook]
}

struct NativeReadingReportSnapshot: Equatable {
    let options: NativeReadingReportOptions
    let today: Date
    let periodStart: Date
    let periodEnd: Date
    let totalSeconds: Int64
    let readingSeconds: Int64
    let listeningSeconds: Int64
    let dailyAverageSeconds: Int64
    let activeDays: Int
    let periodDayCount: Int
    let streakDays: Int
    let longestStreakDays: Int
    let longestStreakStart: Date?
    let longestStreakEnd: Date?
    let singleDayMaxSeconds: Int64
    let booksCount: Int
    let booksFinishedCount: Int
    let totalWords: Int64
    let annotationCount: Int
    let bookmarkCount: Int
    let peakReadingHour: Int?
    let peakListeningHour: Int?
    let dailyPoints: [NativeReadingReportDayPoint]
    let monthlyPoints: [NativeReadingReportMonthPoint]
    let heatmapDays: [NativeReadingReportDayPoint]
    let books: [NativeReadingReportBook]

    // The dashboard is ordered by recency, while posters rank books by reading time.
    // Use the same selection for loading artwork and drawing the poster.
    var displayedBooks: [NativeReadingReportBook] {
        guard options.showBooks else { return [] }
        switch options.template {
        case .brief: return Array(books.prefix(3))
        case .shelf: return Array(books.prefix(9))
        case .annual: return []
        }
    }
}

enum NativeReadingReportCalculator {
    private static let stageThresholds: [Int64] = [
        0, 1, 3_600, 18_000, 72_000, 216_000, 648_000
    ]

    static let utcCalendar: Calendar = {
        var cal = Calendar(identifier: .gregorian)
        cal.timeZone = TimeZone(secondsFromGMT: 0)!
        cal.firstWeekday = 2 // Monday
        return cal
    }()

    static func companionStageIndex(forTotalSeconds seconds: Int64) -> Int {
        let clamped = max(0, seconds)
        var stage = 0
        for (idx, threshold) in stageThresholds.enumerated() where clamped >= threshold {
            stage = idx
        }
        return stage
    }

    static func parseDay(_ key: String) -> Date? {
        let parts = key.split(separator: "-")
        guard parts.count == 3,
              let y = Int(parts[0]),
              let m = Int(parts[1]),
              let d = Int(parts[2]) else { return nil }
        return utcCalendar.date(from: DateComponents(year: y, month: m, day: d))
    }

    static func dayKey(_ date: Date) -> String {
        let c = utcCalendar.dateComponents([.year, .month, .day], from: date)
        return String(format: "%04d-%02d-%02d", c.year ?? 2026, c.month ?? 1, c.day ?? 1)
    }

    static func build(
        input: NativeReadingReportInput,
        options: NativeReadingReportOptions
    ) -> NativeReadingReportSnapshot {
        let today = parseDay(input.todayKey) ?? utcCalendar.startOfDay(for: Date())

        var dayMap: [String: (active: Int64, listening: Int64)] = [:]
        for item in input.dailyReading {
            let active = max(0, item.activeSeconds)
            let listening = min(active, max(0, item.listeningSeconds))
            if let existing = dayMap[item.date] {
                dayMap[item.date] = (existing.active + active, existing.listening + listening)
            } else {
                dayMap[item.date] = (active, listening)
            }
        }

        let bounds = resolvePeriodBounds(period: options.period, today: today, days: input.dailyReading)
        let start = bounds.start
        let end = bounds.end
        let effectiveEnd = min(end, today)
        let spanDays = max(1, (utcCalendar.dateComponents([.day], from: start, to: end).day ?? 0) + 1)
        let elapsedDays = effectiveEnd >= start
            ? max(1, (utcCalendar.dateComponents([.day], from: start, to: effectiveEnd).day ?? 0) + 1)
            : 1

        let chartStart: Date
        let chartEnd: Date
        switch options.period {
        case .week, .month:
            chartStart = start
            chartEnd = end
        case .year, .all:
            chartStart = utcCalendar.date(byAdding: .day, value: -6, to: today) ?? today
            chartEnd = today
        }
        let dailyPoints = buildDaySeries(from: chartStart, to: chartEnd, today: today, map: dayMap, includeListening: options.showListening)

        let targetYear = utcCalendar.component(.year, from: options.period == .all ? today : start)
        let monthlyPoints = buildYearMonths(year: targetYear, today: today, map: dayMap, includeListening: options.showListening)
        let hmStart = utcCalendar.date(from: DateComponents(year: targetYear, month: 1, day: 1)) ?? start
        let hmEnd = utcCalendar.date(from: DateComponents(year: targetYear, month: 12, day: 31)) ?? end
        let heatmapDays = buildDaySeries(from: hmStart, to: hmEnd, today: today, map: dayMap, includeListening: options.showListening)

        let periodDays = buildDaySeries(from: start, to: max(start, effectiveEnd), today: today, map: dayMap, includeListening: options.showListening)

        let totalSeconds: Int64
        let readingSeconds: Int64
        let listeningSeconds: Int64
        if options.period == .all {
            let rawTotal = max(0, input.totalSeconds)
            let rawListen = min(rawTotal, max(0, input.listeningSeconds))
            let rawRead = max(0, rawTotal - rawListen)
            listeningSeconds = options.showListening ? rawListen : 0
            readingSeconds = rawRead
            totalSeconds = readingSeconds + listeningSeconds
        } else {
            totalSeconds = periodDays.reduce(0) { $0 + $1.totalSeconds }
            readingSeconds = periodDays.reduce(0) { $0 + $1.readingSeconds }
            listeningSeconds = periodDays.reduce(0) { $0 + $1.listeningSeconds }
        }

        let activeDays = periodDays.filter { $0.totalSeconds > 0 }.count
        let dailyAverage = Int64((Double(totalSeconds) / Double(elapsedDays)).rounded())
        let singleDayMax = periodDays.map(\.totalSeconds).max() ?? 0
        let streakInfo = computeLongestStreak(periodDays)

        let displayStreak: Int
        if options.period == .week {
            displayStreak = min(activeDays, min(spanDays, max(input.streakDays, streakInfo.length)))
        } else {
            displayStreak = max(input.streakDays, streakInfo.length)
        }

        let selectedBooks = selectBooks(input.books, period: options.period, start: start, end: end)
        let mappedBooks: [NativeReadingReportBook] = selectedBooks.map { book in
            let rawTotal = max(0, book.cumulativeSeconds)
            let rawListen = min(rawTotal, max(0, book.listeningSeconds))
            let rawRead = max(0, rawTotal - rawListen)
            let effListen = options.showListening ? rawListen : 0
            return NativeReadingReportBook(
                id: book.id,
                title: book.title,
                author: book.author,
                coverPath: book.coverPath,
                progressPercent: book.hasFinished ? 100 : min(100, max(0, book.progressPercent)),
                totalSeconds: rawRead + effListen,
                readingSeconds: rawRead,
                listeningSeconds: effListen,
                hasFinished: book.hasFinished || book.progressPercent >= 99.5
            )
        }

        let booksCount = options.period == .all ? max(input.booksStarted, mappedBooks.count) : mappedBooks.count
        let booksFinished = options.period == .all ? input.booksFinished : mappedBooks.filter(\.hasFinished).count

        let periodWords: Int64
        if !options.showWords || input.totalWords <= 0 {
            periodWords = 0
        } else if options.period == .all {
            periodWords = input.totalWords
        } else if totalSeconds <= 0 {
            periodWords = 0
        } else {
            let ratio = min(1.0, max(0.0, Double(totalSeconds) / Double(max(1, input.totalSeconds))))
            periodWords = Int64((Double(input.totalWords) * ratio).rounded())
        }

        return NativeReadingReportSnapshot(
            options: options,
            today: today,
            periodStart: start,
            periodEnd: end,
            totalSeconds: totalSeconds,
            readingSeconds: readingSeconds,
            listeningSeconds: listeningSeconds,
            dailyAverageSeconds: dailyAverage,
            activeDays: activeDays,
            periodDayCount: spanDays,
            streakDays: displayStreak,
            longestStreakDays: streakInfo.length,
            longestStreakStart: streakInfo.start,
            longestStreakEnd: streakInfo.end,
            singleDayMaxSeconds: singleDayMax,
            booksCount: booksCount,
            booksFinishedCount: booksFinished,
            totalWords: periodWords,
            annotationCount: options.showAnnotations ? input.annotationCount : 0,
            bookmarkCount: options.showAnnotations ? input.bookmarkCount : 0,
            peakReadingHour: input.peakReadingHour,
            peakListeningHour: options.showListening ? input.peakListeningHour : nil,
            dailyPoints: dailyPoints,
            monthlyPoints: monthlyPoints,
            heatmapDays: heatmapDays,
            books: options.showBooks ? mappedBooks : []
        )
    }

    private static func resolvePeriodBounds(
        period: NativeReadingReportPeriod,
        today: Date,
        days: [NativeReadingReportInputDay]
    ) -> (start: Date, end: Date) {
        let comps = utcCalendar.dateComponents([.year, .month, .day, .weekday], from: today)
        switch period {
        case .week:
            let weekday = comps.weekday ?? 2
            let offsetFromMonday = (weekday + 5) % 7
            let monday = utcCalendar.date(byAdding: .day, value: -offsetFromMonday, to: today) ?? today
            let sunday = utcCalendar.date(byAdding: .day, value: 6, to: monday) ?? today
            return (monday, sunday)
        case .month:
            let start = utcCalendar.date(from: DateComponents(year: comps.year, month: comps.month, day: 1)) ?? today
            let range = utcCalendar.range(of: .day, in: .month, for: start) ?? 1..<31
            let end = utcCalendar.date(byAdding: .day, value: range.count - 1, to: start) ?? today
            return (start, end)
        case .year:
            let start = utcCalendar.date(from: DateComponents(year: comps.year, month: 1, day: 1)) ?? today
            let end = utcCalendar.date(from: DateComponents(year: comps.year, month: 12, day: 31)) ?? today
            return (start, end)
        case .all:
            let activeDates = days.filter { $0.activeSeconds > 0 }.compactMap { parseDay($0.date) }
            let first = activeDates.min() ?? (utcCalendar.date(byAdding: .day, value: -364, to: today) ?? today)
            return (min(first, today), today)
        }
    }

    private static func buildDaySeries(
        from start: Date,
        to end: Date,
        today: Date,
        map: [String: (active: Int64, listening: Int64)],
        includeListening: Bool
    ) -> [NativeReadingReportDayPoint] {
        guard end >= start else { return [] }
        let count = (utcCalendar.dateComponents([.day], from: start, to: end).day ?? 0) + 1
        var result: [NativeReadingReportDayPoint] = []
        result.reserveCapacity(count)
        for i in 0..<count {
            guard let date = utcCalendar.date(byAdding: .day, value: i, to: start) else { continue }
            let key = dayKey(date)
            if date > today {
                result.append(NativeReadingReportDayPoint(dateKey: key, date: date, totalSeconds: 0, readingSeconds: 0, listeningSeconds: 0))
            } else {
                let entry = map[key] ?? (0, 0)
                let read = max(0, entry.active - entry.listening)
                let listen = includeListening ? entry.listening : 0
                result.append(NativeReadingReportDayPoint(dateKey: key, date: date, totalSeconds: read + listen, readingSeconds: read, listeningSeconds: listen))
            }
        }
        return result
    }

    private static func buildYearMonths(
        year: Int,
        today: Date,
        map: [String: (active: Int64, listening: Int64)],
        includeListening: Bool
    ) -> [NativeReadingReportMonthPoint] {
        var result: [NativeReadingReportMonthPoint] = []
        for month in 1...12 {
            guard let start = utcCalendar.date(from: DateComponents(year: year, month: month, day: 1)),
                  let range = utcCalendar.range(of: .day, in: .month, for: start) else { continue }
            var read: Int64 = 0
            var listen: Int64 = 0
            for offset in 0..<range.count {
                guard let day = utcCalendar.date(byAdding: .day, value: offset, to: start), day <= today else { break }
                if let entry = map[dayKey(day)] {
                    read += max(0, entry.active - entry.listening)
                    if includeListening { listen += entry.listening }
                }
            }
            result.append(NativeReadingReportMonthPoint(year: year, month: month, totalSeconds: read + listen, readingSeconds: read, listeningSeconds: listen))
        }
        return result
    }

    private static func computeLongestStreak(_ days: [NativeReadingReportDayPoint]) -> (length: Int, start: Date?, end: Date?) {
        var bestLen = 0
        var bestStart: Date?
        var bestEnd: Date?
        var curLen = 0
        var curStart: Date?
        for day in days {
            if day.totalSeconds > 0 {
                if curLen == 0 {
                    curLen = 1
                    curStart = day.date
                } else {
                    curLen += 1
                }
                if curLen >= bestLen {
                    bestLen = curLen
                    bestStart = curStart
                    bestEnd = day.date
                }
            } else {
                curLen = 0
                curStart = nil
            }
        }
        return (bestLen, bestStart, bestEnd)
    }

    private static func selectBooks(
        _ books: [NativeReadingReportInputBook],
        period: NativeReadingReportPeriod,
        start: Date,
        end: Date
    ) -> [NativeReadingReportInputBook] {
        guard !books.isEmpty else { return [] }
        if period == .all {
            return books.sorted { lhs, rhs in
                if lhs.cumulativeSeconds != rhs.cumulativeSeconds { return lhs.cumulativeSeconds > rhs.cumulativeSeconds }
                return (lhs.updatedAt ?? "") > (rhs.updatedAt ?? "")
            }
        }
        let startKey = dayKey(start)
        let endKey = dayKey(end)
        let inRange = books.filter { book in
            guard let updated = book.updatedAt, updated.count >= 10 else { return false }
            let prefix = String(updated.prefix(10))
            return prefix >= startKey && prefix <= endKey
        }.sorted { $0.cumulativeSeconds > $1.cumulativeSeconds }
        if !inRange.isEmpty { return inRange }
        return Array(books.sorted { ($0.updatedAt ?? "") > ($1.updatedAt ?? "") }.prefix(9))
    }
}
