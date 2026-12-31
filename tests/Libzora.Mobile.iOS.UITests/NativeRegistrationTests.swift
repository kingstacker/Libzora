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
        app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.nativepreview")
        // Exercise the actual account entry on an empty, isolated preview.
        // Skipping the welcome UI alone does not make online features available.
        app.launchArguments = ["--libzora-disable-restore", "--libzora-test-registration"]
        app.launch()
        let profile = app.tabBars.buttons["我的"]
        let skip = app.buttons["welcome.skip"]
        XCTAssertTrue(wait { profile.exists || skip.exists })
        if skip.exists {
            skip.tap()
            let agree = app.buttons["welcome.agree.toggle"]
            XCTAssertTrue(agree.waitForExistence(timeout: 10))
            agree.tap()
            app.buttons["welcome.accept"].tap()
            XCTAssertTrue(profile.waitForExistence(timeout: 15))
        }
    }
    override func tearDown() { app.terminate(); super.tearDown() }

    func testAccountRowFocusAndKeyboardRouting() {
        app.tabBars.buttons["我的"].tap()
        app.buttons["profile.account"].tap()
        let modes = app.segmentedControls["account.mode"]
        XCTAssertTrue(modes.waitForExistence(timeout: 15))
        let user = app.textFields["account.usernameField"]
        let email = app.textFields["account.emailField"]
        let code = app.textFields["account.registration.code"]
        let password = app.secureTextFields["account.password"]
        let confirmation = app.secureTextFields["account.confirmation"]
        let keyboard = app.keyboards.firstMatch

        // Hit the leading icon, not the narrow native text rectangle.
        func icon(_ field: XCUIElement) -> XCUICoordinate {
            field.coordinate(withNormalizedOffset: CGVector(dx: 0, dy: 0.5))
                .withOffset(CGVector(dx: -23, dy: 0))
        }
        icon(user).tap()
        assertDefaultKeyboard()
        user.typeText("a_b.c-d\n")
        password.typeText("p\n")
        XCTAssertTrue(wait { !keyboard.exists })
        XCTAssertFalse(app.staticTexts["account.status"].exists)

        modes.buttons["注册"].tap()
        icon(user).tap()
        assertDefaultKeyboard()
        user.typeText("\n")
        assertDefaultKeyboard()
        email.typeText("x@example.invalid\n")
        typeNewPassword("a\n", into: password)
        typeNewPassword("b\n", into: confirmation)
        XCTAssertTrue(wait { !keyboard.exists })
        XCTAssertFalse(app.buttons["account.registration.confirm"].exists)
        XCTAssertFalse(app.staticTexts["account.status"].exists)

        // No idle waits or explicit dismissal between taps. A stale focus
        // callback must not move the next keystroke away from the last row.
        let emailIcon = icon(email), codeIcon = icon(code)
        emailIcon.tap(); codeIcon.tap(); emailIcon.tap(); codeIcon.tap()
        assertDefaultKeyboard()
        code.typeText("37")
        XCTAssertEqual(code.value as? String, "37")
        XCTAssertEqual(email.value as? String, "x@example.invalid")
        dismissKeyboard()
        XCTAssertTrue(wait { !keyboard.exists })

        icon(password).tap()
        let eye = app.buttons.matching(NSPredicate(format: "label == %@", "显示密码")).firstMatch
        eye.tap()
        let visible = app.textFields["account.password"]
        XCTAssertTrue(visible.waitForExistence(timeout: 5))
        XCTAssertEqual(visible.value as? String, "a")
        visible.typeText("b")
        XCTAssertEqual(visible.value as? String, "ab")
        app.buttons["隐藏密码"].tap()
        password.typeText("c")
        modes.buttons["登录"].tap()
        XCTAssertTrue(wait { !keyboard.exists })
        XCTAssertFalse(code.exists)
        XCTAssertFalse(confirmation.exists)
        XCTAssertFalse(app.textFields["account.password"].exists)
    }

    func testPasswordResetKeepsPreferredKeyboardThroughCodeEntry() {
        app.tabBars.buttons["我的"].tap()
        app.buttons["profile.account"].tap()
        let user = app.textFields["account.usernameField"]
        XCTAssertTrue(user.waitForExistence(timeout: 15))
        user.tap(); user.typeText("test_reader"); dismissKeyboard()
        app.buttons["account.forgot"].tap()
        let code = app.textFields["account.reset.code"]
        XCTAssertTrue(code.waitForExistence(timeout: 10))
        user.tap()
        assertDefaultKeyboard()
        user.typeText("\n")
        assertDefaultKeyboard()
        code.typeText("37\n")
        XCTAssertEqual(code.value as? String, "37")
        typeNewPassword("a\n", into: app.secureTextFields["account.reset.password"])
        let confirmation = app.secureTextFields["account.reset.confirmation"]
        typeNewPassword("a\n", into: confirmation)
        XCTAssertTrue(wait { !self.app.keyboards.firstMatch.exists })
        confirmation.tap()
        // Refocusing alone must not expose or replace the confirmation.
        typeNewPassword("\n", into: confirmation)
        XCTAssertTrue(wait { !self.app.keyboards.firstMatch.exists })
        let eye = app.buttons.matching(NSPredicate(format: "label == %@", "显示密码")).element(boundBy: 1)
        eye.tap()
        let visible = app.textFields["account.reset.confirmation"]
        XCTAssertTrue(visible.waitForExistence(timeout: 5))
        XCTAssertEqual(visible.value as? String, "a")
        app.buttons["隐藏密码"].tap()
        XCTAssertTrue(confirmation.waitForExistence(timeout: 5))
        XCTAssertTrue(app.buttons["account.reset.submit"].exists)
    }

    private func assertDefaultKeyboard() {
        let keyboard = app.keyboards.firstMatch
        XCTAssertTrue(keyboard.waitForExistence(timeout: 5))
        // Compare against the regular keyboard on this test iPhone, not the
        // dedicated email layout (an @ key) or an OTP number pad (no space).
        XCTAssertFalse(keyboard.keys["@"].exists)
        XCTAssertTrue(keyboard.keys[" "].exists)
    }

    func testRegistrationFieldOrderAndExplicitContinuation() {
        app.tabBars.buttons["我的"].tap()
        let account = app.buttons["profile.account"]
        account.tap()
        let tab = app.segmentedControls["account.mode"].buttons["注册"]
        XCTAssertTrue(tab.waitForExistence(timeout: 15))
        assertNoRegionPicker()
        tab.tap()
        let user = app.textFields["account.usernameField"]
        let email = app.textFields["account.emailField"]
        let confirmation = app.secureTextFields["account.confirmation"]
        let code = app.textFields["account.registration.code"]
        XCTAssertTrue(email.waitForExistence(timeout: 5))
        assertNoRegionPicker()
        XCTAssertLessThan(user.frame.midY, email.frame.midY)
        XCTAssertLessThan(email.frame.midY, confirmation.frame.midY)
        XCTAssertLessThan(confirmation.frame.midY, code.frame.midY)
        XCTAssertFalse(app.buttons["account.registration.resume"].exists)
        XCTAssertFalse(app.buttons["邮箱验证"].exists)
        let address = "reader@example.invalid"
        fill(address)
        let send = app.buttons["account.registration.resend"]
        reveal(send); send.tap()
        let confirm = app.buttons["account.registration.confirm"]
        XCTAssertTrue(confirm.waitForExistence(timeout: 10))
        dismissKeyboard()
        app.buttons["account.back"].tap()
        XCTAssertTrue(account.waitForExistence(timeout: 10))
        account.tap()
        XCTAssertTrue(tab.waitForExistence(timeout: 10))
        tab.tap()
        email.tap(); email.typeText(address); dismissKeyboard()
        let submit = app.buttons["account.submit"]
        XCTAssertEqual(submit.label, "注册")
        code.tap(); code.typeText("123456"); dismissKeyboard()
        reveal(submit)
        XCTAssertEqual(submit.label, "继续注册")
        XCTAssertFalse(confirm.exists)
        submit.tap()
        XCTAssertTrue(confirm.waitForExistence(timeout: 10))
        XCTAssertEqual(confirm.label, "确认注册")
        XCTAssertFalse(app.staticTexts["account.email.verified"].exists)
        XCTAssertFalse(user.exists)
        XCTAssertFalse(send.isEnabled)
        reveal(confirm); confirm.tap()
        XCTAssertTrue(app.staticTexts["account.email.verified"].waitForExistence(timeout: 15))
    }

    func testPendingWrongCodeReturnAndConfirmOnlyThenSignsIn() {
        app.tabBars.buttons["我的"].tap()
        app.buttons["profile.account"].tap()
        let loginTab = app.segmentedControls["account.mode"].buttons["登录"]
        XCTAssertTrue(loginTab.waitForExistence(timeout: 15))
        print("LIBZORA_VISUAL_CHECKPOINT:账号-登录")
        Thread.sleep(forTimeInterval: 1)
        let registerTab = app.segmentedControls["account.mode"].buttons["注册"]
        registerTab.tap()
        print("LIBZORA_VISUAL_CHECKPOINT:账号-注册")
        Thread.sleep(forTimeInterval: 1)
        fill("reader@example.invalid")
        reveal(app.buttons["account.submit"]); app.buttons["account.submit"].tap()
        let code = app.textFields["account.registration.code"]
        XCTAssertTrue(app.buttons["account.registration.confirm"].waitForExistence(timeout: 15))
        XCTAssertTrue(app.keyboards.firstMatch.waitForExistence(timeout: 5), "Code entry should focus automatically.")
        XCTAssertFalse(app.staticTexts["account.email.verified"].exists)
        XCTAssertFalse(app.buttons["account.registration.resend"].isEnabled)
        code.typeText("00000000"); dismissKeyboard()
        print("LIBZORA_VISUAL_CHECKPOINT:注册-验证码")
        Thread.sleep(forTimeInterval: 1)
        app.buttons["account.registration.confirm"].tap()
        let status = app.staticTexts["account.status"]
        XCTAssertTrue(status.waitForExistence(timeout: 10))
        XCTAssertTrue(wait { status.label.contains("注册验证码不正确") })
        XCTAssertFalse(app.staticTexts["account.email.verified"].exists)
        let email = app.textFields["account.emailField"]
        XCTAssertTrue(email.waitForExistence(timeout: 10))
        XCTAssertEqual(email.value as? String, "reader@example.invalid")
        email.tap(); email.press(forDuration: 1)
        if app.menuItems["全选"].exists { app.menuItems["全选"].tap() }
        else if app.menuItems["Select All"].exists { app.menuItems["Select All"].tap() }
        email.typeText(String(repeating: XCUIKeyboardKey.delete.rawValue, count: 254))
        email.typeText("changed@example.invalid"); dismissKeyboard()
        XCTAssertTrue(app.buttons["account.submit"].exists)
        // Changing registration details must not bypass the mail cooldown.
        let resend = app.buttons["account.registration.resend"]
        XCTAssertFalse(resend.isEnabled)
        let ready = XCTNSPredicateExpectation(predicate: NSPredicate { _, _ in resend.isEnabled }, object: nil)
        XCTAssertEqual(XCTWaiter.wait(for: [ready], timeout: 65), .completed)
        reveal(app.buttons["account.submit"]); app.buttons["account.submit"].tap()
        XCTAssertTrue(app.buttons["account.registration.confirm"].waitForExistence(timeout: 15))
        XCTAssertTrue(app.keyboards.firstMatch.waitForExistence(timeout: 5))
        code.typeText("123456"); dismissKeyboard()
        app.buttons["account.registration.confirm"].tap()
        XCTAssertTrue(app.staticTexts["account.email.verified"].waitForExistence(timeout: 15))
        XCTAssertFalse(app.textFields["account.registration.code"].exists)
    }

    func testConfirmationPasswordVisibilityAndModeSwitch() {
        app.tabBars.buttons["我的"].tap()
        app.buttons["profile.account"].tap()
        let registerTab = app.segmentedControls["account.mode"].buttons["注册"]
        XCTAssertTrue(registerTab.waitForExistence(timeout: 15))
        registerTab.tap()
        fill("reader@example.invalid")
        let confirmation = app.secureTextFields["account.confirmation"]
        XCTAssertEqual(confirmation.label, "再次确认密码")
        confirmation.tap(); typeNewPassword("-different", into: confirmation); dismissKeyboard()
        reveal(app.buttons["account.submit"]); app.buttons["account.submit"].tap()
        let status = app.staticTexts["account.status"]
        XCTAssertTrue(wait { status.exists && status.label.contains("两次输入的密码不一致") })
        XCTAssertFalse(app.buttons["account.registration.confirm"].exists)
        XCTAssertTrue(app.buttons["account.registration.resend"].isEnabled)
        let revealPassword = app.buttons.matching(NSPredicate(format: "label == %@", "显示密码")).firstMatch
        reveal(revealPassword); revealPassword.tap()
        XCTAssertEqual(app.textFields["account.password"].value as? String, "fictional-ui-password")
        app.buttons.matching(NSPredicate(format: "label == %@", "隐藏密码")).firstMatch.tap()
        XCTAssertTrue(app.secureTextFields["account.password"].exists)
        let login = app.segmentedControls["account.mode"].buttons["登录"]
        for _ in 0..<6 { if login.isHittable { break }; app.swipeDown() }
        login.tap()
        XCTAssertFalse(app.textFields["account.emailField"].exists)
        XCTAssertFalse(app.secureTextFields["account.confirmation"].exists)
        app.buttons["account.back"].tap()
        XCTAssertTrue(app.buttons["profile.account"].waitForExistence(timeout: 10))
    }

    func testGlassModeSliderWithoutRegionPicker() {
        app.tabBars.buttons["我的"].tap()
        app.buttons["profile.account"].tap()
        let modes = app.segmentedControls["account.mode"]
        XCTAssertTrue(modes.waitForExistence(timeout: 15))
        let login = modes.buttons["登录"]
        let register = modes.buttons["注册"]
        XCTAssertTrue(login.isSelected)
        print("LIBZORA_VISUAL_CHECKPOINT:账号-玻璃登录滑块")
        Thread.sleep(forTimeInterval: 1)
        login.press(forDuration: 0.1, thenDragTo: register)
        XCTAssertTrue(wait { register.isSelected })
        assertNoRegionPicker()
        XCTAssertTrue(app.textFields["account.emailField"].exists)
        print("LIBZORA_VISUAL_CHECKPOINT:账号-玻璃注册滑块")
        Thread.sleep(forTimeInterval: 1)
        register.press(forDuration: 0.1, thenDragTo: login)
        XCTAssertTrue(wait { login.isSelected })
        XCTAssertFalse(app.textFields["account.emailField"].exists)
        assertNoRegionPicker()
    }

    private func assertNoRegionPicker() {
        XCTAssertFalse(app.buttons["account.region"].exists)
        XCTAssertFalse(app.staticTexts["账号区域"].exists)
        XCTAssertFalse(app.staticTexts["account.regionUnavailable"].exists)
        XCTAssertFalse(app.alerts["中国区账号暂未上线"].exists)
        XCTAssertFalse(app.descendants(matching: .any).matching(
            NSPredicate(format: "label CONTAINS %@", "中国区")
        ).firstMatch.exists)
    }

    func testAccountAppearanceInLightAndDark() throws {
        app.tabBars.buttons["我的"].tap()
        let theme = app.buttons["profile.theme"]
        XCTAssertTrue(theme.waitForExistence(timeout: 15))
        let originalTheme = try XCTUnwrap(theme.value as? String)
        defer {
            if app.buttons["account.back"].exists { app.buttons["account.back"].tap() }
            if app.navigationBars["外观"].exists { app.navigationBars["外观"].buttons.firstMatch.tap() }
            if theme.waitForExistence(timeout: 10), theme.value as? String != originalTheme {
                reveal(theme); theme.tap(); app.buttons[originalTheme].tap()
                app.navigationBars["外观"].buttons.firstMatch.tap()
            }
        }
        for appearance in ["浅色", "深色"] {
            reveal(theme); theme.tap()
            let option = app.buttons[appearance]
            XCTAssertTrue(option.waitForExistence(timeout: 5))
            option.tap()
            app.navigationBars["外观"].buttons.firstMatch.tap()
            XCTAssertTrue(wait { theme.exists && theme.value as? String == appearance })
            let account = app.buttons["profile.account"]
            for _ in 0..<6 { if account.isHittable { break }; app.swipeDown() }
            account.tap()
            XCTAssertTrue(app.segmentedControls["account.mode"].buttons["登录"].waitForExistence(timeout: 15))
            let apple = app.buttons["account.apple.signin"]
            guard apple.exists else { throw XCTSkip("Requires signed Apple capability") }
            XCTAssertTrue(apple.isHittable)
            XCTAssertEqual(apple.label, "通过 Apple 登录")
            print("LIBZORA_VISUAL_CHECKPOINT:Apple字体-登录-\(appearance)")
            Thread.sleep(forTimeInterval: 1)
            app.segmentedControls["account.mode"].buttons["注册"].tap()
            XCTAssertTrue(app.secureTextFields["account.confirmation"].exists)
            XCTAssertTrue(app.buttons["《用户协议》"].isHittable)
            XCTAssertEqual(apple.label, "通过 Apple 注册")
            print("LIBZORA_VISUAL_CHECKPOINT:Apple字体-注册-\(appearance)")
            Thread.sleep(forTimeInterval: 1)
            app.buttons["account.back"].tap()
        }
    }

    func testAppleButtonUsesBothInterfaceFonts() throws {
        app.tabBars.buttons["我的"].tap()
        let setting = app.buttons["profile.uiFont"]
        XCTAssertTrue(setting.waitForExistence(timeout: 15))
        let original = try XCTUnwrap(setting.value as? String)
        let originalId = original == "系统默认" ? 1 : 0
        defer {
            if app.buttons["account.back"].exists { app.buttons["account.back"].tap() }
            if app.navigationBars["界面字体"].exists { app.navigationBars["界面字体"].buttons.firstMatch.tap() }
            reveal(setting); setting.tap()
            app.buttons["profile.uiFont.option.\(originalId)"].tap()
            app.navigationBars["界面字体"].buttons.firstMatch.tap()
        }
        for (id, name) in [(0, "京华老宋体"), (1, "系统默认")] {
            reveal(setting); setting.tap()
            app.buttons["profile.uiFont.option.\(id)"].tap()
            app.navigationBars["界面字体"].buttons.firstMatch.tap()
            XCTAssertTrue(wait { setting.exists && setting.value as? String == name })
            let account = app.buttons["profile.account"]
            for _ in 0..<6 { if account.isHittable { break }; app.swipeDown() }
            account.tap()
            XCTAssertTrue(app.segmentedControls["account.mode"].buttons["登录"].waitForExistence(timeout: 15))
            app.segmentedControls["account.mode"].buttons["注册"].tap()
            guard app.buttons["account.apple.signin"].exists else { throw XCTSkip("Requires signed Apple capability") }
            XCTAssertEqual(app.buttons["account.apple.signin"].label, "通过 Apple 注册")
            XCTAssertTrue(app.buttons["account.apple.signin"].isHittable)
            print("LIBZORA_VISUAL_CHECKPOINT:Apple字体-\(name)")
            Thread.sleep(forTimeInterval: 1)
            app.buttons["account.back"].tap()
        }
    }

    private func fill(_ email: String) {
        let user = app.textFields["account.usernameField"]
        user.tap(); user.typeText("registration_test"); dismissKeyboard()
        let field = app.textFields["account.emailField"]
        field.tap(); field.typeText(email); dismissKeyboard()
        fillPasswords()
    }
    private func typeNewPassword(_ value: String, into field: XCUIElement) {
        // Do not inject input through an iOS password suggestion. Decline
        // the sheet and verify the field remains secure before typing.
        let suggestion = app.staticTexts["使用强密码？"]
        if suggestion.waitForExistence(timeout: 3) {
            let close = app.buttons.matching(NSPredicate(format: "label IN {'关闭', 'Close', '取消', 'Cancel'}")).firstMatch
            XCTAssertTrue(close.exists)
            close.tap()
            XCTAssertTrue(wait { !suggestion.exists })
        }
        XCTAssertTrue(app.keyboards.firstMatch.waitForExistence(timeout: 5))
        XCTAssertTrue(field.exists)
        field.typeText(value)
    }
    private func fillPasswords() {
        for id in ["account.password", "account.confirmation"] {
            let field = app.secureTextFields[id]; reveal(field); field.tap()
            typeNewPassword("fictional-ui-password", into: field)
            dismissKeyboard()
        }
    }
    private func dismissKeyboard() {
        guard app.keyboards.firstMatch.exists else { return }
        // The form's left margin stays clear even when the keyboard is visible.
        app.coordinate(withNormalizedOffset: CGVector(dx: 0.025, dy: 0.30)).tap()
        XCTAssertTrue(wait { !self.app.keyboards.firstMatch.exists })
    }
    private func reveal(_ element: XCUIElement) {
        for _ in 0..<6 { if element.isHittable { return }; app.swipeUp() }
    }
    private func wait(_ predicate: @escaping () -> Bool) -> Bool {
        let expectation = XCTNSPredicateExpectation(predicate: NSPredicate { _, _ in predicate() }, object: nil)
        return XCTWaiter.wait(for: [expectation], timeout: 10) == .completed
    }
}

