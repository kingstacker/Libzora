#!/usr/bin/env python3
"""Build a compressed, offline Calibre payload inside a desktop publish directory.

Only build machines download upstream material. Installed Libzora never does.
LIBZORA_CALIBRE_INPUT, LIBZORA_KFX_INPUT and LIBZORA_CALIBRE_SOURCE can supply
local inputs for offline builds; HTTP(S)_PROXY is honored for build downloads.
"""
from __future__ import annotations

import argparse
import hashlib
import http.client
import importlib.util
import json
import os
import platform
import re
import shutil
import subprocess
import tarfile
import tempfile
import urllib.error
import urllib.request
from pathlib import Path

VERSION = "9.21.0"
ROOT = Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("calibre_builder", ROOT / "build-calibre-converter.py")
assert SPEC and SPEC.loader
BUILDER = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(BUILDER)


def digest(path: Path) -> str:
    return BUILDER.sha256_file(path)


LOCK = ROOT / "calibre-bundles.lock.json"
RID_INPUTS = {
    "linux-x64": f"calibre-{VERSION}-x86_64.txz",
    "linux-arm64": f"calibre-{VERSION}-arm64.txz",
    "win-x64": f"calibre-64bit-{VERSION}.msi",
    "osx-x64": f"calibre-{VERSION}.dmg",
    "osx-arm64": f"calibre-{VERSION}.dmg",
}
PLUGIN = "kfx-input-bundled.zip"
SOURCE = f"calibre-{VERSION}.tar.xz"
MIRROR = "https://dl.libzora.org"
UPSTREAM = f"https://download.calibre-ebook.com/{VERSION}"


def archive_name(rid: str) -> str:
    # The macOS intermediate must still go through the release signing pipeline.
    prefix = "pretrimmed" if rid.startswith("osx-") else "converter"
    extension = "zip" if rid == "win-x64" else "tar.xz"
    return f"calibre-{prefix}-{VERSION}-{rid}.{extension}"


def builder_digest() -> str:
    # Git for Windows may check the same recipe out as CRLF.
    return hashlib.sha256((ROOT / "build-calibre-converter.py").read_text(encoding="utf-8").encode()).hexdigest()


def read_lock() -> dict:
    lock = json.loads(LOCK.read_text(encoding="utf-8"))
    if lock["version"] != VERSION or lock["builderSha256"] != builder_digest():
        raise ValueError("Calibre recipe changed; regenerate and review the prebuilt pins")
    expected = {PLUGIN, SOURCE, *RID_INPUTS.values(), *(archive_name(rid) for rid in RID_INPUTS)}
    files = lock["files"]
    if set(files) != expected:
        raise ValueError("Unexpected Calibre lock inventory")
    for name, pin in files.items():
        limit_mb = 768 if name in RID_INPUTS.values() else 64 if name == PLUGIN else 128 if name == SOURCE else 256
        if (type(pin["size"]) is not int or not 0 < pin["size"] <= limit_mb * 1024 * 1024
                or not re.fullmatch("[0-9a-f]{64}", pin["sha256"])):
            raise ValueError(f"Invalid Calibre lock entry: {name}")
    return files


def key(name: str, pin: dict) -> str:
    return f"calibre/{VERSION}/{pin['sha256']}/{name}"


def matches(path: Path, pin: dict) -> bool:
    return (not path.is_symlink() and path.is_file() and path.stat().st_size == pin["size"]
            and digest(path) == pin["sha256"])


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise ValueError("Unexpected redirect for a pinned Calibre asset")


def download(url: str, path: Path, pin: dict) -> None:
    # URLs come from constants and the closed inventory above, never a remote manifest.
    request = urllib.request.Request(url, headers={"User-Agent": "ConverterPackageBuilder/1.0"})
    with urllib.request.build_opener(NoRedirect).open(request, timeout=120) as response, path.open("xb") as target:
        count = 0
        while chunk := response.read(1024 * 1024):
            count += len(chunk)
            if count > pin["size"]:
                raise ValueError(f"Oversized build input: {path.name}")
            target.write(chunk)
    if not matches(path, pin):
        raise ValueError(f"Build input size/SHA-256 mismatch: {path.name}")


