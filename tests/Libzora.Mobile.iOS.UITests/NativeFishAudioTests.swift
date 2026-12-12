import XCTest

/// Opt-in live-service check. Provision the device-only Keychain credential locally;
/// this suite never reads, prints, types or embeds an API key.
final class NativeFishAudioTests: XCTestCase {
    func testSavedKeySettingsAndChineseBookPlayback() throws {
        continueAfterFailure = false
        let app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora")
        app.launchArguments = ["--libzora-disable-restore"]
        app.launch()
        XCTAssertTrue(app.tabBars.buttons["我的"].waitForExistence(timeout: 30))
        app.tabBars.buttons["我的"].tap()
        let settings = app.buttons["profile.speech"]
        for _ in 0..<4 {
            if settings.isHittable { break }
            app.swipeUp()
        }
        XCTAssertTrue(settings.waitForExistence(timeout: 10))
        settings.tap()
        let provider = app.segmentedControls["speech.provider"]
        XCTAssertTrue(provider.waitForExistence(timeout: 10))
        provider.buttons["Fish Audio"].tap()
        let keyField = app.secureTextFields["speech.fish.key"]
        XCTAssertTrue(keyField.waitForExistence(timeout: 5))
        XCTAssertTrue(app.staticTexts["API Key 仅保存在本机安全存储中，不会显示已保存的密钥。"].exists,
                      "Provision a Fish Audio credential in the app's device-only Keychain before this opt-in test.")
        app.buttons["speech.fish.voice.faccba1a8ac54016bcfc02761285e67f"].tap()
        capture("Fish-Audio-设置", app: app)
        app.buttons["speech.save"].tap()
        XCTAssertTrue(app.tabBars.buttons["书库"].waitForExistence(timeout: 10))
        app.tabBars.buttons["书库"].tap()
        let book = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.' AND label CONTAINS %@", "额尔古纳河右岸")).firstMatch
        for _ in 0..<12 {
            if book.exists && book.isHittable { break }
            app.swipeUp()
        }
        XCTAssertTrue(book.waitForExistence(timeout: 10) && book.isHittable)
        book.tap()
        let read = app.buttons["book.read"]
        if read.waitForExistence(timeout: 2) { read.tap() }
        let page = app.descendants(matching: .any)["reader.page"]
        XCTAssertTrue(page.waitForExistence(timeout: 40))
        let listen = app.buttons["reader.听书"]
        reveal(listen, app: app)
        // Move beyond the cover/front matter to a Chinese prose page.
        let next = app.buttons["下一章或下一页"]
        if next.exists && next.isHittable { next.tap() }
        reveal(listen, app: app)
        XCTAssertTrue(listen.waitForExistence(timeout: 5))
        listen.tap()
        if app.alerts["听书隐私授权"].waitForExistence(timeout: 1) { app.alerts["听书隐私授权"].buttons["同意并继续"].tap() }
        let dock = app.buttons["reader.speech.dock"]
        let pause = app.buttons["reader.speech.pause"]
        // The pause icon also exists while generating. Only a successful pause
        // proves the shared service actually reached Playing (not merely waiting).
        XCTAssertTrue(wait(100) {
            if dock.exists && dock.isHittable { dock.tap() }
            if pause.exists && pause.isHittable && pause.label == "暂停朗读" { pause.tap() }
            return pause.exists && pause.label == "继续朗读"
        }, "Fish Audio must produce playable audio, not just a generating toolbar.")
        capture("Fish-Audio-暂停", app: app)
        pause.tap()
        XCTAssertTrue(wait(5) { pause.label == "暂停朗读" })
        capture("Fish-Audio-中文朗读", app: app)
        app.buttons["reader.speech.stop"].tap()
        XCTAssertTrue(wait(10) { !pause.exists && !dock.exists })
    }

    func testCloudSynthesisNoticeIsOnlyShownForFishAudio() {
        continueAfterFailure = false
        let app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora")
        app.launchArguments = ["--libzora-disable-restore"]
        app.launch()
        openSpeechSettings(app)
        let provider = app.segmentedControls["speech.provider"]
        let notice = app.staticTexts["speech.fish.cloudNotice"]
        provider.buttons["系统语音"].tap()
        XCTAssertTrue(wait(5) { !notice.exists })
        provider.buttons["Fish Audio"].tap()
        XCTAssertTrue(notice.waitForExistence(timeout: 5))
        XCTAssertEqual(notice.label, "朗读文本会发送到 Fish Audio 云端合成。")
        for _ in 0..<3 {
            if notice.isHittable { break }
            app.swipeUp()
        }
        XCTAssertTrue(notice.isHittable)
        capture("Fish-Audio-云端合成提示", app: app)
    }

