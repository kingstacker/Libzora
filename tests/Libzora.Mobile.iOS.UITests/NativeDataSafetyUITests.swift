import XCTest

/// Only the synthetic iossafetycheck bundle is touched; never the user's preview library.
final class NativeDataSafetyUITests: XCTestCase {
    private var app: XCUIApplication!
    private let title = "脚注回归·旧式锚点"

    override func setUpWithError() throws {
        continueAfterFailure = false
        app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.iossafetycheck")
        relaunch()
    }
    override func tearDownWithError() throws { app.terminate() }

    func testAFirstUseLinkWaitsForPersistedAgreement() throws {
        guard #available(iOS 16.4, *) else { throw XCTSkip("URL launch requires iOS 16.4") }
        let id = String(book().identifier.dropFirst("book.".count))
        relaunch(bypass: false, expectLibrary: false)
        XCTAssertTrue(app.buttons["welcome.skip"].waitForExistence(timeout: 20))
        XCTAssertFalse(app.buttons["network.allow"].exists)
        XCTAssertFalse(app.buttons["network.offline"].exists)
        app.open(try XCTUnwrap(URL(string: "libzora://dashboard")))
        XCTAssertTrue(app.buttons["welcome.skip"].isHittable)
        app.open(try XCTUnwrap(URL(string: "libzora://read/\(id)")))
        XCTAssertTrue(app.buttons["welcome.skip"].waitForExistence(timeout: 15))
        XCTAssertFalse(app.descendants(matching: .any)["reader.page"].isHittable)
        capture("首次使用-深链接等待协议同意")
        app.buttons["welcome.skip"].tap()
        let accept = app.buttons["welcome.accept"]
        XCTAssertTrue(accept.waitForExistence(timeout: 10)); XCTAssertFalse(accept.isEnabled)
        app.buttons["welcome.agree.toggle"].tap()
        accept.tap()
        XCTAssertTrue(wait { self.app.descendants(matching: .any)["reader.page"].isHittable })
        closeReader()
    }

    func testRestoreButtonRespondsToOrdinaryTouch() {
        let id = book().identifier
        book().press(forDuration: 0.6)
        app.buttons["book.action.delete"].tap()
        let confirm = app.alerts.buttons["移到回收站"]
        XCTAssertTrue(confirm.waitForExistence(timeout: 10)); confirm.tap()
        XCTAssertTrue(wait { !self.app.buttons[id].exists })
        app.tabBars.buttons["我的"].tap()
        reveal(app.buttons["profile.trash"]); app.buttons["profile.trash"].tap()
        let restore = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'trash.restore.'")).firstMatch
        XCTAssertTrue(restore.waitForExistence(timeout: 15))
        capture("回收站-恢复按钮独立触摸区域")
        restore.tap()
        XCTAssertTrue(app.staticTexts["回收站是空的"].waitForExistence(timeout: 15))
        app.navigationBars.buttons.firstMatch.tap()
        app.tabBars.buttons["书库"].tap()
        XCTAssertTrue(app.buttons[id].waitForExistence(timeout: 15))
    }

    func testFailedReflectionLoadCannotOverwriteAndCanRetry() {
        let text = createReflection()
        relaunch(extra: ["--libzora-test-editor-load-failure"])
        openReflectionEditor()
        let retry = app.buttons["reflection.retry"]
        XCTAssertTrue(retry.waitForExistence(timeout: 15))
        XCTAssertFalse(app.buttons["reflection.save"].isEnabled)
        capture("读后思考-读取失败禁止覆盖")
        retry.tap()
        let editor = app.textViews["reflection.editor"]
        XCTAssertTrue(editor.waitForExistence(timeout: 15))
        XCTAssertTrue((editor.value as? String ?? "").contains(text))
        capture("读后思考-重试恢复原内容")
        app.buttons["reflection.cancel"].tap()
    }

