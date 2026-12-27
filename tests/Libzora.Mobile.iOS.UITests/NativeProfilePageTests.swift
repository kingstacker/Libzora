import XCTest

/// Profile-only checks use the existing preview library, never submit account
/// or sync actions, and restore the appearance preferences they temporarily use.
final class NativeProfilePageTests: XCTestCase {
    private var app: XCUIApplication!

    override func setUpWithError() throws {
        continueAfterFailure = false
        app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.nativepreview")
        app.launchArguments = ["--libzora-disable-restore"]
        if name.contains("testGuestCompanionRenameRoundTrip") {
            app.launchArguments += ["--libzora-skip-onboarding", "-AppleLanguages", "(zh-Hans)",
                                    "-libzora.network.choice.v1", "offline"]
        }
        if name.contains("testDiagnosticPreviewCancelAndClear") {
            app.launchArguments += ["--libzora-test-diagnostic-failure"]
        }
        if name.contains("testProfileFlatGroupsAcrossThemes") {
            app.launchArguments += ["--native-member-entitlement-fixture=lifetime"]
        }
        app.launch()
        XCTAssertTrue(app.tabBars.buttons["我的"].waitForExistence(timeout: 30))
    }

    // Use only the isolated preview app. Never select a destination on the share sheet.
    func testDiagnosticPreviewCancelAndClear() {
        openProfile()
        let feedback = app.buttons["profile.feedback"]
        for _ in 0..<6 {
            if feedback.exists && feedback.isHittable { break }
            app.swipeUp()
        }
        feedback.tap()
        let review = app.buttons["feedback.diagnostics"]
        XCTAssertTrue(review.waitForExistence(timeout: 10))
        capture("反馈-本机诊断")
        review.tap()
        let preview = app.staticTexts["diagnostics.preview"]
        XCTAssertTrue(preview.waitForExistence(timeout: 10))
        XCTAssertTrue(preview.label.hasPrefix("Libzora iOS | build "))
        XCTAssertTrue(preview.label.contains("Library  Timeout  AtLeast10s"))
        XCTAssertFalse(preview.label.contains("fixture-not-for-export"))
        capture("反馈-日志预览")
        let share = app.buttons["diagnostics.share"]
        XCTAssertTrue(share.isEnabled)
        share.tap()
        let copy = app.descendants(matching: .any).matching(NSPredicate(
            format: "label IN %@", ["拷贝", "复制", "Copy"])).firstMatch
        XCTAssertTrue(copy.waitForExistence(timeout: 15))
        capture("反馈-系统分享")
        let close = app.buttons.matching(NSPredicate(format: "label IN %@", ["关闭", "Close", "取消", "Cancel"])).firstMatch
        if close.exists { close.tap() } else { app.swipeDown() }
        XCTAssertTrue(copy.waitForNonExistence(timeout: 10))
        XCTAssertTrue(preview.exists)
        app.navigationBars["诊断日志"].buttons.firstMatch.tap()
        let clear = app.buttons["feedback.clearDiagnostics"]
        XCTAssertTrue(clear.waitForExistence(timeout: 5))
        clear.tap()
        app.alerts.firstMatch.buttons["取消"].tap()
        clear.tap()
        app.alerts.firstMatch.buttons["清空日志"].tap()
        let cleared = app.staticTexts["feedback.toast.message"]
        XCTAssertTrue(cleared.waitForExistence(timeout: 5))
        XCTAssertEqual(cleared.label, "日志已清空")
        review.tap()
        XCTAssertTrue(app.staticTexts["diagnostics.empty"].waitForExistence(timeout: 5))
        XCTAssertFalse(share.isEnabled)
    }

    func testProfileFlatGroupsAcrossThemes() {
        openProfile()
        let theme = app.buttons["profile.theme"]
        XCTAssertTrue(theme.waitForExistence(timeout: 10))
        guard let originalTheme = theme.value as? String else {
            XCTFail("The current theme must be known before changing preferences.")
            return
        }
        let originalColorful = colorfulMode()
        defer {
            setColorfulMode(originalColorful)
            selectTheme(originalTheme)
            capture("我的-轻列表-恢复原有外观")
        }

        for (mode, colorful, checkpoint) in [
            ("浅色", false, "我的-轻列表-浅色"),
            ("浅色", true, "我的-轻列表-浅色炫彩"),
            ("深色", true, "我的-轻列表-深色炫彩"),
            ("深色", false, "我的-轻列表-深色")
        ] {
            setColorfulMode(colorful)
            selectTheme(mode)
            assertAlignedRows()
            capture(checkpoint)
        }

        // Navigation still belongs to the whole row, not just its trailing arrow.
        app.buttons["profile.account"].tap()
        XCTAssertTrue(app.navigationBars["用户账号"].waitForExistence(timeout: 10))
        app.navigationBars["用户账号"].buttons.firstMatch.tap()
        XCTAssertTrue(app.staticTexts["page.profile"].waitForExistence(timeout: 10))

        let about = app.buttons["profile.about"]
        for _ in 0..<6 {
            if about.exists && about.isHittable { break }
            app.swipeUp()
        }
        XCTAssertTrue(about.exists && about.isHittable)
        XCTAssertTrue(app.buttons["profile.feedback"].exists)
        capture("我的-轻列表-支持与关于")
        about.tap()
        XCTAssertTrue(app.navigationBars["关于"].waitForExistence(timeout: 10))
        app.navigationBars["关于"].buttons.firstMatch.tap()
        openProfile()
    }

