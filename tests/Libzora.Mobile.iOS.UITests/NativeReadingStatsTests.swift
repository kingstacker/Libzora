import XCTest

/// Only the independent, covered-book fixture from prepare-reading-stats-preview.py.
final class NativeReadingStatsTests: XCTestCase {
    private var app: XCUIApplication!

    override func setUpWithError() throws {
        continueAfterFailure = false
        app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.readingstatscheck")
        app.launchArguments = ["--libzora-disable-restore"]
        app.launch()
        XCTAssertTrue(app.buttons["library.display"].waitForExistence(timeout: 40))
    }

    override func tearDownWithError() throws { app.terminate() }

    func testReportUsesDefaultContentAndShowsCopyConfirmationInsideSheet() {
        app.tabBars.buttons["统计"].tap()
        let share = app.buttons["dashboard.shareReport"]
        XCTAssertTrue(waitUntil { share.exists && share.isEnabled })
        share.tap()
        let wall = app.buttons["阅读书墙"]
        XCTAssertTrue(wall.waitForExistence(timeout: 10))
        for title in ["显示书封与书名", "显示听书数据", "显示阅读字数", "显示批注数量"] {
            XCTAssertFalse(app.switches[title].exists)
        }
        wall.tap()
        let copy = app.buttons["复制图片"]
        if !copy.isHittable { app.swipeUp() }
        XCTAssertTrue(waitUntil { copy.isHittable && copy.isEnabled })
        copy.tap()
        let message = app.staticTexts["feedback.toast.message"]
        XCTAssertTrue(message.waitForExistence(timeout: 5))
        XCTAssertEqual(message.label, "复制成功")
        XCTAssertTrue(message.waitForNonExistence(timeout: 8))
        XCTAssertTrue(copy.isHittable)
    }

    func testReadingListeningBreakdownInLightAndDark() {
        selectTheme("浅色")
        openBreakdown()
        capture("阅读统计-暖灰听书-浅色")
        app.tabBars.buttons["我的"].tap()
        selectTheme("深色")
        openBreakdown()
        capture("阅读统计-暖灰听书-深色")
        // Leave this dedicated demonstration app on its light statistics screen.
        app.tabBars.buttons["我的"].tap()
        selectTheme("浅色")
        openBreakdown()
    }

    func testStatusBarHidesWhileReaderIsStillLoading() {
        app.terminate()
        app.launchArguments.append("--libzora-test-slow-reader-open")
        app.launch()
        XCTAssertTrue(app.buttons["library.display"].waitForExistence(timeout: 40))
        let book = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.'")).firstMatch
        XCTAssertTrue(book.waitForExistence(timeout: 15))
        capture("打开阅读-点击前书库状态栏")
        book.tap()
        // On iOS 26 the status bar is not exposed in the app's accessibility
        // tree. The paired CoreSimulator captures verify the actual pixels.
        capture("打开阅读-加载期间状态栏已收起")
        XCTAssertTrue(app.staticTexts["reader.position"].waitForExistence(timeout: 40))
    }

    func testMaterialsCoverOnlyFoldsChildrenAndEntryStillReads() {
        let book = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.'")).firstMatch
        XCTAssertTrue(book.waitForExistence(timeout: 15))
        let bookId = String(book.identifier.dropFirst("book.".count))
        book.tap()
        XCTAssertTrue(app.staticTexts["reader.position"].waitForExistence(timeout: 40))
        revealReaderChrome()
        let bookmark = app.buttons["reader.bookmark"]
        XCTAssertTrue(bookmark.waitForExistence(timeout: 10))
        if bookmark.value as? String != "1" { bookmark.tap() }
        app.buttons["reader.close"].tap()
        XCTAssertTrue(waitUntil { self.app.buttons["library.display"].isHittable })
        app.tabBars.buttons["资料"].tap()
        let filter = app.segmentedControls["materials.filter"]
        XCTAssertTrue(filter.waitForExistence(timeout: 15))
        filter.buttons["书签"].tap()
        let header = app.buttons["materials.book.\(bookId)"]
        XCTAssertTrue(header.waitForExistence(timeout: 15))
        let entry = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'materials.entry.'")).firstMatch
        XCTAssertTrue(entry.waitForExistence(timeout: 10))
        let entryId = entry.identifier
        capture("阅读资料-封面行与书签展开")
        header.coordinate(withNormalizedOffset: CGVector(dx: 0.07, dy: 0.5)).tap()
        XCTAssertTrue(waitUntil { !self.app.buttons[entryId].exists })
        XCTAssertFalse(app.staticTexts["reader.position"].exists)
        capture("阅读资料-点击封面只收起子项")
        filter.buttons["全部"].tap()
        XCTAssertFalse(app.buttons[entryId].exists, "Filtering must preserve the book's folded state")
        header.coordinate(withNormalizedOffset: CGVector(dx: 0.55, dy: 0.5)).tap()
        XCTAssertTrue(app.buttons[entryId].waitForExistence(timeout: 10))
        XCTAssertFalse(app.staticTexts["reader.position"].exists)
        app.buttons[entryId].tap()
        XCTAssertTrue(app.staticTexts["reader.position"].waitForExistence(timeout: 40))
        revealReaderChrome()
        app.buttons["reader.close"].tap()
        XCTAssertTrue(waitUntil { self.app.buttons[entryId].isHittable })
        capture("阅读资料-书签定位返回后仍展开")
    }

