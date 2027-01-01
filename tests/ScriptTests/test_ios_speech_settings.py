"""SwiftUI composition contracts for saving from the reader sheet and profile page."""
import unittest
from pathlib import Path


SOURCE = (Path(__file__).resolve().parents[2] / "src/Libzora.Mobile.iOS/NativeUI/NativeSpeechSettings.swift").read_text(encoding="utf-8")
SAVE = SOURCE.split("private func saveSpeechSettings()", 1)[1].split("private var zhVoices", 1)[0]


class IOSSpeechSettingsTests(unittest.TestCase):
    def test_save_blocks_interaction_without_dimming_the_form_or_either_save_button(self):
        self.assertIn(".allowsHitTesting(!saving)", SOURCE)
        self.assertIn(".disabled(!ready || busy)", SOURCE)
        self.assertIn("disabled: !ready || busy,", SOURCE)
        self.assertNotIn("busy =", SAVE)
        self.assertIn("var canEdit: Bool { ready && !busy && !saving }", SOURCE)
        self.assertLess(SAVE.index("guard canEdit"), SAVE.index("saving = true"))
        self.assertLess(SAVE.index("saving = true"), SAVE.index("store.perform"))

    def test_only_success_dismisses_and_failure_unlocks_the_draft_for_retry(self):
        self.assertEqual(SAVE.count('store.command("settings.speech.save", settings)'), 1)
        self.assertNotIn("defer", SAVE)
        self.assertNotIn('apiKey = ""', SAVE)
        self.assertRegex(SAVE, r"catch \{\s+saving = false\s+throw error")
        self.assertLess(SAVE.index("throw error"), SAVE.index("if saving { close() }"))
        self.assertRegex(SOURCE, r'\.onDisappear \{\s+saving = false\s+apiKey = ""')

    def test_reappearing_or_cancelled_load_cannot_overwrite_the_draft(self):
        load = SOURCE.split(".task {", 1)[1].split(".onChange(", 1)[0]
        request = load.index('store.request("settings.speech.get")')
        self.assertLess(load.index("guard !ready"), request)
        self.assertLess(request, load.index("guard !Task.isCancelled, !ready"))
        self.assertLess(load.index("guard !Task.isCancelled, !ready"), load.index("voices = value.voices"))


if __name__ == "__main__":
    unittest.main()
