#!/usr/bin/env python3
"""Build trimmed headless Calibre converter packages for Libzora.

Strips GUI apps, QtWebEngine/Chromium (~454 MB), ONNX/Piper TTS (~62 MB),
FFmpeg/QtMultimedia (~51 MB), unused Qt/PyQt6 modules, UI locale translations
(while keeping iso639/iso3166 metadata), and unused CLI launchers so only
`ebook-convert`, `calibre-customize`, `calibre-parallel`, `ebook-meta`,
`calibre-debug`, and required format/image helpers remain.

PDF output is handled natively by Libzora's own layout engine (`EpubToPdfService`),
so QtWebEngine is not needed by the trimmed converter.

See docs/cross-platform.md for preparing and pinning the build inputs.
"""

from __future__ import annotations

import argparse
import glob
import hashlib
import json
import os
import platform
import plistlib
import shutil
import subprocess
import sys
import tarfile
import tempfile
import zipfile
from pathlib import Path

FAT_MAGICS = (b"\xca\xfe\xba\xbe", b"\xbe\xba\xfe\xca", b"\xca\xfe\xba\xbf", b"\xbf\xba\xfe\xca")
MACHO64_MAGICS = (b"\xcf\xfa\xed\xfe", b"\xfe\xed\xfa\xcf")

