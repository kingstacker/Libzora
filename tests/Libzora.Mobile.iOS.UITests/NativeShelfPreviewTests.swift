import XCTest
import UIKit

/// Run against an isolated, populated nativepreview bundle. The visual fixture
/// groups public-domain books under “公版阅读选集”; never change the real library.
final class NativeShelfPreviewTests: XCTestCase {
    private var app: XCUIApplication!
    private var seriesCrop: CGRect?

    override func setUpWithError() throws {
        continueAfterFailure = false
        app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.nativepreview")
        app.launchArguments = ["--libzora-disable-restore"]
        if name.contains("LegacyMaterial") { app.launchArguments.append("--libzora-test-legacy-glass") }
        app.launch()
        XCTAssertTrue(app.buttons["library.display"].waitForExistence(timeout: 40))
    }

    func testSeriesPreviewScalesWholeCardAndRestoresSource() {
        let front = findSeries()
        let sourceCover = front.frame
        let title = app.staticTexts["公版阅读选集"]
        XCTAssertTrue(title.exists)
        let sourceTitle = title.frame
        let sourceAuthor = app.staticTexts.matching(identifier: "book.series.author")
            .allElementsBoundByIndex.first {
                abs($0.frame.minX - sourceCover.minX) < 2
                    && $0.frame.minY >= sourceCover.maxY && $0.frame.minY < sourceCover.maxY + 80
            }
        let sourceAuthorFrame = sourceAuthor?.frame
        let sourceCount = app.buttons.matching(identifier: "books.series.公版阅读选集")
            .allElementsBoundByIndex.filter { $0.isHittable }
            .compactMap { $0.value as? String }.first
        // Keep private books elsewhere on the maintainer shelf out of captures.
        seriesCrop = CGRect(x: max(0, sourceCover.minX - 20), y: sourceCover.minY - 25,
                            width: sourceCover.width + 40, height: sourceCover.height + 88)
        capture("series-before")
        front.press(forDuration: 0.9)
        XCTAssertTrue(app.buttons["book.action.details"].waitForExistence(timeout: 10))
        settle()
        capture("series-enlarged")
        let previewTitle = app.staticTexts["book.preview.title"]
        let previewAuthor = app.staticTexts["book.preview.author"]
        let previewCount = app.staticTexts["book.preview.seriesCount"]
        XCTAssertTrue(previewTitle.exists, "Series preview must include the series title.")
        XCTAssertTrue(previewAuthor.exists, "Series preview must include the author.")
        XCTAssertTrue(previewCount.exists, "Series preview must include the volume-count badge.")
        XCTAssertEqual(previewTitle.label, "公版阅读选集")
        XCTAssertFalse(previewAuthor.label.isEmpty)
        XCTAssertEqual(previewCount.label, sourceCount)
        XCTAssertNotNil(sourceAuthorFrame)
        if let sourceAuthorFrame {
            XCTAssertEqual(previewAuthor.frame.width / sourceAuthorFrame.width, 1.1, accuracy: 0.06)
            XCTAssertEqual(previewAuthor.frame.height / sourceAuthorFrame.height, 1.1, accuracy: 0.06)
        }
        XCTAssertEqual(previewTitle.frame.width / sourceTitle.width, 1.1, accuracy: 0.06)
        let bookID = String(front.identifier.dropFirst("books.series.front.".count))
        let card = app.descendants(matching: .any)["book.preview.\(bookID)"]
        XCTAssertEqual(card.frame.width / sourceCover.width, 1.1, accuracy: 0.06)
        XCTAssertGreaterThan(card.frame.height, sourceCover.height * 1.1)
        let menu = app.descendants(matching: .any)["book.preview.menu"]
        XCTAssertTrue(menu.frame.minY >= card.frame.maxY + 4 || menu.frame.maxY <= card.frame.minY - 4,
                      "The menu must not cover the enlarged author caption.")
        // All actions remain reachable when the available space requires scrolling.
        let deletion = app.buttons["book.action.delete"]
        if !deletion.isHittable { menu.swipeUp() }
        XCTAssertTrue(wait { deletion.isHittable })
        XCTAssertTrue(app.staticTexts["book.preview.author"].exists,
                      "Scrolling the menu must not trigger an action or dismiss the preview.")
        XCTAssertFalse(front.isHittable, "The source must stay hidden while its preview is lifted.")
        app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.98, dy: 0.10)).tap()
        XCTAssertTrue(wait { !self.app.buttons["book.action.details"].exists && front.isHittable })
        settle()
        capture("series-restored")
        XCTAssertEqual(front.frame.minX, sourceCover.minX, accuracy: 1)
        XCTAssertEqual(front.frame.minY, sourceCover.minY, accuracy: 1)
        XCTAssertEqual(title.frame, sourceTitle)
        front.press(forDuration: 0.9)
        XCTAssertTrue(app.staticTexts["book.preview.seriesCount"].waitForExistence(timeout: 10))
        app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.98, dy: 0.10)).tap()
        XCTAssertTrue(wait { !self.app.buttons["book.action.details"].exists && front.isHittable })
    }

    func testReaderTopAndBottomGlassVisualComparison() { compareReaderGlass(prefix: "reader") }

    func testReaderLegacyMaterialVisualComparison() { compareReaderGlass(prefix: "legacy") }

    private func compareReaderGlass(prefix: String) {
        let front = findSeries()
        front.tap()
        XCTAssertTrue(app.staticTexts["reader.position"].waitForExistence(timeout: 45))
        let search = app.buttons["reader.search"]
        for _ in 0..<4 {
            if search.isHittable { break }
            app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.45)).tap()
            settle()
        }
        XCTAssertTrue(search.isHittable)
        XCTAssertTrue(app.buttons["reader.目录"].isHittable)
        app.sliders["reader.progress"].adjust(toNormalizedSliderPosition: 0)
        settle()
        // Skip title/imprint pages so glass is compared over actual prose.
        for _ in 0..<3 {
            app.buttons["下一章或下一页"].tap()
            settle()
        }
        capture("\(prefix)-toolbars")
        search.tap()
        XCTAssertTrue(app.textFields["reader.search.query"].waitForExistence(timeout: 10))
        // Hide the keyboard without dismissing search; both glass bars remain visible.
        app.textFields["reader.search.query"].typeText("xyz-no-match\n")
        settle()
        capture("\(prefix)-search-and-bottom")
        XCTAssertTrue(app.buttons["reader.目录"].exists)
        app.buttons["reader.search.close"].tap()
        app.buttons["reader.close"].tap()
        XCTAssertTrue(app.buttons["library.display"].waitForExistence(timeout: 15))
    }

    private func findSeries() -> XCUIElement {
        // Searching deliberately flattens series into individual books. The
        // isolated fixture puts its public-domain series first in normal grid view.
        let fronts = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'books.series.front.'"))
        XCTAssertTrue(wait { fronts.allElementsBoundByIndex.contains(where: { $0.isHittable }) })
        let front = fronts.allElementsBoundByIndex.first(where: { $0.isHittable })!
        settle()
        return front
    }

    private func capture(_ name: String) {
        let screenshot = XCUIScreen.main.screenshot()
        let attachment: XCTAttachment
        if name.hasPrefix("series"), let crop = seriesCrop, let image = screenshot.image.cgImage {
            let scale = CGFloat(image.width) / app.frame.width
            let pixels = CGRect(x: crop.minX * scale, y: crop.minY * scale,
                                width: crop.width * scale, height: crop.height * scale).integral
            attachment = XCTAttachment(image: UIImage(cgImage: image.cropping(to: pixels)!))
            print("LIBZORA_SERIES_CROP: \(Int(pixels.minX)),\(Int(pixels.minY)),\(Int(pixels.width)),\(Int(pixels.height))")
        } else {
            attachment = XCTAttachment(screenshot: screenshot)
        }
        attachment.name = name
        attachment.lifetime = .keepAlways
        add(attachment)
        print("LIBZORA_VISUAL_CHECKPOINT: \(name)")
        settle()
    }

    private func settle() { RunLoop.current.run(until: Date().addingTimeInterval(1.2)) }

    private func wait(_ predicate: @escaping () -> Bool) -> Bool {
        let deadline = Date().addingTimeInterval(10)
        while Date() < deadline {
            if predicate() { return true }
            RunLoop.current.run(until: Date().addingTimeInterval(0.15))
        }
        return predicate()
    }
}
