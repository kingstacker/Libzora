import XCTest

/// Actual native pages with memory-only account/provider replies in the isolated
/// Debug preview. No real account, cloud connection or library is mutated.
final class NativeSyncAccountProfileTests: XCTestCase {
    private var app: XCUIApplication!

    private func open(_ mode: String) {
        continueAfterFailure = false
        app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.nativepreview")
        app.launchArguments = ["--libzora-disable-restore", "--libzora-skip-onboarding",
                               "--libzora-test-cloud-sync=\(mode)", "-AppleLanguages", "(zh-Hans)", "-AppleLocale", "zh_CN"]
        app.launch()
        let profile = app.tabBars.buttons["我的"]
        XCTAssertTrue(profile.waitForExistence(timeout: 30))
        profile.tap()
        let entry = app.buttons["profile.sync"]
        XCTAssertTrue(entry.waitForExistence(timeout: 15))
        entry.tap()
        XCTAssertTrue(app.navigationBars["同步"].waitForExistence(timeout: 10))
    }

    override func tearDown() { app?.terminate(); super.tearDown() }

    private func capture(_ name: String) {
        let attachment = XCTAttachment(screenshot: app.screenshot())
        attachment.name = name
        attachment.lifetime = .keepAlways
        add(attachment)
        print("LIBZORA_VISUAL_CHECKPOINT:\(name)")
        Thread.sleep(forTimeInterval: 5)
    }

    func testSignedOutHasLoginEntryWithoutOldAccountError() {
        open("signed-out")
        let message = app.staticTexts["sync.access"]
        XCTAssertTrue(message.waitForExistence(timeout: 10))
        XCTAssertTrue(message.label.contains("本地阅读和备份不受影响"))
        XCTAssertFalse(message.label.contains("原 Libzora"))
        let login = app.buttons["sync.login"]
        XCTAssertTrue(login.waitForExistence(timeout: 10))
        XCTAssertFalse(app.switches["sync.enable"].isEnabled)
        capture("同步-退出账号")
        login.tap()
        XCTAssertTrue(app.buttons["account.submit"].waitForExistence(timeout: 10))
    }

    func testSameAccountShowsManualResumeAndKeepsPreferences() {
        open("paused")
        let enable = app.switches["sync.enable"]
        XCTAssertTrue(enable.waitForExistence(timeout: 10))
        XCTAssertEqual(enable.label, "恢复同步")
        let ready = XCTNSPredicateExpectation(predicate: NSPredicate(format: "enabled == YES"), object: enable)
        XCTAssertEqual(XCTWaiter.wait(for: [ready], timeout: 10), .completed)
        XCTAssertEqual(enable.value as? String, "0")
        XCTAssertFalse(app.buttons["sync.run"].exists)
        capture("同步-同账号手动恢复")
        enable.coordinate(withNormalizedOffset: CGVector(dx: 0.93, dy: 0.5)).tap()
        XCTAssertTrue(app.buttons["sync.run"].waitForExistence(timeout: 10))
        XCTAssertEqual(app.switches["sync.enable"].value as? String, "1")
    }

    func testNewAccountMustConfirmBeforeEnablingAndCanCancel() {
        open("new-account")
        XCTAssertFalse(app.staticTexts["sync.access"].exists)
        let menu = app.buttons["sync.provider"]
        menu.tap()
        app.buttons["iCloud"].tap()
        let retry = app.buttons["sync.icloud.recheck"]
        XCTAssertTrue(retry.waitForExistence(timeout: 10))
        retry.tap()
        let enable = app.switches["sync.enable"]
        let ready = XCTNSPredicateExpectation(predicate: NSPredicate(format: "enabled == YES"), object: enable)
        XCTAssertEqual(XCTWaiter.wait(for: [ready], timeout: 10), .completed)
        XCTAssertTrue(enable.isHittable)
        enable.coordinate(withNormalizedOffset: CGVector(dx: 0.93, dy: 0.5)).tap()
        let prompt = app.alerts["将本机书库同步至当前账号？"]
        XCTAssertTrue(prompt.waitForExistence(timeout: 10))
        XCTAssertTrue(prompt.staticTexts.matching(NSPredicate(format: "label CONTAINS '不会迁移原账号的云端数据'")).firstMatch.exists)
        capture("同步-新账号首次启用确认")
        prompt.buttons["取消"].tap()
        XCTAssertFalse(app.buttons["sync.run"].exists)
        let off = XCTNSPredicateExpectation(predicate: NSPredicate(format: "value == '0'"), object: enable)
        XCTAssertEqual(XCTWaiter.wait(for: [off], timeout: 10), .completed)
        // A canceled managed save reloads the unchanged saved profile. Select
        // the new provider again; it must still require confirmation.
        menu.tap()
        app.buttons["iCloud"].tap()
        let retryReady = XCTNSPredicateExpectation(predicate: NSPredicate(format: "enabled == YES"), object: enable)
        XCTAssertEqual(XCTWaiter.wait(for: [retryReady], timeout: 10), .completed)
        XCTAssertTrue(enable.isHittable)
        enable.coordinate(withNormalizedOffset: CGVector(dx: 0.93, dy: 0.5)).tap()
        XCTAssertTrue(prompt.waitForExistence(timeout: 10))
        prompt.buttons["确认并继续"].tap()
        XCTAssertTrue(app.buttons["sync.run"].waitForExistence(timeout: 10))
    }
}
