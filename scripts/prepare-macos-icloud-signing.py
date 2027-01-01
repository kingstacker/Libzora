#!/usr/bin/env python3
"""Prepare runtime/app/widget entitlements from an Apple profile or identity."""

from __future__ import annotations

import argparse
from datetime import datetime, timezone
from fnmatch import fnmatchcase
from pathlib import Path
import plistlib
import re

CONTAINER = "iCloud.com.kingstacker.libzora"
BETA_CONTAINER = "iCloud.com.kingstacker.libzora.beta"
BUNDLE_ID = "io.github.kingstacker.libzora"
DEFAULT_APP_GROUP = "group.com.kingstacker.libzora"
TEAM_ID_SUFFIX_RE = re.compile(r"\(([A-Z0-9]{10})\)\s*$")
CLOUD_KEYS = (
    "com.apple.developer.icloud-container-identifiers",
    "com.apple.developer.ubiquity-container-identifiers",
    "com.apple.developer.icloud-services",
)


def extract_team_id(
    profile: dict | None,
    signing_identity: str | None = None,
    explicit_team_id: str | None = None,
) -> str | None:
    """Resolve the 10-character Apple Team ID from explicit value, profile, or identity."""
    if explicit_team_id and explicit_team_id.strip():
        return explicit_team_id.strip()
    if profile is not None:
        allowed = profile.get("Entitlements")
        if isinstance(allowed, dict):
            team_id = allowed.get("com.apple.developer.team-identifier")
            if isinstance(team_id, str) and team_id.strip():
                return team_id.strip()
        teams = profile.get("TeamIdentifier")
        if isinstance(teams, list) and len(teams) == 1 and isinstance(teams[0], str) and teams[0].strip():
            return teams[0].strip()
    if signing_identity:
        match = TEAM_ID_SUFFIX_RE.search(signing_identity.strip())
        if match:
            return match.group(1)
    return None


def resolve_widget_app_group(
    profile: dict | None,
    signing_identity: str | None = None,
    explicit_group: str | None = None,
    explicit_team_id: str | None = None,
) -> str:
    """Resolve macOS Widget App Group, prefixing Team ID for signed distribution builds."""
    if explicit_group and explicit_group.strip():
        return explicit_group.strip()
    team_id = extract_team_id(profile, signing_identity=signing_identity, explicit_team_id=explicit_team_id)
    if team_id:
        return f"{team_id}.{DEFAULT_APP_GROUP}"
    return DEFAULT_APP_GROUP


def allows_app_group(allowed: dict, app_group: str) -> bool:
    groups = allowed.get("com.apple.security.application-groups")
    return isinstance(groups, list) and any(
        isinstance(group, str) and fnmatchcase(app_group, group) for group in groups
    )


def prepare_widget_entitlements(widget_base: dict, app_group: str, profile: dict | None = None) -> dict:
    """Return widget entitlements updated with the resolved macOS App Group."""
    if not app_group or not app_group.strip():
        raise ValueError("The widget App Group identifier cannot be empty.")
    updated = dict(widget_base)
    updated["com.apple.security.application-groups"] = [app_group.strip()]
    if profile is not None:
        allowed = validate_distribution_profile(profile)
        app_id = allowed.get("com.apple.application-identifier") or allowed.get("application-identifier")
        if not isinstance(app_id, str) or not app_id.endswith("." + BUNDLE_ID + ".widgets"):
            raise ValueError("The widget profile must authorize the macOS widget App ID.")
        if not allows_app_group(allowed, app_group):
            raise ValueError("The widget profile must authorize its shared App Group.")
        updated["com.apple.application-identifier"] = app_id
        updated["com.apple.developer.team-identifier"] = allowed["com.apple.developer.team-identifier"]
    return updated


def validate_distribution_profile(profile: dict) -> dict:
    expiry = profile.get("ExpirationDate")
    if not isinstance(expiry, datetime) or expiry.replace(tzinfo=timezone.utc) <= datetime.now(timezone.utc):
        raise ValueError("The provisioning profile is missing an expiration date or has expired.")
    if "Platform" in profile and "OSX" not in profile["Platform"]:
        raise ValueError("Use a macOS distribution provisioning profile.")
    allowed = profile.get("Entitlements")
    if not isinstance(allowed, dict):
        raise ValueError("The provisioning profile has no entitlements.")
    allowed = dict(allowed)
    if allowed.get("get-task-allow") or allowed.get("com.apple.security.get-task-allow"):
        raise ValueError("Use a Developer ID distribution profile, not a development profile.")
    teams = profile.get("TeamIdentifier")
    team_id = allowed.get("com.apple.developer.team-identifier")
    if not team_id and isinstance(teams, list) and len(teams) == 1:
        team_id = teams[0]
    if not isinstance(team_id, str) or not team_id or not isinstance(teams, list) or team_id not in teams:
        raise ValueError("The provisioning profile is missing a valid Apple team identifier.")
    allowed["com.apple.developer.team-identifier"] = team_id
    return allowed


