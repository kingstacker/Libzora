import Foundation

/// The library wire model is Foundation-only so its grouping and decoding can
/// be exercised without UIKit, a simulator or the user's application data.
struct LibraryBook: Decodable, Identifiable, Equatable {
    let id: String
    let title: String
    let authors: String
    let formats: String
    let size: String
    let coverPath: String?
    let progress: Double
    let favorite: Bool
    let readingStatus: Int
    let syncStatus: Int?
    var hasLocalICloudDownload: Bool?
    let collectionIds: [String]
    let updatedAt: String
    let createdAt: String
    let description: String?
    let series: String?
    let seriesIndex: Double?
    let fileTitles: [String]?
    let publisher: String?
    let publishDate: String?
    let isbn: String?
    let pageCount: String?
    let binding: String?
    let tags: String
    let category: String
    let onlineRating: Double?
    var readingStatusExplicit: Bool?

    /// The bridge sends one title per file, including duplicate extensions.
    /// Do not query file availability or progress while displaying the shelf.
    var hasMultipleFiles: Bool {
        (fileTitles?.count ?? formats.split(separator: "·").count) > 1
    }
}

enum NativeBookReadingStatus {
    static func value(_ book: LibraryBook) -> Int {
        if book.readingStatusExplicit == true || book.readingStatus == 1 || book.readingStatus == 2 {
            return min(2, max(0, book.readingStatus))
        }
        if book.progress >= 99.5 { return 2 }
        if book.progress > 0 { return 1 }
        return 0
    }
}

struct NativeBookFileRecord: Decodable, Identifiable {
    let id: String
    let name: String
    let format: String
    let size: String
    let readable: Bool
    let local: Bool

    var canReadLocally: Bool { readable && local }
}
struct NativeBookFilesSnapshot: Decodable {
    let files: [NativeBookFileRecord]
    let preferredFileId: String?

    /// Preserve bridge order within each group. A recent cloud-only file
    /// must never outrank a downloaded copy in the explicit local picker.
    var readingFiles: [NativeBookFileRecord] {
        files.filter(\.canReadLocally) + files.filter { $0.readable && !$0.local }
    }
}
