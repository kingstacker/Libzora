import Foundation
import CoreGraphics

/// Runs the production Foundation-only models and policies. No app launch,
/// simulator, network connection or library data is involved.
@main
struct NativeLibraryLogicTests {
    private static var assertions = 0

    private static func check(_ condition: @autoclosure () -> Bool, _ message: String) {
        assertions += 1
        guard condition() else { fatalError("Regression failed: \(message)") }
    }

    private static func book(_ id: String, _ title: String, author: String = "Author", series: String? = nil,
                             index: Double? = nil, files: [String]? = nil) -> LibraryBook {
        LibraryBook(id: id, title: title, authors: author, formats: "EPUB", size: "1 MB", coverPath: nil,
                    progress: 0, favorite: false, readingStatus: 0, syncStatus: nil, collectionIds: [],
                    updatedAt: "2026-11-18T00:00:00Z", createdAt: "2026-11-18T00:00:00Z", description: nil,
                    series: series, seriesIndex: index, fileTitles: files, publisher: nil, publishDate: nil,
                    isbn: nil, pageCount: nil, binding: nil, tags: "", category: "", onlineRating: nil)
    }

    private static func stack(_ books: [LibraryBook]) -> NativeBookSeries {
        let entries = NativeBookSeries.entries(books)
        check(entries.count == 1, "Expected one series stack")
        guard case .series(let series) = entries[0] else { fatalError("Expected a series, not a book") }
        return series
    }

    private static func testReaderFootnoteCardLayout() {
        // At x=213 on a 393pt phone the old card left 24pt on the left but only 8pt on the right.
        for inset: CGFloat in [16, 24, 36] {
            for anchor: CGFloat in [48, 213, 345] {
                let card = NativeAdaptiveLayout.readerFootnoteHorizontalLayout(
                    viewportWidth: 393, bodyInset: inset, anchorX: anchor)
                let left = card.centerX - card.width / 2
                let right = 393 - (card.centerX + card.width / 2)
                check(left == inset && right == inset,
                      "Phone note or figure at x=\(anchor) must match both \(inset)pt body margins, got \(left) and \(right)")
            }
        }

        // A reference near the left edge used to pull text notes to an 8pt inset.
        let note = NativeAdaptiveLayout.readerFootnoteHorizontalLayout(
            viewportWidth: 393, bodyInset: 16, anchorX: 69)
        check(note.width == 361 && note.centerX == 196.5,
              "An off-center note must match the figure's 16pt margins on both sides")

        // In landscape a capped card can follow its reference until it reaches a text edge.
        let cases: [(anchor: CGFloat?, center: CGFloat)] = [(48, 266), (410, 410), (700, 474), (nil, 370)]
        for (anchor, center) in cases {
            let card = NativeAdaptiveLayout.readerFootnoteHorizontalLayout(
                viewportWidth: 740, bodyInset: 36, anchorX: anchor)
            check(card.width == 460 && card.centerX == center,
                  "Landscape note or figure must stay within the 36pt body margins and center at x=\(center)")
        }
    }

