#!/usr/bin/env python3
"""Normalize embedded device framework Info.plist manifests before codesigning."""

from __future__ import annotations

import argparse
from pathlib import Path
import plistlib
import sys

SIMULATOR_METADATA_KEYS = (
    "DTPlatformName",
    "DTPlatformBuild",
    "DTPlatformVersion",
    "DTSDKName",
    "DTSDKBuild",
)


def normalize_framework_plist(plist_dict: dict) -> tuple[dict, bool]:
    """Rewrite stale iPhoneSimulator metadata in a device framework Info.plist."""
    updated = dict(plist_dict)
    changed = False

    platforms = updated.get("CFBundleSupportedPlatforms")
    dt_platform = str(updated.get("DTPlatformName", ""))
    dt_sdk = str(updated.get("DTSDKName", ""))
    has_simulator_platform = isinstance(platforms, list) and "iPhoneSimulator" in platforms
    has_simulator_dt = dt_platform.lower() == "iphonesimulator" or dt_sdk.lower().startswith("iphonesimulator")

    if has_simulator_platform or has_simulator_dt:
        if updated.get("CFBundleSupportedPlatforms") != ["iPhoneOS"]:
            updated["CFBundleSupportedPlatforms"] = ["iPhoneOS"]
            changed = True
        for key in SIMULATOR_METADATA_KEYS:
            if key in updated:
                del updated[key]
                changed = True

    return updated, changed


def normalize_frameworks_dir(frameworks_dir: Path) -> int:
    """Update all Info.plist files under Frameworks/*.framework; return modified count."""
    modified = 0
    if not frameworks_dir.is_dir():
        return 0
    for framework in sorted(frameworks_dir.glob("*.framework")):
        manifest = framework / "Info.plist"
        if not manifest.is_file():
            continue
        with manifest.open("rb") as stream:
            data = plistlib.load(stream)
        updated, changed = normalize_framework_plist(data)
        if changed:
            with manifest.open("wb") as stream:
                plistlib.dump(updated, stream, fmt=plistlib.FMT_XML, sort_keys=False)
            modified += 1
    return modified


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--app-bundle", type=Path, help="Path to the .app bundle")
    group.add_argument("--frameworks-dir", type=Path, help="Path to the Frameworks directory")
    args = parser.parse_args(argv)

    frameworks_dir = args.frameworks_dir if args.frameworks_dir is not None else args.app_bundle / "Frameworks"
    normalize_frameworks_dir(frameworks_dir)
    return 0


if __name__ == "__main__":
    sys.exit(main())
