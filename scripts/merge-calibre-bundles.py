#!/usr/bin/env python3
"""Merge verified architecture bundles into one macOS Resources directory."""
import hashlib
import json
import shutil
import sys
from pathlib import Path


def merge(source: Path, destination: Path) -> None:
    incoming = json.loads((source / "manifest.json").read_text(encoding="utf-8"))
    destination.mkdir(parents=True, exist_ok=True)
    manifest_path = destination / "manifest.json"
    existing = json.loads(manifest_path.read_text(encoding="utf-8")) if manifest_path.exists() else {"version": incoming["version"], "files": []}
    if existing["version"] != incoming["version"]:
        raise ValueError("Cannot merge different Calibre versions")
    files = {item["name"]: item for item in existing["files"]}
    for item in incoming["files"]:
        name = item["name"]
        if Path(name).name != name or "/" in name or "\\" in name:
            raise ValueError("Invalid bundle filename")
        path = source / name
        hash_value = hashlib.sha256()
        with path.open("rb") as stream:
            for chunk in iter(lambda: stream.read(1024 * 1024), b""):
                hash_value.update(chunk)
        if path.stat().st_size != item["size"] or hash_value.hexdigest() != item["sha256"]:
            raise ValueError("Bundle size/SHA-256 mismatch")
        if name in files and files[name] != item:
            raise ValueError("Conflicting bundled payload")
        shutil.copyfile(path, destination / name)
        files[name] = item
    source_material = source / "CorrespondingSource"
    if source_material.exists():
        target = destination / "CorrespondingSource"
        target.mkdir(exist_ok=True)
        for path in source_material.iterdir():
            output = target / path.name
            if output.exists() and output.read_bytes() != path.read_bytes():
                raise ValueError("Conflicting corresponding source")
            shutil.copyfile(path, output)
    manifest_path.write_text(json.dumps({"version": incoming["version"], "files": list(files.values())}, indent=2) + "\n", encoding="utf-8")
    (destination / "SHA256SUMS.txt").write_text("".join(f'{item["sha256"]}  {item["name"]}\n' for item in files.values()), encoding="utf-8")


if __name__ == "__main__":
    merge(Path(sys.argv[1]), Path(sys.argv[2]))