/// Run explicitly in an isolated account-enabled preview with a synthetic
/// root library, onboarding completed, and activeRegion: 0 already persisted.
/// Do not use the registration mock, which supplies an international account.
final class NativeLegacyLibraryAccountTests: XCTestCase {
    func testLocalLibraryRemainsReadableWithoutAccountRouting() {
        continueAfterFailure = false
        let app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.nativepreview")
        app.launchArguments = ["--libzora-disable-restore"]
        defer { app.terminate() }
        app.launch()
        let profile = app.tabBars.buttons["我的"]
        XCTAssertTrue(profile.waitForExistence(timeout: 30))
        profile.tap()
        XCTAssertTrue(app.staticTexts["profile.account.localOnly"].waitForExistence(timeout: 15))
        XCTAssertFalse(app.buttons["profile.account"].exists)
        XCTAssertFalse(app.buttons["account.region"].exists)
        XCTAssertFalse(app.descendants(matching: .any).matching(
            NSPredicate(format: "label CONTAINS %@", "中国区")
        ).firstMatch.exists)
        app.buttons["profile.sync"].tap()
        XCTAssertTrue(app.buttons["sync.provider"].waitForExistence(timeout: 10))
        XCTAssertFalse(app.buttons["sync.account"].exists)
        XCTAssertFalse(app.segmentedControls["account.mode"].exists)

        app.terminate()
        app.launch()
        let book = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.'")).firstMatch
        XCTAssertTrue(book.waitForExistence(timeout: 30))
        book.tap()
        XCTAssertTrue(app.staticTexts["reader.position"].waitForExistence(timeout: 40))
    }
}

