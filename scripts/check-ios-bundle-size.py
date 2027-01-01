#!/usr/bin/env python3
"""Measure one iOS app offline and check shared resources against this checkout.

python3 -I scripts/check-ios-bundle-size.py --app PATH
python3 -I scripts/check-ios-bundle-size.py --ipa PATH [--report-only]

Exit 1 for resource violations, 2 for unreadable or ambiguous input. Historical
packages can use --report-only to keep diagnostics without failing on violations.
"""

from __future__ import annotations

import argparse
from collections import Counter, defaultdict
import hashlib
import os
from pathlib import Path
import plistlib
import re
import stat
import sys
from typing import BinaryIO, NamedTuple
import zipfile
import zlib


SRC = Path(__file__).resolve().parents[1] / "src"
FONT = "Assets/Fonts/KingHwaOldSong-v3.0.ttf"
LICENSE = "Assets/Fonts/KingHwaOldSong-LICENSE.txt"
COMPANIONS = "ReadingCompanions/"
EXTENSION = re.compile(r"PlugIns/[^/]+\.appex/")
CHUNK = 1024 * 1024


class File(NamedTuple):
    size: int
    compressed: int
    digest: bytes
    info: dict | None


def source_hashes() -> dict[str, bytes]:
    images = sorted((SRC / "Libzora.Widgets/CompanionAssets").glob("*.png"))
    if not images:
        raise ValueError
    paths = {name: SRC / "Libzora.App" / name for name in (FONT, LICENSE)}
    paths.update((COMPANIONS + image.name, image) for image in images)
    hashes = {}
    for name, path in paths.items():
        digest = hashlib.sha256()
        with path.open("rb") as stream:
            while chunk := stream.read(CHUNK):
                digest.update(chunk)
        hashes[name] = digest.digest()
    return hashes


def measure(name: str, stream: BinaryIO, compressed: int | None = None) -> File:
    digest = hashlib.sha256()
    compressor = zlib.compressobj(level=6, wbits=-15) if compressed is None else None
    extension = EXTENSION.match(name)
    manifest = name == (extension[0] if extension else "") + "Info.plist"
    data = bytearray()
    size = estimate = 0
    while chunk := stream.read(CHUNK):
        digest.update(chunk)
        size += len(chunk)
        if compressor:
            estimate += len(compressor.compress(chunk))
        if manifest and size <= CHUNK:
            data.extend(chunk)
    if compressor:
        estimate += len(compressor.flush())
    info = None
    if manifest and size <= CHUNK:
        try:
            value = plistlib.loads(bytes(data))
            if isinstance(value, dict):
                info = value
        except Exception:
            # Malformed XML/binary plists can include private data in parser errors.
            pass
    return File(size, estimate if compressed is None else compressed, digest.digest(), info)


def read_app(root: Path) -> dict[str, File]:
    if root.suffix != ".app" or not root.is_dir():
        raise ValueError
    files = {}

    def visit(folder: Path) -> None:
        with os.scandir(folder) as entries:
            for entry in entries:
                path = Path(entry.path)
                if entry.is_dir(follow_symlinks=False):
                    visit(path)
                elif entry.is_file(follow_symlinks=False):
                    name = path.relative_to(root).as_posix()
                    with path.open("rb") as stream:
                        files[name] = measure(name, stream)
                else:
                    raise ValueError

    visit(root)
    return files


def read_ipa(path: Path) -> dict[str, File]:
    files = {}
    with zipfile.ZipFile(path) as archive:
        roots = {match[0] for entry in archive.infolist()
                 if (match := re.match(r"Payload/[^/]+\.app/", entry.filename))}
        if len(roots) != 1:
            raise ValueError
        root = roots.pop()
        for entry in archive.infolist():
            if not entry.filename.startswith(root) or entry.is_dir():
                continue
            name = entry.filename[len(root):]
            if (name in files or "\\" in name or entry.orig_filename != entry.filename
                    or {"", ".", ".."}.intersection(name.split("/"))
                    or stat.S_ISLNK(entry.external_attr >> 16)):
                raise ValueError
            with archive.open(entry) as stream:
                files[name] = measure(name, stream, entry.compress_size)
    return files