def resolve(name: str, files: dict, cache: Path, work: Path) -> Path | None:
    pin = files[name]
    # Copy into private staging before use. A restored Actions cache is untrusted.
    target = work / name
    cached = cache / pin["sha256"] / name
    if not cached.is_symlink() and cached.is_file() and cached.stat().st_size == pin["size"]:
        shutil.copyfile(cached, target)
        if matches(target, pin):
            return target
        target.unlink()

    if name in RID_INPUTS.values():
        # Only needed for a cold bootstrap or when preparing a new revision.
        download(f"{UPSTREAM}/{name}", target, pin)
        return target
    try:
        download(f"{MIRROR}/{key(name, pin)}", target, pin)
    except (urllib.error.URLError, TimeoutError, ConnectionError, http.client.IncompleteRead):
        # Availability fallback only. Never fall through a hash or redirect error.
        target.unlink(missing_ok=True)
        if name not in (PLUGIN, SOURCE):
            print(f"Prebuilt {name} unavailable; rebuilding from pinned upstream input", flush=True)
            return None
        url = "https://plugins.calibre-ebook.com/291290.zip" if name == PLUGIN else f"{UPSTREAM}/{SOURCE}"
        download(url, target, pin)
    cache_verified(target, cached)
    return target


def cache_verified(source: Path, destination: Path) -> None:
    destination.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=destination.parent) as tmp:
        staged = Path(tmp) / source.name
        shutil.copyfile(source, staged)
        staged.replace(destination)


def entry(path: Path) -> dict:
    return {"name": path.name, "size": path.stat().st_size, "sha256": digest(path)}


def extract_windows_msi(msi: Path, work: Path) -> Path:
    # Never execute a downloaded MSI before validating its Authenticode signature.
    script = "if ((Get-AuthenticodeSignature -LiteralPath $env:CALIBRE_MSI).Status -ne 'Valid') { exit 1 }"
    subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script],
                   env=dict(os.environ, CALIBRE_MSI=str(msi)), check=True)
    target = work / "msi"
    subprocess.run(["msiexec.exe", "/a", str(msi), "/qn", f"TARGETDIR={target}"], check=True)
    matches = list(target.rglob("ebook-convert.exe"))
    if len(matches) != 1:
        raise ValueError("Cannot locate converter in administrative MSI extraction")
    return matches[0].parent


def build_archive(rid: str, source: Path, work: Path) -> Path:
    platform_name, arch = rid.split("-", 1)
    if platform_name == "osx":
        staged, *_ = BUILDER.trim_macos(source, arch, work)
        archive = work / archive_name(rid)
        BUILDER.write_prebuilt_tar(staged, archive)
        return archive
    if platform_name == "win":
        if source.suffix.lower() == ".msi":
            source = extract_windows_msi(source, work)
        result = BUILDER.build_windows(source, arch, VERSION, work)
    else:
        result = BUILDER.build_linux(source, arch, VERSION, work, verify=False)
    return Path(result["output_path"])


def verify_linux(archive: Path, rid: str, work: Path) -> None:
    if not rid.startswith("linux-") or platform.system() != "Linux":
        return
    if rid != {"aarch64": "linux-arm64", "x86_64": "linux-x64"}.get(platform.machine()):
        return
    # Exercise the bytes we actually ship, including a restored or mirrored bundle.
    check = work / "verify"
    check.mkdir()
    with tarfile.open(archive, "r:xz") as tf:
        tf.extractall(check, filter="data")
    subprocess.run([str(check / "calibre-converter/ebook-convert"), "--version"], check=True)


def local_file(path: Path, pin: dict) -> Path:
    if not matches(path, pin):
        raise ValueError(f"Local input size/SHA-256 mismatch: {path.name}")
    return path.resolve()