MACOS_REMOVE_PATTERNS = [
    # Nested Chromium/WebEngine data inside headless.app (63 MB), keeping the
    # headless.app/Contents/MacOS/calibre-parallel shell itself (312 KB).
    "ebook-viewer.app/Contents/ebook-edit.app/Contents/headless.app/Contents/SharedSupport",
    "ebook-viewer.app/Contents/_CodeSignature",
    "ebook-viewer.app/Contents/ebook-edit.app/Contents/_CodeSignature",
    "ebook-viewer.app/Contents/ebook-edit.app/Contents/headless.app/Contents/_CodeSignature",
    # WebEngine & WebChannel (~456 MB)
    "Frameworks/QtWebEngineCore.framework",
    "Frameworks/QtWebEngineWidgets.framework",
    "Frameworks/QtWebEngineQuick.framework",
    "Frameworks/QtWebChannel.framework",
    # ONNX / Piper / Espeak TTS (~62 MB)
    "Frameworks/plugins/seq2seq.so",  # Editor-only plugin requires the removed ONNX library.
    "Frameworks/libonnxruntime*.dylib",
    "Frameworks/libespeak-ng*.dylib",
    "Frameworks/QtTextToSpeech.framework",
    "Resources/espeak-ng-data",
    "PlugIns/texttospeech",
    # FFmpeg / Multimedia (~51 MB); keep libavif + libdav1d (needed by avif.so)
    "Frameworks/libavcodec*.dylib",
    "Frameworks/libavfilter*.dylib",
    "Frameworks/libavformat*.dylib",
    "Frameworks/libavutil*.dylib",
    "Frameworks/libavdevice*.dylib",
    "Frameworks/libswscale*.dylib",
    "Frameworks/libswresample*.dylib",
    "Frameworks/libpostproc*.dylib",
    "Frameworks/QtMultimedia*.framework",
    "Frameworks/QtSpatialAudio.framework",
    "PlugIns/multimedia",
    # Unused Qt frameworks (keep QtCore, QtGui, QtWidgets, QtSvg, QtNetwork)
    "Frameworks/QtQuick*.framework",
    "Frameworks/QtQml*.framework",
    "Frameworks/QtOpenGL*.framework",
    "Frameworks/QtPositioning*.framework",
    "Frameworks/QtSensors*.framework",
    "Frameworks/QtSql*.framework",
    "Frameworks/QtConcurrent*.framework",
    "Frameworks/QtPdf*.framework",
    "PlugIns/sqldrivers",
    "PlugIns/styles",
    "PlugIns/tls",
    "PlugIns/imageformats/libqpdf.dylib",
    # Unused PyQt6 and native plugins
    "Frameworks/plugins/PyQt6.QtWebEngine*.so",
    "Frameworks/plugins/PyQt6.QtWebChannel.so",
    "Frameworks/plugins/PyQt6.QtQuick*.so",
    "Frameworks/plugins/PyQt6.QtQml*.so",
    "Frameworks/plugins/PyQt6.QtMultimedia*.so",
    "Frameworks/plugins/PyQt6.QtSpatialAudio.so",
    "Frameworks/plugins/PyQt6.QtOpenGL*.so",
    "Frameworks/plugins/PyQt6.QtSensors.so",
    "Frameworks/plugins/PyQt6.QtPositioning.so",
    "Frameworks/plugins/PyQt6.QtSql.so",
    "Frameworks/plugins/PyQt6.QtPdf*.so",
    "Frameworks/plugins/PyQt6.QtTextToSpeech.so",
    "Frameworks/plugins/PyQt6.QtPrintSupport.so",
    "Frameworks/plugins/PyQt6.QtSvgWidgets.so",
    "Frameworks/plugins/PyQt6.QtTest.so",
    "Frameworks/plugins/pictureflow.so",
    "Frameworks/plugins/progress_indicator.so",
    "Frameworks/plugins/_test*.so",
    "Frameworks/plugins/piper*.so",
    "Frameworks/plugins/libmtp*.so",
    "Frameworks/plugins/libusb.so",
    "Frameworks/plugins/hunspell.so",
    "Frameworks/plugins/unrardll.unrar.so",
    "Frameworks/plugins/ffmpeg.so",
    # Unused device / spellcheck / unrar dylibs
    "Frameworks/libhunspell*.dylib",
    "Frameworks/libmtp*.dylib",
    "Frameworks/libusb*.dylib",
    "Frameworks/libunrar*.dylib",
    # Unused CLI launchers (keep ebook-convert, calibre-customize, calibre-parallel, ebook-meta, calibre-debug)
    "MacOS/calibre",
    "MacOS/calibre-complete",
    "MacOS/calibre-server",
    "MacOS/calibre-smtp",
    "MacOS/calibredb",
    "MacOS/ebook-device",
    "MacOS/ebook-edit",
    "MacOS/ebook-polish",
    "MacOS/ebook-viewer",
    "MacOS/fetch-ebook-metadata",
    "MacOS/lrf2lrs",
    "MacOS/lrfviewer",
    "MacOS/lrs2lrf",
    "MacOS/markdown-calibre",
    "MacOS/web2disk",
    # Unused GUI/server/recipe/locale assets (keep iso639/iso3166/stats msgpacks)
    "Resources/Assets.car",
    "Resources/*.icns",
    "Resources/resources/content-server",
    "Resources/resources/builtin_recipes.zip",
    "Resources/resources/builtin_recipes.xml",
    "Resources/resources/viewer.js",
    "Resources/resources/viewer.js.map",
    "Resources/resources/viewer.html",
    "Resources/resources/editor.js",
    "Resources/resources/editor-help",
    "Resources/resources/stylelint-bundle.min.js",
    "Resources/resources/rapydscript",
    "Resources/resources/quick_start",
    "Resources/resources/mathjax",
    "Resources/resources/images",
    "Resources/resources/icons.rcc",
    "Resources/resources/dictionaries",
    "Resources/resources/localization/locales.zip",
    "Resources/resources/piper-voices.json",
    "Resources/resources/changelog.json",
    "Resources/resources/ebook-convert-complete.calibre_msgpack",
    # Old signatures (replaced after thinning)
    "_CodeSignature",
    "CodeResources",
    "utils.app/Contents/_CodeSignature",
]

