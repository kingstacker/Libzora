#!/usr/bin/env python3
"""Build immutable Libzora client release plans. This tool never builds or publishes."""
from __future__ import annotations

import argparse
import hashlib
import hmac
import json
import os
import plistlib
import re
import secrets
import stat
import subprocess
import sys
import tarfile
import time
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
LIFETIME = 45 * 60
MAX_DOCUMENT = 16 * 1024
SHA = re.compile(r"[0-9a-f]{40}")
DIGEST = re.compile(r"[0-9a-f]{64}")
VERSION = re.compile(r"\d{1,6}\.\d{1,6}\.\d{1,6}")
# Read-only identity of the physical bucket, never its private name.
PRODUCTION_R2_BUCKET_SHA256 = "95ba8248c21cd154ddcdca7e270a2737d563579d87c56e9db5e048c06602557a"
PRODUCTION_CHANNELS = {"ios-app-store-review", "desktop-stable", "windows-stable"}
BETA_R2_BUCKET_SHA256 = "91fab9c0d2ea23ede832789790026185d471d94f09342e1773b3bc25dc18859a"
PINNED = {
    "beta": ("https://sandbox.libzora.org", "https://uploads-beta.libzora.org", "sha256:" + BETA_R2_BUCKET_SHA256),
    "production": ("https://api.libzora.org", "https://uploads.libzora.org", "sha256:" + PRODUCTION_R2_BUCKET_SHA256),
}
RELEASE_MODES = (*PINNED, "stable-beta")
OVERRIDES = (
    "LibzoraFullBeta", "LIBZORA_FULL_BETA", "LIBZORA_ACCOUNT_SERVER_INTERNATIONAL", "LIBZORA_ACCOUNT_SERVER_CHINA",
    "LIBZORA_ENABLE_OFFICIAL_CLOUD_QA", "LIBZORA_ENABLE_OFFICIAL_CLOUD_PRODUCT_SANDBOX",
    "LIBZORA_OFFICIAL_CLOUD_QA_PROFILE", "LibzoraOfficialCloudSandbox", "LibzoraOfficialCloud",
    "LIBZORA_OFFICIAL_CLOUD_SANDBOX", "LIBZORA_APPLE_STOREKIT_SANDBOX", "LibzoraAppleStoreKitSandbox",
)


QA_TEXT = (
    "sandbox.example.invalid", "uploads-beta.example.invalid", "icloud.example.invalid.beta",
    "uploads-beta.libzora.org", "example-r2-direct-beta", "iCloud.com.kingstacker.libzora.beta".lower(), "full-beta",
    "sandbox.libzora.org", "uploads.beta.example.invalid", "fixture-r2-beta", "accounts.beta.example.invalid",
    "uploads.legacy.example.invalid", "fixture-r2-legacy",
    "com.kingstacker.libzora.sync25r2isolated", "libzora-official-cloud-product-sandbox",
    "libzora_enable_official_cloud_qa", "libzora_official_cloud_sandbox", "libzora_apple_storekit_sandbox", "apple-storekit-sandbox",
)
QA_BYTES = tuple(value.encode(encoding) for value in QA_TEXT for encoding in ("utf-8", "utf-16-le", "utf-16-be"))
QA_OVERLAP = max(map(len, QA_BYTES)) - 1
# Shared binaries intentionally know the isolated service. A QA URL or
# diagnostic in dead code is not the endpoint that the signed app selects.
QA_BIN_FLAGS = tuple(value.encode(encoding)
    for value in ("com.kingstacker.libzora.sync25r2isolated", "libzora_official_cloud_sandbox", "libzora_apple_storekit_sandbox")
    for encoding in ("utf-8", "utf-16-le", "utf-16-be"))
MAX_PACKAGE_CONTENT = 8 * 1024**3


class Refused(ValueError):
    pass


def source_sha() -> str:
    # Read local revision only. Explicitly disable a worktree's filesystem
    # monitor (it can be a configured subprocess), and never fetch refs.
    def git(*args: str) -> str:
        return subprocess.check_output(
            ["git", "-c", "core.fsmonitor=false", "-c", "core.untrackedCache=false", "-C", str(ROOT), *args],
            text=True, stderr=subprocess.DEVNULL,
            env={key: value for key, value in os.environ.items() if not key.startswith("GIT_")},
        ).strip()

    if git("status", "--porcelain=v1", "--untracked-files=normal"):
        raise Refused("Commit tracked changes and remove unexpected files before preparing a release plan.")
    sha = git("rev-parse", "--verify", "HEAD^{commit}")
    if not SHA.fullmatch(sha):
        raise Refused("Expected a full Git commit SHA.")
    return sha


