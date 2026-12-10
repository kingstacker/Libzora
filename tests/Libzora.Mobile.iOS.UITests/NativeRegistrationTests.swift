import XCTest

/// Host outboxes are opt-in and read-only. Missing configuration explicitly
/// skips real-server scenarios, not the memory-only registration UI regression.
struct RegistrationTestOutbox {
    let root: URL
    init(region: String) throws {
        guard let path = ProcessInfo.processInfo.environment["LIBZORA_TEST_OUTBOX_" + region],
              FileManager.default.isReadableFile(atPath: path) else {
            throw XCTSkip("Configure a read-only Development outbox path for this region to run real-server registration.")
        }
        root = URL(fileURLWithPath: path, isDirectory: true)
    }
    func snapshot() -> Set<String> {
        Set((try? FileManager.default.contentsOfDirectory(atPath: root.path)) ?? [])
    }
    func newCode(since baseline: Set<String>) -> String? {
        for name in snapshot().subtracting(baseline).sorted() where name.hasSuffix(".json") {
            guard let data = try? Data(contentsOf: root.appendingPathComponent(name)),
                  let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                  let body = (json["body"] ?? json["textBody"]) as? String,
                  let range = body.range(of: "(?<![0-9])[0-9]{8}(?![0-9])", options: .regularExpression) else { continue }
            return String(body[range])
        }
        return nil
    }
}

/// Run against an isolated Debug preview bundle. The opt-in backend is memory
/// only; no outbox, live service, account, session token or entitlement is used.
final class NativeRegistrationTests: XCTestCase {
    private var app: XCUIApplication!
    override func setUp() {
        super.setUp()
        continueAfterFailure = false
        app = XCUIApplication()
        app.launchArguments = ["--libzora-disable-restore", "--libzora-skip-onboarding",
            "--libzora-enable-registration", "--libzora-test-registration"]
        app.launch()
    }
    override func tearDown() { app.terminate(); super.tearDown() }

    func testPendingWrongCodeReturnAndConfirmOnlyThenSignsIn() {
        app.tabBars.buttons["我的"].tap()
        app.buttons["profile.account"].tap()
        let mode = app.segmentedControls["account.mode"]
        XCTAssertTrue(mode.waitForExistence(timeout: 15))
        mode.buttons["注册"].tap()
        fill("reader@example.invalid")
        reveal(app.buttons["account.submit"]); app.buttons["account.submit"].tap()
        let code = app.textFields["account.registration.code"]
        XCTAssertTrue(code.waitForExistence(timeout: 15))
        XCTAssertFalse(app.staticTexts["account.email.verified"].exists)
        XCTAssertFalse(app.buttons["account.registration.resend"].isEnabled)
        code.tap(); code.typeText("00000000"); dismissKeyboard()
        app.buttons["account.registration.confirm"].tap()
        let status = app.staticTexts["account.status"]
        XCTAssertTrue(status.waitForExistence(timeout: 10))
        XCTAssertTrue(wait { status.label.contains("注册验证码不正确") })
        XCTAssertFalse(app.staticTexts["account.email.verified"].exists)
        app.buttons["account.registration.back"].tap()
        XCTAssertTrue(app.textFields["account.emailField"].waitForExistence(timeout: 10))
        let email = app.textFields["account.emailField"]
        XCTAssertEqual(email.value as? String, "reader@example.invalid")
        email.tap(); email.press(forDuration: 1)
        if app.menuItems["全选"].exists { app.menuItems["全选"].tap() }
        else if app.menuItems["Select All"].exists { app.menuItems["Select All"].tap() }
        email.typeText(String(repeating: XCUIKeyboardKey.delete.rawValue, count: 254))
        email.typeText("changed@example.invalid"); dismissKeyboard()
        fillPasswords()
        reveal(app.buttons["account.submit"]); app.buttons["account.submit"].tap()
        XCTAssertTrue(code.waitForExistence(timeout: 15))
        code.tap(); code.typeText("12345678"); dismissKeyboard()
        app.buttons["account.registration.confirm"].tap()
        XCTAssertTrue(app.staticTexts["account.email.verified"].waitForExistence(timeout: 15))
        XCTAssertFalse(app.textFields["account.registration.code"].exists)
    }