WINDOWS_REMOVE_PATTERNS = [
    # WebEngine / Chromium
    "app/bin/Qt6WebEngineCore.dll",
    "app/bin/Qt6WebEngineWidgets.dll",
    "app/bin/Qt6WebEngineQuick*.dll",
    "app/bin/Qt6WebChannel*.dll",
    "app/bin/QtWebEngineProcess.exe",
    "app/bin/qtwebengine_locales",
    "app/bin/resources/qtwebengine*",
    "app/bin/resources/icudtl.dat",
    "app/bin/icudtl.dat",
    "app/bin/qtwebengine*.pak",
    # TTS / ONNX / Espeak
    "app/bin/onnxruntime*.dll",
    "app/bin/espeak-ng*.dll",
    "app/bin/Qt6TextToSpeech.dll",
    "app/resources/espeak-ng-data",
    "app/bin/espeak-ng-data",
    "app/bin/plugins/texttospeech",
    # FFmpeg / Multimedia (keep avif + dav1d)
    "app/bin/avcodec*.dll",
    "app/bin/avfilter*.dll",
    "app/bin/avformat*.dll",
    "app/bin/avutil*.dll",
    "app/bin/avdevice*.dll",
    "app/bin/swscale*.dll",
    "app/bin/swresample*.dll",
    "app/bin/postproc*.dll",
    "app/bin/Qt6Multimedia*.dll",
    "app/bin/Qt6SpatialAudio.dll",
    "app/bin/plugins/multimedia",
    # Unused Qt DLLs & plugins
    "app/bin/Qt6Quick*.dll",
    "app/bin/Qt6Qml*.dll",
    "app/bin/Qt6OpenGL*.dll",
    "app/bin/Qt6Positioning*.dll",
    "app/bin/Qt6Sensors*.dll",
    "app/bin/Qt6Sql*.dll",
    "app/bin/Qt6Concurrent*.dll",
    "app/bin/Qt6Pdf*.dll",
    "app/bin/plugins/sqldrivers",
    "app/bin/plugins/imageformats/qpdf.dll",
    "app/bin/PyQt6.QtWebEngine*.pyd",
    "app/bin/PyQt6.QtWebChannel.pyd",
    "app/bin/PyQt6.QtQuick*.pyd",
    "app/bin/PyQt6.QtQml*.pyd",
    "app/bin/PyQt6.QtMultimedia*.pyd",
    "app/bin/PyQt6.QtSpatialAudio.pyd",
    "app/bin/PyQt6.QtOpenGL*.pyd",
    "app/bin/PyQt6.QtSensors.pyd",
    "app/bin/PyQt6.QtPositioning.pyd",
    "app/bin/PyQt6.QtSql.pyd",
    "app/bin/PyQt6.QtPdf*.pyd",
    "app/bin/PyQt6.QtTextToSpeech.pyd",
    "app/bin/PyQt6.QtPrintSupport.pyd",
    "app/bin/PyQt6.QtSvgWidgets.pyd",
    "app/bin/PyQt6.QtTest.pyd",
    "app/bin/pictureflow.pyd",
    "app/bin/progress_indicator.pyd",
    "app/bin/_test*.pyd",
    "app/bin/piper*.pyd",
    "app/bin/hunspell.pyd",
    "app/bin/ffmpeg.pyd",
    "app/bin/libhunspell*.dll",
    # Unused GUI launchers
    "calibre.exe",
    "calibre-server.exe",
    "calibre-smtp.exe",
    "calibredb.exe",
    "ebook-edit.exe",
    "ebook-polish.exe",
    "ebook-viewer.exe",
    "fetch-ebook-metadata.exe",
    "lrf2lrs.exe",
    "lrfviewer.exe",
    "lrs2lrf.exe",
    "markdown-calibre.exe",
    "web2disk.exe",
    # Unused resources (keep localization/iso*.calibre_msgpack & stats)
    "app/resources/content-server",
    "app/resources/builtin_recipes.zip",
    "app/resources/builtin_recipes.xml",
    "app/resources/viewer.js",
    "app/resources/viewer.js.map",
    "app/resources/viewer.html",
    "app/resources/editor.js",
    "app/resources/editor-help",
    "app/resources/stylelint-bundle.min.js",
    "app/resources/rapydscript",
    "app/resources/quick_start",
    "app/resources/mathjax",
    "app/resources/images",
    "app/resources/icons.rcc",
    "app/resources/dictionaries",
    "app/resources/localization/locales.zip",
    "app/resources/piper-voices.json",
    "app/resources/changelog.json",
    "app/resources/ebook-convert-complete.calibre_msgpack",
]

