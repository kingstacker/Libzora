#!/usr/bin/env python3
"""Local-only iOS Full Beta build. No upload or install. Default: unsigned policy check."""

from __future__ import annotations

import argparse
from datetime import datetime, timezone
import hashlib
import os
from pathlib import Path
import plistlib
import re
import runpy
import subprocess
import sys
import tempfile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
APP = ROOT / "src/Libzora.Mobile.iOS"
PROJECT = APP / "Libzora.Mobile.iOS.csproj"
SIGN = runpy.run_path(str(HERE / "prepare-ios-testflight-signing.py"))
VERIFY = runpy.run_path(str(HERE / "verify-ios-ipa.py"))
CONTAINER = "iCloud.com.kingstacker.libzora.beta"


def export_options(profile: dict, *, invited: bool = False) -> dict:
    return {
        "destination": "export", "method": "app-store-connect",
        "manageAppVersionAndBuildNumber": False, "testFlightInternalTestingOnly": not invited,
        "signingStyle": "manual", "signingCertificate": "Apple Distribution",
        "teamID": profile["team_id"], "uploadSymbols": False,
        "iCloudContainerEnvironment": "Production",
        "provisioningProfiles": {
            SIGN["DEFAULT_APP_BUNDLE_ID"]: profile["app_uuid"],
            SIGN["DEFAULT_WIDGET_BUNDLE_ID"]: profile["widget_uuid"],
        },
    }


def check_app(app: Path, version: str, build: str, *, exported: bool, invited: bool = False) -> None:
    errors = VERIFY["verify_app_bundle"](app, expect_version=version, expect_build=build, full_beta=True)
    if errors:
        raise ValueError("; ".join(errors))
    info = plistlib.loads((app / "Info.plist").read_bytes())
    # Xcode omits this key on a normal distribution export. Do not accept an
    # internal-only IPA for the invited group, or an unmarked IPA for internal QA.
    if exported and info.get("TFInternalTestingOnly", False) is not (not invited):
        raise ValueError("Unexpected TestFlight audience marker in exported Beta IPA.")


def run(*args) -> None:
    subprocess.run(args, cwd=ROOT, check=True)


def development_profiles(app: dict, widget: dict) -> dict:
    """Check installed device profiles without exposing their device lists."""
    team = SIGN["_extract_team_id"](app, "app")
    if SIGN["_extract_team_id"](widget, "widget") != team:
        raise ValueError("Development profiles must be from the same team.")
    if not set(app.get("ProvisionedDevices", [])) & set(widget.get("ProvisionedDevices", [])):
        raise ValueError("Development profiles must share a registered device.")
    for profile, bundle in ((app, SIGN["DEFAULT_APP_BUNDLE_ID"]), (widget, SIGN["DEFAULT_WIDGET_BUNDLE_ID"])):
        expiry = profile.get("ExpirationDate")
        if not isinstance(expiry, datetime) or (expiry if expiry.tzinfo else expiry.replace(tzinfo=timezone.utc)) <= datetime.now(timezone.utc):
            raise ValueError("Missing or expired development profile.")
        ent = profile["Entitlements"]
        if (ent.get("get-task-allow") is not True or ent.get("beta-reports-active")
                or ent.get("application-identifier") != f"{team}.{bundle}"
                or SIGN["DEFAULT_APP_GROUP"] not in ent.get("com.apple.security.application-groups", [])):
            raise ValueError("Incorrect development identity, app group or application identifier.")
    ent = app["Entitlements"]
    for key, value in (("com.apple.developer.icloud-container-identifiers", CONTAINER),
                       ("com.apple.developer.ubiquity-container-identifiers", CONTAINER),
                       ("com.apple.developer.icloud-container-environment", "Development"),
                       ("com.apple.developer.icloud-services", "CloudKit"),
                       ("com.apple.developer.applesignin", "Default")):
        allowed = ent.get(key, [])
        if key == "com.apple.developer.icloud-services" and allowed in ("*", ["*"]):
            continue  # Apple grants all services; verify the actual CloudKit signature below.
        if value not in (allowed if isinstance(allowed, list) else [allowed]):
            raise ValueError(f"Development app profile does not authorize {value}.")
    return {"team_id": team, "app_uuid": app["UUID"], "widget_uuid": widget["UUID"]}


