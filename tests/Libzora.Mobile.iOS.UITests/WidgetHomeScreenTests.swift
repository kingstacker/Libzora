import XCTest

/// Select explicitly after installing a widget preview and placing the small /
/// medium widgets on page 3, and the medium tree / large stats on page 4.
/// These checks exercise WidgetKit's real home-screen renderer, not mock views.
final class WidgetHomeScreenTests: XCTestCase {
    func testWidgetsHaveReadableMetricLabels() throws {
        continueAfterFailure = false
        XCUIDevice.shared.press(.home)
        let home = XCUIApplication(bundleIdentifier: "com.apple.springboard")
        XCTAssertTrue(home.wait(for: .runningForeground, timeout: 15))
        RunLoop.current.run(until: Date().addingTimeInterval(1))
        XCUIDevice.shared.press(.home)
        RunLoop.current.run(until: Date().addingTimeInterval(1))

        home.swipeLeft()
        home.swipeLeft()
        RunLoop.current.run(until: Date().addingTimeInterval(3))
        print("WIDGET_PAGE: \(home.pageIndicators.firstMatch.value ?? "unknown")")
        XCTAssertTrue(element(containing: "阅读伙伴", in: home).waitForExistence(timeout: 20), home.debugDescription)
        let hasContinueBooks = element(containing: "继续阅读", in: home).exists
        let hasEmptyShelf = element(containing: "书架还空着", in: home).exists
        XCTAssertTrue(hasContinueBooks || hasEmptyShelf, "Continue widget must show either books or its empty shelf state: \(home.debugDescription)")
        XCTAssertTrue(element(containing: "阅读数据", in: home).exists, home.debugDescription)
        XCTAssertTrue(element(containing: "连续", in: home).exists, "Streak must have a readable label rather than only a dot and days")
        XCTAssertTrue(element(containing: "累计", in: home).exists, "Tree duration must explain that it is cumulative")
        capture("小组件-小号与中号")

        home.swipeLeft()
        RunLoop.current.run(until: Date().addingTimeInterval(3))
        XCTAssertTrue(element(containing: "阅读伙伴", in: home).waitForExistence(timeout: 15), home.debugDescription)
        XCTAssertTrue(element(containing: "阅读数据", in: home).exists, home.debugDescription)
        XCTAssertTrue(element(containing: "累计阅读", in: home).exists, home.debugDescription)
        capture("小组件-中号树与大号数据")
    }