    /// Run against a clean, network-disabled simulator; edits only its guest tree.
    func testGuestCompanionRenameRoundTrip() {
        openProfile()
        let row = app.buttons["profile.companion"]
        for _ in 0..<6 {
            if row.isHittable { break }
            app.swipeUp()
        }
        row.tap()
        let rename = app.buttons["profile.companion.rename"]
        XCTAssertTrue(rename.waitForExistence(timeout: 10))
        rename.tap()
        let editor = app.alerts.textFields.firstMatch
        XCTAssertTrue(editor.waitForExistence(timeout: 5))
        editor.tap()
        editor.typeText("Sprout")
        app.alerts.buttons["保存"].tap()
        let tree = app.buttons["profile.companion.option.tree"]
        XCTAssertEqual(tree.label, "Sprout")
        rename.tap()
        app.alerts.buttons["恢复默认"].tap()
        XCTAssertEqual(tree.label, "小树苗")
    }

    /// Check authorization and persisted companion selection through the real picker.
    func testAllEightCompanionsGateSelectionAndKeepPreviousChoice() {
        app.terminate()
        let ids = ["tree", "plum", "orchid", "bamboo", "chrysanthemum", "cat", "dog", "fox"]
        let names = ["小树苗", "梅", "兰", "竹", "菊", "小猫", "小狗", "小狐狸"]
        let paid = "--native-member-entitlement-fixture=lifetime"
        app.launchArguments = ["--libzora-disable-restore", "-libzora.network.choice.v1", "offline"]
        app.launch()
        func reveal(_ element: XCUIElement) {
            // Disabled rows are valid accessibility targets and can report
            // not hittable, so use visible position for the free-state case.
            for _ in 0..<5 {
                if element.exists, element.frame.midY >= 105, element.frame.midY <= app.frame.maxY - 120 { break }
                app.swipeUp()
            }
            XCTAssertTrue(element.waitForExistence(timeout: 8))
        }
        func openPicker() {
            openProfile()
            let button = app.buttons["profile.companion"]
            reveal(button)
            button.tap()
            XCTAssertTrue(app.descendants(matching: .any)["profile.companion.preview"].firstMatch.waitForExistence(timeout: 8))
        }
        openPicker()
        for (id, title) in zip(ids, names) {
            let option = app.buttons["profile.companion.option." + id]
            reveal(option)
            XCTAssertEqual(option.label, title)
            XCTAssertEqual(option.isEnabled, id == "tree")
        }
        capture("阅读伙伴-免费小树与七款锁定")

        app.terminate()
        app.launchArguments.append(paid)
        app.launch()
        openPicker()
        for (id, _) in zip(ids, names) {
            let option = app.buttons["profile.companion.option." + id]
            reveal(option)
            XCTAssertTrue(option.isEnabled)
            option.tap()
            XCTAssertTrue(option.isSelected)
        }
        capture("阅读伙伴-会员选择小狐狸")
        app.swipeDown()
        capture("阅读伙伴-小狐狸成长预览")

        app.terminate()
        app.launchArguments.removeAll { $0 == paid }
        app.launch()
        openPicker()
        let tree = app.buttons["profile.companion.option.tree"]
        reveal(tree)
        XCTAssertTrue(tree.isSelected)
        app.terminate()
        app.launchArguments.append(paid)
        app.launch()
        openPicker()
        let fox = app.buttons["profile.companion.option.fox"]
        reveal(fox)
        XCTAssertTrue(fox.isSelected)
        for _ in 0..<4 where !tree.isHittable { app.swipeDown() }
        tree.tap()
    }

    /// Capture actual iOS picker portraits under both appearance themes.
    func testWidgetCompanionPortraitsAcrossThemes() throws {
        openProfile()
        let row = app.buttons["profile.companion"]
        guard row.waitForExistence(timeout: 5) else {
            throw XCTSkip("Requires the widget extension on iOS 17 or later.")
        }
        let original = try XCTUnwrap(app.buttons["profile.theme"].value as? String)
        defer { selectTheme(original) }

        for mode in ["浅色", "深色"] {
            selectTheme(mode)
            if !row.isHittable { app.swipeUp() }
            XCTAssertEqual(row.label, "小组件")
            row.tap()
            let bar = app.navigationBars["阅读伙伴"]
            XCTAssertTrue(bar.waitForExistence(timeout: 10))
            let tree = app.buttons["profile.companion.option.tree"]
            XCTAssertEqual(tree.label, "小树苗")
            for pet in ["plum", "orchid"] {
                let option = app.buttons["profile.companion.option.\(pet)"]
                XCTAssertTrue(option.isHittable)
                XCTAssertEqual(tree.frame.height, option.frame.height, accuracy: 1)
            }
            capture("阅读伙伴-\(mode)")
            bar.buttons.firstMatch.tap()
            openProfile()
        }
    }