    func testRecentBooksPromoteAfterReadingAndReturnStripToFront() {
        app.tabBars.buttons["统计"].tap()
        let cards = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'dashboard.recent.'"))
        XCTAssertTrue(waitUntil(timeout: 20) { cards.count >= 3 })
        for _ in 0..<6 {
            if cards.element(boundBy: 1).isHittable { break }
            app.swipeUp()
        }
        let originalFirst = cards.element(boundBy: 0).identifier
        let secondId = cards.element(boundBy: 1).identifier
        for id in [secondId, originalFirst] {
            let card = app.buttons[id]
            XCTAssertTrue(card.isHittable)
            let previousX = card.frame.minX
            capture("最近在读-切换前-\(id == secondId ? 1 : 2)")
            card.tap()
            XCTAssertTrue(app.staticTexts["reader.position"].waitForExistence(timeout: 40))
            revealReaderChrome()
            print("LIBZORA_RECENT_REORDER_CLOSE:\(Date().timeIntervalSince1970)")
            app.buttons["reader.close"].tap()
            XCTAssertTrue(waitUntil(timeout: 20) { cards.element(boundBy: 0).identifier == id && card.isHittable })
            XCTAssertLessThan(card.frame.minX, previousX - 40, "The same book card must move to the leading slot")
            capture("最近在读-当前书移到最前-\(id == secondId ? 1 : 2)")
        }
        // Open a book after scrolling past the first slot, then return from
        // reading: the promoted book must be visible at the strip's front.
        let strip = app.scrollViews["dashboard.recentBooks"]
        XCTAssertTrue(strip.exists)
        strip.swipeLeft()
        let candidate = cards.allElementsBoundByIndex.last { $0.isHittable }
        guard let candidate else { XCTFail("Expected another visible recent book"); return }
        let promotedId = candidate.identifier
        candidate.tap()
        XCTAssertTrue(app.staticTexts["reader.position"].waitForExistence(timeout: 40))
        revealReaderChrome()
        app.buttons["reader.close"].tap()
        let promoted = app.buttons[promotedId]
        XCTAssertTrue(waitUntil(timeout: 20) { cards.element(boundBy: 0).identifier == promotedId && promoted.isHittable })
        XCTAssertEqual(promoted.frame.minX, strip.frame.minX, accuracy: 3)
        capture("最近在读-横向滚动后回到最前")
    }

    func testFirstDashboardWidgetHandoffDoesNotWaitForReaderTeardown() throws {
        guard #available(iOS 16.4, *) else { throw XCTSkip("URL launch requires iOS 16.4") }
        let book = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.'")).firstMatch
        XCTAssertTrue(book.waitForExistence(timeout: 15))
        book.tap()
        XCTAssertTrue(app.staticTexts["reader.position"].waitForExistence(timeout: 40))
        let start = Date()
        app.open(try XCTUnwrap(URL(string: "libzora://dashboard")))
        XCTAssertTrue(waitUntil(timeout: 8) {
            self.app.staticTexts["page.dashboard"].isHittable && !self.app.staticTexts["reader.position"].isHittable
        }, "The first dashboard load must not deadlock with the widget's presentation-before-save handoff")
        XCTAssertLessThan(Date().timeIntervalSince(start), 10)
        capture("阅读数据-首次小组件跳转无需等待关闭超时")
    }

    private func revealReaderChrome() {
        let close = app.buttons["reader.close"]
        for _ in 0..<4 {
            if close.exists && close.isHittable { return }
            app.staticTexts["reader.position"].tap()
            if close.waitForExistence(timeout: 2) && close.isHittable { return }
        }
        XCTAssertTrue(close.exists && close.isHittable)
    }

    private func openBreakdown() {
        app.tabBars.buttons["统计"].tap()
        let heading = app.staticTexts["读得最久"]
        XCTAssertTrue(heading.waitForExistence(timeout: 20))
        let row = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'dashboard.mostRead.'")).firstMatch
        for _ in 0..<8 {
            if row.exists && row.isHittable { break }
            if row.exists && row.frame.maxY < app.windows.firstMatch.frame.minY + 100 { app.swipeDown() }
            else { app.swipeUp() }
        }
        XCTAssertTrue(row.exists && row.isHittable, app.debugDescription)
        // Place the longest-read list high enough to show several covered books.
        let window = app.windows.firstMatch
        let delta = max(-260, min(260, window.frame.minY + 125 - heading.frame.midY))
        if abs(delta) > 24 {
            let start = window.coordinate(withNormalizedOffset: CGVector(dx: 0.9, dy: 0.5))
            start.press(forDuration: 0.05, thenDragTo: start.withOffset(CGVector(dx: 0, dy: delta)),
                        withVelocity: .slow, thenHoldForDuration: 0.2)
        }
        XCTAssertTrue(row.label.contains("听书"), "Mixed rows describe listening in their accessible value")
    }