    /// Requires a populated preview library and its real medium Continue widget.
    /// Pair CoreSimulator video with the checkpoints: iOS 26 does not expose
    /// the system status bar in the app's accessibility tree.
    func testMediumContinueWidgetOpensBooks() throws {
        continueAfterFailure = false
        let app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora")
        let home = XCUIApplication(bundleIdentifier: "com.apple.springboard")
        app.terminate()
        showWidgetPage(home)
        let books = continueWidgetBooks(home)
        XCTAssertGreaterThanOrEqual(books.count, 2, "The real 4×2 widget needs multiple covered books")
        let titles = books.suffix(2).map { $0.label.components(separatedBy: ", 已读")[0] }
        XCTAssertEqual(Set(titles).count, 2)
        capture("小组件换书-4×2桌面")
        for (index, title) in [titles[0], titles[1], titles[0]].enumerated() {
            let book = try XCTUnwrap(continueWidgetBooks(home).first {
                $0.label.components(separatedBy: ", 已读")[0] == title
            })
            capture("小组件换书-点击前-\(index)")
            book.tap()
            XCTAssertTrue(app.wait(for: .runningForeground, timeout: 20))
            let page = app.descendants(matching: .any)["reader.page"]
            let loading = app.descendants(matching: .any)["reader.loading"]
            // Manga and readers with a hidden footer do not expose reader.position.
            XCTAssertTrue(waitUntil(timeout: 50) { page.exists && !loading.exists }, app.debugDescription)
            capture("小组件换书-正文已就绪-\(index)")
            app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.45)).tap()
            XCTAssertTrue(app.buttons["reader.close"].waitForExistence(timeout: 10))
            XCTAssertTrue(app.staticTexts[title].exists, "A different widget cover must open its own book")
            capture("小组件换书-工具栏可显示状态栏-\(index)")
            for _ in 0..<3 {
                app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.45)).tap()
                if waitUntil(timeout: 2, { !app.buttons["reader.close"].exists }) { break }
            }
            XCTAssertFalse(app.buttons["reader.close"].exists)
            XCUIDevice.shared.press(.home)
            XCTAssertTrue(home.wait(for: .runningForeground, timeout: 15))
            XCTAssertTrue(waitUntil(timeout: 20) {
                let columns = self.continueWidgetBooks(home)
                return columns.count >= 2 && columns.first?.label.components(separatedBy: ", 已读")[0] == title
            }, "The book just opened must move to the leftmost widget slot: \(title)")
            capture("小组件换书-返回首位-\(index)")
        }
        app.terminate()
    }

    func testContinuousScrollHasClearPageEdges() throws {
        continueAfterFailure = false
        let app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora")
        app.launchArguments = ["--libzora-disable-restore"]
        app.launch()
        XCTAssertTrue(app.buttons["library.display"].waitForExistence(timeout: 40))
        let book = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.' AND label CONTAINS 'Native UI EPUB'")).firstMatch
        for _ in 0..<15 {
            if book.exists && book.isHittable { break }
            app.swipeUp()
        }
        XCTAssertTrue(book.exists && book.isHittable, app.debugDescription)
        book.tap()
        let page = app.descendants(matching: .any)["reader.page"]
        let loading = app.descendants(matching: .any)["reader.loading"]
        XCTAssertTrue(waitUntil(timeout: 50) { app.staticTexts["reader.position"].exists && !loading.exists })
        app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.45)).tap()
        XCTAssertTrue(app.buttons["reader.排版"].waitForExistence(timeout: 10))
        app.buttons["reader.排版"].tap()
        let flow = app.segmentedControls["typography.flowMode"]
        XCTAssertTrue(flow.waitForExistence(timeout: 10))
        XCTAssertTrue(flow.exists && flow.isHittable)
        let originalMode = flow.buttons["翻页"].isSelected ? "翻页" : "滚动"
        flow.buttons["滚动"].tap()
        XCTAssertTrue(flow.buttons["滚动"].isSelected)
        app.buttons["typography.done"].tap()
        app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.45)).tap()
        XCTAssertTrue(waitUntil { !app.buttons["reader.close"].exists })
        capture("正文滚动-上下无渐隐遮罩")
        let start = app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.6, dy: 0.76))
        let end = app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.6, dy: 0.26))
        start.press(forDuration: 0.05, thenDragTo: end)
        XCTAssertTrue(app.staticTexts["reader.position"].exists && !loading.exists)
        capture("正文滚动-滑动后上下文字清晰")
        start.press(forDuration: 0.05, thenDragTo: end)
        capture("正文滚动-再次滑动后无模糊")
        app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.45)).tap()
        XCTAssertTrue(app.buttons["reader.排版"].waitForExistence(timeout: 10))
        app.buttons["reader.排版"].tap()
        XCTAssertTrue(flow.waitForExistence(timeout: 10))
        flow.buttons[originalMode].tap()
        XCTAssertTrue(flow.buttons[originalMode].isSelected)
        app.buttons["typography.done"].tap()
        app.terminate()
    }

    /// Use the isolated scroll fixture with --with-page-tabs on a portrait iPhone.
    func testPersistentPageTabsScrollJumpAndEdit() throws {
        guard UIDevice.current.userInterfaceIdiom == .phone else { throw XCTSkip("Phone rail geometry") }
        continueAfterFailure = false
        let app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.readerscrollcheck")
        app.launchArguments = ["--libzora-disable-restore"]
        app.launch()
        defer { app.terminate() }
        let book = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.' AND label CONTAINS '双向跨章'")).firstMatch
        XCTAssertTrue(book.waitForExistence(timeout: 40))
        book.tap()
        let first = app.staticTexts["第一章"]
        XCTAssertTrue(first.waitForExistence(timeout: 40))
        func tab(_ name: String) -> XCUIElement {
            app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'reader.pageTab.' AND label == %@", name)).firstMatch
        }
        let start = tab("贴01"), end = tab("贴18")
        XCTAssertTrue(start.waitForExistence(timeout: 10))
        let window = app.windows.firstMatch
        let x = start.frame.midX - window.frame.minX
        let origin = window.coordinate(withNormalizedOffset: .zero)
        let position = app.staticTexts["reader.position"]
        XCTAssertTrue(position.waitForExistence(timeout: 10))
        XCTAssertEqual(start.identifier, "reader.pageTab.expand", "Smart mode must open folded")
        let toolbar = app.otherElements["reader.topToolbar"]
        let center = window.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5))
        center.tap()
        XCTAssertTrue(toolbar.waitForExistence(timeout: 5))
        XCTAssertEqual(start.identifier, "reader.pageTab.expand", "Showing the toolbar must not expand the rail")
        center.tap()
        XCTAssertTrue(toolbar.waitForNonExistence(timeout: 5))
        XCTAssertEqual(start.identifier, "reader.pageTab.expand")
        XCTAssertTrue(position.waitForExistence(timeout: 5))
        let initialPosition = position.label
        let targetY = tab("贴05").frame.midY - window.frame.minY
        for inset: CGFloat in [3, 26] {
            let from = origin.withOffset(CGVector(dx: window.frame.width - inset, dy: targetY))
            from.press(forDuration: 0.04, thenDragTo: from.withOffset(CGVector(dx: -165, dy: 0)),
                       withVelocity: .fast, thenHoldForDuration: 0)
            // Inspect the transient title before other XCUI queries use up the 1.5s timeout.
            XCTAssertEqual(start.identifier, "reader.pageTab.jump", "Swiping left reveals the rail without jumping")
            XCTAssertTrue(first.exists && position.exists)
            XCTAssertEqual(position.label, initialPosition, "An edge drag must not turn pages or follow the tab.")
            XCTAssertFalse(app.textFields["reader.pageTab.title"].exists)
            XCTAssertTrue(waitUntil { start.identifier == "reader.pageTab.expand" })
        }
        for _ in 0..<5 where !end.exists || !end.isHittable {
            origin.withOffset(CGVector(dx: x, dy: window.frame.height * 0.76))
                .press(forDuration: 0.05, thenDragTo: origin.withOffset(CGVector(dx: x, dy: window.frame.height * 0.26)))
        }
        XCTAssertTrue(end.exists && end.isHittable)
        XCTAssertTrue(first.exists, "Sliding the rail must not move the reader")
        XCTAssertEqual(end.identifier, "reader.pageTab.expand", "Scrolling must not expand the rail")
        end.tap()
        XCTAssertTrue(waitUntil { end.identifier == "reader.pageTab.jump" })
        XCTAssertTrue(first.exists, "The first tap only reveals the titles")
        XCTAssertEqual(position.label, initialPosition)
        end.tap()
        XCTAssertTrue(app.staticTexts["第二章"].waitForExistence(timeout: 10))
        XCTAssertFalse(app.textFields["reader.pageTab.title"].exists)
        XCTAssertTrue(end.isHittable, "A cross-chapter jump must retain the rail scroll position")
        end.press(forDuration: 0.7)
        let title = app.textFields["reader.pageTab.title"]
        XCTAssertTrue(title.waitForExistence(timeout: 5))
        XCTAssertEqual(title.value as? String, "贴18")
        capture("页边贴-编辑弹层背景满铺")
        app.buttons["reader.pageTab.cancel"].tap()
        XCTAssertTrue(title.waitForNonExistence(timeout: 5))
        XCTAssertTrue(app.staticTexts["第二章"].exists)
        // Gestures which start in the body still belong to the book.
        let beforeTurn = position.label
        window.coordinate(withNormalizedOffset: CGVector(dx: 0.25, dy: 0.5)).press(
            forDuration: 0.04, thenDragTo: window.coordinate(withNormalizedOffset: CGVector(dx: 0.80, dy: 0.5)))
        XCTAssertTrue(waitUntil { position.exists && position.label != beforeTurn })
    }

    /// Only the synthetic short chapters from prepare-reader-scroll-preview.py.
    func testContinuousScrollTracksFingerAndCrossesChaptersBothWays() {
        continueAfterFailure = false
        let app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.readerscrollcheck")
        app.launchArguments = ["--libzora-disable-restore"]
        app.launch()
        let book = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.' AND label CONTAINS '手指位移'")).firstMatch
        XCTAssertTrue(book.waitForExistence(timeout: 40))
        capture("连续滚动-三本真实封面测试书")
        book.tap()
        let position = app.staticTexts["reader.position"]
        XCTAssertTrue(position.waitForExistence(timeout: 40))
        XCTAssertTrue(app.staticTexts["第一章"].waitForExistence(timeout: 15))
        func percent() -> Double {
            let value = position.label.components(separatedBy: "·").last ?? ""
            return Double(value.replacingOccurrences(of: "%", with: "").trimmingCharacters(in: .whitespaces)) ?? -1
        }
        XCTAssertEqual(percent(), 0, "The top of a scrolling book must not start at one-page-chapter 50%")
        let window = app.windows.firstMatch
        let start = window.coordinate(withNormalizedOffset: CGVector(dx: 0.65, dy: 0.7))
        start.press(forDuration: 0.05, thenDragTo: start.withOffset(CGVector(dx: 0, dy: -50)),
                    withVelocity: .slow, thenHoldForDuration: 0.2)
        capture("连续滚动-短拖50点跟手且无上下遮罩")
        let shortProgress = percent()
        XCTAssertGreaterThan(shortProgress, 0, "Even movement within a single page must update the continuous percentage")
        start.press(forDuration: 0.05, thenDragTo: start.withOffset(CGVector(dx: 0, dy: -170)),
                    withVelocity: .slow, thenHoldForDuration: 0.2)
        capture("连续滚动-长拖170点")
        let longProgress = percent()
        XCTAssertGreaterThan(longProgress, shortProgress, "Longer finger displacement must advance the footer percentage")
        // A deliberate press before swiping must still scroll. The previous
        // long-press word selection froze the page and only opened a selection
        // popup on release, which looked like a bounce.
        start.press(forDuration: 0.6, thenDragTo: start.withOffset(CGVector(dx: 0, dy: -120)),
                    withVelocity: .slow, thenHoldForDuration: 0.1)
        capture("连续滚动-长按后上滑仍跟随手指")
        XCTAssertGreaterThan(percent(), longProgress,
                             "A held press followed by an upward swipe must move the text with the finger")
        for _ in 0..<6 {
            if app.staticTexts["第二章"].exists { break }
            start.press(forDuration: 0.05,
                        thenDragTo: window.coordinate(withNormalizedOffset: CGVector(dx: 0.65, dy: 0.22)),
                        withVelocity: .fast, thenHoldForDuration: 0)
            RunLoop.current.run(until: Date().addingTimeInterval(0.4))
        }
        XCTAssertTrue(app.staticTexts["第二章"].waitForExistence(timeout: 15), "Upward finger flicks continuously enter chapter two")
        capture("连续滚动-快滑连续进入第二章")
        let secondChapterProgress = percent()
        XCTAssertGreaterThan(secondChapterProgress, longProgress)
        XCTAssertLessThanOrEqual(secondChapterProgress, 100)
        let reverse = window.coordinate(withNormalizedOffset: CGVector(dx: 0.65, dy: 0.25))
        for _ in 0..<6 {
            if app.staticTexts["第一章"].exists { break }
            reverse.press(forDuration: 0.05,
                          thenDragTo: window.coordinate(withNormalizedOffset: CGVector(dx: 0.65, dy: 0.74)),
                          withVelocity: .fast, thenHoldForDuration: 0)
            RunLoop.current.run(until: Date().addingTimeInterval(0.4))
        }
        XCTAssertTrue(app.staticTexts["第一章"].waitForExistence(timeout: 15), "Downward finger flicks continuously return to chapter one")
        capture("连续滚动-反向快滑连续返回第一章")
        XCTAssertLessThan(percent(), secondChapterProgress, "Reverse scrolling must decrease the same continuous percentage")
        app.terminate()
    }

    /// Uses two 480-paragraph chapters, rather than a short chapter that can
    /// hide the cost of repainting a full native text surface on every frame.
    func testLongChapterScrollKeepsChromeResponsive() {
        continueAfterFailure = false
        let app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.readerscrollcheck")
        app.launchArguments = ["--libzora-disable-restore"]
        app.launch()
        let book = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.' AND label CONTAINS '快滑惯性'")).firstMatch
        XCTAssertTrue(book.waitForExistence(timeout: 40))
        book.tap()
        let position = app.staticTexts["reader.position"]
        let loading = app.descendants(matching: .any)["reader.loading"]
        XCTAssertTrue(waitUntil(timeout: 50) { position.exists && !loading.exists })
        capture("长章节切片缓存-开始滚动")
        let window = app.windows.firstMatch
        let bottom = window.coordinate(withNormalizedOffset: CGVector(dx: 0.65, dy: 0.75))
        let top = window.coordinate(withNormalizedOffset: CGVector(dx: 0.65, dy: 0.25))
        for _ in 0..<5 {
            bottom.press(forDuration: 0.05, thenDragTo: top, withVelocity: .fast, thenHoldForDuration: 0.1)
        }
        capture("长章节切片缓存-连续快速向下阅读")
        for _ in 0..<3 {
            top.press(forDuration: 0.05, thenDragTo: bottom, withVelocity: .fast, thenHoldForDuration: 0.1)
        }
        XCTAssertTrue(position.exists && !loading.exists)
        window.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.45)).tap()
        XCTAssertTrue(app.buttons["reader.close"].waitForExistence(timeout: 10))
        capture("长章节切片缓存-反向快滑后工具栏立即可用")
        app.terminate()
    }

    /// A checkpoint is emitted during the hold, not just after touch release.
    /// Compare these captures with the baseline to verify the word follows 170pt.
    func testHeldDragKeepsTheTouchedTextAtTheFinger() {
        continueAfterFailure = false
        let app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.readerscrollcheck")
        app.launchArguments = ["--libzora-disable-restore"]
        app.launch()
        let book = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.' AND label CONTAINS '快滑惯性'")).firstMatch
        XCTAssertTrue(book.waitForExistence(timeout: 40))
        book.tap()
        XCTAssertTrue(app.staticTexts["reader.position"].waitForExistence(timeout: 40))
        capture("按住跟手-拖动前")
        print("LIBZORA_SCROLL_GEOMETRY viewport_width=\(app.windows.firstMatch.frame.width)")
        let start = app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.65, dy: 0.7))
        DispatchQueue.global().asyncAfter(deadline: .now() + 2.5) {
            print("LIBZORA_VISUAL_CHECKPOINT:按住跟手-上移170点仍未松手")
        }
        start.press(forDuration: 0.05, thenDragTo: start.withOffset(CGVector(dx: 0, dy: -170)),
                    withVelocity: .slow, thenHoldForDuration: 4)
        capture("按住跟手-停住再松手不漂移")
        app.terminate()
    }

    func testEqualDistanceFlicksHaveDistinctSlowMediumFastRunways() {
        continueAfterFailure = false
        let app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.readerscrollcheck")
        app.launchArguments = ["--libzora-disable-restore", "--libzora-test-reader-scroll-metrics"]
        app.launch()
        let book = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.' AND label CONTAINS '快滑惯性'")).firstMatch
        XCTAssertTrue(book.waitForExistence(timeout: 40))
        book.tap()
        let position = app.staticTexts["reader.position"]
        XCTAssertTrue(position.waitForExistence(timeout: 40))
        let window = app.windows.firstMatch
        let middle = window.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.45))
        let start = window.coordinate(withNormalizedOffset: CGVector(dx: 0.65, dy: 0.7))
        var distances: [Double] = []
        for (name, velocity) in [("慢", XCUIGestureVelocity.slow), ("中", XCUIGestureVelocity(rawValue: 500)), ("快", XCUIGestureVelocity.fast)] {
            middle.tap()
            let slider = app.sliders["reader.progress"]
            XCTAssertTrue(slider.waitForExistence(timeout: 10))
            slider.adjust(toNormalizedSliderPosition: 0)
            middle.tap()
            RunLoop.current.run(until: Date().addingTimeInterval(0.3))
            start.press(forDuration: 0.05, thenDragTo: start.withOffset(CGVector(dx: 0, dy: -170)),
                        withVelocity: velocity, thenHoldForDuration: 0)
            RunLoop.current.run(until: Date().addingTimeInterval(1.6))
            let progress = Double(position.value as? String ?? "")
            XCTAssertNotNil(progress, "Exact progress must be provided by the opt-in Debug accessibility value")
            let percent = progress ?? -1
            XCTAssertTrue((0...100).contains(percent), "Bridge progress is already a percentage")
            distances.append(percent)
            let label = String(format: "%.3f", percent)
            capture("惯性区间-等距170点-\(name)滑-\(label)%")
        }
        XCTAssertGreaterThan(distances[1], distances[0], "A medium flick must travel farther than the same slow drag")
        XCTAssertGreaterThan(distances[2], distances[1], "A fast flick must travel farther than the same medium drag")
        app.terminate()
    }

    /// Measures real covered-reader readiness/input handoff across short and long
    /// chapters. Opt-in app logs separately record first-frame and 3D duration.
    func testDifferentBooksOpenWithTheSameThreeDimensionalFlight() {
        continueAfterFailure = false
        let app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.readerscrollcheck")
        app.launchArguments = ["--libzora-disable-restore", "--libzora-test-reader-open-metrics"]
        app.launch()
        for round in 0..<2 {
            for name in ["手指位移", "双向跨章", "快滑惯性"] {
                let book = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.' AND label CONTAINS %@", name)).firstMatch
                XCTAssertTrue(book.waitForExistence(timeout: 40) && book.isHittable)
                let began = Date()
                book.tap()
                let position = app.staticTexts["reader.position"]
                XCTAssertTrue(position.waitForExistence(timeout: 40))
                let middle = app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.45))
                // Readiness alone can precede animation completion. A chrome tap
                // must actually get through the flight's input blocker.
                XCTAssertTrue(waitUntil(timeout: 15) {
                    if app.buttons["reader.close"].exists { return true }
                    middle.tap()
                    return app.buttons["reader.close"].exists
                })
                print("LIBZORA_READER_OPEN_UI round=\(round) book=\(name) interactive_ms=\(Int(Date().timeIntervalSince(began) * 1000))")
                capture("开书首帧-\(round)-\(name)")
                app.buttons["reader.close"].tap()
                XCTAssertTrue(book.waitForExistence(timeout: 15))
            }
        }
        app.terminate()
    }

    /// Uses the same widget URLs in the independent covered-book scroll fixture.
    /// No home-screen rearrangement or changes to the user's library are needed.
    func testWidgetLinksSlideIntoTabsAndReplaceReaders() throws {
        guard #available(iOS 16.4, *) else { throw XCTSkip("URL launch requires iOS 16.4.") }
        continueAfterFailure = false
        let app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.readerscrollcheck")
        app.launchArguments = ["--libzora-disable-restore"]
        app.launch()
        var links: [URL] = []
        for name in ["手指位移", "双向跨章"] {
            let book = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.' AND label CONTAINS %@", name)).firstMatch
            XCTAssertTrue(book.waitForExistence(timeout: 40) && book.isHittable)
            let id = try XCTUnwrap(UUID(uuidString: String(book.identifier.dropFirst("book.".count))))
            links.append(try XCTUnwrap(URL(string: "libzora://read/\(id.uuidString)")))
        }
        let dashboard = try XCTUnwrap(URL(string: "libzora://dashboard"))
        let materials = try XCTUnwrap(URL(string: "libzora://materials"))
        app.terminate()
        app.open(dashboard)
        XCTAssertTrue(app.descendants(matching: .any)["dashboard.content"].waitForExistence(timeout: 40))
        capture("快速左滑-小组件冷启动进入阅读数据")
        app.open(materials)
        let filter = app.segmentedControls["materials.filter"]
        XCTAssertTrue(waitUntil { filter.exists && filter.isHittable })
        capture("快速左滑-小组件热启动进入阅读资料")
        app.open(dashboard)
        app.open(materials)
        app.open(materials)
        XCTAssertTrue(waitUntil { filter.exists && filter.isHittable })
        XCTAssertFalse(app.descendants(matching: .any)["reader.loading"].exists)
        for (index, link) in links.enumerated() {
            app.open(link)
            let position = app.staticTexts["reader.position"]
            let loading = app.descendants(matching: .any)["reader.loading"]
            XCTAssertTrue(waitUntil(timeout: 50) { position.exists && !loading.exists })
            let middle = app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.45))
            middle.tap()
            XCTAssertTrue(app.buttons["reader.close"].waitForExistence(timeout: 10), "The completed slide must release its input overlay")
            XCTAssertTrue(app.staticTexts["脚注回归·\(index == 0 ? "手指位移" : "双向跨章")"].exists,
                          "Each widget link must open its own covered book")
            capture("快速左滑-小组件换书后工具栏可交互-\(index)")
        }
        app.open(materials)
        XCTAssertTrue(waitUntil { filter.exists && filter.isHittable && !app.staticTexts["reader.position"].exists })
        app.tabBars.buttons["书库"].tap()
        XCTAssertTrue(app.buttons["library.display"].waitForExistence(timeout: 10))
        capture("快速左滑-从正文跳资料后仍可切回书库")
        app.terminate()
    }

    private func continueWidgetBooks(_ home: XCUIApplication) -> [XCUIElement] {
        home.buttons.matching(NSPredicate(format: "label CONTAINS '已读'"))
            .allElementsBoundByIndex.filter { $0.isHittable && $0.frame.width < 120 }
            .sorted { $0.frame.minX < $1.frame.minX }
    }

    private func showWidgetPage(_ home: XCUIApplication) {
        XCUIDevice.shared.press(.home)
        XCTAssertTrue(home.wait(for: .runningForeground, timeout: 15))
        XCUIDevice.shared.press(.home)
        for _ in 0..<7 {
            let widget = home.icons.matching(NSPredicate(format: "label IN {'Libzora', 'Libzora Beta'}"))
                .allElementsBoundByIndex.first { $0.frame.width > home.windows.firstMatch.frame.width * 0.7 }
            if let widget, widget.isHittable {
                XCTAssertTrue(waitUntil(timeout: 20) {
                    self.continueWidgetBooks(home).count >= 2
                }, home.debugDescription)
                return
            }
            home.swipeLeft()
        }
        XCTFail("Install the main preview app's medium Continue widget on its own page before selecting this suite: \(home.debugDescription)")
    }

    private func waitUntil(timeout: TimeInterval = 15, _ condition: () -> Bool) -> Bool {
        let end = Date().addingTimeInterval(timeout)
        repeat {
            if condition() { return true }
            RunLoop.current.run(until: Date().addingTimeInterval(0.05))
        } while Date() < end
        return condition()
    }

    private func element(containing text: String, in home: XCUIApplication) -> XCUIElement {
        home.descendants(matching: .any).matching(NSPredicate(format: "label CONTAINS %@", text)).firstMatch
    }

    private func capture(_ name: String) {
        let attachment = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        attachment.name = name
        attachment.lifetime = .keepAlways
        add(attachment)
        print("LIBZORA_VISUAL_CHECKPOINT:\(name)")
        RunLoop.current.run(until: Date().addingTimeInterval(2))
    }
}
