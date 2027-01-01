#!/usr/bin/env python3
"""Validate iOS App Store / TestFlight provisioning profiles before publishing."""

from __future__ import annotations

import argparse
from datetime import datetime, timezone
import json
from pathlib import Path
import plistlib
import subprocess
import sys

DEFAULT_APP_BUNDLE_ID = "com.kingstacker.libzora"
DEFAULT_WIDGET_BUNDLE_ID = "com.kingstacker.libzora.widgets"
DEFAULT_ICLOUD_CONTAINER = "iCloud.com.kingstacker.libzora"
DEFAULT_APP_GROUP = "group.com.kingstacker.libzora"
DEFAULT_PROFILES_DIR = Path.home() / "Library/Developer/Xcode/UserData/Provisioning Profiles"


def decode_mobileprovision(profile_path: Path) -> dict:
    """Decode a CMS-signed .mobileprovision file into a plist dictionary."""
    try:
        output = subprocess.check_output(
            ["security", "cms", "-D", "-i", str(profile_path)],
            stderr=subprocess.PIPE,
        )
    except subprocess.CalledProcessError as error:
        detail = error.stderr.decode("utf-8", errors="replace").strip()
        raise ValueError(f"Unable to decode provisioning profile {profile_path}: {detail}") from error
    return plistlib.loads(output)


def resolve_profile_input(value: str, profiles_dir: Path | None = None) -> tuple[Path, dict]:
    """Resolve either a .mobileprovision file path or a provisioning UUID."""
    candidate = Path(value).expanduser()
    if candidate.is_file():
        return candidate.resolve(), decode_mobileprovision(candidate)

    search_dir = (profiles_dir or DEFAULT_PROFILES_DIR).expanduser()
    direct_uuid_file = search_dir / f"{value}.mobileprovision"
    if direct_uuid_file.is_file():
        return direct_uuid_file.resolve(), decode_mobileprovision(direct_uuid_file)

    if search_dir.is_dir():
        for path in sorted(search_dir.glob("*.mobileprovision")):
            try:
                decoded = decode_mobileprovision(path)
            except ValueError:
                continue
            if str(decoded.get("UUID", "")).strip().lower() == value.strip().lower():
                return path.resolve(), decoded

    raise ValueError(f"Provisioning profile not found by path or UUID: {value}")


def _extract_team_id(profile: dict, label: str) -> str:
    allowed = profile.get("Entitlements")
    teams = profile.get("TeamIdentifier")
    team_id = allowed.get("com.apple.developer.team-identifier") if isinstance(allowed, dict) else None
    if not team_id and isinstance(teams, list) and len(teams) == 1:
        team_id = teams[0]
    if not isinstance(team_id, str) or not team_id.strip():
        raise ValueError(f"The {label} profile is missing a valid Apple TeamIdentifier.")
    if isinstance(teams, list) and teams and team_id not in teams:
        raise ValueError(f"The {label} profile TeamIdentifier does not match its entitlements.")
    return team_id.strip()


def _validate_distribution_base(profile: dict, bundle_id: str, label: str) -> tuple[str, datetime, dict]:
    expiry = profile.get("ExpirationDate")
    if not isinstance(expiry, datetime):
        raise ValueError(f"The {label} profile is missing an ExpirationDate.")
    expiry_utc = expiry if expiry.tzinfo is not None else expiry.replace(tzinfo=timezone.utc)
    if expiry_utc <= datetime.now(timezone.utc):
        raise ValueError(f"The {label} profile has expired ({expiry_utc.isoformat()}).")

    allowed = profile.get("Entitlements")
    if not isinstance(allowed, dict):
        raise ValueError(f"The {label} profile has no Entitlements dictionary.")
    if allowed.get("get-task-allow") or allowed.get("com.apple.security.get-task-allow"):
        raise ValueError(f"Use an App Store distribution profile for {label}, not a development profile (get-task-allow is enabled).")
    if allowed.get("beta-reports-active") is not True:
        raise ValueError(
            f"The {label} profile must include beta-reports-active=true for TestFlight "
            "(create an App Store distribution profile, not Ad Hoc)."
        )

    team_id = _extract_team_id(profile, label)
    app_id = allowed.get("application-identifier") or allowed.get("com.apple.application-identifier")
    expected_app_id = f"{team_id}.{bundle_id}"
    if app_id != expected_app_id:
        raise ValueError(
            f"The {label} profile authorizes '{app_id}', expected '{expected_app_id}'."
        )
    return team_id, expiry_utc, allowed


