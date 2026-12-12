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
        app.launchArguments = ["--libzora-disable-restore", "--libzora-test-registration",
            "-libzora.network.choice.v1", "allowed"]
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

    func testRegistrationFieldOrderAndExplicitContinuation() {
        app.tabBars.buttons["我的"].tap()
        let account = app.buttons["profile.account"]
        account.tap()
        let tab = app.segmentedControls["account.mode"].buttons["注册"]
        XCTAssertTrue(tab.waitForExistence(timeout: 15))
        tab.tap()
        let user = app.textFields["account.usernameField"]
        let email = app.textFields["account.emailField"]
        let code = app.textFields["account.registration.code"]
        XCTAssertTrue(email.waitForExistence(timeout: 5))
        XCTAssertLessThan(user.frame.midY, email.frame.midY)
        XCTAssertLessThan(email.frame.midY, code.frame.midY)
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
        confirmation.tap(); confirmation.typeText("-different"); dismissKeyboard()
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

    func testGlassModeSliderAndRegionMenuAlignment() {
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
        XCTAssertTrue(app.textFields["account.emailField"].exists)
        print("LIBZORA_VISUAL_CHECKPOINT:账号-玻璃注册滑块")
        Thread.sleep(forTimeInterval: 1)
        register.press(forDuration: 0.1, thenDragTo: login)
        XCTAssertTrue(wait { login.isSelected })
        XCTAssertFalse(app.textFields["account.emailField"].exists)
        app.buttons["account.region"].tap()
        let china = app.buttons.matching(NSPredicate(format: "label == %@", "中国区")).firstMatch
        let international = app.buttons.matching(NSPredicate(format: "label == %@", "国际区")).firstMatch
        XCTAssertTrue(china.waitForExistence(timeout: 5))
        XCTAssertTrue(international.exists)
        let chinaLabel = china.staticTexts["中国区"]
        let internationalLabel = international.staticTexts["国际区"]
        if chinaLabel.exists && internationalLabel.exists {
            XCTAssertEqual(chinaLabel.frame.minX, internationalLabel.frame.minX, accuracy: 1)
        }
        print("LIBZORA_VISUAL_CHECKPOINT:账号-区域选中勾文字对齐")
        Thread.sleep(forTimeInterval: 1)
        international.tap()
        XCTAssertFalse(app.alerts.firstMatch.exists)
        XCTAssertTrue(modes.exists)
    }

    func testRegionMenuClearsRegistrationDraft() {
        app.tabBars.buttons["我的"].tap()
        app.buttons["profile.account"].tap()
        XCTAssertTrue(app.segmentedControls["account.mode"].buttons["注册"].waitForExistence(timeout: 15))
        app.segmentedControls["account.mode"].buttons["注册"].tap()
        let email = app.textFields["account.emailField"]
        email.tap(); email.typeText("draft@example.invalid"); dismissKeyboard()
        let region = app.buttons["account.region"]
        XCTAssertTrue(wait { region.value as? String == "国际区" })
        region.tap()
        let chinaOption = app.buttons.matching(NSPredicate(format: "label == %@", "中国区")).firstMatch
        XCTAssertTrue(chinaOption.waitForExistence(timeout: 5))
        chinaOption.tap()
        let alert = app.alerts["中国区账号暂未上线"]
        XCTAssertTrue(alert.waitForExistence(timeout: 10))
        print("LIBZORA_VISUAL_CHECKPOINT:账号-中国区弹窗")
        Thread.sleep(forTimeInterval: 1)
        alert.buttons["好"].tap()
        XCTAssertTrue(wait { !alert.exists })
        XCTAssertTrue(app.staticTexts["account.regionUnavailable"].waitForExistence(timeout: 5))
        XCTAssertTrue(wait {
            let value = email.value as? String ?? ""
            return value.isEmpty || value == email.placeholderValue || value == "邮箱地址"
        }, "Current region: \(String(describing: region.value)); email: \(String(describing: email.value)); placeholder: \(String(describing: email.placeholderValue))")
        XCTAssertFalse(app.buttons["account.registration.confirm"].exists)
        XCTAssertFalse(app.buttons["account.registration.resend"].isEnabled)
        XCTAssertFalse(app.buttons["account.apple.signin"].exists)
        let submit = app.buttons["account.submit"]
        reveal(submit)
        XCTAssertTrue(submit.isEnabled)
        XCTAssertEqual(submit.label, "暂未上线")
        print("LIBZORA_VISUAL_CHECKPOINT:账号-中国区暂未上线")
        Thread.sleep(forTimeInterval: 1)
        submit.tap()
        XCTAssertTrue(alert.waitForExistence(timeout: 5))
        alert.buttons["好"].tap()
        XCTAssertTrue(wait { !alert.exists })
        XCTAssertFalse(app.staticTexts["account.email.verified"].exists)

        for _ in 0..<6 { if region.isHittable { break }; app.swipeDown() }
        region.tap()
        let internationalOption = app.buttons.matching(NSPredicate(format: "label == %@", "国际区")).firstMatch
        XCTAssertTrue(internationalOption.waitForExistence(timeout: 5))
        print("LIBZORA_VISUAL_CHECKPOINT:账号-中国区勾选菜单")
        Thread.sleep(forTimeInterval: 1)
        internationalOption.tap()
        let switched = wait { region.value as? String == "国际区" }
        print("LIBZORA_VISUAL_CHECKPOINT:账号-切回国际区")
        Thread.sleep(forTimeInterval: 1)
        let status = app.staticTexts["account.status"]
        XCTAssertTrue(switched, "Region value: \(String(describing: region.value)); status: \(status.exists ? status.label : "none")")
        XCTAssertFalse(app.staticTexts["account.regionUnavailable"].exists)
        XCTAssertTrue(app.buttons["account.registration.resend"].isEnabled)
        reveal(submit)
        XCTAssertEqual(submit.label, "注册")
        XCTAssertFalse(app.buttons["account.apple.signin"].exists)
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

    func testDeletionRequiresSeparateConfirmationAndKeepsStatusAfterSignOut() {
        app.terminate()
        app.launchArguments.append("--libzora-test-account-deletion")
        app.launch()
        app.tabBars.buttons["我的"].tap()
        app.buttons["profile.account"].tap()
        let delete = app.buttons["account.deletion.open"]
        XCTAssertTrue(delete.waitForExistence(timeout: 15))
        reveal(delete); delete.tap()
        fillSecure("account.close.password", "fictional-ui-password")
        let confirm = app.buttons["account.close.confirm"]
        XCTAssertFalse(confirm.isEnabled)
        let phrase = app.textFields["account.close.confirmation"]
        phrase.tap(); phrase.typeText("申请删除账号"); dismissKeyboard()
        reveal(confirm)
        XCTAssertTrue(confirm.isEnabled)
        confirm.tap()
        let receipt = app.buttons["account.deletion.status"]
        XCTAssertTrue(receipt.waitForExistence(timeout: 15))
        XCTAssertFalse(app.buttons["account.deletion.open"].exists)
        receipt.tap()
        XCTAssertTrue(wait { !receipt.exists })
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