/// Local iCloud prerequisite presentation only; no real cloud or settings writes.
final class NativeICloudReadinessTests: XCTestCase {
    func testICloudDraftDoesNotReplaceAccountAuthorization() {
        continueAfterFailure = false
        let app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.nativepreview")
        app.launchArguments = ["--libzora-disable-restore", "--libzora-test-icloud-readiness"]
        app.launch()
        app.prepareSyncPreview()
        defer { app.terminate() }
        app.tabBars.buttons["我的"].tap()
        app.buttons["profile.sync"].tap()
        XCTAssertTrue(app.staticTexts["sync.access"].waitForExistence(timeout: 15))
        XCTAssertFalse(app.buttons["sync.icloud.recheck"].exists)
        XCTAssertFalse(app.textFields["sync.prefix"].exists)
        XCTAssertFalse(app.staticTexts["iCloud 同步使用系统 Apple 账户，无需登录 Libzora 账号。"].exists)
        for identifier in ["sync.run", "sync.test", "sync.save"] {
            XCTAssertFalse(app.buttons[identifier].exists)
        }
    }

}

/// Never contacts a real account or cloud provider. Opens the real profile
/// navigation and uses memory-only responses inside the Debug preview bundle.
final class NativeCloudSyncAccessTests: XCTestCase {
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