LINUX_REMOVE_PATTERNS = [
    # WebEngine / Chromium
    "lib/libQt6WebEngineCore*",
    "lib/libQt6WebEngineWidgets*",
    "lib/libQt6WebEngineQuick*",
    "lib/libQt6WebChannel*",
    "libexec/QtWebEngineProcess",
    "resources/qtwebengine*",
    "resources/icudtl.dat",
    "translations/qtwebengine_locales",
    # TTS / ONNX / Espeak
    "lib/libonnxruntime*",
    "lib/libespeak-ng*",
    "lib/libQt6TextToSpeech*",
    "share/espeak-ng-data",
    "plugins/texttospeech",
    # FFmpeg / Multimedia (keep libavif + libdav1d)
    "lib/libavcodec*",
    "lib/libavfilter*",
    "lib/libavformat*",
    "lib/libavutil*",
    "lib/libavdevice*",
    "lib/libswscale*",
    "lib/libswresample*",
    "lib/libpostproc*",
    "lib/libQt6Multimedia*",
    "lib/libQt6SpatialAudio*",
    "plugins/multimedia",
    # Unused Qt libs & plugins
    "lib/libQt6Quick*",
    "lib/libQt6Qml*",
    "lib/libQt6OpenGL*",
    "lib/libQt6Positioning*",
    "lib/libQt6Sensors*",
    "lib/libQt6Sql*",
    "lib/libQt6Concurrent*",
    "lib/libQt6Pdf*",
    "plugins/sqldrivers",
    "plugins/imageformats/libqpdf.so",
    "lib/calibre-extensions/PyQt6.QtWebEngine*.so",
    "lib/calibre-extensions/PyQt6.QtWebChannel.so",
    "lib/calibre-extensions/PyQt6.QtQuick*.so",
    "lib/calibre-extensions/PyQt6.QtQml*.so",
    "lib/calibre-extensions/PyQt6.QtMultimedia*.so",
    "lib/calibre-extensions/PyQt6.QtSpatialAudio.so",
    "lib/calibre-extensions/PyQt6.QtOpenGL*.so",
    "lib/calibre-extensions/PyQt6.QtSensors.so",
    "lib/calibre-extensions/PyQt6.QtPositioning.so",
    "lib/calibre-extensions/PyQt6.QtSql.so",
    "lib/calibre-extensions/PyQt6.QtPdf*.so",
    "lib/calibre-extensions/PyQt6.QtTextToSpeech.so",
    "lib/calibre-extensions/PyQt6.QtPrintSupport.so",
    "lib/calibre-extensions/PyQt6.QtSvgWidgets.so",
    "lib/calibre-extensions/PyQt6.QtTest.so",
    "lib/calibre-extensions/pictureflow.so",
    "lib/calibre-extensions/progress_indicator.so",
    "lib/calibre-extensions/_test*.so",
    "lib/calibre-extensions/piper*.so",
    "lib/calibre-extensions/libmtp*.so",
    "lib/calibre-extensions/libusb.so",
    "lib/calibre-extensions/hunspell.so",
    "lib/calibre-extensions/unrardll.unrar.so",
    "lib/calibre-extensions/ffmpeg.so",
    "lib/libhunspell*",
    "lib/libmtp*",
    "lib/libusb*",
    "lib/libunrar*",
    # Unused launchers
    "calibre",
    "calibre-complete",
    "calibre-server",
    "calibre-smtp",
    "calibredb",
    "ebook-device",
    "ebook-edit",
    "ebook-polish",
    "ebook-viewer",
    "fetch-ebook-metadata",
    "lrf2lrs",
    "lrfviewer",
    "lrs2lrf",
    "markdown-calibre",
    "web2disk",
    # Unused resources
    "resources/content-server",
    "resources/builtin_recipes.zip",
    "resources/builtin_recipes.xml",
    "resources/viewer.js",
    "resources/viewer.js.map",
    "resources/viewer.html",
    "resources/editor.js",
    "resources/editor-help",
    "resources/stylelint-bundle.min.js",
    "resources/rapydscript",
    "resources/quick_start",
    "resources/mathjax",
    "resources/images",
    "resources/icons.rcc",
    "resources/dictionaries",
    "resources/localization/locales.zip",
    "resources/piper-voices.json",
    "resources/changelog.json",
    "resources/ebook-convert-complete.calibre_msgpack",
]


def dir_size_bytes(path: Path) -> int:
    total = 0
    for root, _, files in os.walk(path):
        for name in files:
            fp = os.path.join(root, name)
            if not os.path.islink(fp):
                total += os.path.getsize(fp)
    return total


