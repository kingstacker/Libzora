#!/usr/bin/env python3
"""Prepare a dedicated reimport regression bundle; never modify the maintainer's library."""
import argparse
from pathlib import Path
import plistlib
import shutil
import subprocess
import tempfile

BUNDLE = "com.kingstacker.libzora.readingstatsreimport"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    parser.add_argument("--simulator", required=True)
    parser.add_argument("--covers-from", type=Path, required=True)
    parser.add_argument("--source", type=Path, help="Covered public-domain EPUB imported, deleted and reimported")
    parser.add_argument("--evidence", type=Path, help="New directory for database snapshots and totals")
    parser.add_argument("--preserve-data", action="store_true", help="Update only the dedicated app for the after capture")
    args = parser.parse_args()
    here = Path(__file__).resolve().parent
    if not args.preserve_data:
        if not args.source or not args.evidence:
            parser.error("Initial preparation requires --source and --evidence.")
        subprocess.run(["python3", "-I", str(here / "prepare-reader-footnote-preview.py"),
                        "--app", str(args.app.resolve(strict=True)), "--simulator", args.simulator,
                        "--covers-from", str(args.covers_from.resolve(strict=True)),
                        "--bundle-id", BUNDLE, "--international"], check=True)
    else:
        subprocess.run(["xcrun", "simctl", "terminate", args.simulator, BUNDLE], capture_output=True)
        preview = Path(tempfile.mkdtemp(prefix="libzora-stats-reimport-update-")) / "StatsReimport.app"
        shutil.copytree(args.app.resolve(strict=True), preview)
        for bundle, identifier in [(preview / "PlugIns/LibzoraWidgets.appex", BUNDLE + ".widgets"), (preview, BUNDLE)]:
            if not bundle.exists():
                continue
            info = bundle / "Info.plist"
            value = plistlib.loads(info.read_bytes())
            value["CFBundleIdentifier"] = identifier
            info.write_bytes(plistlib.dumps(value, fmt=plistlib.FMT_BINARY))
            subprocess.run(["codesign", "--force", "--preserve-metadata=entitlements", "--identifier", identifier,
                            "--sign", "-", str(bundle)], check=True)
        subprocess.run(["xcrun", "simctl", "install", args.simulator, str(preview)], check=True)
    container = Path(subprocess.check_output(["xcrun", "simctl", "get_app_container", args.simulator, BUNDLE, "data"], text=True).strip())
    root = container / "Documents/Libzora/regions/international"
    marker = root / ".reader-stats-reimport-fixture"
    if args.preserve_data:
        if not marker.is_file():
            raise RuntimeError("No marked reimport fixture is installed; refusing to seed or reset data.")
    else:
        marker.touch()
        subprocess.run(["dotnet", "run", "--project", str(here / "ReadingStatsReimportHarness/ReadingStatsReimportHarness.csproj"),
                        "--", str(root), str(args.source.resolve(strict=True)), str(args.evidence.resolve())], check=True)
    print(f"Prepared {BUNDLE}; statistics and snapshots retained; mode={'update' if args.preserve_data else 'reproduce'}")


if __name__ == "__main__":
    main()