    private static func testAdaptiveLayout() {
        var lastBooks = 0
        var lastCollections = 0
        for width in stride(from: 260, through: 1400, by: 1) {
            let pageWidth = CGFloat(width)
            let books = NativeAdaptiveLayout.bookGrid(pageWidth: pageWidth)
            let collections = NativeAdaptiveLayout.collectionGrid(pageWidth: pageWidth)
            for grid in [books, collections] {
                let occupied = CGFloat(grid.columns) * grid.itemWidth
                    + CGFloat(grid.columns - 1) * grid.spacing + NativeAdaptiveLayout.pageInset * 2
                check(abs(occupied - pageWidth) < 0.001, "Grid fills the available width without overflow at \(width)")
                check(grid.columns > 0 && grid.itemWidth > 0, "Narrow windows retain usable grid geometry")
            }
            check(books.columns >= lastBooks, "Widening a window must not remove book columns")
            check(collections.columns >= lastCollections, "Widening a window must not remove collection columns")
            lastBooks = books.columns
            lastCollections = collections.columns
        }
        let phone = NativeAdaptiveLayout.bookGrid(pageWidth: 393)
        check(phone.columns == 3, "Keep iPhone 17's three-column shelf")
        check(abs(phone.itemWidth - (393 - 48 - 32) / 3) < 0.001, "Keep the existing phone cover width")
        check(NativeAdaptiveLayout.bookGrid(pageWidth: 320).columns == 2, "Compact iPad windows can use two columns")
        check(NativeAdaptiveLayout.collectionGrid(pageWidth: 393).columns == 2, "Keep the phone's collection layout")
        check(NativeAdaptiveLayout.collectionGrid(pageWidth: 820).columns == 4, "iPad portrait collections use four columns")
        check(NativeAdaptiveLayout.collectionGrid(pageWidth: 1180).columns == 6, "iPad landscape collections use six columns")
        check(NativeAdaptiveLayout.bookGrid(pageWidth: .nan).columns == 1, "Transient invalid widths are safe")
        check(NativeAdaptiveLayout.pageWidth(viewportWidth: 1180) == 1180,
              "All pages keep the shelf's full-width boundaries on iPad")
        check(NativeAdaptiveLayout.pageWidth(viewportWidth: 393) == 393,
              "Phone pages preserve their existing window boundaries")
        check(NativeAdaptiveLayout.pageInset == 24 && NativeAdaptiveLayout.mastheadHeight == 44
              && NativeAdaptiveLayout.mastheadTopInset == 16,
              "Every top-level page uses the shelf's title and edge geometry")
        check(NativeAdaptiveLayout.readerWidth(viewportWidth: 1180, isPdf: false) == 840, "EPUB text is constrained on iPad")
        check(NativeAdaptiveLayout.readerWidth(viewportWidth: 1180, isPdf: false, isTwoPage: true) == 1180,
              "EPUB two-page spread uses available width up to spread limit on iPad")
        check(NativeAdaptiveLayout.readerWidth(viewportWidth: 1366, isPdf: false, isTwoPage: true) == 1240,
              "EPUB two-page spread caps at spread maximum on 13-inch iPad")
        check(NativeAdaptiveLayout.readerWidth(viewportWidth: 1180, isPdf: true) == 1180, "PDF keeps its full-width viewport")
        check(NativeAdaptiveLayout.readerWidth(viewportWidth: 393, isPdf: false) == 393, "Phone reading remains full width")
        check(NativeAdaptiveLayout.isLandscapeSpread(
            viewportSize: CGSize(width: 1194, height: 834),
            isPdf: false, isManga: false, verticalWriting: false, twoPageInLandscape: true),
            "Full iPad landscape uses two-column spread")
        check(!NativeAdaptiveLayout.isLandscapeSpread(
            viewportSize: CGSize(width: 774, height: 834),
            isPdf: false, isManga: false, verticalWriting: false, twoPageInLandscape: true),
            "Docked AI sidebar narrowing reading viewport below height falls back to single column")
        check(!NativeAdaptiveLayout.isLandscapeSpread(
            viewportSize: CGSize(width: 680, height: 400),
            isPdf: false, isManga: false, verticalWriting: false, twoPageInLandscape: true),
            "Narrow landscape split view below 760pt stays single column")
        check(NativeAdaptiveLayout.noteWidth(viewportWidth: 1180) == 560, "An iPad note editor must not stretch across the screen")
        check(NativeAdaptiveLayout.dashboardColumns(pageWidth: 393) == 2, "Phone statistic cards remain in two columns")
        check(NativeAdaptiveLayout.dashboardColumns(pageWidth: 980) == 3, "Six statistics fill two rows on a tablet")
        check(NativeAdaptiveLayout.dashboardColumns(pageWidth: 1024) == 6, "All six statistics fit across a wide window")

        for regular in [false, true] {
            check(NativeAdaptiveLayout.cardInset(isTablet: true, isRegularWidth: regular) == NativeAdaptiveLayout.pageInset,
                  "Resizing a tablet across size classes must keep its shelf edges")
        }
        check(NativeAdaptiveLayout.cardInset(isTablet: false, isRegularWidth: false) == 16, "Preserve phone cards")
        for width in [CGFloat(320), 375, 504, 600, 834, 1194, 1366] {
            let available = width - 2 * NativeAdaptiveLayout.pageInset - 32
            for count in [7, 12, 28, 29, 30, 31] {
                let slot = NativeAdaptiveLayout.chartBucketWidth(availableWidth: available, count: count)
                check(slot >= 44 && abs(slot * CGFloat(count) - max(available, CGFloat(count) * 44)) < 0.01,
                      "Day buttons have no dead gaps and scroll only when necessary")
            }
        }
        func viewport(_ width: CGFloat, height: CGFloat = 500) -> NativeAdaptiveLayout.ReaderViewport {
            .init(session: "reader", left: 0, top: 0, right: 0, bottom: 0, viewportLeft: 0,
                  size: CGSize(width: width, height: height))
        }
        check(viewport(519.5) != viewport(520) && viewport(759.5) != viewport(760)
            && viewport(760, height: 759.5) != viewport(760, height: 760),
              "Half-point changes at PDF, EPUB and orientation boundaries invalidate the viewport")

        let window = CGRect(x: 0, y: 0, width: 600, height: 700)
        check(NativeAdaptiveLayout.keyboardOverlap(windowBounds: window,
            keyboardFrame: CGRect(x: 0, y: 480, width: 600, height: 300)) == 220,
              "Docked keyboard overlap uses the resized window")
        check(NativeAdaptiveLayout.keyboardOverlap(windowBounds: window,
            keyboardFrame: CGRect(x: 100, y: 400, width: 300, height: 200)) == 0,
              "Floating keyboards must not lift the note card")
        check(NativeAdaptiveLayout.keyboardOverlap(windowBounds: window,
            keyboardFrame: CGRect(x: 700, y: 480, width: 600, height: 300)) == 0,
              "A keyboard in another window reserves nothing")
        check(NativeAdaptiveLayout.keyboardOverlap(windowBounds: window,
            keyboardFrame: CGRect(x: 0, y: 300, width: 600, height: 200)) == 0,
              "An undocked wide keyboard is not bottom padding")

        let safe = CGRect(x: 0, y: 24, width: 1180, height: 776)
        let padBounds = NativeAdaptiveLayout.popupBounds(in: CGSize(width: 1180, height: 820), safeArea: safe)
        check(padBounds.maxY == 792, "iPad top tabs do not reserve a phone-sized bottom strip")
        let bottomTabs = NativeAdaptiveLayout.popupBounds(in: CGSize(width: 1180, height: 820),
            safeArea: safe, bottomBarInset: 80)
        check(bottomTabs.maxY == 732, "A real bottom tab bar remains protected")
        for height in [CGFloat(160), 220, 320, 600, 1000] {
            for metadata in [CGFloat(0), 62, 124] {
                let panel = NativeAdaptiveLayout.seriesPanel(in: CGSize(width: 600, height: height),
                    preferredCoverWidth: 220, headerHeight: 44, metadataHeight: metadata)
                check(panel.height <= height - 32, "Series preview fits short/resized windows")
                check(panel.width <= 568 && panel.coverWidth <= 160, "Series covers use panel geometry, not screen width")
                check(abs(panel.headerHeight + panel.rowHeight + 12 - panel.height) < 0.001,
                      "Series panel rows fit the actual panel height")
            }
        }
        let gallerySeries = NativeAdaptiveLayout.seriesPanel(in: CGSize(width: 600, height: 800),
            preferredCoverWidth: 110, headerHeight: 44, metadataHeight: 0)
        let standardSeries = NativeAdaptiveLayout.seriesPanel(in: CGSize(width: 600, height: 800),
            preferredCoverWidth: 110, headerHeight: 44, metadataHeight: 62)
        check(gallerySeries.coverWidth == standardSeries.coverWidth && gallerySeries.height < standardSeries.height,
              "Gallery series panel omits metadata height without shrinking covers")
        check(NativeAdaptiveLayout.readerSettingsHeight(maxHeight: 1000, isPdf: false, isTablet: true) == 374,
              "Tablet typography sheets fit the five prose rows and advanced entry")
        check(NativeAdaptiveLayout.readerSettingsHeight(maxHeight: 800, isPdf: false, isTablet: false) == 354,
              "Phone typography leaves the page visible")
        check(NativeAdaptiveLayout.readerSettingsHeight(maxHeight: 800, isPdf: true, isTablet: false) == 304,
              "Visual readers fit their primary settings and the advanced entry")
        check(NativeAdaptiveLayout.assistantSidebarWidth(contentWidth: 1180) == 420,
              "Default iPad AI sidebar keeps its balanced width")
        check(NativeAdaptiveLayout.assistantSidebarWidth(contentWidth: 1180, preferredWidth: 160) == 280,
              "AI sidebar width clamps at the readable minimum")
        check(NativeAdaptiveLayout.assistantSidebarWidth(contentWidth: 1180, preferredWidth: 800) == 600,
              "AI sidebar width leaves room for the reading surface")
        check(NativeAdaptiveLayout.readerSurfaceTopInset(
                isContinuousScroll: false, isPdfOrManga: false, isRegularWidth: false,
                safeTopInset: 62, bodyInset: 24) == 38,
              "iPhone portrait paged prose subtracts internal page margin from safe top so Dynamic Island gap is not double-padded")
        check(NativeAdaptiveLayout.readerSurfaceTopInset(
                isContinuousScroll: false, isPdfOrManga: false, isRegularWidth: false,
                safeTopInset: 0, bodyInset: 24) == 0,
              "iPhone landscape paged prose keeps no extra top host inset")
        check(NativeAdaptiveLayout.readerSurfaceTopInset(
                isContinuousScroll: false, isPdfOrManga: true, isRegularWidth: false,
                safeTopInset: 62, bodyInset: 24) == 62,
              "PDF and Manga keep full safe top inset on iPhone because they have no internal text top margin")
        check(NativeAdaptiveLayout.readerSurfaceTopInset(
                isContinuousScroll: true, isPdfOrManga: false, isRegularWidth: false,
                safeTopInset: 62, bodyInset: 24) == 0,
              "Continuous scroll reads edge-to-edge under the top safe area")
        check(NativeAdaptiveLayout.readerSurfaceTopInset(
                isContinuousScroll: true, isPdfOrManga: true, isRegularWidth: false,
                safeTopInset: 62, bodyInset: 24) == 0,
              "Webtoon manga scrolls edge-to-edge under the top safe area while paged manga keeps safe top")
        check(NativeAdaptiveLayout.readerSurfaceTopInset(
                isContinuousScroll: false, isPdfOrManga: false, isRegularWidth: true,
                safeTopInset: 0, bodyInset: 24) == 0
              && NativeAdaptiveLayout.readerSurfaceTopInset(
                isContinuousScroll: false, isPdfOrManga: false, isRegularWidth: true,
                safeTopInset: 24, bodyInset: 16) == 8,
              "iPad top inset matches legacy 24pt floor minus internal page margin")
        check(NativeAdaptiveLayout.readerSurfaceBottomInset(
                isContinuousScroll: false, isPdf: false, isManga: true,
                footerVisible: true, safeBottomInset: 34, bodyInset: 24) == 0
              && NativeAdaptiveLayout.readerSurfaceBottomInset(
                isContinuousScroll: true, isPdf: false, isManga: true,
                footerVisible: false, safeBottomInset: 34, bodyInset: 24) == 0,
              "Manga hides persistent footer and fills down to the bottom edge")
        check(NativeAdaptiveLayout.readerSurfaceBottomInset(
                isContinuousScroll: false, isPdf: false, isManga: false,
                footerVisible: true, safeBottomInset: 34, bodyInset: 24) == 34
              && NativeAdaptiveLayout.readerSurfaceBottomInset(
                isContinuousScroll: false, isPdf: false, isManga: false,
                footerVisible: true, safeBottomInset: 34, bodyInset: 16) == 42
              && NativeAdaptiveLayout.readerSurfaceBottomInset(
                isContinuousScroll: false, isPdf: false, isManga: false,
                footerVisible: true, safeBottomInset: 34, bodyInset: 36) == 34,
              "Paged prose with visible footer adds only the uncovered footer margin over safe bottom")
        check(NativeAdaptiveLayout.readerSurfaceBottomInset(
                isContinuousScroll: false, isPdf: false, isManga: false,
                footerVisible: false, safeBottomInset: 34, bodyInset: 24) == 12
              && NativeAdaptiveLayout.readerSurfaceBottomInset(
                isContinuousScroll: false, isPdf: false, isManga: false,
                footerVisible: false, safeBottomInset: 20, bodyInset: 24) == 12
              && NativeAdaptiveLayout.readerSurfaceBottomInset(
                isContinuousScroll: false, isPdf: false, isManga: false,
                footerVisible: false, safeBottomInset: 0, bodyInset: 24) == 0,
              "Paged prose with footer hidden caps safe bottom at 12pt so 20pt total clears Home Indicator")
        check(NativeAdaptiveLayout.readerSurfaceBottomInset(
                isContinuousScroll: true, isPdf: false, isManga: false,
                footerVisible: true, safeBottomInset: 34, bodyInset: 24) == 58
              && NativeAdaptiveLayout.readerSurfaceBottomInset(
                isContinuousScroll: true, isPdf: false, isManga: false,
                footerVisible: false, safeBottomInset: 34, bodyInset: 24) == 0,
              "Continuous scroll prose reserves footer height when shown and runs edge-to-edge when hidden")
        check(NativeAdaptiveLayout.readerSurfaceBottomInset(
                isContinuousScroll: false, isPdf: true, isManga: false,
                footerVisible: true, safeBottomInset: 34, bodyInset: 24) == 58
              && NativeAdaptiveLayout.readerSurfaceBottomInset(
                isContinuousScroll: false, isPdf: true, isManga: false,
                footerVisible: false, safeBottomInset: 34, bodyInset: 24) == 12
              && NativeAdaptiveLayout.readerSurfaceBottomInset(
                isContinuousScroll: false, isPdf: true, isManga: false,
                footerVisible: false, safeBottomInset: 0, bodyInset: 24) == 0,
              "PDF reserves footer height when shown and tightens bottom safe area when hidden")
        check(NativeAdaptiveLayout.readerStatusBarBackdropHeight(statusBarVisible: true, safeTopInset: 62) == 82
              && NativeAdaptiveLayout.readerStatusBarBackdropHeight(statusBarVisible: true, safeTopInset: 24) == 44
              && NativeAdaptiveLayout.readerStatusBarBackdropHeight(statusBarVisible: true, safeTopInset: 0) == 0
              && NativeAdaptiveLayout.readerStatusBarBackdropHeight(statusBarVisible: false, safeTopInset: 62) == 0,
              "Status-bar blur backdrop appears only when the status bar is visible over a non-zero top safe area")
    }