    func testReflectionDeleteRequiresConfirmationAndCancelKeepsEditor() {
        let text = createReflection()
        openReflectionEditor()
        XCTAssertTrue(app.textViews["reflection.editor"].waitForExistence(timeout: 15))
        app.buttons["更多操作"].tap(); app.buttons["删除读后思考"].tap()
        let cancel = app.alerts.buttons["取消"]
        XCTAssertTrue(cancel.waitForExistence(timeout: 10))
        capture("读后思考-删除二次确认")
        cancel.tap()
        XCTAssertTrue(wait { self.app.buttons["reflection.save"].isEnabled })
        XCTAssertTrue((app.textViews["reflection.editor"].value as? String ?? "").contains(text))
        app.buttons["reflection.cancel"].tap()
    }

    func testMaterialsDeleteCancellationAndFailureKeepTheRecord() {
        _ = createReflection()
        relaunch()
        app.tabBars.buttons["资料"].tap()
        app.segmentedControls["materials.filter"].buttons["思考"].tap()
        var entry = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'materials.entry.'")).firstMatch
        XCTAssertTrue(entry.waitForExistence(timeout: 15))
        let id = entry.identifier
        revealDelete(entry)
        let cancel = app.alerts.buttons["取消"]
        XCTAssertTrue(cancel.waitForExistence(timeout: 10)); cancel.tap()
        XCTAssertTrue(wait { self.app.buttons[id].isEnabled })
        relaunch(extra: ["--libzora-test-material-delete-failure"])
        app.tabBars.buttons["资料"].tap()
        app.segmentedControls["materials.filter"].buttons["思考"].tap()
        entry = app.buttons[id]
        XCTAssertTrue(entry.waitForExistence(timeout: 15))
        revealDelete(entry)
        let acknowledge = app.alerts.buttons["好"]
        XCTAssertTrue(acknowledge.waitForExistence(timeout: 10)); acknowledge.tap()
        XCTAssertTrue(wait { self.app.buttons[id].isEnabled })
        capture("阅读资料-删除失败记录仍可操作")
    }

