"""Exercise the real iOS catalog CLI against isolated, synthetic source trees."""
import json
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest


CHECKER = Path(__file__).with_name("check-ios-localization.py")
LANGUAGES = ("en-US", "zh-Hant", "ja-JP", "de-DE", "fr-FR", "ko-KR", "es-ES", "it-IT", "pt-BR")
SOURCE = "已恢复 {0}"
CATALOG = {SOURCE: "Restored {0}", "取消": "Cancel"}


class LocalizationTests(unittest.TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.catalogs = self.root / "src/Libzora.Mobile/Localization"
        self.catalogs.mkdir(parents=True)
        for language in LANGUAGES:
            self.write(language, CATALOG)
        shared = self.root / "src/Libzora.App/Resources"
        shared.mkdir(parents=True)
        for language in ("zh-CN", "en-US"):
            (shared / f"Strings.{language}.axaml").write_text("<Resources/>", encoding="utf-8")
        ios = self.root / "src/Libzora.Mobile.iOS"
        (ios / "NativeUI").mkdir(parents=True)
        self.swift = ios / "NativeUI/Example.swift"
        self.swift.write_text(f'L("{SOURCE}", 1)', encoding="utf-8")
        (ios / "IOSNativeFrontend.Example.cs").write_text('UiText.Get("取消")', encoding="utf-8")

    def write(self, language, data):
        path = self.catalogs / f"Strings.{language}.json"
        path.write_text(json.dumps(data), encoding="utf-8")
        return path

    def check(self, want, *args):
        result = subprocess.run([sys.executable, "-I", str(CHECKER), "--root", str(self.root), *args],
                                capture_output=True, text=True, check=False)
        self.assertEqual(want, result.returncode, result.stdout + result.stderr)
        self.assertNotIn("Traceback", result.stderr)
        return result.stdout

    def test_deferred_missing_requires_valid_english_and_is_reported(self):
        self.check(0, "--strict")
        self.write("fr-FR", {"取消": "Annuler"})
        self.assertIn("[fr-FR] 1 missing", self.check(0))
        self.assertIn("[fr-FR] missing translation", self.check(1, "--strict"))
        self.write("en-US", {"取消": "Cancel"})
        self.assertIn("missing English translation", self.check(1))
        for value in (" ", "Restored {1}", "未翻译 {0}"):
            with self.subTest(english=value):
                self.write("en-US", {SOURCE: value, "取消": "Cancel"})
                self.assertIn("Invalid localization catalog", self.check(1))

    def test_simplified_source_and_active_native_and_backend_keys_stay_required(self):
        self.write("zh-Hant", {"取消": "取消"})
        self.assertIn("[zh-Hant] missing translation", self.check(1))
        self.write("zh-Hant", {SOURCE: "已恢復 {0}"})
        self.assertIn("[zh-Hant] missing translation", self.check(1))
        self.write("zh-Hant", CATALOG)
        self.swift.write_text('Text("未本地化")', encoding="utf-8")
        self.assertIn("UI string is not localized", self.check(1))

    def test_existing_deferred_entries_cannot_hide_behind_fallback(self):
        for value in (" ", None, 2, "復原 {0}", "Restored {1}", "Restored {0} {0}", "Restored {0} {"):
            with self.subTest(value=value):
                self.write("fr-FR", {SOURCE: value})
                self.assertIn("Invalid localization catalog", self.check(1))
        self.write("fr-FR", {**CATALOG, "旧键 {0}": "Missing argument"})
        self.assertIn("formatting arguments differ", self.check(1))

    def test_broken_or_deleted_catalog_is_not_a_deferred_translation(self):
        path = self.write("ko-KR", CATALOG)
        for invalid in ("{", "[]", "{}", '{"a":"x","a":"y"}'):
            path.write_text(invalid, encoding="utf-8")
            self.assertIn("Invalid localization catalog", self.check(1))
        path.unlink()
        self.assertIn("missing catalog", self.check(1))


if __name__ == "__main__":
    unittest.main()