def canonical(obj: dict) -> bytes:
    return (json.dumps(obj, sort_keys=True, ensure_ascii=True, separators=(",", ":"), allow_nan=False) + "\n").encode()


def encode_hash(obj: dict) -> str:
    return hashlib.sha256(canonical(obj)).hexdigest()


def strict_doc(raw: bytes) -> dict:
    if len(raw) > MAX_DOCUMENT:
        raise Refused("Plan is too large.")

    def unique(pairs: list[tuple[str, object]]) -> dict:
        values = {}
        for key, value in pairs:
            if key in values:
                raise Refused("Duplicate keys in release plan.")
            values[key] = value
        return values

    try:
        value = json.loads(raw, object_pairs_hook=unique, parse_constant=lambda _: None)
    except (UnicodeError, ValueError) as error:
        raise Refused("Invalid release plan.") from error
    if not isinstance(value, dict) or raw.rstrip(b"\n") != canonical(value).rstrip(b"\n"):
        raise Refused("Release plan was not preserved in canonical form.")
    return value


def release_shape(environment: str, version: str, build: int, sha: str, channels: list[str], rollback: str | None) -> dict:
    stable_beta = environment == "stable-beta"
    if (environment not in RELEASE_MODES or not VERSION.fullmatch(version) or not SHA.fullmatch(sha)
            or type(build) is not int or not 0 < build <= 2_147_483_647
            or not isinstance(channels, list) or channels != sorted(set(channels))):
        raise Refused("Invalid environment, version, build, or source SHA.")
    account, upload, bucket = PINNED["beta" if stable_beta else environment]
    prod = environment == "production"
    if prod and (not channels or set(channels) - PRODUCTION_CHANNELS
                 or {"desktop-stable", "windows-stable"} <= set(channels)):
        raise Refused("Explicit, non-overlapping production channels are required.")
    if stable_beta and channels != ["desktop-stable"]:
        raise Refused("Stable with Beta accounts is desktop-only.")
    if (prod or stable_beta) and (not isinstance(rollback, str) or not VERSION.fullmatch(rollback) or rollback == version):
        raise Refused("Name the known previous stable version for rollback.")
    if not prod and not stable_beta and (channels != ["beta"] or rollback is not None):
        raise Refused("Beta can only prepare private Beta; it cannot select release channels.")
    return {
        "schema": 1, "environment": environment, "version": version, "build": build, "source_sha": sha,
        "channels": channels, "desktop_tag": f"v{version}" if prod or stable_beta else None,
        "account_vps": account, "worker_upload": upload, "r2_bucket": bucket,
        "region": "international-only", "enable_china": False,
        "ios": None if stable_beta else {
            "bundle_id": "com.kingstacker.libzora",
            "configuration": "Release",
            "signing": "Apple Distribution + matching app and widget profiles",
            "cloudkit_container": "iCloud.com.kingstacker.libzora" if prod else "iCloud.com.kingstacker.libzora.beta",
            "testflight": not prod,
            "internal_only": not prod,
            "submit_for_app_review": "ios-app-store-review" in channels,
            "app_store_submission": "manual App Store Connect approval; Apple controls review and release timing" if prod else "forbidden",
            "official_build_recipe": "scripts/build-ios-testflight.sh --app-store (App Store build only)" if prod else "scripts/build-ios-full-beta.py (internal export only)",
        },
        "desktop": {
            "macos": "Developer ID + notarization + Beta CloudKit" if stable_beta else "Developer ID + notarization" if prod else "Full Beta; requires a Beta-enabled Apple profile for CloudKit",
            "windows": "Windows release packaging; Authenticode not verified here" if prod else "Full Beta; verify on a Windows host before distributing",
            "build_recipes": ["scripts/build-macos-release.sh", "scripts/Build-Release.ps1", "scripts/build-linux-release.sh"],
            "github_environment": "client-production" if prod or stable_beta else None,
            **({"account_channel": "full-beta", "cloudkit_container": "iCloud.com.kingstacker.libzora.beta"} if stable_beta else {}),
        },
        "rollback_client_version": rollback,
        "rollback": "Disable official cloud capability separately if needed. Keep previous signed desktop assets; iOS rollback requires a newer reviewed build. Never copy sandbox sessions, keys or libraries.",
        "publish_performed": False,
    }


