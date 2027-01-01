#!/usr/bin/env python3
"""Verify an iOS .ipa or .app bundle satisfies App Store / TestFlight invariants."""

from __future__ import annotations

import argparse
import os
from pathlib import Path
import plistlib
import re
import shutil
import subprocess
import sys
import tempfile
import zipfile

EXPECTED_APP_BUNDLE_ID = "com.kingstacker.libzora"
EXPORT_CODE_ENV = "LIBZORA_IOS_EXPORT_COMPLIANCE_CODE"
EXPECTED_WIDGET_BUNDLE_ID = "com.kingstacker.libzora.widgets"
REQUIRED_PRIVACY_CATEGORIES = (
    "NSPrivacyAccessedAPICategoryUserDefaults",
    "NSPrivacyAccessedAPICategoryFileTimestamp",
    "NSPrivacyAccessedAPICategoryDiskSpace",
    "NSPrivacyAccessedAPICategorySystemBootTime",
)
# Keep this inventory in sync with App Privacy and the embedded policies. A
# new purpose or category needs a fresh review, not just a valid plist type.
ACCOUNT_DATA_TYPES = {
    "NSPrivacyCollectedDataType" + name for name in (
        "EmailAddress", "UserID", "DeviceID", "PurchaseHistory",
        "ProductInteraction", "OtherUserContent", "OtherDataTypes",
    )
}


def _check_data_use(manifest: dict, label: str, expected: set[str], errors: list[str]) -> None:
    if manifest.get("NSPrivacyTracking") is not False or manifest.get("NSPrivacyTrackingDomains") != []:
        errors.append(f"{label}: tracking or tracking domains do not match the privacy policy.")
    entries = manifest.get("NSPrivacyCollectedDataTypes")
    if not isinstance(entries, list) or len(entries) != len(expected):
        errors.append(f"{label}: unexpected collected data inventory.")
        return
    remaining = expected.copy()
    for entry in entries:
        kind = entry.get("NSPrivacyCollectedDataType") if isinstance(entry, dict) else None
        if (not isinstance(kind, str) or kind not in remaining
                or entry.get("NSPrivacyCollectedDataTypeLinked") is not True
                or entry.get("NSPrivacyCollectedDataTypeTracking") is not False
                or entry.get("NSPrivacyCollectedDataTypePurposes") != ["NSPrivacyCollectedDataTypePurposeAppFunctionality"]):
            errors.append(f"{label}: unexpected collected data type, linkage, tracking or purpose.")
            return
        remaining.remove(kind)


REQUIRED_FRAMEWORKS = (
    ("libpdfium.framework", "libpdfium"),
    ("libSkiaSharp.framework", "libSkiaSharp"),
    ("libHarfBuzzSharp.framework", "libHarfBuzzSharp"),
)
ICLOUD_CONTAINER = "iCloud.com.kingstacker.libzora"
BETA_ICLOUD_CONTAINER = "iCloud.com.kingstacker.libzora.beta"
VERSION_RE = re.compile(r"^\d+(?:\.\d+)*$")


def _parse_version_tuple(version: str) -> tuple[int, ...]:
    if not version or not VERSION_RE.match(version):
        raise ValueError(f"Invalid version string: {version!r}")
    parts = [int(part) for part in version.split(".")]
    while len(parts) < 3:
        parts.append(0)
    return tuple(parts)


def _load_plist(path: Path) -> dict:
    with path.open("rb") as stream:
        data = plistlib.load(stream)
    if not isinstance(data, dict):
        raise ValueError(f"Plist root is not a dictionary: {path}")
    return data


