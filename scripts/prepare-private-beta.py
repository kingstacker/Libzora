#!/usr/bin/env python3
"""Create and verify a local, Git-free Beta signing tree. Never prints private bindings."""
from __future__ import annotations

import argparse
import hashlib
import io
import json
from pathlib import Path
import re
import runpy
import subprocess
import sys
import zipfile

ROOT = Path(__file__).resolve().parent.parent
MARKER = ".libzora-private-beta.json"
PRODUCTION_R2_BUCKET_SHA256 = runpy.run_path(str(ROOT / "scripts/client-release.py"))["PRODUCTION_R2_BUCKET_SHA256"]
TEMPLATES = {
    "account_host": "sandbox.example.invalid",
    "worker_host": "uploads-beta.example.invalid",
    "icloud_container": "iCloud.example.invalid.beta",
    "r2_bucket": "example-r2-direct-beta",
}
# Only these reviewed inputs may be populated. Production constants and all fixtures stay public.
SOURCES = (
    "scripts/build-ios-full-beta.py", "scripts/build-macos-release.sh", "scripts/client-release.py",
    "scripts/verify-ios-ipa.py", "scripts/prepare-macos-icloud-signing.py",
    "src/Libzora.Core/AccountServerEndpoints.cs", "src/Libzora.Desktop.MacOS/Info.Beta.plist",
    "src/Libzora.Infrastructure/IICloudSyncFileSystem.cs", "src/Libzora.Infrastructure/OfficialCloudEndpoints.cs",
    "src/Libzora.Infrastructure/OfficialCloudQaProviderFactory.cs",
    "src/Libzora.Mobile.iOS/Entitlements.FullBeta.plist", "src/Libzora.Mobile.iOS/IOSMobileHost.cs",
    "src/Libzora.Mobile.iOS/Info.FullBeta.plist", "src/Libzora.Mobile.iOS/NativeUI/NativeCloudStoreKitPolicy.swift",
    "src/Libzora.Mobile.iOS/NativeUI/NativeStoreKitPolicy.swift", "src/Libzora.Platform.Common/Apple/LibzoraContainer.h",
)
PRODUCTION_HOSTS = {"api.libzora.org", "uploads.libzora.org", "www.libzora.org", "libzora.org"}
HOST = re.compile(r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+")
BUCKET = re.compile(r"[a-z0-9](?:[a-z0-9-]{1,61})[a-z0-9]")


def validate_bindings(value: dict) -> dict[str, str]:
    if type(value) is not dict:
        raise ValueError("Supply the four documented private Beta bindings.")
    # Older local files may still contain the retired isolation pair. Do not
    # populate a third runtime environment from it or copy those values to source.
    legacy = {"legacy_worker_host", "legacy_r2_bucket"}
    if set(value) not in (set(TEMPLATES), set(TEMPLATES) | legacy):
        raise ValueError("Supply the four documented private Beta bindings.")
    value = {key: value[key] for key in TEMPLATES}
    for key, v in value.items():
        if type(v) is not str or not v or v in TEMPLATES.values():
            raise ValueError(f"Missing real private Beta binding: {key}.")
        if key.endswith("_host"):
            if not HOST.fullmatch(v) or len(v) > 253 or not v.split(".")[-1].isalpha() \
                    or v.endswith((".invalid", ".test", ".example", ".localhost", ".local")) \
                    or v in PRODUCTION_HOSTS:
                raise ValueError(f"Invalid non-production hostname: {key}.")
        if key.endswith("_bucket") and (not BUCKET.fullmatch(v)
                                         or digest(v.encode("ascii")) == PRODUCTION_R2_BUCKET_SHA256):
            raise ValueError(f"Invalid non-production bucket: {key}.")
        if key == "icloud_container" and (not re.fullmatch(r"iCloud\.[A-Za-z0-9]+(?:[.-][A-Za-z0-9]+)+", v)
                                            or len(v) > 255 or v == "iCloud.com.kingstacker.libzora"):
            raise ValueError("Invalid non-production CloudKit container.")
    if len(set(value.values())) != len(value):
        raise ValueError("Beta identities must not share bindings.")
    return value


def digest(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def require_private_beta_tree(root: Path) -> None:
    marker = root / MARKER
    if not marker.is_file() or (root / ".git").exists():
        raise ValueError("Signed Beta requires a Git-free staging tree from prepare-private-beta.py.")
    state = json.loads(marker.read_text(encoding="utf-8"))
    if type(state) is not dict or type(state.get("files")) is not dict or set(state["files"]) != set(SOURCES) \
            or not re.fullmatch(r"[0-9a-f]{40}", str(state.get("source", ""))):
        raise ValueError("Invalid private Beta staging manifest.")
    for source in SOURCES:
        path = root / source
        data = path.read_bytes()
        if digest(data) != state["files"][source] or any(x.encode() in data for x in TEMPLATES.values()):
            raise ValueError(f"Private Beta binding is missing or changed in {source}.")


def prepare(root: Path, destination: Path, config: Path) -> None:
    # Reject an output nested anywhere in Git, not just within this checkout.
    root, destination, config = root.resolve(), destination.resolve(), config.resolve()
    if destination.exists() or not destination.parent.is_dir() or destination.is_relative_to(root) \
            or config.is_relative_to(root):
        raise ValueError("Choose a new staging directory and a private config file outside the checkout.")
    for path in destination.parents:
        if (path / ".git").exists():
            raise ValueError("The private Beta tree must not be inside a Git checkout.")
    for path in config.parents:
        if (path / ".git").exists():
            raise ValueError("Do not keep the private Beta config in a Git checkout.")
    if config.stat().st_size > 8192:
        raise ValueError("Private Beta config is too large.")
    bindings = validate_bindings(json.loads(config.read_text(encoding="utf-8")))
    if subprocess.check_output(["git", "status", "--porcelain"], cwd=root).strip():
        raise ValueError("Commit and review the source before creating private Beta staging.")
    rev = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
    archive = subprocess.check_output(["git", "archive", "--format=zip", rev], cwd=root)
    destination.mkdir(mode=0o700)
    with zipfile.ZipFile(io.BytesIO(archive)) as snapshot:
        snapshot.extractall(destination)
        # zipfile does not restore repository executable bits; preserve the Git ZIP modes.
        for item in snapshot.infolist():
            if not item.is_dir() and (item.external_attr >> 16) & 0o111:
                (destination / item.filename).chmod(0o700)
    found = set()
    files = {}
    for source in SOURCES:
        path = destination / source
        body = path.read_text(encoding="utf-8")
        for key, token in TEMPLATES.items():
            if token in body:
                found.add(key)
                body = body.replace(token, bindings[key])
        path.write_text(body, encoding="utf-8")
        files[source] = digest(path.read_bytes())
    if found != set(TEMPLATES):
        raise ValueError("A required Beta template is missing from the committed source.")
    (destination / MARKER).write_text(json.dumps({"source": rev, "files": files}), encoding="utf-8")
    require_private_beta_tree(destination)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="mode", required=True)
    build = sub.add_parser("prepare")
    build.add_argument("--config", required=True, type=Path)
    build.add_argument("--out", required=True, type=Path)
    sub.add_parser("check")
    args = parser.parse_args()
    try:
        if args.mode == "prepare":
            prepare(ROOT, args.out, args.config)
            print("Private Beta staging tree prepared from committed source.")
        else:
            require_private_beta_tree(ROOT)
    except (ValueError, OSError, subprocess.CalledProcessError) as error:
        print(f"Private Beta preparation refused: {error}", file=sys.stderr)
        return 2
    return 0


if __name__ == "__main__":
    sys.exit(main())