def validate(plan: dict, digest: str, *, expected_sha: str, channel: str | None = None, expected_tag: str | None = None,
             expected_environment: str = "production") -> None:
    if not DIGEST.fullmatch(digest) or not hmac.compare_digest(encode_hash(plan), digest):
        raise Refused("Release plan digest changed.")
    try:
        created, expires = plan["created_unix"], plan["expires_unix"]
        nonce = plan["nonce"]
        if type(created) is not int or type(expires) is not int or expires != created + LIFETIME:
            raise Refused("Invalid release plan validity window.")
        if not isinstance(nonce, str) or not re.fullmatch(r"[0-9a-f]{32}", nonce):
            raise Refused("Invalid release plan nonce.")
        if not created <= int(time.time()) < expires:
            raise Refused("Release plan expired or is not current. Prepare a new plan.")
        expected = release_shape(plan["environment"], plan["version"], plan["build"], plan["source_sha"],
                                 plan["channels"], plan["rollback_client_version"])
        expected.update(created_unix=created, expires_unix=expires, nonce=nonce)
        if canonical(expected) != canonical(plan) or plan["source_sha"] != expected_sha:
            raise Refused("Plan does not match the fixed release policy or current source SHA.")
        if channel and (expected_environment not in ("production", "stable-beta") or plan["environment"] != expected_environment
                        or channel not in plan["channels"] or plan["desktop_tag"] != expected_tag):
            raise Refused("Plan does not authorize this production channel and tag.")
    except (KeyError, TypeError) as error:
        raise Refused("Invalid release plan fields.") from error


def write_new(path: Path, data: bytes) -> None:
    if path.resolve().is_relative_to(ROOT):
        raise Refused("Keep plan and receipt files outside the source checkout.")
    # Exclusive creation prevents replacing an earlier approval or following a symlink.
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    with os.fdopen(fd, "wb") as stream:
        stream.write(data)


def read_plan(path: Path) -> dict:
    flags = os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0)
    if path.is_symlink():
        raise Refused("Refusing a linked release plan.")
    fd = os.open(path, flags)
    with os.fdopen(fd, "rb") as stream:
        if not stat.S_ISREG(os.fstat(stream.fileno()).st_mode):
            raise Refused("The release plan must be a regular file.")
        return strict_doc(stream.read(MAX_DOCUMENT + 1))


def guard_environment() -> None:
    if any(name in os.environ for name in OVERRIDES) or os.environ.get("UPLOAD_TO_TESTFLIGHT", "0") != "0":
        raise Refused("Unset QA, server and upload overrides before preparing a production release.")


def summary(plan: dict, digest: str) -> None:
    ios, desktop = plan["ios"], plan["desktop"]
    print(f"{plan['environment'].upper()}: {plan['version']} build {plan['build']} @ {plan['source_sha']}")
    print(f"VPS: {plan['account_vps']} | Worker: {plan['worker_upload']} | R2: {plan['r2_bucket']}")
    print(f"International only; mainland China not enabled. Channels: {', '.join(plan['channels'])}")
    if ios is not None:
        print(f"iOS: {ios['bundle_id']} | {ios['signing']} | TestFlight: {ios['testflight']} | App Review: {ios['submit_for_app_review']}")
    else:
        print(f"Desktop only: {desktop['account_channel']} | {desktop['cloudkit_container']} | no iOS release")
    print(f"macOS: {desktop['macos']} | Windows: {desktop['windows']}")
    print(f"Rollback: {plan['rollback_client_version'] or 'keep existing app'} | {plan['rollback']}")
    print(f"Plan SHA-256: {digest}\nNo build, signing, deployment, upload or release performed.")


def confirm(args: argparse.Namespace, plan: dict) -> None:
    guard_environment()
    if args.environment != "production" or plan["environment"] != "production":
        raise Refused("Confirmation requires an explicit production plan and command.")
    validate(plan, args.digest, expected_sha=source_sha())
    summary(plan, args.digest)
    if not sys.stdin.isatty() or not sys.stdout.isatty():
        raise Refused("A human must reconfirm in an interactive terminal. No stdin pipe or environment approval.")
    phrase = "CONFIRM PRODUCTION " + args.digest
    print("To prepare the local handoff, type exactly:\n" + phrase, flush=True)
    if input().strip() != phrase:
        raise Refused("Production handoff was not confirmed.")
    # Recheck expiry, file bytes, endpoints and Git after the interactive wait.
    latest = read_plan(args.file)
    validate(latest, args.digest, expected_sha=source_sha())
    write_new(args.receipt, canonical({
        "environment": "production", "plan_sha256": args.digest, "source_sha": latest["source_sha"],
        "channels": latest["channels"], "expires_unix": latest["expires_unix"],
        "kind": "handoff-only", "publish_performed": False,
        "requires_review": "Repository owner approval in the protected GitHub environment for desktop; separate user verification in App Store Connect for iOS."
    }))
    print("Local handoff written. It is not a deployment credential or an upload.")


