import XCTest

/// Offline UI regression against a separately installed fishmodelpreview bundle.
/// No credentials are provisioned and this suite never asks for speech synthesis.
final class NativeFishAudioModelTests: XCTestCase {
    private let app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora.fishmodelpreview")

    func testModelListDefaultAndRestartPersistenceWithoutCredentials() {
        continueAfterFailure = false
        app.launchArguments = ["--libzora-disable-restore"]
        app.launch()
        XCTAssertTrue(app.tabBars.buttons["书库"].waitForExistence(timeout: 30))
        capture("Fish模型-真实书库")
        openSettings()
        app.segmentedControls["speech.provider"].buttons["Fish Audio"].tap()
        let modelButton = app.buttons["speech.fish.model"]
        XCTAssertTrue(modelButton.waitForExistence(timeout: 10))
        XCTAssertTrue(modelButton.label.contains("S3 Pro Free"), "The original explicit model must remain the default.")
        capture("Fish模型-原默认模型")
        modelButton.tap()
        let ids = ["s3-pro-free", "s3-pro", "drama-3", "s2.1-pro", "s2-pro", "s1"]
        for id in ids {
            XCTAssertTrue(app.buttons["speech.fish.model.\(id)"].waitForExistence(timeout: 10))
        }
        capture("Fish模型-液态玻璃列表")
        let selected = app.buttons["speech.fish.model.s3-pro"]
        XCTAssertTrue(selected.isHittable)
        selected.tap()
        XCTAssertTrue(modelButton.waitForExistence(timeout: 10))
        XCTAssertTrue(modelButton.label.contains("S3 Pro"))
        app.buttons["speech.save"].tap()
        app.terminate()
        app.launch()
        XCTAssertTrue(app.tabBars.buttons["我的"].waitForExistence(timeout: 30))
        openSettings()
        XCTAssertTrue(app.buttons["speech.fish.model"].waitForExistence(timeout: 10))
        XCTAssertTrue(app.buttons["speech.fish.model"].label.contains("S3 Pro"))
        XCTAssertFalse(app.buttons["speech.fish.model"].label.contains("Free"))
        capture("Fish模型-重启保留选择")
        app.buttons["speech.fish.model"].tap()
        let s1 = app.buttons["speech.fish.model.s1"]
        for _ in 0..<4 where !s1.isHittable { app.swipeUp() }
        XCTAssertTrue(s1.isHittable)
        capture("Fish模型-S1退休提示")
        // Restore the default for a kept-open offline review fixture.
        let free = app.buttons["speech.fish.model.s3-pro-free"]
        for _ in 0..<4 where !free.isHittable { app.swipeDown() }
        XCTAssertTrue(free.isHittable)
        free.tap()
        app.buttons["speech.save"].tap()
    }

    private func openSettings() {
        app.tabBars.buttons["我的"].tap()
        let settings = app.buttons["朗读设置"]
        for _ in 0..<5 where !settings.isHittable { app.swipeUp() }
        XCTAssertTrue(settings.waitForExistence(timeout: 15))
        settings.tap()
        XCTAssertTrue(app.segmentedControls["speech.provider"].waitForExistence(timeout: 15))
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
