#!/usr/bin/env python3
"""Offline CLI tests using a miniature source tree and synthetic iOS bundles."""

from __future__ import annotations

from pathlib import Path
import plistlib
import shutil
import subprocess
import sys
import tempfile
import unittest
import warnings
import zipfile


ROOT = Path(__file__).resolve().parents[2]
FONT = "Assets/Fonts/KingHwaOldSong-v3.0.ttf"
LICENSE = "Assets/Fonts/KingHwaOldSong-LICENSE.txt"
IMAGE = "ReadingCompanions/fox.png"
WIDGET = "PlugIns/AlternateName.appex/"
PAYLOAD = "Payload/PrivateFixture.app/"


def write(path: Path, data: bytes):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)


def widget_info(**extra):
    return plistlib.dumps({"NSExtension": {"NSExtensionPointIdentifier": "com.apple.widgetkit-extension"}, **extra})


class IOSBundleSizeTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.script = self.root / "scripts/check-ios-bundle-size.py"
        self.script.parent.mkdir()
        shutil.copyfile(ROOT / "scripts" / self.script.name, self.script)
        self.app = self.root / "PrivateFixture.app"
        self.ipa = self.root / "PrivateFixture.ipa"
        self.files = {
            FONT: b"mock font" * 150000,
            LICENSE: b"mock permission",
            IMAGE: b"mock fox png",
            "ReadingCompanions/cat.png": b"mock cat png",
        }
        for name, data in self.files.items():
            if name.startswith("ReadingCompanions/"):
                source = self.root / "src/Libzora.Widgets/CompanionAssets" / Path(name).name
            else:
                source = self.root / "src/Libzora.App" / name
            write(source, data)
        self.files.update({
            "Info.plist": plistlib.dumps({"UIAppFonts": [FONT], "CFBundleExecutable": "PrivateFixture"},
                                          fmt=plistlib.FMT_BINARY),
            "PrivateFixture": b"mock executable",
            WIDGET + "Info.plist": widget_info(),
            WIDGET + "Widget": b"mock extension",
        })

    def make_app(self):
        for name, data in self.files.items():
            write(self.app / name, data)

    def make_ipa(self):
        with zipfile.ZipFile(self.ipa, "w", zipfile.ZIP_DEFLATED) as archive:
            archive.writestr("SwiftSupport/ignored", (self.root / "src/Libzora.App" / FONT).read_bytes())
            for name, data in self.files.items():
                archive.writestr(PAYLOAD + name, data)
            return sum(entry.compress_size for entry in archive.infolist() if entry.filename.startswith(PAYLOAD))

    def check(self, *args, code=0):
        run = subprocess.run([sys.executable, "-I", str(self.script), *map(str, args)],
                             cwd=self.root, capture_output=True, text=True)
        output = run.stdout + run.stderr
        self.assertEqual(code, run.returncode, output)
        self.assertNotIn("PrivateFixture", output)
        self.assertNotIn(str(self.root), output)
        self.assertNotIn("Traceback", output)
        return output

    def test_local_app_without_widget_and_non_resource_duplicates(self):
        self.files = {name: data for name, data in self.files.items() if not name.startswith(WIDGET)}
        for index in range(3):
            self.files[f"PrivateFixture-{index}"] = b"same"
        self.make_app()
        output = self.check("--app", self.app)
        self.assertIn("estimates", output)
        self.assertIn("groups=1, extra copies): files=2 bytes=8 ", output)
        self.assertIn("0 violations (strict)", output)

    def test_ipa_counts_only_main_tree_and_does_not_extract(self):
        self.files["Frameworks/libpdfium.framework/libpdfium"] = b"mock framework"
        compressed = self.make_ipa()
        before = set(self.root.rglob("*"))
        output = self.check("--ipa", self.ipa)
        self.assertEqual(before, set(self.root.rglob("*")))
        self.assertIn(f"IPA bytes (whole archive)={self.ipa.stat().st_size}", output)
        self.assertIn(f"App total: files={len(self.files)} bytes={sum(map(len, self.files.values()))} "
                      f"compressed_bytes={compressed}", output)
        self.assertIn("ReadingCompanions: files=2", output)
        self.assertIn("Main executable: files=1", output)
        self.assertIn("PDFium: files=1", output)
        self.assertIn("WidgetKit: files=2", output)
        self.assertIn("groups=0", output)

    def test_duplicate_size_uses_widget_compression(self):
        self.make_ipa()
        with zipfile.ZipFile(self.ipa, "a") as archive:
            archive.writestr(PAYLOAD + WIDGET + IMAGE, self.files[IMAGE], zipfile.ZIP_STORED)
        size = len(self.files[IMAGE])
        output = self.check("--ipa", self.ipa, code=1)
        self.assertIn(f"groups=1, extra copies): files=1 bytes={size} compressed_bytes={size}", output)

    def test_missing_or_changed_source_resources(self):
        for name in (FONT, LICENSE, IMAGE):
            with self.subTest(name=name):
                original = self.files.pop(name)
                self.make_ipa()
                self.assertIn("missing " + name, self.check("--ipa", self.ipa, code=1))
                self.files[name] = original[:-1] + b"!"
                self.make_ipa()
                self.assertIn("SHA-256 mismatch for " + name, self.check("--ipa", self.ipa, code=1))
                self.files[name] = original

    def test_renamed_copies_anywhere_and_report_only(self):
        self.files[WIDGET + "PrivateFixture.dat"] = self.files[FONT]
        self.files[WIDGET + "AnotherFile"] = self.files[IMAGE]
        self.files["Old/Copy"] = self.files[LICENSE]
        self.make_ipa()
        output = self.check("--ipa", self.ipa, code=1)
        for name in (FONT, IMAGE, LICENSE):
            self.assertIn("duplicate " + name, output)
        self.assertIn("groups=3, extra copies): files=3", output)
        report = self.check("--ipa", self.ipa, "--report-only")
        self.assertEqual(output.replace("(strict)", "(report-only)"), report)

    def test_stale_resources_are_detected_even_if_bytes_changed(self):
        self.files[WIDGET + "Fonts/KingHwaOldSong-v3.0.ttf"] = b"old font"
        self.files[WIDGET + IMAGE] = b"old image"
        self.files["ReadingCompanions/old.png"] = b"removed image"
        self.make_app()
        output = self.check("--app", self.app, code=1)
        self.assertIn("extension still contains a shared resource (2 files)", output)
        self.assertIn("unexpected main app ReadingCompanions PNG", output)

    def test_registration_checked_in_each_bundle_without_disclosing_plist_data(self):
        self.files[WIDGET + "Info.plist"] = widget_info(UIAppFonts=["Fonts/PrivateFixture.ttf"])
        self.make_app()
        self.assertIn("invalid extension UIAppFonts", self.check("--app", self.app, code=1))
        write(self.app / WIDGET / "Info.plist", widget_info())
        for fonts in ([], FONT, [FONT, "PrivateFixture.ttf"]):
            with self.subTest(fonts=fonts):
                write(self.app / "Info.plist", plistlib.dumps({"UIAppFonts": fonts}))
                self.assertIn("invalid main app UIAppFonts", self.check("--app", self.app, code=1))
        write(self.app / "Info.plist", b"PrivateFixture invalid plist")
        self.assertIn("invalid main app Info.plist", self.check("--app", self.app, code=1))

    def test_report_only_does_not_hide_bad_inputs(self):
        self.ipa.write_bytes(b"bad archive")
        self.check("--ipa", self.ipa, "--report-only", code=2)
        for entry in (PAYLOAD + FONT, PAYLOAD + "../PrivateFixture", "Payload/Other.app/Info.plist"):
            with self.subTest(entry=entry), warnings.catch_warnings():
                warnings.simplefilter("ignore", UserWarning)
                self.make_ipa()
                with zipfile.ZipFile(self.ipa, "a") as archive:
                    archive.writestr(entry, b"PrivateFixture")
                self.check("--ipa", self.ipa, "--report-only", code=2)

    def test_app_does_not_follow_symlinks(self):
        self.make_app()
        (self.app / "link").symlink_to(self.script)
        self.check("--app", self.app, code=2)

    def test_requires_exactly_one_bundle(self):
        self.check(code=2)
        self.check("--app", self.app, "--ipa", self.ipa, code=2)


if __name__ == "__main__":
    unittest.main()