def is_release_metadata(name: str) -> bool:
    base = name.rsplit("/", 1)[-1].lower()
    return (base in ("info.plist", "appsettings.json", "appsettings.production.json",
                     "deployment.json", "libzora-deployment.json")
            or base.endswith((".runtimeconfig.json", ".dll.config", ".exe.config", ".entitlements")))


def scan_stream(stream, *, effective_metadata: bool) -> bool:
    previous = b""
    shared_literals = False
    while chunk := stream.read(128 * 1024):
        current = (previous + chunk).lower()
        if any(marker in current for marker in (QA_BYTES if effective_metadata else QA_BIN_FLAGS)):
            # Do not echo archive paths/contents: they may be secret-bearing.
            raise Refused("Production artifact contains a QA domain in effective metadata, or a QA bundle or build flag.")
        if not effective_metadata:
            shared_literals |= any(marker in current for marker in QA_BYTES)
        previous = current[-QA_OVERLAP:]
    return shared_literals


def scan_production(path: Path, platform: str, version: str | None, build: int | None) -> None:
    guard_environment()
    if not path.is_file() or path.is_symlink():
        raise Refused("Expected a regular package file.")
    if not version or not VERSION.fullmatch(version) or (platform == "ios" and (build is None or build <= 0)):
        raise Refused("Use the release plan's exact version and iOS build.")
    total = 0
    primary = []
    shared_literals = False
    if path.suffix in (".ipa", ".zip"):
        if platform == "ios" and path.suffix != ".ipa":
            raise Refused("iOS production verification requires the exact IPA.")
        with zipfile.ZipFile(path) as archive:
            for entry in archive.infolist():
                total += entry.file_size
                if total > MAX_PACKAGE_CONTENT:
                    raise Refused("Unpacked production archive exceeds the inspection limit.")
                if any(marker in entry.filename.lower() for marker in QA_TEXT):
                    raise Refused("Production artifact has a QA entry name.")
                if entry.is_dir():
                    continue
                is_app = (platform == "ios" and re.fullmatch(r"Payload/[^/]+\.app/Info\.plist", entry.filename)
                          or platform == "macos" and re.fullmatch(r"(?:[^/]+/)?Libzora\.app/Contents/Info\.plist", entry.filename))
                if is_app:
                    if entry.file_size > 128 * 1024:
                        raise Refused("Unexpected app metadata size.")
                    primary.append(plistlib.loads(archive.read(entry)))
                with archive.open(entry) as part:
                    shared_literals |= scan_stream(part, effective_metadata=is_release_metadata(entry.filename))
    elif platform in ("linux", "windows") and path.name.endswith((".tar.gz", ".tgz")):
        with tarfile.open(path, "r|gz") as archive:
            for entry in archive:
                total += entry.size
                if total > MAX_PACKAGE_CONTENT:
                    raise Refused("Unpacked production archive exceeds the inspection limit.")
                if any(marker in entry.name.lower() for marker in QA_TEXT):
                    raise Refused("Production artifact has a QA entry name.")
                if entry.isfile():
                    part = archive.extractfile(entry)
                    if part is None:
                        raise Refused("Could not inspect a production archive entry.")
                    with part:
                        shared_literals |= scan_stream(part, effective_metadata=is_release_metadata(entry.name))
    else:
        raise Refused("Scan an unpackable IPA, ZIP or TAR.GZ, not an opaque installer or disk image.")
    if platform in ("ios", "macos"):
        expected_id = "com.kingstacker.libzora" if platform == "ios" else "io.github.kingstacker.libzora"
        if len(primary) != 1 or not isinstance(primary[0], dict) or primary[0].get("CFBundleIdentifier") != expected_id \
                or primary[0].get("CFBundleDisplayName") != "Libzora" \
                or str(primary[0].get("CFBundleShortVersionString")) != version \
                or primary[0].get("LibzoraAccountDeployment") != "production" \
                or (platform == "ios" and (primary[0].get("TFInternalTestingOnly") is True or str(primary[0].get("CFBundleVersion")) != str(build))):
            raise Refused("App metadata does not match the production bundle, release version and build.")
    with path.open("rb") as package:
        package_hash = hashlib.file_digest(package, "sha256").hexdigest() if hasattr(hashlib, "file_digest") else package_sha(package)
    print(f"Production artifact static QA/metadata check passed. SHA-256: {package_hash}")
    if shared_literals:
        print("Shared code contains QA literals; this inspection cannot prove every effective runtime account endpoint.")
    print("This is not signature verification, notarization, an upload, or publication.")