def verify_debug(app: Path, profile: dict, version: str, build: str) -> None:
    run("codesign", "--verify", "--deep", "--strict", app)
    widget = app / "PlugIns/LibzoraWidgets.appex"
    for path, bundle in ((app, SIGN["DEFAULT_APP_BUNDLE_ID"]), (widget, SIGN["DEFAULT_WIDGET_BUNDLE_ID"])):
        info = plistlib.loads((path / "Info.plist").read_bytes())
        ent = plistlib.loads(subprocess.check_output(["codesign", "-d", "--entitlements", "-", "--xml", path]))
        signature = subprocess.check_output(["codesign", "-dv", "--verbose=2", path],
            stderr=subprocess.STDOUT, text=True)
        if (info.get("DTPlatformName") != "iphoneos" or "Authority=Apple Development:" not in signature
                or info.get("CFBundleVersion") != build or info.get("CFBundleShortVersionString") != version
                or info.get("CFBundleIdentifier") != bundle or info.get("LibzoraAccountDeployment") != "full-beta"
                or ent.get("get-task-allow") is not True or ent.get("beta-reports-active")
                or ent.get("application-identifier") != f"{profile['team_id']}.{bundle}"
                or ent.get("com.apple.security.application-groups") != [SIGN["DEFAULT_APP_GROUP"]]):
            raise ValueError("Not a signed development Beta app/widget pair.")
        for key in ("com.apple.developer.icloud-container-identifiers", "com.apple.developer.ubiquity-container-identifiers"):
            if ent.get(key, []) != ([CONTAINER] if path == app else []):
                raise ValueError("Unexpected iCloud container in development Beta signature.")
        if path == app and (ent.get("com.apple.developer.icloud-container-environment") != "Development"
                            or "CloudKit" not in ent.get("com.apple.developer.icloud-services", [])
                            or ent.get("com.apple.developer.applesignin") != ["Default"]
                            or list(info.get("NSUbiquitousContainers", {})) != [CONTAINER]):
            raise ValueError("Unexpected CloudKit or Apple sign-in environment.")