    func testAnnotationDeletesRefreshMaterialsImmediately() {
        book().tap()
        let read = app.buttons["book.read"]
        if read.waitForExistence(timeout: 10) { read.tap() }
        XCTAssertTrue(app.descendants(matching: .any)["reader.page"].waitForExistence(timeout: 40))
        let window = app.windows.firstMatch
        if app.buttons["reader.排版"].exists {
            window.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.45)).tap()
        }
        let highlight = app.buttons["reader.划线"]
        for point in [0.13, 0.18, 0.23, 0.28] where !highlight.exists {
            window.coordinate(withNormalizedOffset: CGVector(dx: 0.3, dy: point)).press(forDuration: 1)
            if !highlight.waitForExistence(timeout: 3) { window.coordinate(withNormalizedOffset: CGVector(dx: 0.9, dy: 0.5)).tap() }
        }
        XCTAssertTrue(highlight.exists, app.debugDescription)
        highlight.tap()
        XCTAssertTrue(wait { !highlight.exists })
        capture("划线已添加")
        closeReader()
        let back = app.buttons["book.back"]
        if back.waitForExistence(timeout: 10) { back.tap() }
        app.tabBars.buttons["资料"].tap()
        app.segmentedControls["materials.filter"].buttons["划线"].tap()
        let entries = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'materials.entry.'"))
        let entry = entries.firstMatch
        XCTAssertTrue(entry.waitForExistence(timeout: 15))
        let id = entry.identifier
        revealDelete(entry)
        let confirm = app.alerts.buttons["删除"]
        XCTAssertTrue(confirm.waitForExistence(timeout: 10)); confirm.tap()
        XCTAssertTrue(wait { !self.app.buttons[id].exists })
        capture("删除划线后资料立即更新")
        XCTAssertTrue(app.staticTexts["还没有划线"].waitForExistence(timeout: 10))
    }

    func testReaderNoteDeleteRefreshesMaterials() {
        book().tap()
        let read = app.buttons["book.read"]
        if read.waitForExistence(timeout: 10) { read.tap() }
        XCTAssertTrue(app.descendants(matching: .any)["reader.page"].waitForExistence(timeout: 40))
        let window = app.windows.firstMatch
        if app.buttons["reader.排版"].exists {
            window.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.45)).tap()
        }
        let notePosition = window.coordinate(withNormalizedOffset: CGVector(dx: 0.30, dy: 0.13))
        notePosition.press(forDuration: 1)
        let noteAction = app.buttons["reader.笔记"]
        XCTAssertTrue(noteAction.waitForExistence(timeout: 10)); noteAction.tap()
        let editor = app.descendants(matching: .any)["reader.note.editor"]
        XCTAssertTrue(editor.waitForExistence(timeout: 10))
        let text = app.descendants(matching: .any)["reader.note.text"]
        text.tap(); text.typeText("test note")
        app.buttons["reader.note.save"].tap()
        XCTAssertTrue(wait { !editor.exists })
        capture("批注已添加")
        notePosition.tap()
        let delete = app.buttons["reader.note.delete"]
        XCTAssertTrue(delete.waitForExistence(timeout: 10), app.debugDescription)
        delete.tap()
        let confirm = app.buttons["reader.note.confirmDelete"]
        XCTAssertTrue(confirm.waitForExistence(timeout: 10))
        confirm.tap()
        XCTAssertTrue(wait { !editor.exists })
        capture("正文批注删除后")
        closeReader()
        let back = app.buttons["book.back"]
        if back.waitForExistence(timeout: 10) { back.tap() }
        app.tabBars.buttons["资料"].tap()
        app.segmentedControls["materials.filter"].buttons["笔记"].tap()
        XCTAssertTrue(app.staticTexts["还没有笔记"].waitForExistence(timeout: 10))
    }

    func testConsecutiveHighlightDeletes() {
        book().tap()
        let read = app.buttons["book.read"]
        if read.waitForExistence(timeout: 10) { read.tap() }
        XCTAssertTrue(app.descendants(matching: .any)["reader.page"].waitForExistence(timeout: 40))
        let window = app.windows.firstMatch
        if app.buttons["reader.排版"].exists {
            window.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.45)).tap()
        }
        for x in [0.30, 0.60] {
            window.coordinate(withNormalizedOffset: CGVector(dx: x, dy: 0.13)).press(forDuration: 1)
            let highlight = app.buttons["reader.划线"]
            XCTAssertTrue(highlight.waitForExistence(timeout: 10)); highlight.tap()
            XCTAssertTrue(wait { !highlight.exists })
        }
        capture("两条划线已添加")
        closeReader()
        let back = app.buttons["book.back"]
        if back.waitForExistence(timeout: 10) { back.tap() }
        app.tabBars.buttons["资料"].tap()
        app.segmentedControls["materials.filter"].buttons["划线"].tap()
        let entries = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'materials.entry.'"))
        XCTAssertTrue(wait { entries.count == 2 })
        for remaining in [1, 0] {
            let entry = entries.firstMatch
            let id = entry.identifier
            revealDelete(entry)
            let confirm = app.alerts.buttons["删除"]
            XCTAssertTrue(confirm.waitForExistence(timeout: 10)); confirm.tap()
            XCTAssertTrue(wait { !self.app.buttons[id].exists && entries.count == remaining })
        }
        capture("连续删除划线后")
        XCTAssertTrue(app.staticTexts["还没有划线"].waitForExistence(timeout: 10))
    }

    func testBookDetailEditsAreOnlyInTheActionsMenu() {
        openDetails()
        let card = app.otherElements["book.reflection.card"]
        reveal(card)
        XCTAssertFalse(app.buttons["book.reflection.card"].exists)
        XCTAssertFalse(app.buttons["book.reflection.edit"].exists)
        XCTAssertFalse(app.buttons["编辑"].exists)
        card.tap()
        XCTAssertFalse(app.textViews["reflection.editor"].waitForExistence(timeout: 1))
        bookActions.tap()
        XCTAssertTrue(app.buttons["book.reflection.edit"].waitForExistence(timeout: 5))
        app.buttons["book.info.edit"].tap()
        XCTAssertTrue(app.navigationBars["编辑书籍"].waitForExistence(timeout: 10))
        app.navigationBars.buttons["取消"].tap()
    }

    func testManualStatusUpdatesBookDetailLabel() {
        openDetails()
        reveal(app.buttons["book.readingStatus"]); app.buttons["book.readingStatus"].tap()
        app.buttons["book.status.2"].tap()
        XCTAssertTrue(wait { self.app.buttons["book.readingStatus"].label == "读完" })
        app.buttons["book.readingStatus"].tap(); app.buttons["book.status.0"].tap()
        XCTAssertTrue(wait { self.app.buttons["book.readingStatus"].label == "待读" })
        bookActions.tap()
        XCTAssertTrue(app.buttons["book.chooseFormat"].waitForExistence(timeout: 5))
        app.buttons["导出原书"].tap()
        let files = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.file.'"))
        XCTAssertTrue(files.firstMatch.waitForExistence(timeout: 15))
        XCTAssertGreaterThanOrEqual(files.count, 2)
        capture("书籍详情-手动阅读状态与原书导出列表")
    }

    func testChooseReadingFormatOpensTheSelectedFile() {
        openDetails()
        for (format, control) in [("PDF", "reader.显示"), ("EPUB", "reader.排版")] {
            bookActions.tap()
            let choose = app.buttons["book.chooseFormat"]
            XCTAssertTrue(choose.waitForExistence(timeout: 5))
            choose.tap()
            let row = app.buttons.matching(NSPredicate(
                format: "identifier BEGINSWITH 'book.readFile.' AND label CONTAINS %@", format)).firstMatch
            XCTAssertTrue(row.waitForExistence(timeout: 15))
            XCTAssertTrue(row.isEnabled)
            XCTAssertFalse(app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.file.'")).firstMatch.exists)
            row.tap()
            XCTAssertTrue(app.staticTexts["reader.position"].waitForExistence(timeout: 40))
            closeReader(expectedControl: control)
            XCTAssertTrue(wait { self.app.buttons["book.read"].isHittable })
        }
        // Wait for close/persistence, not just the start of the closing animation.
        bookActions.tap()
        let choose = app.buttons["book.chooseFormat"]
        XCTAssertTrue(wait { choose.isHittable && choose.isEnabled })
        choose.tap()
        let recent = app.buttons.matching(NSPredicate(
            format: "identifier BEGINSWITH 'book.readFile.' AND label CONTAINS 'EPUB' AND label CONTAINS '最近在读'"))
        XCTAssertTrue(recent.firstMatch.waitForExistence(timeout: 10))
        app.buttons["取消"].tap()
        XCTAssertTrue(wait { self.app.buttons["book.read"].isHittable })
    }

    func testExportBookOpensTheSystemShareSheet() {
        openDetails()
        bookActions.tap()
        let exportAction = app.buttons["导出原书"]
        XCTAssertTrue(exportAction.waitForExistence(timeout: 5))
        exportAction.tap()
        let file = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.file.'")).firstMatch
        XCTAssertTrue(file.waitForExistence(timeout: 15)); file.tap()
        let shared = wait(timeout: 15) {
            ["拷贝", "复制", "存储到“文件”", "存储到文件", "Copy", "Save to Files"].contains {
                self.app.descendants(matching: .any)[$0].exists
            }
        }
        capture("原书导出-系统分享面板")
        XCTAssertTrue(shared, app.debugDescription)
    }

    func testReadingCacheModePersistsAlongsideCacheCleanup() {
        func openStorage() -> XCUIElement {
            app.tabBars.buttons["我的"].tap()
            let entry = app.buttons["profile.storage"]
            reveal(entry)
            entry.tap()
            let clear = app.buttons["storage.clearCache"]
            XCTAssertTrue(clear.waitForExistence(timeout: 15))
            let picker = app.segmentedControls["storage.readerCacheMode"]
            reveal(picker)
            return picker
        }
        let picker = openStorage()
        let modes = ["智能", "低占用", "高性能"]
        let original = modes.first { picker.buttons[$0].isSelected }
        guard let original else { return XCTFail("未选中阅读缓存策略") }
        let target = original == "高性能" ? "低占用" : "高性能"
        picker.buttons[target].tap()
        XCTAssertTrue(wait { picker.buttons[target].isSelected })
        capture("存储占用-阅读缓存策略")
        relaunch()
        let reopened = openStorage()
        XCTAssertTrue(reopened.buttons[target].isSelected)
        reopened.buttons[original].tap()
        XCTAssertTrue(wait { reopened.buttons[original].isSelected })
    }

    func testTxtPreviewSwitchPersists() {
        app.tabBars.buttons["我的"].tap()
        app.buttons["profile.librarySettings"].tap()
        let toggle = app.switches["library.settings.txtPreview"]
        reveal(toggle)
        if toggle.value as? String != "1" { toggle.tap() }
        XCTAssertTrue(wait { toggle.value as? String == "1" })
        capture("书库设置-TXT规则预览开关")
        relaunch()
        app.tabBars.buttons["我的"].tap(); app.buttons["profile.librarySettings"].tap()
        reveal(toggle)
        XCTAssertEqual(toggle.value as? String, "1")
    }

    func testSavingLocksTheEditorAndKeepsSubmittedText() {
        relaunch(extra: ["--libzora-test-slow-reflection-save"])
        openReflectionEditor()
        let editor = app.textViews["reflection.editor"]
        XCTAssertTrue(editor.waitForExistence(timeout: 15))
        let text = "保存保护" + String(UUID().uuidString.prefix(6))
        editor.tap(); editor.typeText(text)
        app.buttons["reflection.save"].tap()
        XCTAssertTrue(wait(timeout: 3) {
            self.app.buttons["reflection.save"].exists && !self.app.buttons["reflection.save"].isEnabled
                && !self.app.keyboards.firstMatch.exists
        })
        capture("读后思考-保存期间锁定输入")
        XCTAssertTrue(wait { !editor.exists })
        openReflectionEditor()
        XCTAssertTrue(editor.waitForExistence(timeout: 15))
        XCTAssertTrue((editor.value as? String ?? "").contains(text))
        app.buttons["reflection.cancel"].tap()
    }

    func testTxtRulesPreviewAndCancellation() throws {
        guard #available(iOS 16.4, *) else { throw XCTSkip("URL launch requires iOS 16.4") }
        app.tabBars.buttons["我的"].tap(); app.buttons["profile.librarySettings"].tap()
        let toggle = app.switches["library.settings.txtPreview"]
        reveal(toggle); if toggle.value as? String != "1" { toggle.tap() }
        XCTAssertTrue(wait { toggle.value as? String == "1" })
        relaunch()
        app.open(try XCTUnwrap(URL(string: "libzora://test-txt-import")))
        XCTAssertTrue(app.navigationBars["TXT 导入"].waitForExistence(timeout: 15))
        XCTAssertTrue(app.staticTexts.matching(NSPredicate(format: "label CONTAINS '2 个目录项'")).firstMatch.waitForExistence(timeout: 15))
        capture("TXT导入-编码规则和真实目录预览")
        app.navigationBars.buttons["取消"].tap()
        XCTAssertTrue(app.staticTexts["TXT确认样例.txt"].waitForExistence(timeout: 15))
        let confirm = app.navigationBars["TXT 导入"].buttons["导入"]
        XCTAssertTrue(wait { confirm.isHittable && confirm.isEnabled })
        confirm.tap()
        let imported = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.' AND label CONTAINS 'TXT确认样例'")).firstMatch
        XCTAssertTrue(imported.waitForExistence(timeout: 20), app.debugDescription)
        XCTAssertFalse(app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.' AND label CONTAINS 'TXT规则样例'")).firstMatch.exists)
    }

    private func relaunch(extra: [String] = [], bypass: Bool = true, expectLibrary: Bool = true) {
        app.terminate()
        app.launchArguments = ["--libzora-disable-restore"] + (bypass ? ["--libzora-skip-onboarding"] : []) + extra
        app.launch()
        if expectLibrary { XCTAssertTrue(app.buttons["library.display"].waitForExistence(timeout: 40)) }
    }
    private func book() -> XCUIElement {
        let result = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.' AND label CONTAINS %@", title)).firstMatch
        reveal(result)
        return result
    }
    // SwiftUI exposes the menu as either a button or a pop-up button depending on iOS.
    private var bookActions: XCUIElement {
        app.descendants(matching: .any)["书籍选项"]
    }
    private func openDetails() {
        if app.buttons["book.read"].exists && app.buttons["book.read"].isHittable { return }
        book().press(forDuration: 0.6)
        let detail = app.buttons["book.action.details"]
        XCTAssertTrue(detail.waitForExistence(timeout: 10)); detail.tap()
        XCTAssertTrue(bookActions.waitForExistence(timeout: 15))
    }
    private func openReflectionEditor() {
        openDetails()
        bookActions.tap()
        let edit = app.buttons["book.reflection.edit"]
        XCTAssertTrue(edit.waitForExistence(timeout: 5))
        edit.tap()
    }
    private func createReflection() -> String {
        openReflectionEditor()
        let editor = app.textViews["reflection.editor"]
        XCTAssertTrue(editor.waitForExistence(timeout: 15))
        let text = "安全回归" + String(UUID().uuidString.prefix(6))
        editor.tap(); editor.typeText(text)
        app.buttons["reflection.save"].tap()
        XCTAssertTrue(wait { !editor.exists })
        return text
    }
    private func revealDelete(_ entry: XCUIElement) {
        entry.coordinate(withNormalizedOffset: CGVector(dx: 0.8, dy: 0.5))
            .press(forDuration: 0.02, thenDragTo: entry.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5)))
        let id = String(entry.identifier.dropFirst("materials.entry.".count))
        let button = app.buttons["materials.delete.\(id)"]
        XCTAssertTrue(button.waitForExistence(timeout: 10)); button.tap()
    }
    private func closeReader(expectedControl: String? = nil) {
        let close = app.buttons["reader.close"]
        for _ in 0..<5 {
            if close.exists && close.isHittable { break }
            app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5)).tap()
            if close.waitForExistence(timeout: 2) && close.isHittable { break }
        }
        XCTAssertTrue(close.isHittable, app.debugDescription)
        if let expectedControl {
            XCTAssertTrue(app.buttons[expectedControl].isHittable, "Expected the selected format's reader controls")
        }
        close.tap()
    }
    private func reveal(_ element: XCUIElement) {
        for _ in 0..<10 {
            if element.exists && element.isHittable { return }
            app.swipeUp()
        }
        XCTAssertTrue(element.exists && element.isHittable, app.debugDescription)
    }
    private func wait(timeout: TimeInterval = 25, _ condition: () -> Bool) -> Bool {
        let deadline = Date().addingTimeInterval(timeout)
        repeat {
            if condition() { return true }
            RunLoop.current.run(until: Date().addingTimeInterval(0.2))
        } while Date() < deadline
        return condition()
    }
    private func capture(_ name: String) {
        let attachment = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        attachment.name = name; attachment.lifetime = .keepAlways; add(attachment)
        print("LIBZORA_VISUAL_CHECKPOINT:\(name)")
        RunLoop.current.run(until: Date().addingTimeInterval(1))
    }
}