def package_sha(package) -> str:
    digest = hashlib.sha256()
    while chunk := package.read(128 * 1024):
        digest.update(chunk)
    return digest.hexdigest()


def main() -> int:
    cli = argparse.ArgumentParser(description=__doc__)
    sub = cli.add_subparsers(dest="command", required=True)
    plan = sub.add_parser("plan", help="prepare a dry-run plan; default is isolated Beta")
    plan.add_argument("--environment", choices=sorted(RELEASE_MODES), default="beta")
    plan.add_argument("--version")
    plan.add_argument("--build", type=int)
    plan.add_argument("--channel", choices=sorted(PRODUCTION_CHANNELS | {"beta"}), action="append")
    plan.add_argument("--rollback")
    plan.add_argument("--out", required=True, type=Path)
    approve = sub.add_parser("confirm", help="reconfirm a production plan and write a local handoff, never publish")
    approve.add_argument("environment", choices=["production"])
    approve.add_argument("file", type=Path)
    approve.add_argument("--digest", required=True)
    approve.add_argument("--receipt", required=True, type=Path)
    ci = sub.add_parser("verify-ci", help="verify plan from stdin, not a substitute for protected environment review")
    ci.add_argument("--environment", choices=("production", "stable-beta"), default="production")
    ci.add_argument("--digest", required=True)
    ci.add_argument("--sha", required=True)
    ci.add_argument("--tag", required=True)
    ci.add_argument("--channel", choices=["desktop-stable", "windows-stable"], required=True)
    scan = sub.add_parser("scan-production", help="reject QA identifiers in a release archive; no network or signature operations")
    scan.add_argument("file", type=Path)
    scan.add_argument("--platform", choices=["ios", "macos", "windows", "linux"], required=True)
    scan.add_argument("--version", required=True)
    scan.add_argument("--build", type=int)
    args = cli.parse_args()
    try:
        if args.command == "plan":
            if args.environment != "beta":
                guard_environment()
                if not args.version or args.build is None or not args.channel:
                    raise Refused("Stable release requires explicit --version, --build, --channel and --rollback.")
            project = ET.parse(ROOT / "src/Libzora.Mobile.iOS/Libzora.Mobile.iOS.csproj")
            version = args.version or project.findtext(".//ApplicationDisplayVersion", "")
            build = args.build if args.build is not None else int(project.findtext(".//ApplicationVersion", "0"))
            channels = sorted(set(args.channel or ["beta"]))
            proposal = release_shape(args.environment, version, build, source_sha(), channels, args.rollback)
            now = int(time.time())
            proposal.update(created_unix=now, expires_unix=now + LIFETIME, nonce=secrets.token_hex(16))
            write_new(args.out, canonical(proposal))
            summary(proposal, encode_hash(proposal))
        elif args.command == "confirm":
            confirm(args, read_plan(args.file))
        elif args.command == "scan-production":
            scan_production(args.file, args.platform, args.version, args.build)
        else:
            guard_environment()
            if source_sha() != args.sha:
                raise Refused("GitHub checkout differs from the approved source.")
            proposal = strict_doc(sys.stdin.buffer.read(MAX_DOCUMENT + 1))
            validate(proposal, args.digest, expected_sha=args.sha, channel=args.channel, expected_tag=args.tag,
                     expected_environment=args.environment)
            print(f"Verified release plan {args.digest}; protected environment approval is still required.")
    except (Refused, OSError, ValueError, EOFError, subprocess.SubprocessError, ET.ParseError,
            zipfile.BadZipFile, tarfile.TarError, RuntimeError) as error:
        # Paths and Git diagnostics can contain credentials; only print policy wording.
        print(f"Release preflight refused: {error if isinstance(error, Refused) else 'could not read or write required local inputs'}", file=sys.stderr)
        return 2
    return 0


if __name__ == "__main__":
    sys.exit(main())