    /// The About page must offer the user agreement and privacy policy and keep
    /// both reachable without any network or account state.
    func testAboutPageOpensLegalDocumentsInApp() {
        openProfile()
        let about = app.buttons["profile.about"]
        for _ in 0..<6 {
            if about.exists && about.isHittable { break }
            app.swipeUp()
        }
        XCTAssertTrue(about.exists && about.isHittable)
        about.tap()
        XCTAssertTrue(app.navigationBars["关于"].waitForExistence(timeout: 10))
        for (id, title, firstHeading, lastHeading) in [
            ("terms", "用户协议", "一、协议的接受", "十三、联系我们"),
            ("privacy", "隐私政策", "一、适用范围", "十二、联系我们")
        ] {
            let row = app.buttons["profile.about.\(id)"]
            XCTAssertTrue(row.waitForExistence(timeout: 5))
            row.tap()
            let bar = app.navigationBars[title]
            XCTAssertTrue(bar.waitForExistence(timeout: 5))
            XCTAssertTrue(app.staticTexts[firstHeading].waitForExistence(timeout: 10))
            XCTAssertFalse(app.links["在浏览器中打开"].exists)
            capture(title)
            let lastSection = app.staticTexts[lastHeading]
            let document = app.scrollViews.firstMatch
            for _ in 0..<16 {
                if lastSection.isHittable { break }
                document.swipeUp()
            }
            XCTAssertTrue(lastSection.isHittable)
            bar.buttons.firstMatch.tap()
            XCTAssertTrue(app.navigationBars["关于"].waitForExistence(timeout: 5))
        }
    }

    private func assertAlignedRows() {
        let title = app.staticTexts["page.profile"]
        XCTAssertTrue(title.exists && title.isHittable)
        for identifier in ["profile.account", "profile.sync", "profile.librarySettings",
                           "profile.dictionary", "profile.ai", "profile.kindle"] {
            let row = app.buttons[identifier]
            XCTAssertTrue(row.exists && row.isHittable, "Missing profile destination: \(identifier)")
            XCTAssertEqual(row.frame.minX, title.frame.minX, accuracy: 2,
                           "Rows should align with the page title instead of sitting inside an inset card.")
            XCTAssertGreaterThanOrEqual(row.frame.height, 44)
        }
        XCTAssertTrue(app.buttons["profile.theme"].isHittable)
    }

    private func openProfile() {
        app.tabBars.buttons["我的"].tap()
        let title = app.staticTexts["page.profile"]
        XCTAssertTrue(title.waitForExistence(timeout: 15))
        for _ in 0..<6 {
            if title.isHittable { break }
            app.swipeDown()
        }
        XCTAssertTrue(title.isHittable)
    }

    private func colorfulMode() -> Bool {
        openProfile()
        app.buttons["profile.librarySettings"].tap()
        let setting = app.switches["library.settings.colorful"]
        XCTAssertTrue(setting.waitForExistence(timeout: 10))
        let enabled = setting.value as? String == "1"
        app.navigationBars["书库设置"].buttons.firstMatch.tap()
        XCTAssertTrue(app.buttons["profile.theme"].waitForExistence(timeout: 10))
        return enabled
    }

    private func setColorfulMode(_ enabled: Bool) {
        openProfile()
        app.buttons["profile.librarySettings"].tap()
        let setting = app.switches["library.settings.colorful"]
        XCTAssertTrue(setting.waitForExistence(timeout: 10))
        if (setting.value as? String == "1") != enabled { setting.tap() }
        XCTAssertTrue(waitUntil { (setting.value as? String == "1") == enabled })
        app.navigationBars["书库设置"].buttons.firstMatch.tap()
        XCTAssertTrue(app.buttons["profile.theme"].waitForExistence(timeout: 10))
    }

    private func selectTheme(_ label: String) {
        let theme = app.buttons["profile.theme"]
        XCTAssertTrue(theme.waitForExistence(timeout: 10))
        if theme.value as? String == label { return }
        theme.tap()
        let option = app.buttons[label]
        XCTAssertTrue(option.waitForExistence(timeout: 5))
        option.tap()
        let choices = app.navigationBars["外观"]
        if choices.exists { choices.buttons.firstMatch.tap() }
        XCTAssertTrue(waitUntil { theme.exists && theme.value as? String == label })
    }

    private func waitUntil(_ condition: @escaping () -> Bool) -> Bool {
        let expectation = XCTNSPredicateExpectation(predicate: NSPredicate { _, _ in condition() }, object: nil)
        return XCTWaiter.wait(for: [expectation], timeout: 10) == .completed
    }

    private func capture(_ name: String) {
        print("LIBZORA_VISUAL_CHECKPOINT: \(name)")
        RunLoop.current.run(until: Date().addingTimeInterval(2))
    }
}
