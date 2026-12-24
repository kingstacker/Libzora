#!/usr/bin/env python3
"""Build a compressed, offline Calibre payload inside a desktop publish directory.

Only build machines download upstream material. Installed Libzora never does.
LIBZORA_CALIBRE_INPUT, LIBZORA_KFX_INPUT and LIBZORA_CALIBRE_SOURCE can supply
local inputs for offline builds; HTTP(S)_PROXY is honored for build downloads.
"""
from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import os
import shutil
import subprocess
import tempfile
import urllib.parse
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


def download(url: str, path: Path, limit: int, expected: dict | None = None) -> None:
    parsed = urllib.parse.urlsplit(url)
    if parsed.scheme != "https" or parsed.hostname not in {"libzora.org", "download.calibre-ebook.com"}:
        raise ValueError("Untrusted build download URL")
    request = urllib.request.Request(url, headers={"User-Agent": "ConverterPackageBuilder/1.0"})
    with urllib.request.urlopen(request, timeout=120) as response, path.open("xb") as target:
        final = urllib.parse.urlsplit(response.geturl())
        if final.scheme != "https" or final.hostname != parsed.hostname:
            raise ValueError("Untrusted build download redirect")
        count = 0
        while chunk := response.read(1024 * 1024):
            count += len(chunk)
            if count > limit:
                raise ValueError("Build download exceeds size limit")
            target.write(chunk)
    if expected and (path.stat().st_size != expected["size"] or digest(path) != expected["sha256"].lower()):
        raise ValueError("Build input size/SHA-256 mismatch")


def entry(path: Path) -> dict:
    return {"name": path.name, "size": path.stat().st_size, "sha256": digest(path)}


def select_input(files: list[dict], rid: str) -> dict:
    if rid.startswith("osx-"):
        name = f"calibre-{VERSION}.dmg"
        matches = [f for f in files if f.get("name") == name]
    elif rid == "win-x64":
        matches = [f for f in files if f.get("name") == f"calibre-64bit-{VERSION}.msi"]
    else:
        arch = "x86_64" if rid == "linux-x64" else "arm64"
        matches = [f for f in files if f.get("name") == f"calibre-{VERSION}-{arch}.txz"]
    if len(matches) != 1:
        raise ValueError(f"Mirror has no pinned {VERSION} build input for {rid}")
    return matches[0]


def fetch_entry(item: dict, work: Path) -> Path:
    name = item["name"]
    if Path(name).name != name or "/" in name or "\\" in name:
        raise ValueError("Invalid build input filename")
    sha = item.get("sha256", "")
    if len(sha) != 64 or any(c not in "0123456789abcdefABCDEF" for c in sha):
        raise ValueError("Missing build input SHA-256")
    url = item["url"]
    if url.startswith("/"):
        url = "https://libzora.org" + url
    path = work / name
    download(url, path, 768 * 1024 * 1024, item)
    return path


def extract_windows_msi(msi: Path, work: Path) -> Path:
    # Never execute a downloaded MSI before validating its Authenticode signature.
    script = "if ((Get-AuthenticodeSignature -LiteralPath $args[0]).Status -ne 'Valid') { exit 1 }"
    subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script, str(msi)], check=True)
    target = work / "msi"
    subprocess.run(["msiexec.exe", "/a", str(msi), "/qn", f"TARGETDIR={target}"], check=True)
    matches = list(target.rglob("ebook-convert.exe"))
    if len(matches) != 1:
        raise ValueError("Cannot locate converter in administrative MSI extraction")
    return matches[0].parent


def build_payload(args: argparse.Namespace) -> None:
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    if (output / "manifest.json").exists():
        raise ValueError("Refusing to replace an existing bundled converter manifest")
    platform_name, arch = args.rid.split("-", 1)
    with tempfile.TemporaryDirectory(prefix="libzora-converter-build-") as tmp:
        work = Path(tmp)
        source = args.input
        plugin = args.kfx_input
        source_archive = args.source
        if source is None or plugin is None:
            manifest_path = work / "mirror.json"
            download("https://libzora.org/calibre.json", manifest_path, 1024 * 1024)
            manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
            files = manifest["files"]
            if source is None:
                source = fetch_entry(select_input(files, args.rid), work)
            if plugin is None:
                plugins = [f for f in files if f.get("name", "").startswith("kfx-input-") and f["name"].endswith(".zip")]
                if len(plugins) != 1:
                    raise ValueError("Mirror must contain exactly one KFX Input package")
                plugin = fetch_entry(plugins[0], work)
        if source_archive is None:
            source_archive = work / f"calibre-{VERSION}.tar.xz"
            download(f"https://download.calibre-ebook.com/{VERSION}/calibre-{VERSION}.tar.xz", source_archive, 128 * 1024 * 1024)

        if platform_name == "osx":
            identity = os.environ.get("APPLE_SIGNING_IDENTITY", "-")
            result = BUILDER.build_macos(source, arch, VERSION, output,
                None if identity == "-" else identity, identity == "-",
                ROOT / "macos/CalibreConverter.entitlements", True, "tar.xz")
        elif platform_name == "win":
            if source.suffix.lower() == ".msi":
                source = extract_windows_msi(source, work)
            result = BUILDER.build_windows(source, arch, VERSION, output)
        else:
            result = BUILDER.build_linux(source, arch, VERSION, output, verify=arch == ("arm64" if os.uname().machine == "aarch64" else "x64"))

        plugin_target = output / "kfx-input-bundled.zip"
        shutil.copyfile(plugin, plugin_target)
        # Publish the manifest last: runtime treats it as the complete-payload marker.
        files = [entry(Path(result["output_path"])), entry(plugin_target)]
        source_dir = output / "CorrespondingSource"
        source_dir.mkdir(exist_ok=True)
        shutil.copyfile(source_archive, source_dir / f"calibre-{VERSION}.tar.xz")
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
    parser.add_argument("--rid", required=True, choices=["osx-arm64", "osx-x64", "win-x64", "linux-x64", "linux-arm64"])
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--input", type=Path, default=os.environ.get("LIBZORA_CALIBRE_INPUT"))
    parser.add_argument("--kfx-input", type=Path, default=os.environ.get("LIBZORA_KFX_INPUT"))
    parser.add_argument("--source", type=Path, default=os.environ.get("LIBZORA_CALIBRE_SOURCE"))
    build_payload(parser.parse_args())


if __name__ == "__main__":
    main()