def build_beta(args) -> None:
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", args.version) or not re.fullmatch(r"[1-9][0-9]{0,8}", args.build):
        raise ValueError("Use X.Y.Z and a positive numeric build number.")
    if os.environ.get("UPLOAD_TO_TESTFLIGHT", "0") != "0" or any(
        key in os.environ for key in (*runpy.run_path(str(HERE / "client-release.py"))["OVERRIDES"], "LibzoraProductionAccounts")
    ):
        raise ValueError("Remove upload, account, cloud and deployment overrides.")
    runpy.run_path(str(HERE / "check-beta-config.py"))["check"](ROOT)
    debug = args.debug_device
    invited = args.archive_invited_beta
    if invited and (debug or args.archive_internal_only or args.audit_archive_only):
        raise ValueError("Invited TestFlight builds require a separate local export.")
    if invited and (os.getenv("CI") or os.getenv("GITHUB_ACTIONS")):
        raise ValueError("Invited TestFlight export requires the local signing Mac.")
    if debug and args.beta_schema_confirmed:
        raise ValueError("TestFlight schema confirmation is not a device-build option.")
    props = [
        "-p:Configuration=Debug" if debug else "-p:Configuration=Release",
        "-p:RuntimeIdentifier=ios-arm64", "-p:_SdkIsSimulator=false", "-p:LibzoraFullBeta=true",
        "-p:LibzoraProductionAccounts=false", "-p:LibzoraAppleStoreKitSandbox=false",
        "-p:LibzoraOfficialCloudSandbox=false", "-p:LibzoraOfficialCloud=false",
        "-p:EnableICloud=true", "-p:EnableWidgets=true", "-p:EnableAppleSignIn=true",
        "-p:EnableIosSyncBuyout=true", "-p:EnableAccountUi=true", "-p:UseSwiftUIFrontend=true",
        "-p:ICloudContainerEnvironment=Development" if debug else "-p:ICloudContainerEnvironment=Production",
        "-p:BuildIpa=false", "-nodeReuse:false",
        f"-p:ApplicationDisplayVersion={args.version}", f"-p:ApplicationVersion={args.build}",
    ]
    if not (args.archive_internal_only or invited or args.audit_archive_only or (debug and args.out)):
        if args.out:
            raise ValueError("Choose an explicit build mode with --out.")
        run("dotnet", "msbuild", PROJECT, *props, "-p:EnableCodeSigning=false", "-t:ValidateFullBeta")
        print("Unsigned policy check only. No signing, archive, export or upload.")
        return

    if not args.out or ((args.archive_internal_only or invited) and not args.beta_schema_confirmed):
        raise ValueError("Require a new --out directory and explicit --beta-schema-confirmed before archiving.")
    if not debug:
        VERIFY["configured_export_code"]()
    output = args.out.resolve()
    if output.is_relative_to(ROOT) or output.exists() or any(c in str(output) for c in ";,\n"):
        raise ValueError("Choose a new output directory outside the checkout.")
    prefix = "APPLE_IOS_DEVELOPMENT_" if debug else "APPLE_IOS_"
    identity = os.environ.get(prefix + "SIGNING_IDENTITY", "")
    certificate = "Apple Development: " if debug else "Apple Distribution: "
    if not identity.startswith(certificate) or any(c in identity for c in ";,\n"):
        raise ValueError(f"Set {prefix}SIGNING_IDENTITY to the {certificate.strip(': ')} signing identity.")
    app_path, app_profile = SIGN["resolve_profile_input"](os.environ[prefix + "PROVISIONING_PROFILE"])
    widget_path, widget_profile = SIGN["resolve_profile_input"](os.environ[prefix + "WIDGET_PROVISIONING_PROFILE"])
    profile = (development_profiles(app_profile, widget_profile) if debug else SIGN["validate_ios_testflight_profiles"](
        app_profile, widget_profile, require_apple_signin=True, icloud_container=CONTAINER))
    if not profile["app_uuid"] or not profile["widget_uuid"] or any(c in str(widget_path) for c in ";,\n"):
        raise ValueError("Require installed Xcode profiles for app and widget.")
    # Do not register a new profile, revoke anything, or let Xcode choose a replacement.
    for key, path in (("app_uuid", app_path), ("widget_uuid", widget_path)):
        _, installed = SIGN["resolve_profile_input"](profile[key])
        if installed != (app_profile if path == app_path else widget_profile):
            raise ValueError("Installed provisioning profile mismatch.")

    output.mkdir(mode=0o700, parents=True)
    archive = output / f"Libzora-Beta-{args.build}.xcarchive"
    export = output / ("InvitedBeta" if invited else "InternalOnly")
    options = output / "ExportOptions.plist"
    run("dotnet", "restore", PROJECT, *props)
    signing = ["-p:EnableCodeSigning=true", f"-p:CodesignKey={identity}",
               f"-p:CodesignProvision={profile['app_uuid']}", f"-p:WidgetProvisioningProfile={widget_path}"]
    if debug:
        run("dotnet", "build", PROJECT, "--no-restore", *props, *signing, "-m:4",
            "-p:ArchiveOnBuild=false", "-p:UseSharedCompilation=false", f"-p:LibzoraDebugOutput={output}/")
        apps = list(output.rglob("Libzora.Mobile.iOS.app"))
        if len(apps) != 1:
            raise ValueError("Expected exactly one device application.")
        verify_debug(apps[0], profile, args.version, args.build)
        print("Verified local Debug Beta app and widget. No install, archive, export or upload.")
        return
    run("dotnet", "build", PROJECT, "--no-restore", *props, *signing, "-m:4",
        "-p:ArchiveOnBuild=true", f"-p:ArchiveDir={archive}",
        "-p:UseSharedCompilation=false", "-p:MtouchDebug=false", "-p:MtouchUseLlvm=false",
        "-p:Optimize=true")
    app = archive / "Products/Applications/Libzora.Mobile.iOS.app"
    check_app(app, args.version, args.build, exported=False)
    if args.audit_archive_only:
        print("Local archive checks passed. No export, no upload, no claim of service or schema readiness.")
        return
    options.write_bytes(plistlib.dumps(export_options(profile, invited=invited)))
    run("xcodebuild", "-exportArchive", "-archivePath", archive, "-exportPath", export, "-exportOptionsPlist", options)
    packages = list(export.glob("*.ipa"))
    if len(packages) != 1:
        raise ValueError("Expected exactly one local TestFlight export.")
    ipa = packages[0]
    with tempfile.TemporaryDirectory() as tmp:
        check_app(VERIFY["_find_app_in_ipa"](ipa, Path(tmp)), args.version, args.build, exported=True, invited=invited)
    run("python3", "-I", HERE / "check-ios-bundle-size.py", "--ipa", ipa)
    run("dotnet", "run", "--file", HERE / "verify-third-party.cs", "--", "--repository", ROOT,
        "--assets", APP / "obj/project.assets.json",
        "--resources", APP / "obj/Release/net10.0-ios/ios-arm64/third-party-resources.map",
        "--archive", ipa, "--archive-prefix", "Payload/Libzora.Mobile.iOS.app/", "--configuration", "Release")
    digest = hashlib.sha256()
    with ipa.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024**2), b""):
            digest.update(chunk)
    audience = "invited" if invited else "internal-only"
    print(f"Verified local TestFlight {audience} Beta: {ipa.name} SHA-256 {digest.hexdigest()}. No upload.")


if __name__ == "__main__":
    os.umask(0o077)
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version", required=True)
    parser.add_argument("--build", required=True)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--debug-device", action="store_true", help="Local development Beta. Without --out, only check policy.")
    mode.add_argument("--archive-internal-only", action="store_true")
    mode.add_argument("--archive-invited-beta", action="store_true",
                      help="Local Full Beta IPA eligible for external TestFlight review. No upload or invitation.")
    mode.add_argument("--audit-archive-only", action="store_true", help="Verify only a local signed archive, without exporting.")
    parser.add_argument("--beta-schema-confirmed", action="store_true")
    parser.add_argument("--out", type=Path)
    try:
        build_beta(parser.parse_args())
    except (KeyError, ValueError, OSError, subprocess.CalledProcessError) as error:
        parser.exit(2, f"Beta build stopped: {error}\n")