def remove_patterns(base: Path, patterns: list[str]) -> int:
    removed = 0
    for pattern in patterns:
        for match in glob.glob(str(base / pattern)):
            if os.path.isdir(match) and not os.path.islink(match):
                shutil.rmtree(match)
            else:
                os.remove(match)
            removed += 1
    return removed


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with open(path, "rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def thin_macos_bundle(app_path: Path, target_arch: str) -> int:
    lipo_arch = "arm64" if target_arch == "arm64" else "x86_64"
    thinned = 0
    for root, _, files in os.walk(app_path):
        for name in files:
            fp = os.path.join(root, name)
            if os.path.islink(fp):
                continue
            try:
                with open(fp, "rb") as handle:
                    magic = handle.read(4)
            except OSError:
                continue
            if magic not in FAT_MAGICS:
                continue
            tmp = fp + f".{lipo_arch}"
            res = subprocess.run(["lipo", fp, "-thin", lipo_arch, "-output", tmp], capture_output=True)
            if res.returncode == 0:
                st = os.stat(fp)
                os.replace(tmp, fp)
                os.chmod(fp, st.st_mode)
                thinned += 1
            elif os.path.exists(tmp):
                os.remove(tmp)
    return thinned


def audit_macos_dylib_links(app_path: Path) -> list[tuple[str, str]]:
    contents = app_path / "Contents"
    broken: list[tuple[str, str]] = []
    for root, _, files in os.walk(app_path):
        for name in files:
            fp = os.path.join(root, name)
            if os.path.islink(fp):
                continue
            try:
                with open(fp, "rb") as handle:
                    magic = handle.read(4)
            except OSError:
                continue
            if magic not in MACHO64_MAGICS and magic not in FAT_MAGICS:
                continue
            out = subprocess.check_output(["otool", "-L", fp], text=True, stderr=subprocess.DEVNULL)
            for line in out.splitlines()[1:]:
                dep = line.strip().split(" ")[0]
                if dep.startswith("@executable_path/../"):
                    rel = dep[len("@executable_path/../"):]
                    if not (contents / rel).exists():
                        broken.append((os.path.relpath(fp, contents), rel))
    return broken


def sign_macos_bundle(app_path: Path, identity: str, entitlements: Path | None = None) -> int:
    signed = 0
    is_adhoc = identity == "-"
    base_cmd = ["codesign", "--force", "--sign", identity]
    if not is_adhoc:
        base_cmd.extend(["--options", "runtime", "--timestamp"])

    # A pretrimmed tar intentionally strips the upstream signature xattrs.
    # Sign this non-Mach-O nested code before codesign visits the app launcher.
    frozen = app_path / "Contents/Frameworks/plugins/python-lib.bypy.frozen"
    if frozen.is_file():
        subprocess.run([*base_cmd, str(frozen)], check=True, capture_output=True)
        signed += 1

    macho_files: list[str] = []
    for root, _, files in os.walk(app_path):
        for name in files:
            fp = os.path.join(root, name)
            if os.path.islink(fp):
                continue
            try:
                with open(fp, "rb") as handle:
                    magic = handle.read(4)
            except OSError:
                continue
            if magic in MACHO64_MAGICS or magic in FAT_MAGICS:
                macho_files.append(fp)

    # Sign deepest Mach-O binaries first (inside-out).
    macho_files.sort(key=lambda p: p.count(os.sep), reverse=True)
    for fp in macho_files:
        cmd = list(base_cmd)
        if entitlements is not None and not is_adhoc and fp.endswith(
            ("/ebook-convert", "/calibre-customize", "/calibre-parallel", "/ebook-meta", "/calibre-debug")
        ):
            cmd.extend(["--entitlements", str(entitlements)])
        cmd.append(fp)
        subprocess.run(cmd, check=True, capture_output=True)
        signed += 1

    nested_apps = [
        app_path / "Contents/utils.app",
        app_path / "Contents/ebook-viewer.app/Contents/ebook-edit.app/Contents/headless.app",
        app_path / "Contents/ebook-viewer.app/Contents/ebook-edit.app",
        app_path / "Contents/ebook-viewer.app",
        app_path,
    ]
    for nested in nested_apps:
        if nested.exists():
            cmd = list(base_cmd)
            if entitlements is not None and not is_adhoc and nested == app_path:
                cmd.extend(["--entitlements", str(entitlements)])
            cmd.append(str(nested))
            subprocess.run(cmd, check=True, capture_output=True)
    return signed


def notarize_macos_converter(app_path: Path, work: Path) -> None:
    # Compressed resources are not inspected inside the outer app's submission.
    # Notarize/staple the converter itself before creating its shipped archive.
    upload = work / "converter-notarization.zip"
    subprocess.run(["/usr/bin/ditto", "-c", "-k", "--keepParent", str(app_path), str(upload)], check=True)
    credentials = []
    if profile := os.environ.get("APPLE_NOTARY_PROFILE"):
        credentials = ["--keychain-profile", profile]
    else:
        for flag, variable in [("--key", "APPLE_NOTARY_KEY_PATH"), ("--key-id", "APPLE_NOTARY_KEY_ID"), ("--issuer", "APPLE_NOTARY_ISSUER")]:
            value = os.environ.get(variable)
            if not value:
                raise ValueError("Converter notarization credentials are incomplete")
            credentials.extend([flag, value])
    print("Notarizing compressed converter payload…", flush=True)
    try:
        result = subprocess.run(["xcrun", "notarytool", "submit", str(upload), "--wait", "--output-format", "json", *credentials],
            capture_output=True, text=True, check=True)
        if json.loads(result.stdout).get("status") != "Accepted":
            raise RuntimeError("Converter notarization was not accepted")
        subprocess.run(["xcrun", "stapler", "staple", str(app_path)], capture_output=True, check=True)
        subprocess.run(["xcrun", "stapler", "validate", str(app_path)], capture_output=True, check=True)
    except (subprocess.CalledProcessError, json.JSONDecodeError):
        raise RuntimeError("Converter notarization/stapling failed; no credential details are logged") from None
    finally:
        upload.unlink(missing_ok=True)


def write_prebuilt_tar(staged: Path, archive: Path) -> None:
    # Reproducible inputs for the cache. Never use this for the signed macOS
    # output: only the final system tar invocation preserves signature xattrs.
    def normalize(info):
        info.uid = info.gid = info.mtime = 0
        info.uname = info.gname = ""
        info.mode = 0o755 if info.isdir() or info.mode & 0o111 else 0o644
        return info

    with tarfile.open(archive, "w:xz", preset=6) as tf:
        tf.add(staged, arcname=staged.name, filter=normalize)


def trim_macos(source: Path, arch: str, tmp_path: Path) -> tuple[Path, int, int, int]:
    mounted_dir: Path | None = None
    try:
        if source.is_file() and source.suffix.lower() == ".dmg":
            mounted_dir = tmp_path / "mount"
            mounted_dir.mkdir()
            subprocess.run(
                ["/usr/bin/hdiutil", "attach", str(source), "-nobrowse", "-readonly", "-mountpoint", str(mounted_dir)],
                check=True,
            )
            source_app = mounted_dir / "calibre.app"
            if not source_app.is_dir():
                raise FileNotFoundError(f"calibre.app not found inside {source}")
        elif source.is_dir() and source.name.lower().endswith(".app"):
            source_app = source
        else:
            raise ValueError(f"Unsupported macOS input: {source}")

        staged_app = tmp_path / "calibre-converter.app"
        subprocess.run(["/usr/bin/ditto", str(source_app), str(staged_app)], check=True)
    finally:
        if mounted_dir is not None:
            subprocess.run(["/usr/bin/hdiutil", "detach", str(mounted_dir), "-force"], check=False)

    print("Trimming Calibre runtime…", flush=True)
    original_bytes = dir_size_bytes(staged_app)
    removed = remove_patterns(staged_app / "Contents", MACOS_REMOVE_PATTERNS)
    # Clean up any dangling symlinks left behind after removing GUI launchers
    for root, dirs, files in os.walk(staged_app, topdown=False):
        for name in files + dirs:
            fp = os.path.join(root, name)
            if os.path.islink(fp) and not os.path.exists(fp):
                os.unlink(fp)
                removed += 1
    print(f"Thinning native code to {arch}…", flush=True)
    thinned = thin_macos_bundle(staged_app, arch)
    print("Checking retained dynamic-library dependencies…", flush=True)
    broken = audit_macos_dylib_links(staged_app)
    if broken:
        details = "\n".join(f"  {src} -> {dep}" for src, dep in broken[:20])
        raise RuntimeError(f"Found {len(broken)} broken Mach-O links after trimming:\n{details}")

    # Removing the GUI launcher must not leave CFBundleExecutable pointing
    # at a missing file: codesign verification otherwise fails after install.
    plist_path = staged_app / "Contents/Info.plist"
    plist = plistlib.loads(plist_path.read_bytes())
    plist["CFBundleExecutable"] = "ebook-convert"
    plist_path.write_bytes(plistlib.dumps(plist))

    return staged_app, original_bytes, removed, thinned


def build_macos(
    source: Path,
    arch: str,
    version: str,
    output_dir: Path,
    codesign_identity: str | None,
    adhoc_sign: bool,
    entitlements: Path | None,
    verify: bool,
    archive_format: str,
    *, pretrimmed: bool = False,
) -> dict:
    with tempfile.TemporaryDirectory(prefix="libzora-calibre-macos-") as tmp:
        tmp_path = Path(tmp)
        if pretrimmed:
            # Only called after checking the repository-pinned archive digest.
            subprocess.run(["/usr/bin/tar", "-xJf", str(source), "-C", str(tmp_path)], check=True)
            staged_app = tmp_path / "calibre-converter.app"
            original_bytes, removed, thinned = dir_size_bytes(staged_app), 0, 0
        else:
            staged_app, original_bytes, removed, thinned = trim_macos(source, arch, tmp_path)

        identity = codesign_identity or ("-" if adhoc_sign else None)
        if identity is not None:
            print("Signing trimmed converter…", flush=True)
            sign_macos_bundle(staged_app, identity, entitlements)
            subprocess.run(["codesign", "--verify", "--deep", "--strict", str(staged_app)], check=True)
            if os.environ.get("APPLE_REQUIRE_NOTARIZATION") == "1":
                if identity == "-":
                    raise ValueError("Distributable converter requires Developer ID signing")
                notarize_macos_converter(staged_app, tmp_path)

        if verify:
            host_arch = "arm64" if platform.machine().lower() in ("arm64", "aarch64") else "x64"
            if host_arch == arch:
                exe = staged_app / "Contents/MacOS/ebook-convert"
                res = subprocess.run([str(exe), "--version"], capture_output=True, text=True)
                if res.returncode != 0:
                    raise RuntimeError(f"ebook-convert --version failed: {res.stderr or res.stdout}")
            else:
                print(f"Skipping runtime verification (host={host_arch}, target={arch})", file=sys.stderr)

        trimmed_bytes = dir_size_bytes(staged_app)
        output_dir.mkdir(parents=True, exist_ok=True)
        ext = ".tar.xz" if archive_format == "tar.xz" else ".tar.gz"
        archive_name = f"calibre-converter-{version}-osx-{arch}{ext}"
        archive_path = output_dir / archive_name
        print(f"Compressing trimmed converter as {ext}, preserving macOS signature metadata…", flush=True)
        # Some Calibre frozen Python data is signed through com.apple.cs.*
        # extended attributes. Python tarfile drops them, creating a package
        # that passes codesign before archiving but fails after extraction.
        archive_env = dict(os.environ)
        archive_env.pop("COPYFILE_DISABLE", None)
        subprocess.run(["/usr/bin/tar", "-cJf" if archive_format == "tar.xz" else "-czf",
            str(archive_path), "-C", str(tmp_path), "calibre-converter.app"],
            env=archive_env, check=True)
        if identity is not None:
            roundtrip = tmp_path / "archive-verification"
            roundtrip.mkdir()
            subprocess.run(["/usr/bin/tar", "-xf", str(archive_path), "-C", str(roundtrip)],
                env=archive_env, check=True)
            subprocess.run(["codesign", "--verify", "--deep", "--strict",
                str(roundtrip / "calibre-converter.app")], check=True)

        return {
            "name": archive_name,
            "size": archive_path.stat().st_size,
            "sha256": sha256_file(archive_path),
            "url": f"/dl/calibre/{archive_name}",
            "original_uncompressed_bytes": original_bytes,
            "trimmed_uncompressed_bytes": trimmed_bytes,
            "removed_entries": removed,
            "thinned_binaries": thinned,
            "output_path": str(archive_path),
        }


def build_windows(source: Path, arch: str, version: str, output_dir: Path) -> dict:
    if not source.is_dir():
        raise ValueError(f"Windows input must be an extracted Calibre directory: {source}")
    if not (source / "ebook-convert.exe").is_file():
        raise FileNotFoundError(f"ebook-convert.exe not found in {source}")

    with tempfile.TemporaryDirectory(prefix="libzora-calibre-win-") as tmp:
        staged = Path(tmp) / "calibre-converter"
        shutil.copytree(source, staged, symlinks=False)
        original_bytes = dir_size_bytes(staged)
        removed = remove_patterns(staged, WINDOWS_REMOVE_PATTERNS)
        trimmed_bytes = dir_size_bytes(staged)

        output_dir.mkdir(parents=True, exist_ok=True)
        archive_name = f"calibre-converter-{version}-win-{arch}.zip"
        archive_path = output_dir / archive_name
        with zipfile.ZipFile(archive_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
            for root, dirs, files in os.walk(staged):
                dirs.sort()
                for name in sorted(files):
                    full = Path(root) / name
                    rel = full.relative_to(staged).as_posix()
                    info = zipfile.ZipInfo(f"calibre-converter/{rel}")
                    info.create_system = 3
                    info.external_attr = 0o100644 << 16
                    zf.writestr(info, full.read_bytes(), compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)

        return {
            "name": archive_name,
            "size": archive_path.stat().st_size,
            "sha256": sha256_file(archive_path),
            "url": f"/dl/calibre/{archive_name}",
            "original_uncompressed_bytes": original_bytes,
            "trimmed_uncompressed_bytes": trimmed_bytes,
            "removed_entries": removed,
            "output_path": str(archive_path),
        }


def build_linux(source: Path, arch: str, version: str, output_dir: Path, verify: bool) -> dict:
    with tempfile.TemporaryDirectory(prefix="libzora-calibre-linux-") as tmp:
        staged = Path(tmp) / "calibre-converter"
        staged.mkdir()
        if source.is_file():
            if not hasattr(tarfile, "data_filter"):
                raise RuntimeError("Safe archive extraction requires an updated Python with tarfile.data_filter")
            with tarfile.open(source, "r:*") as tf:
                tf.extractall(staged, filter="data")
        elif source.is_dir():
            shutil.copytree(source, staged, dirs_exist_ok=True, symlinks=True)
        else:
            raise ValueError(f"Unsupported Linux input: {source}")

        if not (staged / "ebook-convert").is_file():
            raise FileNotFoundError(f"ebook-convert not found in {staged}")

        original_bytes = dir_size_bytes(staged)
        removed = remove_patterns(staged, LINUX_REMOVE_PATTERNS)
        trimmed_bytes = dir_size_bytes(staged)

        if verify:
            res = subprocess.run([str(staged / "ebook-convert"), "--version"], capture_output=True, text=True)
            if res.returncode != 0:
                raise RuntimeError(f"ebook-convert --version failed: {res.stderr or res.stdout}")

        output_dir.mkdir(parents=True, exist_ok=True)
        archive_name = f"calibre-converter-{version}-linux-{arch}.tar.xz"
        archive_path = output_dir / archive_name
        write_prebuilt_tar(staged, archive_path)

        return {
            "name": archive_name,
            "size": archive_path.stat().st_size,
            "sha256": sha256_file(archive_path),
            "url": f"/dl/calibre/{archive_name}",
            "original_uncompressed_bytes": original_bytes,
            "trimmed_uncompressed_bytes": trimmed_bytes,
            "removed_entries": removed,
            "output_path": str(archive_path),
        }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Build trimmed Calibre converter archive for Libzora.")
    parser.add_argument("--platform", choices=["macos", "windows", "linux"], required=True)
    parser.add_argument("--arch", choices=["arm64", "x64"], required=True)
    parser.add_argument("--version", required=True, help="Calibre version string, e.g. 9.21.0")
    parser.add_argument("--input", required=True, type=Path, help="Official DMG/.txz or extracted Calibre directory")
    parser.add_argument("--output", required=True, type=Path, help="Output directory for the archive")
    parser.add_argument("--archive-format", choices=["tar.xz", "tar.gz"], default="tar.xz", help="macOS archive format")
    parser.add_argument("--codesign-identity", default=None, help="macOS Developer ID identity")
    parser.add_argument("--adhoc-sign", action="store_true", help="macOS ad-hoc sign for local testing")
    parser.add_argument("--entitlements", type=Path, default=None, help="macOS hardened runtime entitlements plist")
    parser.add_argument("--verify", action="store_true", help="Run ebook-convert --version after trimming")
    parser.add_argument("--manifest-entry", type=Path, default=None, help="Optional path for the legacy archive metadata")
    args = parser.parse_args(argv)

    if args.platform == "macos":
        result = build_macos(
            args.input,
            args.arch,
            args.version,
            args.output,
            args.codesign_identity,
            args.adhoc_sign,
            args.entitlements,
            args.verify,
            args.archive_format,
        )
    elif args.platform == "windows":
        result = build_windows(args.input, args.arch, args.version, args.output)
    else:
        result = build_linux(args.input, args.arch, args.version, args.output, args.verify)

    manifest_entry = {
        "name": result["name"],
        "size": result["size"],
        "sha256": result["sha256"],
        "url": result["url"],
    }
    if args.manifest_entry is not None:
        args.manifest_entry.parent.mkdir(parents=True, exist_ok=True)
        args.manifest_entry.write_text(json.dumps(manifest_entry, indent=2) + "\n", encoding="utf-8")

    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