    private static func testReadingFormats() {
        check(!book("1", "Single", files: ["Story"]).hasMultipleFiles, "Single-file details need no format chooser")
        check(book("2", "Two copies", files: ["Story", "Story"]).hasMultipleFiles,
              "Use file identities, not distinct names or a preferred format")
        let payload = #"""
        {"preferredFileId":"remote","files":[
          {"id":"remote","name":"Book.pdf","format":"PDF","size":"2 MB","readable":true,"local":false},
          {"id":"notes","name":"Notes.bin","format":"BIN","size":"1 KB","readable":false,"local":true},
          {"id":"epub","name":"Book.epub","format":"EPUB","size":"1 MB","readable":true,"local":true},
          {"id":"pdf","name":"Book.pdf","format":"PDF","size":"2 MB","readable":true,"local":true}
        ]}
        """#
        guard let snapshot = try? JSONDecoder().decode(NativeBookFilesSnapshot.self, from: Data(payload.utf8))
        else { fatalError("The book.files contract must remain decodable") }
        check(snapshot.readingFiles.map(\.id) == ["epub", "pdf", "remote"],
              "Downloaded formats come first even if the last-read file is cloud-only")
        check(snapshot.readingFiles.filter(\.canReadLocally).map(\.id) == ["epub", "pdf"],
              "Only exact local, supported files can be picked for reading")
        check(snapshot.files.map(\.id) == ["remote", "notes", "epub", "pdf"] && snapshot.preferredFileId == "remote",
              "Building a reading list must not alter the export list or recent file")
    }

    static func main() {
        testAdaptiveLayout()
        testReaderFootnoteCardLayout()
        testReadingFormats()
        for cardHeight: CGFloat in [145, 183, 205, 248] {
            let cover = CGRect(x: 14.5, y: 320.25, width: 100, height: 145)
            let touch = CGRect(x: 18, y: 326, width: 100, height: cardHeight)
            let frame = NativeSeriesPresentationPolicy.volumePreviewFrame(card: touch, cover: cover, width: 100)
            let pivot = NativeSeriesPresentationPolicy.volumePreviewAnchorY(frame: frame)
            check(frame.origin == cover.origin && frame.height == cardHeight, "Freeze the scrolled volume, not the transformed button")
            if cardHeight == 145 {
                check(abs(pivot - 0.5) < 0.001, "Gallery-mode volume previews scale around the exact cover centre")
            }
            for zoom: CGFloat in [1, 1.05, 1.1, 1.12] {
                let top = frame.minY - frame.height * pivot * (zoom - 1)
                check(abs(top + cover.height * zoom / 2 - cover.midY) < 0.001,
                      "One or two metadata lines cannot move the cover centre during preview")
            }
            check(NativeSeriesPresentationPolicy.volumePreviewFrame(card: touch, cover: nil, width: 100) == touch,
                  "A disconnected anchor retains the captured press frame")
        }
        for badgeWidth in [44.0, 56.0] {
            let leading = CGRect(x: 25, y: 205, width: badgeWidth, height: 34)
            let cover = NativeSeriesPresentationPolicy.coverFrame(fromLeadingBadge: leading, width: 120, height: 174)
            check(cover == CGRect(x: 25, y: 65, width: 120, height: 174),
                  "Left-aligned count anchors expansion to the same cover regardless of label width")
        }
        check(NativeSeriesPresentationPolicy.duration(reduceMotion: false) == 0.26,
              "Panel and badge share a 260ms animation and teardown boundary")
        check(NativeSeriesPresentationPolicy.duration(reduceMotion: true) == 0.12,
              "Reduced motion uses a short crossfade")
        for expanded in [false, true] {
            check(NativeSeriesPresentationPolicy.badgeScale(expanded: expanded, reduceMotion: true) == 1,
                  "Reduced motion never scales the source badge")
            check(NativeSeriesPresentationPolicy.panelScale(visible: !expanded, reduceMotion: true) == 1,
                  "Reduced motion never scales the series panel")
        }
        check(NativeSeriesPresentationPolicy.badgeScale(expanded: false, reduceMotion: false) == 1
              && NativeSeriesPresentationPolicy.badgeScale(expanded: true, reduceMotion: false) == 0.92,
              "Only an expanded series fades/scales its own badge")
        let multiAuthor = stack([book("two", "Second", author: "B", series: "Collection", index: 2),
                                 book("one", "First", author: "A", series: "Collection", index: 1)])
        check(multiAuthor.books.map(\.id) == ["one", "two"], "Explicit multi-author series must group and sort")
        check(multiAuthor.id.authors.isEmpty, "Explicit series identity must not depend on authors")
        let reordered = stack(Array(multiAuthor.books.reversed()))
        check(reordered.id == multiAuthor.id && reordered.books.count == multiAuthor.books.count,
              "Navigation refresh/reordering keeps series identity and badge count")
        check(multiAuthor.booksByPromoting("two").count == multiAuthor.books.count,
              "Promoting the reader's front cover never resets the series count")

        let folded = stack([book("two", "Second", series: "Ｃｏｌｌｅｃｔｉｏｎ", index: 2),
                            book("one", "First", series: " collection ", index: 1)])
        check(folded.id == multiAuthor.id, "Series identity folds width, case and surrounding whitespace")

        let inferred = stack([book("two", "Story Volume 2"), book("one", "Story Volume 1")])
        check(inferred.books.map(\.id) == ["one", "two"], "Inferred volume numbers define ordering")
        let differentAuthors = NativeBookSeries.entries([book("one", "Story Volume 1", author: "A"),
                                                        book("two", "Story Volume 2", author: "B")])
        check(differentAuthors.count == 2, "Inference must still disambiguate different authors")

        let mixed = stack([book("one", "First", series: "Story", index: 1), book("two", "Story Volume 2")])
        check(mixed.books.map(\.id) == ["one", "two"], "Matching author inference joins explicit metadata")
        let ambiguous = NativeBookSeries.entries([book("one", "First", author: "A", series: "Story", index: 1),
                                                 book("two", "Story Volume 2", author: "B")])
        check(ambiguous.count == 2, "Unrelated inferred authors must not join an explicit series")

        let cjk = stack([book("two", "故事 第2卷"), book("one", "故事 第1卷")])
        check(cjk.books.map(\.id) == ["one", "two"], "Escaped CJK volume markers still match")
        check(NativeBookSeries.entries([book("one", "History 1984"), book("two", "History 1985")]).count == 2,
              "Bare years are not volume markers")
        check(NativeBookSeries.entries([book("one", "Story Volume 1"), book("two", "Story Volume 1")]).count == 2,
              "Same-number inferred editions are not a multi-volume stack")
        check(NativeBookSeries.groups([book("one", "First", files: ["Story Volume 1", "Story Volume 2"])]).isEmpty,
              "Conflicting format filenames cannot infer a volume")

        let updated = NativeBookSeries.groups([book("one", "First", author: "A", series: "Collection", index: 3),
                                               book("two", "Second", author: "B", series: "Collection", index: 1),
                                               book("three", "Third", author: "C", series: "Collection", index: 2)])
        check(updated[multiAuthor.id]?.books.map(\.id) == ["two", "three", "one"],
              "Fresh detail snapshots include new members and updated ordering")
        let moved = NativeBookSeries.groups([book("one", "First", series: "Other", index: 1),
                                             book("two", "Second", series: "Collection", index: 2)])
        check(moved[multiAuthor.id]?.books.map(\.id) == ["two"], "Moved members must disappear from the old series")
        check(NativeBookSeries.entries([book("two", "Second", series: "Collection", index: 2)]).count == 1,
              "A single remaining volume appears as an ordinary shelf book")
        check(NativeBookSeries.groups([])[multiAuthor.id] == nil, "Removed series has no stale detail snapshot")
        let finite = stack([book("one", "Story Volume 1", series: "Story", index: .infinity),
                            book("two", "Story Volume 2", series: "Story", index: 2)])
        check(finite.books.map(\.id) == ["one", "two"], "Non-finite positions fall back to safe title inference")

        check(!NativeSyncKeyConfirmation.matches(key: "", confirmation: ""),
              "The backup editor does not clear a stored key")
        check(!NativeSyncKeyConfirmation.matches(key: "   ", confirmation: "   "),
              "The backup editor rejects whitespace-only keys")
        check(!NativeSyncKeyConfirmation.matches(key: "new", confirmation: ""),
              "The backup editor requires a second input")
        check(!NativeSyncKeyConfirmation.matches(key: "new", confirmation: "different"),
              "The backup editor rejects mismatched keys")
        check(NativeSyncKeyConfirmation.matches(key: "new", confirmation: "new"),
              "Matching nonempty keys can be explicitly confirmed by the backup editor")

        var reset = NativeCloudResetProgress()
        let channel = reset.channel
        check(reset.stage == .verification && reset.stage.step == 1, "Reset starts at account verification")
        reset.receive(channel: UUID(), stage: .device)
        check(reset.stage == .verification, "Another attempt cannot advance this dialog")
        reset.receive(channel: channel, stage: .cloud)
        check(reset.stage.step == 2, "The cloud operation follows account verification")
        reset.receive(channel: channel, stage: .device)
        reset.receive(channel: channel, stage: .cloud)
        check(reset.stage == .device && reset.stage.step == 3, "Late cloud progress cannot rewind local finalization")
        reset = NativeCloudResetProgress()
        reset.receive(channel: channel, stage: .device)
        check(reset.stage == .verification, "Exact server retries have independent progress channels")

        let s3Fields = Set(NativeSyncProviderKind.s3.connectionFields)
        let webDAVFields = Set(NativeSyncProviderKind.webDAV.connectionFields)
        check(s3Fields.contains("accessKey") && s3Fields.contains("secretKey"), "S3 exposes its own credentials")
        check(webDAVFields.contains("webDavUsername") && webDAVFields.contains("webDavPassword"), "WebDAV exposes its own credentials")
        check(s3Fields.intersection(webDAVFields) == ["skipTlsVerify", "prefix"], "Providers must not bridge each other's credentials")
        check(NativeSyncProviderKind.iCloud.connectionFields.isEmpty, "iCloud must not send server or credential fields")
        check(!NativeSyncProviderKind.iCloud.allowsConnectionFile, "iCloud has no connection file actions")
        check(NativeSyncProviderKind(rawValue: 5)?.bridgeID == "official-cloud", "Dedicated first-party sync identifier")
        check(NativeSyncProviderKind(rawValue: 2) == nil, "Retired account-server provider stays disabled")
        check(NativeSyncProviderKind.officialCloud.connectionFields.isEmpty, "Official cloud never bridges provider credentials or prefix")
        check(!NativeSyncProviderKind.officialCloud.allowsConnectionFile, "No official connection-file import/export")
        check(NativeSyncProviderKind.officialCloud.usesManagedSwitch && NativeSyncProviderKind.iCloud.usesManagedSwitch,
              "Official and iCloud enable directly via a verified save")
        check(!NativeSyncProviderKind.s3.usesManagedSwitch && !NativeSyncProviderKind.webDAV.usesManagedSwitch,
              "Personal stores keep explicit save")
        check(NativeSyncProviderKind(rawValue: 4) == nil, "A newly advertised provider is preview-only until supported")
        check(!NativeSyncProviderKind.canRun(savedEnabled: false, draftEnabled: true, draftMatchesSaved: true), "Manual sync cannot activate a saved profile")
        check(!NativeSyncProviderKind.canRun(savedEnabled: true, draftEnabled: true, draftMatchesSaved: false), "Manual sync cannot use unsaved edits")
        check(!NativeSyncProviderKind.canRun(savedEnabled: true, draftEnabled: false, draftMatchesSaved: true), "Manual sync is not shown when the user switches off")
        check(NativeSyncProviderKind.canRun(savedEnabled: true, draftEnabled: true, draftMatchesSaved: true), "Manual sync is shown only for the unchanged active provider")
        check(!NativeSyncProviderKind.shouldKeepLiveForm(
            refreshForm: true, sameScopeRefresh: true, allowed: true, hasAuthorizedDraft: false,
            selectedOfficial: true, officialActive: true),
            "Saving an official cloud toggle must reload the persisted enabled form state")
        check(NativeSyncProviderKind.shouldKeepLiveForm(
            refreshForm: false, sameScopeRefresh: true, allowed: true, hasAuthorizedDraft: false,
            selectedOfficial: true, officialActive: true),
            "Background refresh on the same scope keeps the live official form intact")
        check(!NativeSyncProviderKind.shouldKeepLiveForm(
            refreshForm: false, sameScopeRefresh: false, allowed: true, hasAuthorizedDraft: true,
            selectedOfficial: true, officialActive: true),
            "Initial load or account scope change always replaces the form from persisted settings")

        // Batch book selection policy.
        let toggled = NativeLibraryBatchPolicy.toggle("b1", in: [])
        check(toggled == ["b1"], "Toggling an unselected book adds it")
        check(NativeLibraryBatchPolicy.toggle("b1", in: toggled).isEmpty, "Toggling again removes it")
        check(NativeLibraryBatchPolicy.toggle("", in: []).isEmpty, "Empty IDs are ignored")

        let allSelected = NativeLibraryBatchPolicy.toggleAll(visibleIds: ["b1", "b2"], in: ["b3"])
        check(allSelected == ["b1", "b2", "b3"], "Selecting all visible books preserves off-filter selection")
        check(NativeLibraryBatchPolicy.areAllVisibleSelected(visibleIds: ["b1", "b2"], in: allSelected),
              "All visible books are recognized as selected")
        let deselectedVisible = NativeLibraryBatchPolicy.toggleAll(visibleIds: ["b1", "b2"], in: allSelected)
        check(deselectedVisible == ["b3"], "Deselecting all visible books keeps other selected IDs intact")
        check(!NativeLibraryBatchPolicy.areAllVisibleSelected(visibleIds: [], in: ["b1"]),
              "Empty visible shelf does not report all selected")
        check(NativeLibraryBatchPolicy.pruned(["b1", "b2", "gone"], validIds: ["b1", "b2"]) == ["b1", "b2"],
              "Pruning drops IDs no longer in the library")
        check(NativeLibraryBatchPolicy.selectedCount(in: ["b1", "b2", "b3"], from: ["b1", "b3"]) == 2,
              "Series selection count matches selected member volumes")

        // Interactive scroll-driven library masthead & mask policy.
        var chrome = NativeLibraryScrollChromePolicy()
        chrome.updateBounds(contentHeight: 2000, viewportHeight: 800)
        chrome.updateMastheadHeight(64)

        // Scrolling down from top keeps floating masthead hidden while fading in status-bar glass.
        chrome.update(clampedOffset: 24)
        check(chrome.mastheadProgress == 0, "Scrolling down from top keeps floating masthead hidden")
        check(chrome.glassOpacity > 0 && chrome.glassOpacity < 1, "Glass opacity ramps during initial scroll")
        chrome.update(clampedOffset: 300)
        check(chrome.mastheadProgress == 0 && chrome.glassOpacity == 1,
              "Deep downward scroll keeps floating masthead hidden and glass fully opaque")

        // Dragging back up reveals masthead and mask 1:1 with scroll distance.
        chrome.update(clampedOffset: 268) // -32pt => 50%
        check(abs(chrome.mastheadProgress - 0.5) < 0.001,
              "32pt upward scroll reveals half of a 64pt masthead (got \(chrome.mastheadProgress))")
        chrome.update(clampedOffset: 236) // -32pt => 100%
        check(abs(chrome.mastheadProgress - 1.0) < 0.001,
              "64pt upward scroll fully reveals the masthead")

        // Reversing downward hides masthead and mask 1:1 with scroll distance.
        chrome.update(clampedOffset: 252) // +16pt => 75%
        check(abs(chrome.mastheadProgress - 0.75) < 0.001,
              "16pt downward scroll hides 25% of the masthead (got \(chrome.mastheadProgress))")
        chrome.update(clampedOffset: 300) // +48pt => 0%
        check(chrome.mastheadProgress == 0,
              "64pt total downward scroll hides the masthead completely")

        // Returning from bottom overscroll must not reveal the masthead.
        chrome.update(clampedOffset: 1200)
        chrome.update(clampedOffset: 1350) // clamped to maximumOffset 1200
        chrome.update(clampedOffset: 1200)
        check(chrome.mastheadProgress == 0,
              "Bottom overscroll rubber-band does not trigger masthead reveal")

        // Reaching the very top hands off cleanly to the inline header with zero glass.
        chrome.update(clampedOffset: 300)
        chrome.update(clampedOffset: 200) // fully revealed
        check(chrome.mastheadProgress == 1, "Upward scroll reveals floating masthead before reaching top")
        chrome.update(clampedOffset: 20)
        check(chrome.mastheadProgress >= 1 - 20.0 / 64.0,
              "Top-zone invariant prevents inline header pop-in while floating masthead is active")
        chrome.update(clampedOffset: 0)
        check(chrome.mastheadProgress == 0 && chrome.glassOpacity == 0,
              "Returning to offset 0 resets floating masthead and glass for seamless inline handoff")

        // Idle settle completes partial reveals/hides without snapping prematurely while scrolling.
        chrome.update(clampedOffset: 300)
        chrome.update(clampedOffset: 280) // -20pt => 0.3125
        check(chrome.settleTarget() == 0 && chrome.mastheadProgress == 0,
              "Idle settle below 50% hides the masthead")
        chrome.update(clampedOffset: 240) // -40pt => 0.625
        check(chrome.settleTarget() == 1 && chrome.mastheadProgress == 1,
              "Idle settle at or above 50% completes the reveal")

        check(!NativeAdaptiveLayout.isWideBookDetail(viewportSize: CGSize(width: 820, height: 1180)),
              "Portrait iPad uses the stacked phone-style book detail layout instead of an empty two-column split")
        check(NativeAdaptiveLayout.isWideBookDetail(viewportSize: CGSize(width: 1180, height: 820)),
              "Landscape iPad keeps the two-column book detail layout")
        check(!NativeAdaptiveLayout.isWideBookDetail(viewportSize: CGSize(width: 759, height: 390)),
              "Wide breakpoint applies only at or above 760pt width in landscape")

        let deadline = Date(timeIntervalSince1970: 1_800_000_000)
        let trial = NativeSyncAccess(syncUntil: 1_800_000_000_000)
        check(trial.active(at: deadline.addingTimeInterval(-0.001)), "Active until the last millisecond")
        check(!trial.active(at: deadline) && !trial.active(at: deadline.addingTimeInterval(1)), "No grace period")
        check(NativeSyncAccess(syncUntil: 0).active(at: deadline), "Lifetime remains active")
        check((try? JSONDecoder().decode(NativeSyncAccess.self, from: Data("{}".utf8))) == nil,
              "An absent sync decision is not lifetime access")

        // Collapsed series stacks delete every volume together; expanded single volumes delete only that volume.
        check(NativeSeriesPresentationPolicy.deleteTargetBookIDs(
                  bookId: "vol-1", isSeriesStack: true, seriesBookIds: ["vol-1", "vol-2", "vol-3"]) == ["vol-1", "vol-2", "vol-3"],
              "Deleting a collapsed series stack targets every volume in the series")
        check(NativeSeriesPresentationPolicy.deleteTargetBookIDs(
                  bookId: "vol-2", isSeriesStack: false, seriesBookIds: ["vol-1", "vol-2", "vol-3"]) == ["vol-2"],
              "Deleting an expanded series volume targets only that single volume")
        check(NativeSeriesPresentationPolicy.deleteTargetBookIDs(
                  bookId: "single", isSeriesStack: true, seriesBookIds: ["single"]) == ["single"],
              "Single-volume fallback deletes only that book")
        print("Passed \(assertions) iOS adaptive-layout, library and sync-key logic assertions.")
    }
}