    private func noAccountOrKeyEditor() {
        for id in ["sync.account", "sync.encryptionKey", "sync.encryptionKeyConfirm", "backup.local.key", "backup.local.confirm"] {
            XCTAssertFalse(app.descendants(matching: .any)[id].exists)
        }
    }

    func testSignedOutAndFreeCanPreviewWithoutCloudActions() {
        for mode in ["signed-out", "free"] {
            open(mode)
            let message = app.staticTexts["sync.access"]
            XCTAssertTrue(message.waitForExistence(timeout: 10))
            XCTAssertTrue(message.label.contains(mode == "free" ? "会员" : "登录"))
            let options = app.buttons["sync.provider"]
            XCTAssertTrue(options.exists)
            XCTAssertTrue(options.isEnabled)
            let enable = app.switches["sync.enable"]
            XCTAssertTrue(enable.exists)
            XCTAssertFalse(enable.isEnabled)
            XCTAssertEqual(enable.value as? String, "0")
            XCTAssertFalse(app.switches["自动同步"].exists)
            for id in ["sync.test", "sync.run", "sync.save", "sync.backup"] { XCTAssertFalse(app.buttons[id].exists) }
            noAccountOrKeyEditor()
            app.terminate()
        }
    }

    func testCloudResetEntryIsSeparateFromLocalBackupAndOnlyOpensReview() {
        open("cloud-enabled")
        defer { app.terminate() }
        app.navigationBars.buttons.firstMatch.tap()
        let backup = app.buttons["profile.backup"]
        for _ in 0..<4 where !backup.isHittable { app.swipeUp() }
        XCTAssertTrue(backup.waitForExistence(timeout: 10))
        backup.tap()
        let restore = app.buttons["profile.backup.restore"]
        XCTAssertTrue(restore.waitForExistence(timeout: 10))
        let reset = app.buttons["sync.reset.open"]
        if !reset.isHittable { app.swipeUp() }
        XCTAssertTrue(reset.waitForExistence(timeout: 5))
        XCTAssertEqual(reset.label, "重置云端同步数据")
        XCTAssertGreaterThan(reset.frame.minY, restore.frame.maxY)
        XCTAssertFalse(app.buttons["忘记同步密钥？重置云端数据"].exists)
        reset.tap()
        let review = app.navigationBars["重置云端同步数据"]
        XCTAssertTrue(review.waitForExistence(timeout: 5))
        // This offline fixture advertises no reset capability. Never submit a real request.
        XCTAssertTrue(app.staticTexts["当前服务暂不支持重置云端同步数据。"].waitForExistence(timeout: 5))
        XCTAssertFalse(app.buttons["sync.reset.review"].exists)
        review.buttons["取消"].tap()
        XCTAssertTrue(reset.waitForExistence(timeout: 5))
        XCTAssertTrue(app.buttons["backup.local.disable"].exists)
    }