    private func selectTheme(_ label: String) {
        app.tabBars.buttons["我的"].tap()
        let theme = app.buttons["profile.theme"]
        XCTAssertTrue(theme.waitForExistence(timeout: 15))
        if theme.value as? String == label { return }
        theme.tap()
        let choice = app.buttons[label].firstMatch
        XCTAssertTrue(choice.waitForExistence(timeout: 5))
        choice.tap()
        XCTAssertTrue(waitUntil { (theme.exists && theme.value as? String == label) || (choice.exists && choice.isSelected) })
        if !theme.exists { app.buttons["chevron.left"].tap() }
        XCTAssertTrue(waitUntil { theme.exists && theme.value as? String == label })
    }

    private func waitUntil(timeout: TimeInterval = 15, _ condition: () -> Bool) -> Bool {
        let end = Date().addingTimeInterval(timeout)
        repeat {
            if condition() { return true }
            RunLoop.current.run(until: Date().addingTimeInterval(0.1))
        } while Date() < end
        return condition()
    }

    private func capture(_ name: String) {
        let image = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        image.name = name
        image.lifetime = .keepAlways
        add(image)
        print("LIBZORA_VISUAL_CHECKPOINT:\(name)")
        RunLoop.current.run(until: Date().addingTimeInterval(1))
    }
}

/// prepare-reading-stats-reimport-preview.py creates this separate import-pipeline fixture.
final class NativeReadingStatsReimportTests: XCTestCase {
    private var app: XCUIApplication!
    private let title = "卡蜜拉 · 重导入回归"

    override func setUpWithError() throws {
        continueAfterFailure = false
        app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.readingstatsreimport")
        app.launchArguments = ["--libzora-disable-restore"]
        app.launch()
        XCTAssertTrue(app.buttons["library.display"].waitForExistence(timeout: 40))
        app.tabBars.buttons["统计"].tap()
        let heading = app.staticTexts["读得最久"]
        XCTAssertTrue(heading.waitForExistence(timeout: 20))
        for _ in 0..<8 {
            if targetRow.isHittable { break }
            app.swipeUp()
        }
        XCTAssertTrue(targetRow.isHittable, app.debugDescription)
        // Show the longest-read list and several genuine covers in one capture.
        if heading.frame.midY > 180 {
            let start = app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.9, dy: 0.5))
            start.press(forDuration: 0.05, thenDragTo: start.withOffset(CGVector(dx: 0, dy: -200)),
                        withVelocity: .slow, thenHoldForDuration: 0.2)
        }
    }

    override func tearDownWithError() throws { app.terminate() }

    func testBeforeFixShowsTwoIncarnations() {
        XCTAssertTrue(removedTarget.exists, app.debugDescription)
        XCTAssertTrue(targetRow.label.contains("18"), targetRow.label)
        capture("重导入-修复前-旧20分钟与新18分钟")
    }

    func testReimportCombinesHistoryAndCurrentBookStillOpens() {
        XCTAssertFalse(removedTarget.exists, app.debugDescription)
        let matches = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'dashboard.mostRead.' AND label CONTAINS %@", title))
        XCTAssertEqual(matches.count, 1)
        XCTAssertTrue(targetRow.label.contains("38"), targetRow.label)
        XCTAssertTrue(targetRow.label.contains("13"), targetRow.label)
        XCTAssertTrue(app.descendants(matching: .any).matching(NSPredicate(format: "label CONTAINS '已移出书库'")).firstMatch.exists,
                      "A genuinely absent book must remain marked as removed")
        capture("重导入-修复后-合并38分钟含听书13分钟")
        targetRow.tap()
        XCTAssertTrue(app.staticTexts["reader.position"].waitForExistence(timeout: 40))
        for _ in 0..<4 {
            if app.buttons["reader.close"].isHittable { break }
            app.staticTexts["reader.position"].tap()
        }
        XCTAssertTrue(app.buttons["reader.close"].isHittable)
        app.buttons["reader.close"].tap()
        XCTAssertTrue(targetRow.waitForExistence(timeout: 20))
        XCTAssertFalse(removedTarget.exists)
    }

    private var targetRow: XCUIElement {
        app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'dashboard.mostRead.' AND label CONTAINS %@", title)).firstMatch
    }
    private var removedTarget: XCUIElement {
        app.descendants(matching: .any).matching(NSPredicate(format: "label CONTAINS %@", title + "（已移出书库）")).firstMatch
    }
    private func capture(_ name: String) {
        let image = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        image.name = name
        image.lifetime = .keepAlways
        add(image)
        print("LIBZORA_VISUAL_CHECKPOINT:\(name)")
        RunLoop.current.run(until: Date().addingTimeInterval(1))
    }
}