    func testCustomVoicePersistsAndDeleteRequiresConfirmation() throws {
        continueAfterFailure = false
        let app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora")
        let id = UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased()
        app.launchArguments = ["--libzora-disable-restore"]
        app.launch()
        openSpeechSettings(app)
        app.segmentedControls["speech.provider"].buttons["Fish Audio"].tap()
        let name = app.textFields["speech.fish.custom.name"]
        let voiceId = app.textFields["speech.fish.custom.id"]
        for _ in 0..<6 {
            if name.exists && name.isHittable { break }
            app.swipeUp()
        }
        XCTAssertTrue(name.waitForExistence(timeout: 5))
        name.tap()
        name.typeText("自定义音色验证")
        let keyboardDone = app.buttons["完成"]
        XCTAssertTrue(keyboardDone.waitForExistence(timeout: 5))
        keyboardDone.tap()
        for _ in 0..<3 {
            if voiceId.isHittable { break }
            app.swipeUp()
        }
        voiceId.tap()
        voiceId.typeText(id)
        XCTAssertTrue(keyboardDone.waitForExistence(timeout: 5))
        keyboardDone.tap()
        app.buttons["speech.fish.custom.add"].tap()
        let row = app.buttons["speech.fish.custom.\(id)"]
        XCTAssertTrue(row.waitForExistence(timeout: 10))
        capture("Fish-Audio-自定义音色", app: app)
        app.buttons["speech.save"].tap()
        app.terminate()
        app.launch()
        openSpeechSettings(app)
        for _ in 0..<6 {
            if row.exists && row.isHittable { break }
            app.swipeUp()
        }
        XCTAssertTrue(row.exists, "Custom voices must survive relaunch.")
        let delete = app.buttons["speech.fish.delete.\(id)"]
        delete.tap()
        let confirmation = app.alerts["删除自定义音色"]
        XCTAssertTrue(confirmation.waitForExistence(timeout: 5))
        XCTAssertTrue(row.exists, "Opening the confirmation must not remove the voice.")
        capture("Fish-Audio-删除自定义音色确认", app: app)
        confirmation.buttons["取消"].tap()
        XCTAssertTrue(row.exists)
        delete.tap()
        confirmation.buttons["确认删除"].tap()
        XCTAssertTrue(wait(10) { !row.exists })
        app.buttons["speech.save"].tap()
    }

    /// Offline fixture: import a ten-sentence synthetic EPUB titled "TTS Timing Fixture"
    /// into a dedicated simulator, then retrieve Documents/tts-buffer-metrics.log.
    func testOfflineStartupBufferTiming() throws {
        continueAfterFailure = false
        let app = XCUIApplication(bundleIdentifier: "com.kingstacker.libzora")
        app.launchArguments = ["--libzora-disable-restore", "--libzora-test-tts-buffer"]
        app.launch()
        if app.buttons["welcome.skip"].waitForExistence(timeout: 5) {
            app.buttons["welcome.skip"].tap()
            app.buttons["welcome.agree.toggle"].tap()
            app.buttons["welcome.accept"].tap()
        }
        XCTAssertTrue(app.tabBars.buttons["书库"].waitForExistence(timeout: 30))
        let book = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH 'book.' AND label CONTAINS %@", "TTS Timing Fixture")).firstMatch
        for _ in 0..<20 {
            if book.exists && book.isHittable { break }
            app.swipeUp()
        }
        XCTAssertTrue(book.exists && book.isHittable)
        book.tap()
        XCTAssertTrue(app.descendants(matching: .any)["reader.page"].waitForExistence(timeout: 40))
        let listen = app.buttons["reader.听书"]
        reveal(listen, app: app)
        XCTAssertTrue(listen.exists && listen.isHittable)
        print("LIBZORA_TTS_CLICK_UNIX_MS:\(Int64(Date().timeIntervalSince1970 * 1000))")
        listen.tap()
        if app.alerts["听书隐私授权"].waitForExistence(timeout: 1) { app.alerts["听书隐私授权"].buttons["同意并继续"].tap() }
        XCTAssertTrue(app.buttons["reader.speech.pause"].waitForExistence(timeout: 10))
        // Ten 800ms tone files; allow synthesis and platform scheduling overhead.
        RunLoop.current.run(until: Date().addingTimeInterval(14))
        print("LIBZORA_VISUAL_CHECKPOINT:TTS-buffer-offline")
        let attachment = XCTAttachment(screenshot: app.screenshot())
        attachment.name = "TTS-buffer-offline"
        attachment.lifetime = .keepAlways
        add(attachment)
        RunLoop.current.run(until: Date().addingTimeInterval(2))
        let dock = app.buttons["reader.speech.dock"]
        if dock.exists && dock.isHittable { dock.tap() }
        let stop = app.buttons["reader.speech.stop"]
        if stop.exists && stop.isHittable { stop.tap() }
    }

    private func openSpeechSettings(_ app: XCUIApplication) {
        XCTAssertTrue(app.tabBars.buttons["我的"].waitForExistence(timeout: 30))
        app.tabBars.buttons["我的"].tap()
        let settings = app.buttons["profile.speech"]
        for _ in 0..<4 {
            if settings.isHittable { break }
            app.swipeUp()
        }
        XCTAssertTrue(settings.waitForExistence(timeout: 10))
        settings.tap()
        XCTAssertTrue(app.segmentedControls["speech.provider"].waitForExistence(timeout: 10))
    }

    private func reveal(_ target: XCUIElement, app: XCUIApplication) {
        for y in [0.18, 0.45, 0.62] {
            if target.exists && target.isHittable { return }
            app.windows.firstMatch.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: y)).tap()
            let closeImage = app.buttons["reader.media.close"]
            if closeImage.waitForExistence(timeout: 0.5) { closeImage.tap() }
            if target.waitForExistence(timeout: 1.5) { return }
        }
    }

    private func wait(_ timeout: TimeInterval, _ condition: () -> Bool) -> Bool {
        let deadline = Date().addingTimeInterval(timeout)
        repeat {
            if condition() { return true }
            RunLoop.current.run(until: Date().addingTimeInterval(0.3))
        } while Date() < deadline
        return condition()
    }

    private func capture(_ title: String, app: XCUIApplication) {
        print("LIBZORA_VISUAL_CHECKPOINT:\(title)")
        let attachment = XCTAttachment(screenshot: app.screenshot())
        attachment.name = title
        attachment.lifetime = .keepAlways
        add(attachment)
        RunLoop.current.run(until: Date().addingTimeInterval(2))
    }
}