    func testMemberUsesBackupKeyAndRefreshesOnReturn() {
        open("paid-no-key")
        defer { app.terminate() }
        let backup = app.buttons["sync.backup"]
        XCTAssertTrue(backup.waitForExistence(timeout: 10))
        noAccountOrKeyEditor()
        XCTAssertFalse(app.switches["sync.enable"].isEnabled)
        backup.tap()
        let state = app.staticTexts["backup.local.state"]
        XCTAssertTrue(state.waitForExistence(timeout: 10))
        XCTAssertEqual(state.label, "未设置")
        for field in ["backup.local.key", "backup.local.confirm"] {
            let input = app.secureTextFields[field]
            input.tap()
            input.typeText("fixture-sync-key-2026")
        }
        app.buttons["backup.local.save"].tap()
        app.alerts.buttons["使用此密钥"].tap()
        let saved = XCTNSPredicateExpectation(predicate: NSPredicate(format: "label == %@", "同步密钥已设置。"), object: state)
        XCTAssertEqual(XCTWaiter.wait(for: [saved], timeout: 10), .completed)
        app.navigationBars.buttons["返回"].tap()
        let enable = app.switches["sync.enable"]
        let ready = XCTNSPredicateExpectation(predicate: NSPredicate(format: "enabled == YES"), object: enable)
        XCTAssertEqual(XCTWaiter.wait(for: [ready], timeout: 10), .completed)
        noAccountOrKeyEditor()
        XCTAssertFalse(backup.exists)
    }

