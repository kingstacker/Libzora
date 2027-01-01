#!/usr/bin/env python3
"""Validate a Libzora Actions run and verify its original macOS disks."""

import hashlib
import json
from pathlib import Path
import plistlib
import re
import shutil
import subprocess
import sys
from zipfile import BadZipFile, ZipFile


def select_run(run_path, artifacts_path, repository, expected_commit):
    run = json.loads(Path(run_path).read_text())
    commit = run.get("head_sha", "")
    allowed = (
        run.get("event") == "workflow_dispatch"
        and run.get("status") == "completed"
        and run.get("conclusion") == "success"
        and run.get("path", "").split("@", 1)[0] == ".github/workflows/dev-build.yml"
        and run.get("head_repository", {}).get("full_name", "").casefold() == repository.casefold()
        and re.fullmatch(r"[0-9a-f]{40}", commit)
    )
    if not allowed:
        raise ValueError("Select a successful Development Build run from the requested repository.")
    if expected_commit and commit != expected_commit:
        raise ValueError(f"The workflow built {commit}, expected {expected_commit}.")

    files = json.loads(Path(artifacts_path).read_text())["artifacts"]
    selected = {}
    for artifact in files:
        match = re.fullmatch(r"Libzora-(\d+\.\d+\.\d+-dev\.\d+)-(osx-arm64|osx-x64)", artifact["name"])
        if match and not artifact["expired"]:
            version, rid = match.groups()
            digest = artifact.get("digest", "")
            if rid in selected or not re.fullmatch(r"sha256:[0-9a-f]{64}", digest):
                raise ValueError(f"Expected a unique GitHub artifact with a SHA-256 digest for {rid}.")
            selected[rid] = (version, artifact["id"], digest)
    if len(selected) != 2 or len({item[0] for item in selected.values()}) != 1:
        raise ValueError("Expected both unexpired macOS DMGs for the same development version.")
    print(commit)
    print(selected["osx-arm64"][0])
    for rid in ("osx-arm64", "osx-x64"):
        print(*selected[rid][1:])


def extract_disk(archive, expected_digest, output):
    digest = hashlib.sha256()
    with Path(archive).open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    if f"sha256:{digest.hexdigest()}" != expected_digest:
        raise ValueError("Downloaded archive does not match GitHub's artifact digest.")
    disk = Path(output)
    with ZipFile(archive) as files:
        if files.namelist() != [disk.name]:
            raise ValueError(f"Expected a single {disk.name} at the root of the artifact archive.")
        with files.open(disk.name) as source, disk.open("xb") as target:
            shutil.copyfileobj(source, target)


def check_bundles(installer_path, version, arch):
    installer = Path(installer_path).resolve(strict=True)
    app = installer / "Contents/Helpers/Libzora.app"
    widget = app / "Contents/PlugIns/LibzoraWidgets.appex"
    for link in installer.rglob("*"):
        if link.is_symlink() and not link.resolve(strict=True).is_relative_to(installer):
            raise ValueError(f"Bundle has a symbolic link outside the installer: {link.name}")

    for bundle, identifier, executable, arches in (
        (installer, "io.github.kingstacker.libzora.installer", "LibzoraInstaller", {arch}),
        (app, "io.github.kingstacker.libzora", "Libzora", {arch}),
        (widget, "io.github.kingstacker.libzora.widgets", "LibzoraWidgets", {"arm64", "x86_64"}),
    ):
        contents = bundle / "Contents" if (bundle / "Contents").is_dir() else bundle
        plist = plistlib.loads((contents / "Info.plist").read_bytes())
        if plist.get("CFBundleIdentifier") != identifier or plist.get("CFBundleExecutable") != executable:
            raise ValueError(f"Unexpected bundle identifier or executable in {bundle.name}.")
        if plist.get("CFBundleShortVersionString") != version.split("-", 1)[0]:
            raise ValueError(f"Unexpected version in {bundle.name}.")
        binary = contents / "MacOS" / executable if contents != bundle else bundle / executable
        actual = set(subprocess.check_output(["lipo", "-archs", binary], text=True).split())
        if actual != arches:
            raise ValueError(f"Unexpected architecture in {bundle.name}: {', '.join(sorted(actual))}.")

    def group(bundle):
        contents = bundle / "Contents" if (bundle / "Contents").is_dir() else bundle
        return plistlib.loads((contents / "Info.plist").read_bytes()).get("LibzoraWidgetAppGroup")

    if group(app) != group(widget):
        raise ValueError("The downloaded app and widget disagree on their shared App Group.")
    if any(installer.rglob("embedded.provisionprofile")):
        raise ValueError("Expected original Actions bundles without embedded distribution provisioning profiles.")


def select_identity(wanted):
    pattern = r'^\s*\d+\)\s+([A-Fa-f0-9]{40})\s+"(Developer ID Application: [^"]+)"'
    identities = re.findall(pattern, sys.stdin.read(), re.M)
    matches = [(sha, name) for sha, name in identities if not wanted or wanted in (name, sha)]
    if len(matches) != 1:
        raise ValueError("Select one valid Developer ID Application identity with APPLE_SIGNING_IDENTITY.")
    print(*matches[0])


if __name__ == "__main__":
    commands = {"list": select_run, "extract": extract_disk, "check": check_bundles, "identity": select_identity}
    try:
        commands[sys.argv[1]](*sys.argv[2:])
    except (OSError, ValueError, KeyError, BadZipFile, subprocess.CalledProcessError) as error:
        sys.exit(f"macOS Actions artifact: {error}")
