#!/usr/bin/env python3
"""Split a verified desktop converter build into local files and release components, offline."""
from __future__ import annotations

import argparse
import importlib.util
import json
import os
from pathlib import Path
import re
import shutil
import tempfile
from zipfile import ZipFile


SCRIPTS = Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("bundle_calibre", SCRIPTS / "bundle-calibre-converter.py")
assert SPEC and SPEC.loader
BUNDLE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(BUNDLE)
LICENSE = SCRIPTS.parent / "LICENSE"  # GPLv3, also used by Calibre and KFX Input.
SYMBOLS = SCRIPTS.parent / "obj/desktop-symbols"
UNIVERSAL = ("osx-x64", "osx-arm64")


def collect_symbols(payload: Path, build: str) -> None:
    """Keep standalone diagnostics outside the release tree, preserving per-arch paths."""
    destination = None
    for root, directories, files in os.walk(payload):
        directory = Path(root)
        symbols = []
        for name in directories.copy():
            path = directory / name
            # The macOS Contents/PlugIns directory holds the widget, unlike user plugins.
            user_folder = directory == payload and name.lower() in {
                "data", "backups", "browser-data", "regions", "plugins", "plugin-data",
            }
            if path.is_symlink() or user_folder or name.lower() in {"assets", "thirdparty", "correspondingsource"}:
                directories.remove(name)
            elif name.lower().endswith(".dsym"):
                directories.remove(name)
                symbols.append(path)
        for name in files:
            if name.lower().endswith((".pdb", ".dbg", ".debug", ".dll.mdb", ".exe.mdb")):
                symbols.append(directory / name)
        for path in symbols:
            if path.is_symlink():
                continue
            if destination is None:
                SYMBOLS.mkdir(parents=True, exist_ok=True)
                destination = Path(tempfile.mkdtemp(prefix=f"{build}-", dir=SYMBOLS))
                print(f"Desktop debug symbols: {destination}")
            target = destination / path.relative_to(payload)
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.move(str(path), str(target))


def verify_source(source: Path, pins: dict) -> list[Path]:
    scripts = (BUNDLE.LOCK.name, "build-calibre-converter.py", "bundle-calibre-converter.py")
    expected = {*scripts, BUNDLE.SOURCE, "README.txt"}
    if source.is_symlink() or {p.name for p in source.iterdir()} != expected:
        raise ValueError("Unexpected Calibre corresponding source inventory")
    paths = sorted(source.iterdir())
    if any(p.is_symlink() or not p.is_file() or not p.stat().st_size for p in paths):
        raise ValueError("Missing or invalid Calibre corresponding source")
    if any((source / name).read_bytes() != (SCRIPTS / name).read_bytes() for name in scripts):
        raise ValueError("Calibre source recipe differs from this build")
    if not BUNDLE.matches(source / BUNDLE.SOURCE, pins[BUNDLE.SOURCE]):
        raise ValueError("Calibre source size/SHA-256 mismatch")
    return paths


def manifest_bytes(manifest: dict) -> bytes:
    return (json.dumps(manifest, indent=2) + "\n").encode("utf-8")


def write_source_zip(target: Path, paths: list[Path], plugin: Path, manifest: dict, rid: str) -> None:
    # The large inputs are already compressed. Keep the original archives byte-for-byte.
    with ZipFile(target, "x") as archive:
        archive.writestr("manifest.json", manifest_bytes(manifest))
        archive.writestr("SHA256SUMS.txt", "".join(
            f'{item["sha256"]}  {item["name"]}\n' for item in manifest["files"]))
        archive.write(LICENSE, "LICENSE")
        archive.write(plugin, plugin.name)
        for path in paths:
            archive.write(path, f"CorrespondingSource/{path.name}")
        if rid.startswith("osx-"):
            entitlements = "macos/CalibreConverter.entitlements"
            archive.write(SCRIPTS / entitlements, f"CorrespondingSource/{entitlements}")