    private func fill(_ email: String) {
        let field = app.textFields["account.emailField"]
        field.tap(); field.typeText(email); dismissKeyboard()
        let user = app.textFields["account.usernameField"]
        user.tap(); user.typeText("registration_test"); dismissKeyboard()
        fillPasswords()
    }
    private func fillPasswords() {
        for id in ["account.password", "account.confirmation"] {
            let field = app.secureTextFields[id]; reveal(field); field.tap()
            field.typeText("fictional-ui-password"); dismissKeyboard()
        }
    }
    private func dismissKeyboard() {
        if app.buttons["完成"].exists { app.buttons["完成"].tap() }
        else if app.buttons["Done"].exists { app.buttons["Done"].tap() }
    }
    private func reveal(_ element: XCUIElement) {
        for _ in 0..<6 { if element.isHittable { return }; app.swipeUp() }
    }
    private func wait(_ predicate: @escaping () -> Bool) -> Bool {
        let expectation = XCTNSPredicateExpectation(predicate: NSPredicate { _, _ in predicate() }, object: nil)
        return XCTWaiter.wait(for: [expectation], timeout: 10) == .completed
    }
}

/// Local iCloud prerequisite presentation only; no real cloud or settings writes.
final class NativeICloudReadinessTests: XCTestCase {
    func testReadinessBlocksSyncRechecksAndPreservesUnsavedFields() {
        continueAfterFailure = false
        let app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.nativepreview")
        app.launchArguments = ["--libzora-disable-restore", "--libzora-skip-onboarding", "--libzora-test-icloud-readiness"]
        app.launch()
        defer { app.terminate() }
        app.tabBars.buttons["我的"].tap()
        app.buttons["profile.sync"].tap()
        let info = app.descendants(matching: .any).matching(identifier: "sync.icloud.info").firstMatch
        XCTAssertTrue(info.waitForExistence(timeout: 15))
        XCTAssertTrue(wait { app.staticTexts["未登录 iCloud"].exists }, app.debugDescription)
        XCTAssertTrue(app.staticTexts["请在系统设置中登录 Apple 账户并开启 iCloud 云盘。"].exists)
        print("LIBZORA_VISUAL_CHECKPOINT:iCloud-未登录-同步受限")
        let test = app.buttons["sync.test"]
        reveal(test, in: app)
        XCTAssertFalse(test.isEnabled)
        let sync = app.buttons["sync.run"]
        reveal(sync, in: app)
        XCTAssertFalse(sync.isEnabled)
        XCTAssertTrue(app.buttons["sync.save"].isEnabled)
        let prefix = app.textFields["sync.prefix"]
        for _ in 0..<5 { if prefix.isHittable { break }; app.swipeDown() }
        prefix.tap(); prefix.press(forDuration: 1)
        if app.menuItems["全选"].exists { app.menuItems["全选"].tap() }
        else if app.menuItems["Select All"].exists { app.menuItems["Select All"].tap() }
        prefix.typeText(String(repeating: XCUIKeyboardKey.delete.rawValue, count: 32))
        prefix.typeText("unsaved-prefix")
        if app.buttons["完成"].exists { app.buttons["完成"].tap() }
        let recheck = app.buttons["sync.icloud.recheck"]
        for _ in 0..<5 { if recheck.isHittable { break }; app.swipeDown() }
        recheck.tap()
        XCTAssertTrue(wait { app.staticTexts["iCloud 已就绪"].exists }, app.debugDescription)
        XCTAssertEqual(prefix.value as? String, "unsaved-prefix")
        XCTAssertTrue(app.staticTexts["iCloud 同步使用系统 Apple 账户，无需登录 Libzora 账号。"].exists)
        print("LIBZORA_VISUAL_CHECKPOINT:iCloud-已就绪-无需Libzora登录")
        reveal(sync, in: app)
        XCTAssertTrue(sync.isEnabled)
        for _ in 0..<5 { if recheck.isHittable { break }; app.swipeDown() }
        recheck.tap()
        XCTAssertTrue(wait { app.staticTexts["iCloud 暂不可用"].exists }, app.debugDescription)
        XCTAssertEqual(prefix.value as? String, "unsaved-prefix")
        print("LIBZORA_VISUAL_CHECKPOINT:iCloud-不可用-检查系统权限")
        reveal(sync, in: app)
        XCTAssertFalse(sync.isEnabled)
        XCTAssertTrue(app.buttons["sync.save"].isEnabled)
    }

    private func reveal(_ element: XCUIElement, in app: XCUIApplication) {
        for _ in 0..<6 { if element.isHittable { return }; app.swipeUp() }
    }
    private func wait(_ condition: @escaping () -> Bool) -> Bool {
        let expectation = XCTNSPredicateExpectation(predicate: NSPredicate { _, _ in condition() }, object: nil)
        return XCTWaiter.wait(for: [expectation], timeout: 15) == .completed
    }
}