    func testProviderMenuShowsDynamicChoicesAndRelevantFieldsOnly() {
        open("paid")
        defer { app.terminate() }
        let menu = app.buttons["sync.provider"]
        XCTAssertTrue(menu.waitForExistence(timeout: 10))
        XCTAssertEqual(menu.value as? String, "S3")
        XCTAssertTrue(app.textFields["sync.s3.bucket"].exists)
        XCTAssertFalse(app.textFields["sync.webdav.endpoint"].exists)
        XCTAssertFalse(app.buttons["sync.run"].exists)

        func choose(_ title: String) {
            menu.tap()
            let target = app.buttons[title]
            XCTAssertTrue(target.waitForExistence(timeout: 5))
            target.tap()
            XCTAssertEqual(menu.value as? String, title)
        }

        choose("WebDAV")
        XCTAssertTrue(app.textFields["sync.webdav.endpoint"].exists)
        XCTAssertTrue(app.secureTextFields["sync.webdav.password"].exists)
        XCTAssertFalse(app.textFields["sync.s3.bucket"].exists)
        XCTAssertFalse(app.buttons["sync.run"].exists)

        choose("iCloud")
        XCTAssertTrue(app.descendants(matching: .any)["sync.icloud.info"].waitForExistence(timeout: 8))
        XCTAssertFalse(app.textFields["sync.prefix"].exists)
        XCTAssertFalse(app.textFields["sync.webdav.endpoint"].exists)
        XCTAssertFalse(app.textFields["sync.s3.bucket"].exists)
        XCTAssertFalse(app.buttons["sync.connectionFile"].exists)
        XCTAssertFalse(app.buttons["sync.test"].exists)
        XCTAssertFalse(app.buttons["sync.save"].exists)
        let enable = app.switches["sync.enable"]
        XCTAssertFalse(enable.isEnabled)
        let retry = app.buttons["sync.icloud.recheck"]
        XCTAssertTrue(retry.waitForExistence(timeout: 8))
        retry.tap()
        let ready = XCTNSPredicateExpectation(predicate: NSPredicate(format: "enabled == YES"), object: enable)
        XCTAssertEqual(XCTWaiter.wait(for: [ready], timeout: 10), .completed)
        XCTAssertFalse(retry.exists)
        enable.coordinate(withNormalizedOffset: CGVector(dx: 0.93, dy: 0.5)).tap()
        XCTAssertTrue(app.buttons["sync.run"].waitForExistence(timeout: 10))
        let complete = XCTNSPredicateExpectation(predicate: NSPredicate(format: "label == %@", "同步完成，当前已是最新。"),
                                                object: app.staticTexts["sync.status"])
        XCTAssertEqual(XCTWaiter.wait(for: [complete], timeout: 10), .completed)
        enable.coordinate(withNormalizedOffset: CGVector(dx: 0.93, dy: 0.5)).tap()
        let off = XCTNSPredicateExpectation(predicate: NSPredicate(format: "value == %@", "0"), object: enable)
        XCTAssertEqual(XCTWaiter.wait(for: [off], timeout: 10), .completed)
        XCTAssertFalse(app.buttons["sync.run"].exists)
        for _ in 0..<3 where !menu.isHittable { app.swipeDown() }

        // Both future options have the same provider kind but distinct IDs.
        choose("Future One")
        XCTAssertFalse(app.switches["sync.enable"].isEnabled)
        XCTAssertFalse(app.textFields["sync.prefix"].exists)
        choose("Future Two")
        XCTAssertFalse(app.switches["sync.enable"].isEnabled)
        choose("S3")
        XCTAssertTrue(app.textFields["sync.s3.bucket"].exists)
    }