def prepare(base: dict, profile: dict | None, *, beta: bool = False) -> tuple[dict, dict]:
    container = BETA_CONTAINER if beta else CONTAINER
    runtime = {key: value for key, value in base.items()
               if not key.startswith(("com.apple.developer.icloud-", "com.apple.developer.ubiquity-"))
               and key != "com.apple.developer.applesignin"}
    if profile is None:
        # Restricted iCloud entitlements without an Apple profile can prevent
        # an ad-hoc bundle from launching. Diagnostic builds remain runnable.
        return runtime, dict(runtime)

    allowed = validate_distribution_profile(profile)
    app_id = allowed.get("com.apple.application-identifier") or allowed.get("application-identifier")
    if not isinstance(app_id, str) or not app_id.endswith("." + BUNDLE_ID):
        raise ValueError(f"The iCloud profile must authorize the macOS App ID {BUNDLE_ID}.")
    team_id = allowed["com.apple.developer.team-identifier"]
    for key in CLOUD_KEYS[:2]:
        if not isinstance(allowed.get(key), list) or container not in allowed[key]:
            raise ValueError(f"The iCloud profile must authorize {container} in {key}.")
    services = allowed.get(CLOUD_KEYS[2])
    if services != "*" and (not isinstance(services, list) or ("*" not in services and not {"CloudDocuments", "CloudKit"}.issubset(services))):
        raise ValueError("The iCloud profile must authorize both the CloudDocuments and CloudKit services.")

    app = dict(base)
    for key in CLOUD_KEYS[:2]:
        app[key] = [container]
    # Restricted authorization is profile-owned, not claimed by diagnostic builds.
    app.pop("com.apple.developer.applesignin", None)
    if allowed.get("com.apple.developer.applesignin") == ["Default"]:
        app["com.apple.developer.applesignin"] = ["Default"]
    app["com.apple.application-identifier"] = app_id
    app["com.apple.developer.team-identifier"] = team_id
    # Production/Development is chosen by Apple's profile, not guessed by the
    # client. This is deliberately absent from profile-less diagnostic builds.
    environment = allowed.get("com.apple.developer.icloud-container-environment")
    if environment is not None:
        if environment != "Production" and not (isinstance(environment, list) and "Production" in environment):
            raise ValueError("The Developer ID iCloud profile must authorize the Production environment.")
        app["com.apple.developer.icloud-container-environment"] = "Production"
    return runtime, app


def check_signing_scope(profile: dict, mode: str, team_id: str | None) -> None:
    # Refuse a mismatched profile before dependency builds or notarization requests.
    _, app = prepare({}, profile, beta=mode == "full-beta")
    if team_id and app["com.apple.developer.team-identifier"] != team_id:
        raise ValueError("Developer ID and provisioning profile must belong to the same team.")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base", type=Path)
    parser.add_argument("--account-mode", choices=("production", "full-beta"))
    parser.add_argument("--profile", type=Path, help="Decoded plist from security cms -D")
    parser.add_argument("--runtime-output", type=Path)
    parser.add_argument("--app-output", type=Path)
    parser.add_argument("--signing-identity", default="", help="Codesign identity string")
    parser.add_argument("--team-id", default="", help="Explicit Apple Team ID")
    parser.add_argument("--widget-app-group", default="", help="Explicit macOS widget App Group")
    parser.add_argument("--widget-base", type=Path)
    parser.add_argument("--widget-profile", type=Path, help="Decoded macOS widget distribution profile")
    parser.add_argument("--widget-output", type=Path)
    parser.add_argument("--print-widget-app-group", action="store_true")
    args = parser.parse_args()
    try:
        profile = None
        if args.profile is not None:
            with args.profile.open("rb") as stream:
                profile = plistlib.load(stream)

        app_group = resolve_widget_app_group(
            profile,
            signing_identity=args.signing_identity,
            explicit_group=args.widget_app_group,
            explicit_team_id=args.team_id,
        )
        if args.print_widget_app_group:
            if profile is not None and args.account_mode:
                team = extract_team_id(None, signing_identity=args.signing_identity, explicit_team_id=args.team_id)
                check_signing_scope(profile, args.account_mode, team)
            print(app_group)

        app_outputs_requested = any(x is not None for x in (args.base, args.runtime_output, args.app_output))
        if app_outputs_requested:
            if not (args.base and args.runtime_output and args.app_output):
                raise ValueError("--base, --runtime-output, and --app-output must be passed together.")
            with args.base.open("rb") as stream:
                base = plistlib.load(stream)
            if not args.account_mode:
                raise ValueError("Select an explicit --account-mode.")
            runtime, app = prepare(base, profile, beta=args.account_mode == "full-beta")
            if profile is not None and allows_app_group(profile["Entitlements"], app_group):
                app["com.apple.security.application-groups"] = [app_group]
            for path, value in ((args.runtime_output, runtime), (args.app_output, app)):
                with path.open("wb") as stream:
                    plistlib.dump(value, stream, sort_keys=False)

        if args.widget_base is not None or args.widget_output is not None:
            if not (args.widget_base and args.widget_output):
                raise ValueError("--widget-base and --widget-output must be passed together.")
            with args.widget_base.open("rb") as stream:
                widget_base = plistlib.load(stream)
            widget_profile = None
            if args.widget_profile is not None:
                with args.widget_profile.open("rb") as stream:
                    widget_profile = plistlib.load(stream)
            widget_entitlements = prepare_widget_entitlements(widget_base, app_group, widget_profile)
            with args.widget_output.open("wb") as stream:
                plistlib.dump(widget_entitlements, stream, sort_keys=False)
    except (OSError, ValueError, TypeError, plistlib.InvalidFileException) as error:
        parser.exit(2, f"iCloud signing configuration: {error}\n")


if __name__ == "__main__":
    main()