def build_payload(args: argparse.Namespace) -> None:
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    if (output / "manifest.json").exists():
        raise ValueError("Refusing to replace an existing bundled converter manifest")
    files = read_lock()
    cache = args.cache.expanduser().resolve()
    rid = args.rid
    name = archive_name(rid)
    with tempfile.TemporaryDirectory(prefix="libzora-converter-build-") as tmp:
        work = Path(tmp)
        plugin = local_file(args.kfx_input, files[PLUGIN]) if args.kfx_input else resolve(PLUGIN, files, cache, work)
        source_archive = local_file(args.source, files[SOURCE]) if args.source else resolve(SOURCE, files, cache, work)
        archive = None if args.input else resolve(name, files, cache, work)
        if archive is None:
            original = RID_INPUTS[rid]
            if args.input:
                # Explicit local app/directory inputs are for maintainer builds only.
                source = args.input.resolve() if args.input.is_dir() else local_file(args.input, files[original])
            else:
                source = resolve(original, files, cache, work)
            archive = build_archive(rid, source, work)
            if matches(archive, files[name]):
                cache_verified(archive, cache / files[name]["sha256"] / name)
            else:
                # Compression tools can differ. Never promote locally generated
                # bytes to a shared pin based only on the cache key.
                print("Local rebuild differs from prebuilt digest; not caching it", flush=True)

        converter = output / name
        if rid.startswith("osx-"):
            identity = os.environ.get("APPLE_SIGNING_IDENTITY") or "-"
            result = BUILDER.build_macos(archive, rid.split("-")[1], VERSION, output,
                None if identity == "-" else identity, identity == "-",
                ROOT / "macos/CalibreConverter.entitlements", True, "tar.xz", pretrimmed=True)
            converter = Path(result["output_path"])
        else:
            verify_linux(archive, rid, work)
            shutil.copyfile(archive, converter)

        plugin_target = output / PLUGIN
        shutil.copyfile(plugin, plugin_target)
        # Publish the manifest last: runtime treats it as the complete-payload marker.
        files = [entry(converter), entry(plugin_target)]
        if not 0 < files[0]["size"] <= 256 * 1024 * 1024:
            raise ValueError("Compressed converter exceeds the desktop client limit")
        source_dir = output / "CorrespondingSource"
        source_dir.mkdir(exist_ok=True)
        shutil.copyfile(source_archive, source_dir / f"calibre-{VERSION}.tar.xz")
        shutil.copyfile(LOCK, source_dir / LOCK.name)
        shutil.copyfile(ROOT / "build-calibre-converter.py", source_dir / "build-calibre-converter.py")
        shutil.copyfile(ROOT / "bundle-calibre-converter.py", source_dir / "bundle-calibre-converter.py")
        (source_dir / "README.txt").write_text(
            f"Calibre {VERSION}, GPLv3: https://calibre-ebook.com/about\n"
            "This package removes GUI, Chromium, TTS and multimedia components.\n"
            "The matching Calibre source archive and trimming/build scripts are included.\n"
            "KFX Input is supplied as its original plugin ZIP, retaining its source and license.\n"
            "Licenses/notices in the upstream runtime are preserved. Third-party component\n"
            "corresponding sources must remain available with distributed release materials.\n", encoding="utf-8")
        (output / "SHA256SUMS.txt").write_text("".join(f'{f["sha256"]}  {f["name"]}\n' for f in files), encoding="utf-8")
        (output / "manifest.json").write_text(json.dumps({"version": VERSION, "files": files}, indent=2) + "\n", encoding="utf-8")
        print(json.dumps({"rid": args.rid, "compressed_bytes": sum(f["size"] for f in files), "files": files}, indent=2))


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rid", required=True, choices=RID_INPUTS)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--cache", type=Path, default=Path.home() / ".cache/libzora-calibre")
    parser.add_argument("--input", type=Path, default=os.environ.get("LIBZORA_CALIBRE_INPUT"))
    parser.add_argument("--kfx-input", type=Path, default=os.environ.get("LIBZORA_KFX_INPUT"))
    parser.add_argument("--source", type=Path, default=os.environ.get("LIBZORA_CALIBRE_SOURCE"))
    build_payload(parser.parse_args())


if __name__ == "__main__":
    main()