    func testMemberWithExistingKeyCanEnableWithoutEditingOrSendingKey() {
        open("paid")
        defer { app.terminate() }
        let enable = app.switches["sync.enable"]
        XCTAssertTrue(enable.waitForExistence(timeout: 10))
        XCTAssertTrue(enable.isEnabled)
        noAccountOrKeyEditor()
        // SwiftUI exposes the full settings row as a switch accessibility
        // element, while the visible UISwitch responds at the trailing edge.
        enable.coordinate(withNormalizedOffset: CGVector(dx: 0.93, dy: 0.5)).tap()
        let on = XCTNSPredicateExpectation(predicate: NSPredicate(format: "value == %@", "1"), object: enable)
        let result = XCTWaiter.wait(for: [on], timeout: 10)
        let blocked = app.staticTexts["sync.access"]
        XCTAssertEqual(result, .completed, blocked.exists ? blocked.label : "The enable switch did not turn on.")
        XCTAssertFalse(app.buttons["sync.run"].exists, "The unsaved enable switch cannot run sync.")
        let save = app.buttons["sync.save"]
        for _ in 0..<4 where !save.isHittable { app.swipeUp() }
        XCTAssertTrue(save.exists)
        save.tap()
        let manual = app.buttons["sync.run"]
        XCTAssertTrue(manual.waitForExistence(timeout: 10))
        XCTAssertTrue(manual.isEnabled)
        manual.tap()
        XCTAssertTrue(app.staticTexts["sync.status"].waitForExistence(timeout: 10))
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

    func testLogoutShowsCenteredAlertAndCancelKeepsSession() {
        app.tabBars.buttons["我的"].tap()
        app.buttons["profile.account"].tap()
        let logout = app.buttons["account.logout"]
        XCTAssertTrue(logout.waitForExistence(timeout: 15))
        for _ in 0..<2 {
            XCTAssertTrue(wait { logout.isHittable })
            logout.tap()
            let alert = app.alerts.firstMatch
            XCTAssertTrue(alert.waitForExistence(timeout: 10))
            XCTAssertTrue(alert.buttons["account.logout.confirm"].exists)
            XCTAssertTrue(alert.staticTexts["退出后将暂停当前账号的云端同步，本机书库和阅读进度不受影响。"].exists)
            XCTAssertLessThan(abs(alert.frame.midY - app.frame.midY), app.frame.height * 0.15)
            let screenshot = XCTAttachment(screenshot: app.screenshot())
            screenshot.name = "account-logout-centered-alert"
            screenshot.lifetime = .keepAlways
            add(screenshot)
            alert.buttons["取消"].tap()
            XCTAssertTrue(wait { !alert.exists && logout.isHittable })
            XCTAssertTrue(app.staticTexts["account.username"].exists)
        }
    }

    func testOfflineLogoutWarnsAfterLocalSignOutWithoutSettingLoginError() {
        app.terminate()
        app.launchArguments.append("--libzora-test-offline-logout")
        app.launch()
        app.tabBars.buttons["我的"].tap()
        app.buttons["profile.account"].tap()
        let logout = app.buttons["account.logout"]
        XCTAssertTrue(logout.waitForExistence(timeout: 15))
        logout.tap()
        let confirm = app.buttons["account.logout.confirm"]
        XCTAssertTrue(confirm.waitForExistence(timeout: 10))
        confirm.tap()
        let warning = app.staticTexts["feedback.toast.message"]
        XCTAssertTrue(warning.waitForExistence(timeout: 10))
        XCTAssertTrue(warning.label.contains("远端会话将在到期后失效"))
        XCTAssertTrue(app.buttons["account.submit"].waitForExistence(timeout: 10))
        XCTAssertFalse(app.staticTexts["account.status"].exists)
    }

    func testManualRefreshUpdatesProfileAndClearsTransientError() {
        app.terminate()
        app.launchArguments.append("--libzora-test-account-refresh")
        app.launch()
        app.tabBars.buttons["我的"].tap()
        app.buttons["profile.account"].tap()
        let username = app.staticTexts["account.username"]
        let verified = app.staticTexts["account.email.verified"]
        let refresh = app.buttons["membership.refresh"]
        let status = app.staticTexts["account.status"]
        XCTAssertTrue(wait { username.exists && username.label.hasPrefix("reader_") && refresh.isHittable && refresh.isEnabled })
        // Automatic validation on the profile tab is optional. Reach a successful
        // snapshot before exercising the fixture's next failure and recovery.
        if status.exists {
            let initial = username.label
            refresh.tap()
            XCTAssertTrue(wait { username.label != initial && !status.exists && refresh.isEnabled })
        }
        let previous = username.label
        let wasVerified = verified.exists
        refresh.tap()
        XCTAssertTrue(wait { status.exists && refresh.isEnabled })
        XCTAssertEqual(username.label, previous)
        refresh.tap()
        XCTAssertTrue(wait { username.label != previous && !status.exists && verified.exists != wasVerified })
    }

    func testAccountAvatarPickerSelectsAndRestoresDefault() {
        app.tabBars.buttons["我的"].tap()
        app.buttons["profile.account"].tap()
        let avatar = app.buttons["account.avatar.picker"]
        XCTAssertTrue(avatar.waitForExistence(timeout: 15))
        avatar.tap()

        let maple = app.buttons["account.avatar.option.maple"]
        XCTAssertTrue(maple.waitForExistence(timeout: 10))
        XCTAssertTrue(wait { maple.isEnabled })
        print("LIBZORA_VISUAL_CHECKPOINT:账号头像选择")
        let reset = app.buttons["account.avatar.reset"]
        XCTAssertFalse(reset.isEnabled, "An Apple-linked account starts with Libzora's neutral default.")
        maple.tap()
        XCTAssertTrue(wait { avatar.isHittable && avatar.value as? String == "枫树" })

        app.navigationBars.buttons["返回"].tap()
        let profile = app.buttons["profile.account"]
        XCTAssertTrue(wait { profile.isHittable && profile.value as? String == "枫树" })
        profile.tap()
        XCTAssertTrue(wait { avatar.isHittable && avatar.value as? String == "枫树" })

        avatar.tap()
        XCTAssertTrue(reset.waitForExistence(timeout: 10))
        XCTAssertTrue(wait { reset.isEnabled })
        reset.tap()
        XCTAssertTrue(wait { avatar.isHittable && avatar.value as? String != "枫树" })
        app.buttons["account.logout"].tap()
        let confirmLogout = app.buttons["account.logout.confirm"]
        XCTAssertTrue(confirmLogout.waitForExistence(timeout: 10))
        XCTAssertTrue(wait { confirmLogout.isHittable })
        confirmLogout.tap()
        XCTAssertTrue(wait { !avatar.exists })
        XCTAssertTrue(app.buttons["account.submit"].waitForExistence(timeout: 15))
        XCTAssertFalse(app.staticTexts["account.status"].exists)
        XCTAssertFalse(app.buttons["account.deletion.status"].exists)
    }

    func testMembershipCardsOpenSeparatePlans() {
        app.tabBars.buttons["我的"].tap()
        app.buttons["profile.account"].tap()
        XCTAssertFalse(app.descendants(matching: .any)["account.officialCloud.paidUsage"].firstMatch.exists)
        let free = app.descendants(matching: .any)["membership.plan.free"].firstMatch
        XCTAssertTrue(free.waitForExistence(timeout: 15))
        XCTAssertTrue(wait { free.value as? String == "当前方案" })
        XCTAssertTrue(app.staticTexts["account.email.verified"].exists)
        XCTAssertFalse(app.staticTexts["membership.sync.features"].exists)
        let lifetime = app.descendants(matching: .any)["membership.plan.lifetime"].firstMatch
        let trial = app.descendants(matching: .any)["membership.plan.trial"].firstMatch
        XCTAssertTrue(lifetime.exists)
        XCTAssertTrue(trial.exists)
        XCTAssertLessThan(lifetime.frame.midY, free.frame.midY)
        XCTAssertLessThan(lifetime.frame.midY, trial.frame.midY)
        XCTAssertGreaterThanOrEqual(lifetime.frame.width, free.frame.width - 1)
        XCTAssertGreaterThanOrEqual(lifetime.frame.width, trial.frame.width - 1)
        if abs(free.frame.midY - trial.frame.midY) < 24 {
            XCTAssertLessThan(free.frame.midX, trial.frame.midX)
        }
        print("LIBZORA_VISUAL_CHECKPOINT:会员-三卡")

        for plan in ["free", "trial", "lifetime"] {
            let card = app.descendants(matching: .any)["membership.plan.\(plan)"].firstMatch
            reveal(card)
            XCTAssertTrue(card.isHittable)
            card.tap()
            let heading = app.staticTexts["membership.detail.\(plan)"]
            XCTAssertTrue(heading.waitForExistence(timeout: 15))
            if plan == "trial" { print("LIBZORA_VISUAL_CHECKPOINT:会员-试用详情") }
            if plan != "free" {
                XCTAssertTrue(app.descendants(matching: .any)["membership.detail.benefit.provider"].firstMatch.exists)
                XCTAssertTrue(app.descendants(matching: .any)["membership.detail.benefit.booksAndProgress"].firstMatch.exists)
                XCTAssertTrue(app.descendants(matching: .any)["membership.detail.benefit.bookmarksAndAnnotations"].firstMatch.exists)
            }
            XCTAssertFalse(app.buttons["membership.trial.claim"].exists)
            XCTAssertFalse(app.buttons["membership.buy.sync"].exists)
            app.navigationBars.buttons["返回"].tap()
            XCTAssertTrue(free.waitForExistence(timeout: 15))
        }
        XCTAssertTrue(wait { free.value as? String == "当前方案" }, "Browsing plans cannot change current membership")
        reveal(app.buttons["account.profile.open"])
        XCTAssertTrue(app.buttons["account.profile.open"].exists)
        XCTAssertTrue(app.buttons["account.password.open"].exists)
    }

    func testDeletionRequiresConfirmationAndCanReopenPendingReceiptAfterSignOut() {
        app.terminate()
        app.launchArguments += ["--libzora-test-account-deletion", "-AppleLanguages", "(zh-Hans)", "-AppleLocale", "zh_CN"]
        app.launch()
        app.buttons["我的"].firstMatch.tap()
        app.buttons["profile.account"].tap()
        let delete = app.buttons["account.deletion.open"]
        XCTAssertTrue(delete.waitForExistence(timeout: 15))
        reveal(delete); delete.tap()
        let timeline = app.staticTexts["account.deletion.timeline"]
        XCTAssertTrue(timeline.waitForExistence(timeout: 8))
        XCTAssertTrue(timeline.label.contains("7 天"))
        fillSecure("account.close.password", "fictional-ui-password")
        let confirm = app.buttons["account.deletion.review"]
        XCTAssertFalse(confirm.isEnabled)
        let phrase = app.textFields["account.close.confirmation"]
        phrase.tap(); phrase.typeText("申请删除账号"); dismissKeyboard()
        reveal(confirm)
        XCTAssertTrue(confirm.isEnabled)
        confirm.tap()
        // On iPad the confirmation popover exposes the action and its nested button.
        let actions = app.buttons.matching(identifier: "account.deletion.finalConfirm")
        XCTAssertTrue(actions.firstMatch.waitForExistence(timeout: 10))
        guard let secondConfirm = actions.allElementsBoundByIndex.first(where: { $0.isHittable }) else {
            return XCTFail("No interactive confirmation action")
        }
        secondConfirm.tap()
        let message = app.staticTexts["account.deletion.progress.message"]
        XCTAssertTrue(message.waitForExistence(timeout: 15), "Accepted request should open its progress directly")
        XCTAssertEqual(message.label, "删除申请已提交，等待人工审核。")
        let refresh = app.buttons["account.deletion.progress.refresh"]
        XCTAssertTrue(refresh.waitForExistence(timeout: 10))
        app.buttons["account.deletion.progress.done"].tap()
        let reopen = app.buttons["account.deletion.status"]
        XCTAssertTrue(reopen.waitForExistence(timeout: 10))
        reveal(reopen); reopen.tap()
        XCTAssertTrue(wait { message.exists && message.label == "账号已删除。" })
        XCTAssertFalse(refresh.exists)
        app.buttons["account.deletion.progress.done"].tap()

        XCTAssertTrue(app.buttons["account.submit"].waitForExistence(timeout: 15))
        XCTAssertFalse(app.buttons["account.deletion.open"].exists)
        XCTAssertFalse(app.buttons["account.deletion.status"].exists)
    }

    func testSecuritySheetsRejectSwipeDismissDuringSubmittedMutations() {
        app.tabBars.buttons["我的"].tap()
        app.buttons["profile.account"].tap()
        let password = app.buttons["account.password.open"]
        XCTAssertTrue(password.waitForExistence(timeout: 15))
        print("LIBZORA_VISUAL_CHECKPOINT:账号安全-已绑定账号")
        password.tap()
        fillSecure("account.password.current", "fixture-old-password")
        fillSecure("account.password.new", "fictional-ui-password")
        fillSecure("account.password.confirm", "fictional-ui-password")
        let savePassword = app.buttons["account.password.save"]
        reveal(savePassword)
        XCTAssertTrue(savePassword.isEnabled)
        print("LIBZORA_VISUAL_CHECKPOINT:账号安全-修改登录密码")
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
        confirmation.tap(); confirmation.typeText("停用账号"); dismissKeyboard()
        let confirm = app.buttons["account.close.confirm"]
        reveal(confirm)
        XCTAssertTrue(confirm.isEnabled)
        print("LIBZORA_VISUAL_CHECKPOINT:账号安全-停用二次确认")
        confirm.tap()
        dragSheetDown()
        XCTAssertTrue(app.textFields["account.close.confirmation"].exists)
        XCTAssertTrue(app.segmentedControls["account.mode"].buttons["登录"].waitForExistence(timeout: 15))
    }

    private func fillSecure(_ id: String, _ value: String) {
        let field = app.secureTextFields[id]
        XCTAssertTrue(field.waitForExistence(timeout: 10))
        reveal(field); field.tap(); field.typeText(value); dismissKeyboard()
    }
    private func dismissKeyboard() {
        if app.keyboards.firstMatch.exists { app.typeText("\n") }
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
