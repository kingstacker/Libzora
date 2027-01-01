import Foundation

@main
struct NativeReadingReportModelTests {
    static func main() {
        // 1. Companion 7-stage thresholds match widget progression
        precondition(NativeReadingReportCalculator.companionStageIndex(forTotalSeconds: 0) == 0)
        precondition(NativeReadingReportCalculator.companionStageIndex(forTotalSeconds: 1) == 1)
        precondition(NativeReadingReportCalculator.companionStageIndex(forTotalSeconds: 3_600) == 2)
        precondition(NativeReadingReportCalculator.companionStageIndex(forTotalSeconds: 18_000) == 3)
        precondition(NativeReadingReportCalculator.companionStageIndex(forTotalSeconds: 72_000) == 4)
        precondition(NativeReadingReportCalculator.companionStageIndex(forTotalSeconds: 216_000) == 5)
        precondition(NativeReadingReportCalculator.companionStageIndex(forTotalSeconds: 648_000) == 6)

        // 2. Weekly reading + listening aggregation
        let days: [NativeReadingReportInputDay] = [
            .init(date: "2026-12-21", activeSeconds: 3000, listeningSeconds: 1080),
            .init(date: "2026-12-22", activeSeconds: 4140, listeningSeconds: 1320),
            .init(date: "2026-12-23", activeSeconds: 5460, listeningSeconds: 900),
            .init(date: "2026-12-24", activeSeconds: 4140, listeningSeconds: 1680),
            .init(date: "2026-12-25", activeSeconds: 4920, listeningSeconds: 1200),
            .init(date: "2026-12-26", activeSeconds: 6840, listeningSeconds: 1500),
            .init(date: "2026-12-27", activeSeconds: 4380, listeningSeconds: 1080)
        ]
        let books: [NativeReadingReportInputBook] = [
            .init(id: "b1", title: "Book 1", author: "Author 1", coverPath: nil, progressPercent: 68,
                  cumulativeSeconds: 10_500, listeningSeconds: 0, hasFinished: false, updatedAt: "2026-12-26T22:00:00Z"),
            .init(id: "b2", title: "Book 2", author: "Author 2", coverPath: nil, progressPercent: 100,
                  cumulativeSeconds: 10_200, listeningSeconds: 4860, hasFinished: true, updatedAt: "2026-12-25T20:00:00Z")
        ]
        let input = NativeReadingReportInput(
            todayKey: "2026-12-27",
            totalSeconds: 32_880,
            listeningSeconds: 8_760,
            totalWords: 120_000,
            booksStarted: 2,
            booksFinished: 1,
            annotationCount: 12,
            bookmarkCount: 3,
            streakDays: 7,
            peakReadingHour: 22,
            peakListeningHour: 8,
            dailyReading: days,
            books: books
        )

        let week = NativeReadingReportCalculator.build(
            input: input,
            options: NativeReadingReportOptions(template: .brief, period: .week)
        )
        precondition(week.totalSeconds == 32_880)
        precondition(week.listeningSeconds == 8_760)
        precondition(week.readingSeconds == 24_120)
        precondition(week.activeDays == 7)
        precondition(week.longestStreakDays == 7)
        precondition(week.singleDayMaxSeconds == 6840)
        precondition(week.books.count == 2)

        // The top books by duration need not be among the most recent sixteen.
        var ranked: [NativeReadingReportInputBook] = []
        for i in 0..<24 {
            ranked.append(.init(id: "book-\(i)", title: "Title", author: "Author", coverPath: "cover-\(i).jpg",
                                progressPercent: 20, cumulativeSeconds: Int64(100 + i), listeningSeconds: 0,
                                hasFinished: false, updatedAt: i == 23 ? "2026-12-01" : "2026-12-27"))
        }
        let many = NativeReadingReportInput(todayKey: input.todayKey, totalSeconds: 4000, listeningSeconds: 0,
            totalWords: 10, booksStarted: ranked.count, booksFinished: 0, annotationCount: 1, bookmarkCount: 2,
            streakDays: 1, peakReadingHour: nil, peakListeningHour: nil, dailyReading: days, books: ranked)
        let defaults = NativeReadingReportOptions()
        precondition(defaults.showBooks && defaults.showListening && defaults.showWords && defaults.showAnnotations)
        let brief = NativeReadingReportCalculator.build(input: many, options: defaults)
        precondition(brief.displayedBooks.map(\.coverPath) == ["cover-22.jpg", "cover-21.jpg", "cover-20.jpg"])
        let wall = NativeReadingReportCalculator.build(input: many, options: .init(template: .shelf, period: .month))
        precondition(wall.displayedBooks.count == 9 && wall.displayedBooks.first?.id == "book-23")
        let annual = NativeReadingReportCalculator.build(input: many, options: .init(template: .annual, period: .year))
        precondition(annual.displayedBooks.isEmpty)

        // 3. Privacy mode hides books, listening, words, and annotations
        let privateAnnual = NativeReadingReportCalculator.build(
            input: input,
            options: NativeReadingReportOptions(
                template: .annual,
                period: .year,
                showBooks: false,
                showListening: false,
                showWords: false,
                showAnnotations: false
            )
        )
        precondition(privateAnnual.books.isEmpty)
        precondition(privateAnnual.listeningSeconds == 0)
        precondition(privateAnnual.totalSeconds == 24_120)
        precondition(privateAnnual.totalWords == 0)
        precondition(privateAnnual.annotationCount == 0)
        precondition(privateAnnual.peakListeningHour == nil)
        precondition(privateAnnual.peakReadingHour == 22)

        print("Native reading report model checks passed")
    }
}