def validate(files: dict[str, File], expected: dict[str, bytes]) -> list[str]:
    errors = []
    for name, digest in expected.items():
        if name not in files:
            errors.append(f"missing {name}")
        elif files[name].digest != digest:
            errors.append(f"SHA-256 mismatch for {name}")

    # Compare content across the entire app, including renamed extension copies.
    allowed = Counter(expected.values())
    actual = Counter(file.digest for file in files.values())
    for digest, count in allowed.items():
        if actual[digest] > count:
            source = next(name for name, value in expected.items() if value == digest)
            errors.append(f"duplicate {source} ({actual[digest] - count} extra)")

    extensions = sorted({match[0] for name in files if (match := EXTENSION.match(name))})
    for prefix in ["", *extensions]:
        label = "extension" if prefix else "main app"
        plist = files.get(prefix + "Info.plist")
        if not plist or plist.info is None:
            errors.append(f"missing or invalid {label} Info.plist")
            continue
        fonts = plist.info.get("UIAppFonts", [])
        if (not isinstance(fonts, list) or (not prefix and FONT not in fonts)
                or any(not isinstance(font, str) or prefix + font not in files for font in fonts)):
            errors.append(f"invalid {label} UIAppFonts")

    # Old widget resources can also be stale and no longer match a source hash.
    font_names = ("/" + Path(FONT).name, "/" + Path(LICENSE).name)
    for name in files:
        png = name.lower().endswith(".png")
        if png and name.startswith(COMPANIONS) and name not in expected:
            errors.append("unexpected main app ReadingCompanions PNG")
        if EXTENSION.match(name) and (name.endswith(font_names) or (png and "/" + COMPANIONS in name)):
            errors.append("extension still contains a shared resource")
    return errors


def category(name: str, executable: object, files: dict[str, File]) -> str:
    # Use fixed labels only. Never print paths, plist values or content hashes from a package.
    if extension := EXTENSION.match(name):
        manifest = files.get(extension[0] + "Info.plist")
        details = manifest.info.get("NSExtension") if manifest and manifest.info else None
        if isinstance(details, dict) and details.get("NSExtensionPointIdentifier") == "com.apple.widgetkit-extension":
            return "WidgetKit"
        return "Other app extensions"
    if name == executable:
        return "Main executable"
    if name == FONT:
        return "KingHwaOldSong"
    if name.startswith("Assets/Fonts/"):
        return "Other fonts and licenses"
    if name.startswith(COMPANIONS):
        return "ReadingCompanions"
    if name.startswith("Frameworks/"):
        for library in ("PDFium", "SkiaSharp", "OnnxRuntime"):
            if library.lower() in name.lower():
                return library
        return "Other frameworks"
    if name.endswith((".dll", ".aotdata", ".dylib")):
        return "Assemblies and libraries"
    if name.endswith(".car"):
        return "Asset catalogs"
    return "Other files"


def report(files: dict[str, File], ipa: Path | None) -> None:
    if ipa:
        print(f"IPA bytes (whole archive)={ipa.stat().st_size}")
        print("Compressed bytes use ZIP entries inside the main app, excluding headers.")
    else:
        print("Compressed bytes are estimates using per-file DEFLATE level 6, excluding headers.")
    main = files.get("Info.plist")
    executable = main.info.get("CFBundleExecutable") if main and main.info else None
    groups = defaultdict(list)
    copies = defaultdict(list)
    # Keep the main copy first so duplicate bytes reflect the extension's ZIP entries.
    for name in sorted(files, key=lambda path: (bool(EXTENSION.match(path)), path)):
        file = files[name]
        groups[category(name, executable, files)].append(file)
        if file.size:
            copies[file.digest].append(file)

    def totals(label, items):
        print(f"{label}: files={len(items)} bytes={sum(f.size for f in items)} "
              f"compressed_bytes={sum(f.compressed for f in items)}")

    totals("App total", files.values())
    for label, items in sorted(groups.items(), key=lambda pair: -sum(f.size for f in pair[1])):
        totals(label, items)
    duplicates = [items for items in copies.values() if len(items) > 1]
    extras = [item for items in duplicates for item in items[1:]]
    totals(f"Duplicate content (SHA-256, nonempty, groups={len(duplicates)}, extra copies)", extras)


def main() -> int:
    parser = argparse.ArgumentParser(description="Measure an iOS bundle and validate shared resources offline.")
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--app", type=Path, metavar="PATH", help="Local .app directory")
    source.add_argument("--ipa", type=Path, metavar="PATH", help="IPA with a single Payload/*.app")
    parser.add_argument("--report-only", action="store_true", help="Report historical resource violations without exit 1")
    args = parser.parse_args()
    try:
        expected = source_hashes()
    except (OSError, ValueError):
        print("Cannot read the source font, license or companion PNGs.", file=sys.stderr)
        return 2
    try:
        files = read_ipa(args.ipa) if args.ipa else read_app(args.app)
        report(files, args.ipa)
    except (OSError, ValueError, RuntimeError, EOFError, zipfile.BadZipFile, zlib.error):
        print("Cannot read one unambiguous iOS app with regular files only.", file=sys.stderr)
        return 2
    errors = validate(files, expected)
    for message, count in Counter(errors).items():
        print(f"Violation: {message}" + (f" ({count} files)" if count > 1 else ""))
    print(f"Resource check: {len(errors)} violations ({'report-only' if args.report_only else 'strict'})")
    return int(bool(errors) and not args.report_only)


if __name__ == "__main__":
    sys.exit(main())