def validate_ios_testflight_profiles(
    app_profile: dict,
    widget_profile: dict | None,
    *,
    require_widgets: bool = True,
    require_icloud: bool = True,
    require_apple_signin: bool = False,
    app_bundle_id: str = DEFAULT_APP_BUNDLE_ID,
    widget_bundle_id: str = DEFAULT_WIDGET_BUNDLE_ID,
    icloud_container: str = DEFAULT_ICLOUD_CONTAINER,
    app_group: str = DEFAULT_APP_GROUP,
) -> dict:
    """Validate app and widget provisioning profiles for TestFlight distribution."""
    app_team, app_expiry, app_allowed = _validate_distribution_base(app_profile, app_bundle_id, "main app")

    if require_icloud:
        for key in (
            "com.apple.developer.icloud-container-identifiers",
            "com.apple.developer.ubiquity-container-identifiers",
        ):
            containers = app_allowed.get(key)
            if not isinstance(containers, list) or icloud_container not in containers:
                raise ValueError(f"The main app profile must authorize {icloud_container} in {key}.")
        services = app_allowed.get("com.apple.developer.icloud-services")
        if services != "*" and (not isinstance(services, list) or not {"CloudDocuments", "CloudKit"}.issubset(services)):
            raise ValueError("The main app profile must authorize CloudDocuments and CloudKit in com.apple.developer.icloud-services.")

    if require_widgets:
        groups = app_allowed.get("com.apple.security.application-groups")
        if not isinstance(groups, list) or app_group not in groups:
            raise ValueError(f"The main app profile must authorize App Group {app_group}.")

    if require_apple_signin:
        signin = app_allowed.get("com.apple.developer.applesignin")
        if not isinstance(signin, list) or not signin:
            raise ValueError("The main app profile must authorize Sign in with Apple (com.apple.developer.applesignin).")

    widget_uuid = ""
    widget_name = ""
    if require_widgets:
        if widget_profile is None:
            raise ValueError("A widget App Store provisioning profile is required when EnableWidgets=true.")
        widget_team, _, widget_allowed = _validate_distribution_base(
            widget_profile, widget_bundle_id, "widget extension"
        )
        if widget_team != app_team:
            raise ValueError(
                f"Widget profile team ({widget_team}) does not match main app team ({app_team})."
            )
        widget_groups = widget_allowed.get("com.apple.security.application-groups")
        if not isinstance(widget_groups, list) or app_group not in widget_groups:
            raise ValueError(f"The widget profile must authorize App Group {app_group}.")
        widget_uuid = str(widget_profile.get("UUID", "")).strip()
        widget_name = str(widget_profile.get("Name", "")).strip()

    return {
        "app_uuid": str(app_profile.get("UUID", "")).strip(),
        "app_name": str(app_profile.get("Name", "")).strip(),
        "widget_uuid": widget_uuid,
        "widget_name": widget_name,
        "team_id": app_team,
        "expiration": app_expiry.isoformat(),
    }


def _load_plist(path: Path) -> dict:
    with path.open("rb") as stream:
        return plistlib.load(stream)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    app_source = parser.add_mutually_exclusive_group(required=True)
    app_source.add_argument("--app-profile", help="Path or UUID for com.kingstacker.libzora .mobileprovision")
    app_source.add_argument("--app-plist", type=Path, help="Pre-decoded plist for main app profile")

    widget_source = parser.add_mutually_exclusive_group()
    widget_source.add_argument("--widget-profile", help="Path or UUID for com.kingstacker.libzora.widgets .mobileprovision")
    widget_source.add_argument("--widget-plist", type=Path, help="Pre-decoded plist for widget profile")

    parser.add_argument("--require-widgets", action=argparse.BooleanOptionalAction, default=True)
    parser.add_argument("--require-icloud", action=argparse.BooleanOptionalAction, default=True)
    parser.add_argument("--require-apple-signin", action=argparse.BooleanOptionalAction, default=False)
    args = parser.parse_args(argv)

    try:
        app_path = ""
        if args.app_plist is not None:
            app_profile = _load_plist(args.app_plist)
            app_path = str(args.app_plist.resolve())
        else:
            resolved_app_path, app_profile = resolve_profile_input(args.app_profile)
            app_path = str(resolved_app_path)

        widget_path = ""
        widget_profile = None
        if args.widget_plist is not None:
            widget_profile = _load_plist(args.widget_plist)
            widget_path = str(args.widget_plist.resolve())
        elif args.widget_profile:
            resolved_widget_path, widget_profile = resolve_profile_input(args.widget_profile)
            widget_path = str(resolved_widget_path)

        summary = validate_ios_testflight_profiles(
            app_profile,
            widget_profile,
            require_widgets=args.require_widgets,
            require_icloud=args.require_icloud,
            require_apple_signin=args.require_apple_signin,
        )
        summary["app_profile_path"] = app_path
        summary["widget_profile_path"] = widget_path
        print(json.dumps(summary, ensure_ascii=False))
        return 0
    except (OSError, ValueError, TypeError, plistlib.InvalidFileException) as error:
        parser.exit(2, f"iOS TestFlight profile validation: {error}\n")


if __name__ == "__main__":
    sys.exit(main())