def split(bundle: Path, payload: Path, output_root: Path, rid: str, version: str) -> None:
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?", version):
        raise ValueError("Invalid application version")
    rids = UNIVERSAL if rid == "osx-universal" else (rid,)
    resources = payload / "Contents/Resources" if rid.startswith("osx-") else payload
    local = resources / "CalibreConverter"
    components = output_root / "components"
    if (not resources.is_dir() or local.exists() or local.is_symlink() or components.is_symlink()
            or not resources.resolve().is_relative_to(payload.resolve())
            or any(path.resolve().is_relative_to(payload.resolve()) for path in (components, bundle, SYMBOLS))):
        raise ValueError("Expected a fresh desktop payload separate from the converter and release directories")

    pins = BUNDLE.read_lock()
    source = verify_source(bundle / "CorrespondingSource", pins)
    plugin = bundle / BUNDLE.PLUGIN
    if not BUNDLE.matches(plugin, pins[BUNDLE.PLUGIN]):
        raise ValueError("KFX Input size/SHA-256 mismatch")
    manifest = json.loads((bundle / "manifest.json").read_bytes())
    archives = {arch: BUNDLE.archive_name(arch).replace("calibre-pretrimmed-", "calibre-converter-", 1)
                for arch in rids}
    names = {BUNDLE.PLUGIN, *archives.values()}
    entries = manifest["files"]
    if (manifest["version"] != BUNDLE.VERSION or len(entries) != len(names)
            or {entry["name"] for entry in entries} != names):
        raise ValueError("Unexpected converter version or manifest inventory")
    manifest["releaseTag"] = f"v{version}"

    # Validate the actual final bytes, including macOS signatures and stapled tickets.
    # The build-input lock contains only pretrimmed archives for macOS.
    components.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=components) as tmp:
        stage = Path(tmp)
        for item in entries:
            name = item["name"]
            path = bundle / name
            if (path.is_symlink() or not path.is_file() or type(item["size"]) is not int
                    or not 0 < item["size"] <= 256 * 1024 * 1024 or path.stat().st_size != item["size"]):
                raise ValueError(f"Invalid converter payload: {name}")
            shutil.copyfile(path, stage / name)
            if not BUNDLE.matches(stage / name, item):
                raise ValueError(f"Converter size/SHA-256 mismatch: {name}")

        for arch, name in archives.items():
            matching = [entry for entry in entries if entry["name"] in (name, BUNDLE.PLUGIN)]
            write_source_zip(stage / f"calibre-source-{BUNDLE.VERSION}-{arch}.zip", source,
                             stage / BUNDLE.PLUGIN, {**manifest, "files": matching}, arch)

        collect_symbols(payload, f"{version}-{rid}")
        local.mkdir()
        shutil.copyfile(stage / BUNDLE.PLUGIN, local / BUNDLE.PLUGIN)
        shutil.copyfile(LICENSE, local / "LICENSE")
        (local / "manifest.json").write_bytes(manifest_bytes(manifest))
        for path in stage.iterdir():
            if path.name != BUNDLE.PLUGIN:
                path.replace(components / path.name)
                print(f"Release component: {components / path.name}")


def read_zip_manifest(path: Path, name: str) -> bytes:
    with ZipFile(path) as archive:
        matches = [item for item in archive.infolist() if item.filename.replace("\\", "/") == name]
        if len(matches) != 1 or not 0 < matches[0].file_size <= 65536:
            raise ValueError("Missing, duplicate or oversized converter manifest")
        return archive.read(matches[0])


def verify_packaged_manifest(path: Path, output: Path, rid: str, version: str) -> None:
    # Check the actual packaged manifest against both published siblings. Two
    # signed macOS archives can have the same file name and different hashes.
    if path.suffix == ".zip":
        raw = read_zip_manifest(path, "CalibreConverter/manifest.json")
    elif path.is_file() and not path.is_symlink() and 0 < path.stat().st_size <= 65536:
        raw = path.read_bytes()
    else:
        raise ValueError("Invalid packaged converter manifest")
    components = output / "components"
    source = components / f"calibre-source-{BUNDLE.VERSION}-{rid}.zip"
    if raw != read_zip_manifest(source, "manifest.json"):
        raise ValueError("Packaged converter manifest differs from corresponding source")
    manifest = json.loads(raw)
    name = BUNDLE.archive_name(rid).replace("calibre-pretrimmed-", "calibre-converter-", 1)
    pins = {item["name"]: item for item in manifest["files"]}
    if (manifest["releaseTag"] != f"v{version}" or manifest["version"] != BUNDLE.VERSION
            or len(manifest["files"]) != 2 or set(pins) != {name, BUNDLE.PLUGIN}
            or not BUNDLE.matches(components / name, pins[name])):
        raise ValueError("Packaged converter manifest differs from release component")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rid", required=True, choices=[*BUNDLE.RID_INPUTS, "osx-universal"])
    parser.add_argument("--version", required=True)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--bundle", type=Path)
    mode.add_argument("--verify-manifest", type=Path)
    parser.add_argument("--payload", type=Path)
    parser.add_argument("--output-root", required=True, type=Path)
    args = parser.parse_args()
    if args.verify_manifest:
        if args.payload or args.rid == "osx-universal":
            parser.error("Verify one release architecture at a time without --payload")
        verify_packaged_manifest(args.verify_manifest, args.output_root, args.rid, args.version)
    elif args.payload:
        split(args.bundle, args.payload, args.output_root, args.rid, args.version)
    else:
        parser.error("--bundle requires --payload")


if __name__ == "__main__":
    main()
