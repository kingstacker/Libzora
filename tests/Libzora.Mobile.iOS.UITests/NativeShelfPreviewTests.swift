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

    func testSeriesVolumePreviewKeepsCoverCenter() throws {
        let badge = try XCTUnwrap(app.buttons.matching(identifier: "books.series.公版阅读选集")
            .allElementsBoundByIndex.first { $0.isHittable })
        badge.tap()
        let panel = app.descendants(matching: .any)["books.series.detail"]
        XCTAssertTrue(panel.waitForExistence(timeout: 10))
        settle()
        let prefix = "books.series.volume."
        let volumes = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH %@", prefix))
        let width = app.frame.width
        let volume = try XCTUnwrap(volumes.allElementsBoundByIndex.last {
            $0.isHittable && $0.frame.minX > 8 && $0.frame.maxX < width - 8
        })
        let id = String(volume.identifier.dropFirst(prefix.count))
        let source = volume.frame
        // The button includes title and author. Only the artwork is 1:1.45.
        func centerY(_ frame: CGRect) -> CGFloat { frame.minY + frame.width * 1.45 / 2 }
        volume.press(forDuration: 0.85)
        XCTAssertTrue(app.buttons["book.action.details"].waitForExistence(timeout: 10))
        settle()
        let preview = app.descendants(matching: .any)["book.preview.\(id)"]
        XCTAssertTrue(preview.exists)
        XCTAssertEqual(preview.frame.midX, source.midX, accuracy: 1)
        XCTAssertEqual(centerY(preview.frame), centerY(source), accuracy: 1)
        let y = source.midY < app.frame.midY ? 0.08 : 0.87
        app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.035, dy: y)).tap()
        XCTAssertTrue(wait { !preview.exists && volume.isHittable })
        XCTAssertTrue(panel.exists)
        XCTAssertEqual(volume.frame.midX, source.midX, accuracy: 1)
        XCTAssertEqual(centerY(volume.frame), centerY(source), accuracy: 1)
        app.buttons["books.series.close"].tap()
    }

    func testSeriesBadgeSurvivesOtherBookNavigationAndRefresh() {
        let front = findSeries()
        let badge = app.buttons.matching(identifier: "books.series.公版阅读选集")
            .allElementsBoundByIndex.first { $0.isHittable && $0.value is String }!
        let originalCount = badge.value as? String
        let source = front.frame
        seriesCrop = CGRect(x: max(0, source.minX - 20), y: source.minY - 25,
                            width: source.width + 40, height: source.height + 88)
        capture("series-navigation-before")
        let other = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.'"))
            .allElementsBoundByIndex.first { $0.isHittable && $0.frame.minY == source.minY }!
        for attempt in 1...3 {
            other.press(forDuration: 0.9)
            XCTAssertTrue(app.buttons["book.action.details"].waitForExistence(timeout: 10))
            capture("series-other-preview-\(attempt)")
            app.buttons["book.action.details"].tap()
            XCTAssertTrue(app.buttons["book.read"].waitForExistence(timeout: 10))
            app.buttons["book.back"].tap()
            XCTAssertTrue(badge.waitForExistence(timeout: 10))
            XCTAssertEqual(badge.value as? String, originalCount)
            other.tap()
            XCTAssertTrue(app.staticTexts["reader.position"].waitForExistence(timeout: 45))
            if !app.buttons["reader.close"].exists {
                app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.45)).tap()
            }
            app.buttons["reader.close"].tap()
            XCTAssertTrue(app.buttons["library.display"].waitForExistence(timeout: 15))
            // Consecutive captures include the source handoff, before a settle delay.
            for frame in 1...4 {
                XCTAssertTrue(badge.exists)
                XCTAssertEqual(badge.value as? String, originalCount)
                captureImmediate("series-return-\(attempt)-\(frame)")
            }
        }
        let shelf = app.scrollViews["library.ready"]
        let start = shelf.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.15))
        let end = shelf.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.70))
        start.press(forDuration: 0.05, thenDragTo: end)
        settle()
        XCTAssertTrue(badge.isHittable)
        XCTAssertEqual(badge.value as? String, originalCount)
        capture("series-refresh-restored")
    }

    func testSeriesBadgeExpansionAndPreviewTiming() { checkSeriesTiming(reduceMotion: false) }

    /// Select explicitly after enabling the simulator's system Reduce Motion.
    func testSeriesBadgeReducedMotionTiming() { checkSeriesTiming(reduceMotion: true) }

    private func checkSeriesTiming(reduceMotion: Bool) {
        let front = findSeries()
        let source = front.frame
        seriesCrop = CGRect(x: max(0, source.minX - 20), y: source.minY - 25,
                            width: source.width + 40, height: source.height + 88)
        let badge = app.buttons.matching(identifier: "books.series.公版阅读选集")
            .allElementsBoundByIndex.first { $0.isHittable && $0.value is String }!
        let originalCount = badge.value as? String
        capture("series-expansion-before")
        for attempt in 1...3 {
            // The transparent UIKit touch layer and SwiftUI label share an
            // identifier; target the visible badge, not a stale bound index.
            app.windows.firstMatch.coordinate(withNormalizedOffset: .zero)
                .withOffset(CGVector(dx: source.maxX - 16, dy: source.maxY - 12)).tap()
            XCTAssertTrue(app.descendants(matching: .any)["books.series.detail"].waitForExistence(timeout: 10))
            capture("series-expanded-\(attempt)")
            app.buttons["books.series.close"].tap()
            for frame in 1...4 { captureImmediate("series-collapse-\(attempt)-\(frame)") }
            XCTAssertTrue(wait { badge.isHittable })
            XCTAssertEqual(badge.value as? String, originalCount)
            front.press(forDuration: 0.9)
            XCTAssertTrue(app.staticTexts["book.preview.seriesCount"].waitForExistence(timeout: 10))
            XCTAssertEqual(app.staticTexts["book.preview.seriesCount"].label, originalCount)
            capture("series-preview-lift-\(attempt)")
            let bookID = String(front.identifier.dropFirst("books.series.front.".count))
            let preview = app.descendants(matching: .any)["book.preview.\(bookID)"]
            XCTAssertEqual(preview.frame.width / source.width, reduceMotion ? 1 : 1.1, accuracy: 0.03,
                           "System Reduce Motion must remove the whole card/badge scale together.")
            app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.98, dy: 0.10)).tap()
            XCTAssertTrue(wait { !self.app.buttons["book.action.details"].exists && front.isHittable })
            for frame in 1...4 { captureImmediate("series-preview-return-\(attempt)-\(frame)") }
        }
        capture("series-expansion-restored")
    }

    func testReaderTopAndBottomGlassVisualComparison() { compareReaderGlass(prefix: "reader") }

    func testReaderLegacyMaterialVisualComparison() { compareReaderGlass(prefix: "legacy") }

    func testReaderThreeGlassBarsInLightAndDark() { compareThreeReaderBars(prefix: "glass") }

    func testReaderThreeGlassBarsLegacyMaterial() { compareThreeReaderBars(prefix: "legacy-glass") }

    private func compareThreeReaderBars(prefix: String) {
        for appearance in ["浅色", "深色"] {
            app.tabBars.buttons["我的"].tap()
            let theme = app.buttons["profile.theme"]
            XCTAssertTrue(theme.waitForExistence(timeout: 10))
            theme.tap()
            let option = app.buttons[appearance]
            XCTAssertTrue(option.waitForExistence(timeout: 5))
            option.tap()
            app.buttons["chevron.left"].tap()
            XCTAssertTrue(theme.waitForExistence(timeout: 5))
            XCTAssertEqual(theme.value as? String, appearance)
            app.tabBars.buttons["书库"].tap()
            XCTAssertTrue(app.buttons["library.display"].waitForExistence(timeout: 10))
            findSeries().tap()
            XCTAssertTrue(app.staticTexts["reader.position"].waitForExistence(timeout: 45))
            let search = app.buttons["reader.search"]
            for _ in 0..<4 {
                if search.isHittable { break }
                app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.45)).tap()
                settle()
            }
            XCTAssertTrue(search.isHittable)
            // Reader paper is an independent preference; app appearance alone
            // must not let a saved white paper masquerade as the dark capture.
            app.buttons["reader.排版"].tap()
            let paper = app.segmentedControls["typography.paper"]
            XCTAssertTrue(paper.waitForExistence(timeout: 10))
            paper.buttons[appearance == "深色" ? "黑" : "白"].tap()
            app.buttons["typography.done"].tap()
            XCTAssertTrue(search.waitForExistence(timeout: 5))
            app.sliders["reader.progress"].adjust(toNormalizedSliderPosition: 0)
            settle()
            for _ in 0..<3 {
                app.buttons["下一章或下一页"].tap()
                settle()
            }
            capture("\(prefix)-\(appearance)-idle")
            app.buttons["reader.听书"].tap()
            if app.alerts["听书隐私授权"].waitForExistence(timeout: 1) { app.alerts["听书隐私授权"].buttons["同意并继续"].tap() }
            let pause = app.buttons["reader.speech.pause"]
            XCTAssertTrue(pause.waitForExistence(timeout: 20))
            // Starting playback hides ordinary chrome. Reveal it before comparing
            // the three distinct surfaces, then reopen speech if it auto-docked.
            if !search.exists {
                app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.45)).tap()
            }
            XCTAssertTrue(search.waitForExistence(timeout: 5))
            XCTAssertTrue(app.buttons["reader.目录"].isHittable)
            let dock = app.buttons["reader.speech.dock"]
            // Always begin this capture with a fresh expansion. An existing
            // expanded bar may be just milliseconds away from its dock deadline.
            XCTAssertTrue(dock.waitForExistence(timeout: 8))
            dock.tap()
            XCTAssertTrue(pause.exists)
            capture("\(prefix)-\(appearance)-playing-three-bars")
            search.tap()
            let query = app.textFields["reader.search.query"]
            XCTAssertTrue(query.waitForExistence(timeout: 10))
            query.typeText("xyz-no-match\n")
            settle()
            expandSpeechControls()
            capture("\(prefix)-\(appearance)-search-three-bars")
            app.buttons["reader.search.close"].tap()
            expandSpeechControls()
            app.buttons["reader.speech.stop"].tap()
            XCTAssertTrue(wait { !pause.exists && !dock.exists })
            compareSelectionGlass(prefix: "\(prefix)-\(appearance)")
            if !app.buttons["reader.close"].exists {
                app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.45)).tap()
            }
            XCTAssertTrue(app.buttons["reader.close"].waitForExistence(timeout: 5))
            app.buttons["reader.close"].tap()
            XCTAssertTrue(app.buttons["library.display"].waitForExistence(timeout: 15))
        }
    }

    private func compareSelectionGlass(prefix: String) {
        let window = app.windows.firstMatch
        if app.buttons["reader.search"].exists {
            window.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.45)).tap()
        }
        let highlight = app.buttons["reader.划线"]
        for y in [0.5, 0.55, 0.65, 0.4] {
            window.coordinate(withNormalizedOffset: CGVector(dx: 0.2, dy: y)).press(forDuration: 1)
            if highlight.waitForExistence(timeout: 2) { break }
        }
        XCTAssertTrue(highlight.exists, "Long-pressing prose must reveal selection actions.")
        let bar = app.descendants(matching: .any)["reader.selection.toolbar"]
        XCTAssertTrue(bar.exists)
        XCTAssertLessThan(bar.frame.height, 70)
        var previousX: CGFloat = -.infinity
        for action in ["复制", "划线", "笔记", "搜索", "词典", "AI", "翻译", "朗读"] {
            let button = app.buttons["reader.\(action)"]
            XCTAssertTrue(button.exists && button.isHittable)
            XCTAssertGreaterThan(button.frame.midX, previousX)
            previousX = button.frame.midX
        }
        capture("\(prefix)-selection-toolbar")
        highlight.press(forDuration: 0.6)
        XCTAssertTrue(app.descendants(matching: .any)["reader.highlight.palette"].waitForExistence(timeout: 5))
        capture("\(prefix)-selection-palette")
        window.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.92)).tap()
        XCTAssertTrue(wait { !bar.exists })
    }

    private func expandSpeechControls() {
        let pause = app.buttons["reader.speech.pause"]
        let dock = app.buttons["reader.speech.dock"]
        XCTAssertTrue(wait {
            if dock.exists { dock.tap() }
            return pause.exists
        }, "Playback must remain reachable while ordinary reader chrome is visible.")
    }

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
        captureImmediate(name)
        settle()
    }

    private func captureImmediate(_ name: String) {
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
