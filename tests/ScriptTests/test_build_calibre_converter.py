#!/usr/bin/env python3
import importlib.util
import json
import tarfile
import tempfile
import unittest
import zipfile
from pathlib import Path

SCRIPT_PATH = Path(__file__).resolve().parents[2] / "scripts" / "build-calibre-converter.py"
SPEC = importlib.util.spec_from_file_location("build_calibre_converter", SCRIPT_PATH)
assert SPEC and SPEC.loader
MOD = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MOD)


def _touch(path: Path, content: bytes = b"x") -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(content)


class BuildCalibreConverterTests(unittest.TestCase):
    def test_windows_trimming_strips_bloat_and_preserves_required_files(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            src = Path(tmp) / "Calibre2"
            out = Path(tmp) / "dist"

            # Required converter files
            _touch(src / "ebook-convert.exe", b"exe")
            _touch(src / "calibre-customize.exe", b"exe")
            _touch(src / "calibre-parallel.exe", b"exe")
            _touch(src / "app/bin/Qt6Core.dll", b"core")
            _touch(src / "app/bin/Qt6Gui.dll", b"gui")
            _touch(src / "app/bin/Qt6Widgets.dll", b"widgets")
            _touch(src / "app/bin/avif.dll", b"avif")
            _touch(src / "app/bin/dav1d.dll", b"dav1d")
            _touch(src / "app/bin/pdftohtml.exe", b"pdf")
            _touch(src / "app/bin/JxrDecApp.exe", b"jxr")
            _touch(src / "app/resources/localization/iso639.calibre_msgpack", b"iso639")
            _touch(src / "app/resources/localization/iso3166.calibre_msgpack", b"iso3166")

            # Bloat that must be removed
            _touch(src / "calibre.exe", b"gui")
            _touch(src / "ebook-viewer.exe", b"viewer")
            _touch(src / "app/bin/Qt6WebEngineCore.dll", b"0" * 1024)
            _touch(src / "app/bin/QtWebEngineProcess.exe", b"web")
            _touch(src / "app/bin/onnxruntime.dll", b"onnx")
            _touch(src / "app/bin/avcodec-61.dll", b"ffmpeg")
            _touch(src / "app/resources/localization/locales.zip", b"locales")
            _touch(src / "app/resources/content-server/index.html", b"server")

            result = MOD.build_windows(src, "x64", "9.21.0", out)
            self.assertEqual(result["name"], "calibre-converter-9.21.0-win-x64.zip")
            self.assertEqual(result["url"], "/dl/calibre/calibre-converter-9.21.0-win-x64.zip")
            self.assertEqual(len(result["sha256"]), 64)
            self.assertLess(result["trimmed_uncompressed_bytes"], result["original_uncompressed_bytes"])

            archive = out / result["name"]
            with zipfile.ZipFile(archive) as zf:
                names = set(zf.namelist())
                self.assertIn("calibre-converter/ebook-convert.exe", names)
                self.assertIn("calibre-converter/calibre-customize.exe", names)
                self.assertIn("calibre-converter/app/bin/avif.dll", names)
                self.assertIn("calibre-converter/app/bin/JxrDecApp.exe", names)
                self.assertIn("calibre-converter/app/resources/localization/iso639.calibre_msgpack", names)

                self.assertNotIn("calibre-converter/calibre.exe", names)
                self.assertNotIn("calibre-converter/ebook-viewer.exe", names)
                self.assertNotIn("calibre-converter/app/bin/Qt6WebEngineCore.dll", names)
                self.assertNotIn("calibre-converter/app/bin/onnxruntime.dll", names)
                self.assertNotIn("calibre-converter/app/bin/avcodec-61.dll", names)
                self.assertNotIn("calibre-converter/app/resources/localization/locales.zip", names)

    def test_linux_trimming_preserves_iso_msgpack_and_strips_webengine(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            src = Path(tmp) / "calibre-linux"
            out = Path(tmp) / "dist"
            manifest_path = Path(tmp) / "entry.json"

            _touch(src / "ebook-convert", b"#!/bin/sh\necho 9.21.0\n")
            _touch(src / "calibre-customize", b"bin")
            _touch(src / "lib/libavif.so.16", b"avif")
            _touch(src / "resources/localization/iso639.calibre_msgpack", b"iso")
            _touch(src / "lib/libQt6WebEngineCore.so.6", b"webengine")
            _touch(src / "lib/libonnxruntime.so.1", b"onnx")
            _touch(src / "lib/libavcodec.so.61", b"ffmpeg")
            _touch(src / "resources/localization/locales.zip", b"locales")
            _touch(src / "calibre", b"gui")

            rc = MOD.main([
                "--platform", "linux",
                "--arch", "x64",
                "--version", "9.21.0",
                "--input", str(src),
                "--output", str(out),
                "--manifest-entry", str(manifest_path),
            ])
            self.assertEqual(rc, 0)

            entry = json.loads(manifest_path.read_text(encoding="utf-8"))
            self.assertEqual(entry["name"], "calibre-converter-9.21.0-linux-x64.tar.xz")
            self.assertEqual(entry["url"], "/dl/calibre/calibre-converter-9.21.0-linux-x64.tar.xz")

            with tarfile.open(out / entry["name"], "r:xz") as tf:
                names = set(tf.getnames())
                self.assertIn("calibre-converter/ebook-convert", names)
                self.assertIn("calibre-converter/lib/libavif.so.16", names)
                self.assertIn("calibre-converter/resources/localization/iso639.calibre_msgpack", names)
                self.assertNotIn("calibre-converter/lib/libQt6WebEngineCore.so.6", names)
                self.assertNotIn("calibre-converter/lib/libonnxruntime.so.1", names)
                self.assertNotIn("calibre-converter/lib/libavcodec.so.61", names)
                self.assertNotIn("calibre-converter/resources/localization/locales.zip", names)
                self.assertNotIn("calibre-converter/calibre", names)

    def test_macos_remove_patterns_keep_required_runtime_items(self) -> None:
        patterns = MOD.MACOS_REMOVE_PATTERNS
        # Must never delete libavif, utils.app, or the whole localization folder
        self.assertFalse(any("libav*" in p for p in patterns))
        self.assertNotIn("utils.app", patterns)
        self.assertNotIn("ebook-viewer.app", patterns)
        self.assertNotIn("Resources/resources/localization", patterns)
        self.assertIn("Resources/resources/localization/locales.zip", patterns)
        self.assertIn(
            "ebook-viewer.app/Contents/ebook-edit.app/Contents/headless.app/Contents/SharedSupport",
            patterns,
        )

    def test_merge_bundles_verifies_archives_and_combines_architectures(self):
        spec = importlib.util.spec_from_file_location("merge_calibre", SCRIPT_PATH.parent / "merge-calibre-bundles.py")
        merge = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(merge)
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            output = root / "combined"
            for arch in ["x64", "arm64"]:
                source = root / arch
                source.mkdir()
                archive = source / f"calibre-converter-9.21.0-osx-{arch}.tar.xz"
                archive.write_bytes(arch.encode())
                item = {"name": archive.name, "size": archive.stat().st_size, "sha256": MOD.sha256_file(archive)}
                (source / "manifest.json").write_text(json.dumps({"version": "9.21.0", "files": [item]}))
                merge.merge(source, output)
            result = json.loads((output / "manifest.json").read_text())
            self.assertEqual(len(result["files"]), 2)
            self.assertTrue((output / "SHA256SUMS.txt").exists())
            archive.write_bytes(b"tampered")
            with self.assertRaisesRegex(ValueError, "SHA-256"):
                merge.merge(source, root / "invalid")

    def test_installers_do_not_prepare_converter_or_remove_existing_installs(self):
        root = SCRIPT_PATH.parent.parent
        windows = (root / "installer/Libzora.iss").read_text(encoding="utf-8-sig")
        macos = (root / "scripts/macos/LibzoraInstaller.swift").read_text(encoding="utf-8")
        linux = (root / "scripts/build-linux-release.sh").read_text()
        self.assertNotIn("--install-bundled-converter", windows + macos + linux)
        self.assertNotIn("Calibre", windows.split("[InstallDelete]")[1].split("[Files]")[0])
        self.assertIn('Description: "{cm:LaunchProgram', windows)
        self.assertIn("Check: WizardSilent", windows)
        self.assertNotIn("prepareBundledConverter", macos)
        self.assertNotIn("DEBIAN/postinst", linux)
        # Only the read-only package inspection may reference this installed path.
        references = [line.strip() for line in linux.splitlines() if "/opt/libzora/Calibre" in line]
        self.assertEqual(references, ['tar -xOf - ./opt/libzora/CalibreConverter/manifest.json > "$work_root/deb.json"'])
        self.assertNotIn("Suggests: calibre", linux)

    def test_build_entrypoints_only_stage_pins_after_merge_before_packaging_or_signing(self):
        for file, last_merge, package in [
            ("Build-Release.ps1", "Merge-McpPayload -AppPayloadDirectory", "Compress-Archive"),
            ("build-macos-release.sh", "merge-mcp-payload.py", 'sign_macos_app "$app_root"'),
            ("build-linux-release.sh", "merge-mcp-payload.py", 'tar -C "$publish_root"'),
        ]:
            with self.subTest(file=file):
                content = (SCRIPT_PATH.parent / file).read_text()
                split = content.index("calibre-components.py")
                self.assertNotIn("bundle-calibre-converter.py", content)
                self.assertNotIn("split-calibre-components.py", content)
                self.assertLess(content.index(last_merge), split)
                self.assertLess(split, content.index(package))
                self.assertIn("--payload", content[split:content.index(package)])


if __name__ == "__main__":
    unittest.main()
