import XCTest

/// Offline UI regression against a separately installed fishmodelpreview bundle.
/// No credentials are provisioned and this suite never asks for speech synthesis.
final class NativeFishAudioModelTests: XCTestCase {
    private let app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.fishmodelpreview")

    func testModelListDefaultAndRestartPersistenceWithoutCredentials() {
        continueAfterFailure = false
        app.launchArguments = ["--native-member-entitlement-fixture=lifetime", "--libzora-disable-restore", "-libzora.network.choice.v1", "offline",
                               "-AppleLanguages", "(zh-Hans)", "-AppleLocale", "zh_CN"]
        app.launch()
        defer { app.terminate() }
        openSettings()
        let engine = app.segmentedControls["speech.provider"]
        engine.buttons["系统语音"].tap()
        let voice = app.buttons["speech.system.voice"]
        XCTAssertTrue(voice.waitForExistence(timeout: 10))
        capture("系统语音-原生选择器")
        voice.tap()
        let defaultVoice = app.buttons.matching(NSPredicate(format: "label BEGINSWITH '系统默认'")).firstMatch
        XCTAssertTrue(defaultVoice.waitForExistence(timeout: 5))
        capture("系统语音-原生菜单")
        defaultVoice.tap()
        engine.buttons["Fish Audio"].tap()
        let model = app.buttons["speech.fish.model"]
        XCTAssertTrue(model.waitForExistence(timeout: 10))
        waitForModel("S3 Pro Free")
        let fees = app.staticTexts.matching(NSPredicate(format: "label CONTAINS '模型可用性与费用'")).firstMatch
        XCTAssertTrue(fees.waitForExistence(timeout: 5))
        capture("Fish模型-原生选择器")
        model.tap()
        for title in ["S3 Pro Free", "S3 Pro", "Drama 3"] {
            XCTAssertTrue(app.buttons[title].waitForExistence(timeout: 5))
        }
        XCTAssertFalse(app.buttons["S1"].exists)
        XCTAssertFalse(app.buttons["S2.1 Pro"].exists)
        capture("Fish模型-原生菜单")
        app.buttons["Drama 3"].tap()
        waitForModel("Drama 3")
        model.tap()
        app.buttons["S3 Pro"].tap()
        waitForModel("S3 Pro")
        app.buttons["speech.save"].tap()
        XCTAssertTrue(engine.waitForNonExistence(timeout: 10))
        // Losing the entitlement in a new process exposes system-only
        // settings even with an existing Fish model and saved selection.
        let memberArguments = app.launchArguments
        app.terminate()
        app.launchArguments.removeAll { $0 == "--native-member-entitlement-fixture=lifetime" }
        app.launch()
        openSettings(requirePremiumPicker: false)
        XCTAssertTrue(app.descendants(matching: .any)["speech.custom.locked"].firstMatch.waitForExistence(timeout: 10))
        XCTAssertFalse(engine.exists)
        XCTAssertTrue(voice.exists)
        app.buttons["speech.save"].tap()
        XCTAssertTrue(app.buttons["speech.save"].waitForNonExistence(timeout: 10))

        // Paying again restores the parked Fish configuration; saving
        // Free system speech did not overwrite either the model or provider.
        app.terminate()
        app.launchArguments = memberArguments
        app.launch()
        openSettings()
        waitForModel("S3 Pro")
        capture("Fish模型-重启保留选择")
        model.tap()
        app.buttons["S3 Pro Free"].tap()
        waitForModel("S3 Pro Free")
        engine.buttons["系统语音"].tap()
        XCTAssertTrue(voice.waitForExistence(timeout: 5))
        app.buttons["speech.save"].tap()
        XCTAssertTrue(engine.waitForNonExistence(timeout: 10))
    }

    func testFreeSpeechUsesSystemAndLocksCustomProvider() {
        continueAfterFailure = false
        app.launchArguments = ["--libzora-disable-restore", "-libzora.network.choice.v1", "offline",
                               "-AppleLanguages", "(zh-Hans)", "-AppleLocale", "zh_CN"]
        app.launch()
        defer { app.terminate() }
        openSettings(requirePremiumPicker: false)
        XCTAssertTrue(app.descendants(matching: .any)["speech.custom.locked"].firstMatch.waitForExistence(timeout: 10))
        XCTAssertFalse(app.segmentedControls["speech.provider"].exists)
        XCTAssertTrue(app.buttons["speech.system.voice"].exists)
        XCTAssertFalse(app.secureTextFields["speech.fish.key"].exists)
        app.buttons["speech.save"].tap()
        XCTAssertTrue(app.descendants(matching: .any)["speech.custom.locked"].firstMatch.waitForNonExistence(timeout: 10))
    }

    private func waitForModel(_ name: String) {
        let selected = app.buttons["speech.fish.model"]
        // Native pickers can expose the selected option as a separate value or in the label.
        let predicate = NSPredicate(format: "(value == %@ OR label ENDSWITH %@) AND enabled == true", name, name)
        let updated = XCTNSPredicateExpectation(predicate: predicate, object: selected)
        XCTAssertEqual(XCTWaiter.wait(for: [updated], timeout: 8), .completed)
    }

    private func openSettings(requirePremiumPicker: Bool = true) {
        XCTAssertTrue(app.tabBars.buttons["我的"].waitForExistence(timeout: 30))
        app.tabBars.buttons["我的"].tap()
        let settings = app.buttons["profile.speech"]
        for _ in 0..<5 where !settings.isHittable { app.swipeUp() }
        XCTAssertTrue(settings.waitForExistence(timeout: 15))
        settings.tap()
        if requirePremiumPicker {
            XCTAssertTrue(app.segmentedControls["speech.provider"].waitForExistence(timeout: 15))
        }
    }

    private func capture(_ name: String) {
        print("LIBZORA_VISUAL_CHECKPOINT:\(name)")
        RunLoop.current.run(until: Date().addingTimeInterval(2))
        let screenshot = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        screenshot.name = name
        screenshot.lifetime = .keepAlways
        add(screenshot)
    }
}