def _extract_vtool_info(binary: Path) -> tuple[str | None, str | None]:
    output = subprocess.check_output(["vtool", "-show-build", str(binary)], text=True, stderr=subprocess.STDOUT)
    platform: str | None = None
    minos: str | None = None
    cmd_name: str | None = None
    for raw_line in output.splitlines():
        line = raw_line.strip()
        if line.startswith("cmd "):
            cmd_name = line.split(None, 1)[1].strip()
            if cmd_name == "LC_VERSION_MIN_IPHONEOS" and platform is None:
                platform = "IOS"
            continue
        if cmd_name not in ("LC_BUILD_VERSION", "LC_VERSION_MIN_IPHONEOS"):
            continue
        if cmd_name == "LC_BUILD_VERSION":
            if line.startswith("platform "):
                platform = line.split(None, 1)[1].strip()
            elif line.startswith("minos ") and minos is None:
                minos = line.split(None, 1)[1].strip()
        elif cmd_name == "LC_VERSION_MIN_IPHONEOS":
            if line.startswith("version ") and minos is None:
                minos = line.split(None, 1)[1].strip()
    return platform, minos


def _check_macho_binary(binary: Path, app_min_os: tuple[int, ...], label: str, errors: list[str]) -> None:
    try:
        archs = subprocess.check_output(["lipo", "-archs", str(binary)], text=True, stderr=subprocess.STDOUT).strip().split()
    except subprocess.CalledProcessError as error:
        errors.append(f"{label}: failed to inspect architectures via lipo ({error.output.strip()}).")
        return
    if archs != ["arm64"]:
        errors.append(f"{label}: expected arm64 device slice only, found {archs}.")

    try:
        platform, minos = _extract_vtool_info(binary)
    except subprocess.CalledProcessError as error:
        errors.append(f"{label}: failed to inspect build version via vtool ({error.output.strip()}).")
        return
    if platform not in ("IOS", "2"):
        errors.append(f"{label}: expected IOS Mach-O platform, found {platform!r}.")
    if not minos:
        errors.append(f"{label}: missing minimum OS version in Mach-O load commands.")
    else:
        try:
            if _parse_version_tuple(minos) > app_min_os:
                errors.append(
                    f"{label}: Mach-O minos {minos} exceeds app MinimumOSVersion ({'.'.join(map(str, app_min_os))})."
                )
        except ValueError as error:
            errors.append(f"{label}: {error}")


def _verify_signature_and_entitlements(
    target: Path,
    label: str,
    errors: list[str],
    *,
    require_beta_reports: bool = False,
    require_app_group: bool = False,
    require_icloud: bool = False,
    require_apple_signin: bool = False,
    full_beta: bool = False,
) -> None:
    verify = subprocess.run(
        ["codesign", "--verify", "--strict", str(target)],
        text=True,
        capture_output=True,
    )
    if verify.returncode != 0:
        detail = (verify.stderr or verify.stdout).strip()
        errors.append(f"{label}: codesign verification failed ({detail}).")
        return

    if not (require_beta_reports or require_app_group or require_icloud or require_apple_signin):
        return

    ent_proc = subprocess.run(
        ["codesign", "-d", "--entitlements", ":-", "--xml", str(target)],
        capture_output=True,
    )
    if ent_proc.returncode != 0:
        errors.append(f"{label}: failed to read signed entitlements ({ent_proc.stderr.decode('utf-8', 'replace').strip()}).")
        return
    try:
        entitlements = plistlib.loads(ent_proc.stdout)
    except Exception as error:
        errors.append(f"{label}: failed to parse signed entitlements ({error}).")
        return

    if "aps-environment" in entitlements or "com.apple.developer.aps-environment" in entitlements:
        errors.append(f"{label}: unexpected push entitlement in a channel without APNs configuration.")
    if entitlements.get("get-task-allow") is True:
        errors.append(f"{label}: distribution build must not carry get-task-allow=true.")
    if require_beta_reports and entitlements.get("beta-reports-active") is not True:
        errors.append(f"{label}: missing beta-reports-active=true entitlement required for TestFlight.")
    if require_app_group:
        groups = entitlements.get("com.apple.security.application-groups")
        if not isinstance(groups, list) or "group.com.kingstacker.libzora" not in groups:
            errors.append(f"{label}: missing com.apple.security.application-groups entitlement.")
    if require_icloud:
        if entitlements.get("com.apple.developer.icloud-container-environment") != "Production":
            errors.append(f"{label}: iCloud container environment must be the string Production.")
        for key in ("com.apple.developer.icloud-container-identifiers", "com.apple.developer.ubiquity-container-identifiers"):
            containers = entitlements.get(key)
            expected = BETA_ICLOUD_CONTAINER if full_beta else ICLOUD_CONTAINER
            if containers != [expected]:
                errors.append(f"{label}: {key} must contain only {expected}.")
        services = entitlements.get("com.apple.developer.icloud-services")
        if not isinstance(services, list) or not {"CloudDocuments", "CloudKit"}.issubset(services):
            errors.append(f"{label}: iCloud services must include CloudDocuments and CloudKit.")
    if require_apple_signin:
        signin = entitlements.get("com.apple.developer.applesignin")
        if not isinstance(signin, list) or "Default" not in signin:
            errors.append(f"{label}: missing com.apple.developer.applesignin=['Default'] entitlement.")