/// All account changes run against a memory-only fixture in the isolated preview bundle.
final class NativeAccountSecurityTests: XCTestCase {
    private var app: XCUIApplication!
    override func setUp() {
        super.setUp()
        continueAfterFailure = false
        app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.nativepreview")
        app.launchArguments = ["--libzora-disable-restore", "--libzora-skip-onboarding", "--libzora-test-account-security"]
        app.launch()
    }
    override func tearDown() { app.terminate(); super.tearDown() }

    func testSecuritySheetsRejectSwipeDismissDuringSubmittedMutations() {
        app.tabBars.buttons["我的"].tap()
        app.buttons["profile.account"].tap()
        let password = app.buttons["account.password.open"]
        XCTAssertTrue(password.waitForExistence(timeout: 15))
        print("LIBZORA_VISUAL_CHECKPOINT:账号安全-Apple无密码账号")
        password.tap()
        fillSecure("account.password.new", "fictional-ui-password")
        fillSecure("account.password.confirm", "fictional-ui-password")
        let savePassword = app.buttons["account.password.save"]
        reveal(savePassword)
        XCTAssertTrue(savePassword.isEnabled)
        print("LIBZORA_VISUAL_CHECKPOINT:账号安全-设置登录密码")
        savePassword.tap()
        XCTAssertFalse(savePassword.isEnabled)
        dragSheetDown()
        XCTAssertTrue(app.secureTextFields["account.password.new"].exists)
        XCTAssertTrue(password.waitForExistence(timeout: 15))
        XCTAssertTrue(wait { password.label.contains("修改登录密码") })

        app.buttons["account.profile.open"].tap()
        let username = app.textFields["account.profile.username"]
        XCTAssertTrue(username.waitForExistence(timeout: 10))
        username.tap()
        username.press(forDuration: 1)
        if app.menuItems["全选"].exists { app.menuItems["全选"].tap() }
        else if app.menuItems["Select All"].exists { app.menuItems["Select All"].tap() }
        username.typeText(String(repeating: XCUIKeyboardKey.delete.rawValue, count: 32))
        username.typeText("security_updated")
        XCTAssertEqual(username.value as? String, "security_updated")
        dismissKeyboard()
        fillSecure("account.profile.password", "fictional-ui-password")
        let saveProfile = app.buttons["account.profile.save"]
        reveal(saveProfile)
        saveProfile.tap()
        dragSheetDown()
        XCTAssertTrue(app.textFields["account.profile.username"].exists)
        let profile = app.buttons["account.profile.open"]
        XCTAssertTrue(profile.waitForExistence(timeout: 15))
        XCTAssertTrue(wait { profile.label.contains("security_updated") })
        print("LIBZORA_VISUAL_CHECKPOINT:账号安全-资料更新后")

        let close = app.buttons["account.close.open"]
        reveal(close); close.tap()
        fillSecure("account.close.password", "fictional-ui-password")
        let confirmation = app.textFields["account.close.confirmation"]
        confirmation.tap(); confirmation.typeText("注销账号"); dismissKeyboard()
        let confirm = app.buttons["account.close.confirm"]
        reveal(confirm)
        XCTAssertTrue(confirm.isEnabled)
        print("LIBZORA_VISUAL_CHECKPOINT:账号安全-注销二次确认")
        confirm.tap()
        dragSheetDown()
        XCTAssertTrue(app.textFields["account.close.confirmation"].exists)
        XCTAssertTrue(app.segmentedControls["account.mode"].waitForExistence(timeout: 15))
    }

    private func fillSecure(_ id: String, _ value: String) {
        let field = app.secureTextFields[id]
        XCTAssertTrue(field.waitForExistence(timeout: 10))
        reveal(field); field.tap(); field.typeText(value); dismissKeyboard()
    }
    private func dismissKeyboard() {
        if app.buttons["完成"].exists { app.buttons["完成"].tap() }
        else if app.buttons["Done"].exists { app.buttons["Done"].tap() }
    }
    private func reveal(_ element: XCUIElement) {
        for _ in 0..<6 { if element.isHittable { return }; app.swipeUp() }
    }
    private func dragSheetDown() {
        app.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.12)).press(forDuration: 0.05,
            thenDragTo: app.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.85)))
    }
    private func wait(_ predicate: @escaping () -> Bool) -> Bool {
        let expectation = XCTNSPredicateExpectation(predicate: NSPredicate { _, _ in predicate() }, object: nil)
        return XCTWaiter.wait(for: [expectation], timeout: 15) == .completed
    }
}