def configured_export_code() -> str:
    code = os.environ.get(EXPORT_CODE_ENV, "")
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_-]{5,127}", code):
        raise ValueError("Configure a valid LIBZORA_IOS_EXPORT_COMPLIANCE_CODE on the signing host.")
    return code


def verify_app_bundle(
    app_dir: Path,
    *,
    allow_unsigned: bool = False,
    expect_widgets: bool = False,
    expect_icloud: bool = False,
    expect_apple_signin: bool = False,
    full_beta: bool = False,
    expect_version: str | None = None,
    expect_build: str | None = None,
    check_macho: bool | None = None,
) -> list[str]:
    """Return a list of validation error messages (empty list means valid)."""
    errors: list[str] = []
    if not app_dir.is_dir():
        return [f"App bundle directory does not exist: {app_dir}"]

    info_path = app_dir / "Info.plist"
    if not info_path.is_file():
        return [f"Missing main app Info.plist: {info_path}"]
    try:
        app_info = _load_plist(info_path)
    except Exception as error:
        return [f"Invalid main app Info.plist: {error}"]

    if full_beta:
        expect_widgets = expect_icloud = expect_apple_signin = True
        if allow_unsigned or app_info.get("LibzoraAccountDeployment") != "full-beta" or app_info.get("CFBundleDisplayName") != "Libzora Beta":
            errors.append("Expected signed full Beta app metadata.")
        if list(app_info.get("NSUbiquitousContainers") or {}) != [BETA_ICLOUD_CONTAINER]:
            errors.append("Expected only the dedicated Beta iCloud container.")
    elif not allow_unsigned:
        if app_info.get("LibzoraAccountDeployment") != "production" or app_info.get("TFInternalTestingOnly", False) is not False:
            errors.append("Expected production metadata without an internal TestFlight restriction.")
        if expect_icloud and list(app_info.get("NSUbiquitousContainers") or {}) != [ICLOUD_CONTAINER]:
            errors.append("Expected only the production iCloud container.")
    bundle_id = app_info.get("CFBundleIdentifier")
    if bundle_id != EXPECTED_APP_BUNDLE_ID:
        errors.append(f"Main app CFBundleIdentifier is {bundle_id!r}, expected {EXPECTED_APP_BUNDLE_ID!r}.")

    # Inspect the packaged main manifest, not the source or an embedded extension.
    # plistlib distinguishes a Boolean from integer 1 only with an identity check.
    if app_info.get("ITSAppUsesNonExemptEncryption") is not True:
        errors.append("Main app ITSAppUsesNonExemptEncryption must be boolean true.")
    try:
        expected_export_code = configured_export_code()
    except ValueError as error:
        errors.append(str(error))
    else:
        if app_info.get("ITSEncryptionExportComplianceCode") != expected_export_code:
            errors.append("Main app ITSEncryptionExportComplianceCode must match the approved string.")

    short_version = str(app_info.get("CFBundleShortVersionString", ""))
    build_version = str(app_info.get("CFBundleVersion", ""))
    if expect_version is not None and short_version != expect_version:
        errors.append(f"Main app CFBundleShortVersionString is {short_version!r}, expected {expect_version!r}.")
    if expect_build is not None and build_version != expect_build:
        errors.append(f"Main app CFBundleVersion is {build_version!r}, expected {expect_build!r}.")

    min_os_raw = str(app_info.get("MinimumOSVersion", ""))
    try:
        app_min_os = _parse_version_tuple(min_os_raw)
    except ValueError as error:
        errors.append(f"Main app MinimumOSVersion error: {error}")
        app_min_os = (15, 0, 0)

    # Kindle SMTP uses the upstream Lite packages. Do not silently reintroduce
    # the unused managed encryption assembly or its iOS AOT payload.
    for component in sorted(app_dir.rglob("*")):
        if component.is_file() and component.name.casefold().startswith("bouncycastle.cryptography."):
            errors.append(f"Unexpected Bouncy Castle runtime payload: {component.relative_to(app_dir)}")

    # 1. Privacy manifest in main app.
    privacy_path = app_dir / "PrivacyInfo.xcprivacy"
    if not privacy_path.is_file():
        errors.append("Missing main app PrivacyInfo.xcprivacy.")
    else:
        try:
            privacy = _load_plist(privacy_path)
            _check_data_use(privacy, "Main app PrivacyInfo.xcprivacy", ACCOUNT_DATA_TYPES, errors)
            declared = {
                entry.get("NSPrivacyAccessedAPIType"): entry.get("NSPrivacyAccessedAPITypeReasons")
                for entry in privacy.get("NSPrivacyAccessedAPITypes", [])
                if isinstance(entry, dict)
            }
            for category in REQUIRED_PRIVACY_CATEGORIES:
                reasons = declared.get(category)
                if not isinstance(reasons, list) or not reasons:
                    errors.append(f"Main app PrivacyInfo.xcprivacy is missing reasons for {category}.")
        except Exception as error:
            errors.append(f"Invalid main app PrivacyInfo.xcprivacy: {error}")

    # 2. Disallow bare .dylib files at bundle root or directly under Frameworks/.
    for bare_dylib in sorted(app_dir.glob("*.dylib")):
        errors.append(f"Unexpected standalone dylib in app root (ITMS-90171): {bare_dylib.name}")
    frameworks_dir = app_dir / "Frameworks"
    if not frameworks_dir.is_dir():
        errors.append("Missing Frameworks directory.")
    else:
        for bare_dylib in sorted(frameworks_dir.glob("*.dylib")):
            errors.append(f"Unexpected standalone dylib in Frameworks/ (ITMS-90171): {bare_dylib.name}")

        for fw_name, bin_name in REQUIRED_FRAMEWORKS:
            fw_dir = frameworks_dir / fw_name
            if not fw_dir.is_dir():
                errors.append(f"Missing required framework: Frameworks/{fw_name}")
            elif not (fw_dir / bin_name).is_file():
                errors.append(f"Missing framework binary: Frameworks/{fw_name}/{bin_name}")

        for fw_dir in sorted(frameworks_dir.glob("*.framework")):
            fw_plist_path = fw_dir / "Info.plist"
            if not fw_plist_path.is_file():
                errors.append(f"Missing Info.plist in {fw_dir.name}.")
                continue
            try:
                fw_info = _load_plist(fw_plist_path)
            except Exception as error:
                errors.append(f"Invalid Info.plist in {fw_dir.name}: {error}")
                continue
            platforms = fw_info.get("CFBundleSupportedPlatforms")
            if platforms != ["iPhoneOS"]:
                errors.append(
                    f"{fw_dir.name}/Info.plist CFBundleSupportedPlatforms is {platforms!r}, expected ['iPhoneOS'] (ITMS-90542)."
                )
            if str(fw_info.get("DTPlatformName", "")).lower() == "iphonesimulator" or str(
                fw_info.get("DTSDKName", "")
            ).lower().startswith("iphonesimulator"):
                errors.append(f"{fw_dir.name}/Info.plist still contains iphonesimulator DT metadata.")
            fw_min_os = fw_info.get("MinimumOSVersion")
            if fw_min_os is not None:
                try:
                    if _parse_version_tuple(str(fw_min_os)) > app_min_os:
                        errors.append(
                            f"{fw_dir.name}/Info.plist MinimumOSVersion ({fw_min_os}) exceeds app MinimumOSVersion ({min_os_raw})."
                        )
                except ValueError as error:
                    errors.append(f"{fw_dir.name}/Info.plist MinimumOSVersion error: {error}")

    # 3. Widget extension checks.
    widget_dir = app_dir / "PlugIns" / "LibzoraWidgets.appex"
    has_widget = widget_dir.is_dir()
    if expect_widgets and not has_widget:
        errors.append("Missing PlugIns/LibzoraWidgets.appex.")
    elif has_widget:
        widget_info_path = widget_dir / "Info.plist"
        if not widget_info_path.is_file():
            errors.append("Missing PlugIns/LibzoraWidgets.appex/Info.plist.")
        else:
            try:
                widget_info = _load_plist(widget_info_path)
                if full_beta and widget_info.get("LibzoraAccountDeployment") != "full-beta":
                    errors.append("Missing Beta-only widget snapshot scope.")
                if not full_beta and not allow_unsigned and widget_info.get("LibzoraAccountDeployment", "production") != "production":
                    errors.append("Unexpected widget snapshot scope in a production app.")
                if widget_info.get("CFBundleIdentifier") != EXPECTED_WIDGET_BUNDLE_ID:
                    errors.append(
                        f"Widget CFBundleIdentifier is {widget_info.get('CFBundleIdentifier')!r}, expected {EXPECTED_WIDGET_BUNDLE_ID!r}."
                    )
                if widget_info.get("DTPlatformName") != "iphoneos":
                    errors.append("Widget DTPlatformName must be iphoneos (ITMS-90507).")
                required_capabilities = widget_info.get("UIRequiredDeviceCapabilities")
                if not isinstance(required_capabilities, list) or "arm64" not in required_capabilities:
                    errors.append("Widget UIRequiredDeviceCapabilities must include arm64 (ITMS-90502).")
                if str(widget_info.get("CFBundleShortVersionString", "")) != short_version:
                    errors.append(
                        f"Widget CFBundleShortVersionString ({widget_info.get('CFBundleShortVersionString')!r}) "
                        f"does not match main app ({short_version!r})."
                    )
                if str(widget_info.get("CFBundleVersion", "")) != build_version:
                    errors.append(
                        f"Widget CFBundleVersion ({widget_info.get('CFBundleVersion')!r}) "
                        f"does not match main app ({build_version!r})."
                    )
            except Exception as error:
                errors.append(f"Invalid widget Info.plist: {error}")

        widget_privacy = widget_dir / "PrivacyInfo.xcprivacy"
        if not widget_privacy.is_file():
            errors.append("Missing PlugIns/LibzoraWidgets.appex/PrivacyInfo.xcprivacy.")
        else:
            try:
                _check_data_use(_load_plist(widget_privacy), "Widget PrivacyInfo.xcprivacy", set(), errors)
            except Exception as error:
                errors.append(f"Invalid widget PrivacyInfo.xcprivacy: {error}")

    # 4. Mach-O slice & deployment target checks on macOS.
    if check_macho is None:
        check_macho = sys.platform == "darwin" and shutil.which("vtool") is not None and shutil.which("lipo") is not None
    if check_macho:
        main_exe = app_dir / str(app_info.get("CFBundleExecutable", "Libzora.Mobile.iOS"))
        if not main_exe.is_file():
            errors.append(f"Missing main executable: {main_exe.name}")
        else:
            _check_macho_binary(main_exe, app_min_os, main_exe.name, errors)
        for fw_name, bin_name in REQUIRED_FRAMEWORKS:
            fw_bin = frameworks_dir / fw_name / bin_name
            if fw_bin.is_file():
                _check_macho_binary(fw_bin, app_min_os, f"{fw_name}/{bin_name}", errors)
        if has_widget:
            widget_bin = widget_dir / "LibzoraWidgets"
            if widget_bin.is_file():
                # Widget MinimumOSVersion is 17.0, independent from main app 15.0;
                # verify arm64 + IOS platform without clamping widget minos to 15.0.
                try:
                    archs = subprocess.check_output(["lipo", "-archs", str(widget_bin)], text=True).strip().split()
                    if archs != ["arm64"]:
                        errors.append(f"LibzoraWidgets: expected arm64 device slice only, found {archs}.")
                    platform, _ = _extract_vtool_info(widget_bin)
                    if platform not in ("IOS", "2"):
                        errors.append(f"LibzoraWidgets: expected IOS Mach-O platform, found {platform!r}.")
                except subprocess.CalledProcessError as error:
                    errors.append(f"LibzoraWidgets: failed to inspect Mach-O ({error}).")

    # 5. Codesign and TestFlight entitlements checks.
    if not allow_unsigned:
        for fw_dir in sorted(frameworks_dir.glob("*.framework")):
            _verify_signature_and_entitlements(fw_dir, f"Frameworks/{fw_dir.name}", errors)
        if has_widget:
            _verify_signature_and_entitlements(
                widget_dir,
                "PlugIns/LibzoraWidgets.appex",
                errors,
                require_beta_reports=True,
                require_app_group=True,
            )
        _verify_signature_and_entitlements(
            app_dir,
            app_dir.name,
            errors,
            require_beta_reports=True,
            require_app_group=expect_widgets,
            full_beta=full_beta,
            require_icloud=expect_icloud,
            require_apple_signin=expect_apple_signin,
        )

    return errors


def _find_app_in_ipa(ipa_path: Path, scratch_dir: Path) -> Path:
    with zipfile.ZipFile(ipa_path) as archive:
        archive.extractall(scratch_dir)
    payload_dir = scratch_dir / "Payload"
    if not payload_dir.is_dir():
        raise ValueError(f"IPA is missing Payload/ directory: {ipa_path}")
    apps = sorted(payload_dir.glob("*.app"))
    if len(apps) != 1:
        raise ValueError(f"Expected 1 .app bundle in Payload/, found {len(apps)}")
    return apps[0]


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    target = parser.add_mutually_exclusive_group(required=True)
    target.add_argument("--ipa", type=Path, help="Path to the .ipa archive")
    target.add_argument("--app", type=Path, help="Path to the .app bundle")
    parser.add_argument("--allow-unsigned", action="store_true", help="Skip codesign & beta-reports-active checks")
    parser.add_argument("--expect-widgets", action="store_true", help="Require PlugIns/LibzoraWidgets.appex")
    parser.add_argument("--expect-icloud", action="store_true", help="Require signed Production iCloud Documents access")
    parser.add_argument("--expect-apple-signin", action="store_true", help="Require signed Sign in with Apple entitlement")
    parser.add_argument("--expect-version", default=None, help="Expected CFBundleShortVersionString")
    parser.add_argument("--expect-build", default=None, help="Expected CFBundleVersion")
    args = parser.parse_args(argv)

    try:
        if args.ipa is not None:
            if not args.ipa.is_file():
                raise ValueError(f"IPA does not exist: {args.ipa}")
            with tempfile.TemporaryDirectory(prefix="libzora-ipa-verify-") as tmp:
                app_dir = _find_app_in_ipa(args.ipa, Path(tmp))
                errors = verify_app_bundle(
                    app_dir,
                    allow_unsigned=args.allow_unsigned,
                    expect_widgets=args.expect_widgets,
                    expect_icloud=args.expect_icloud,
                    expect_apple_signin=args.expect_apple_signin,
                    expect_version=args.expect_version,
                    expect_build=args.expect_build,
                )
        else:
            errors = verify_app_bundle(
                args.app,
                allow_unsigned=args.allow_unsigned,
                expect_widgets=args.expect_widgets,
                expect_icloud=args.expect_icloud,
                expect_apple_signin=args.expect_apple_signin,
                expect_version=args.expect_version,
                expect_build=args.expect_build,
            )
    except (OSError, ValueError, zipfile.BadZipFile) as error:
        print(f"iOS bundle verification failed: {error}", file=sys.stderr)
        return 2

    if errors:
        print("iOS bundle verification failed:", file=sys.stderr)
        for item in errors:
            print(f"  - {item}", file=sys.stderr)
        return 1

    print("iOS bundle verification passed (0 errors).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
