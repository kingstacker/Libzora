#!/usr/bin/env python3
"""Local-only regression tests for Apple entitlement/profile preparation."""
import copy
from datetime import datetime, timedelta, timezone
import importlib.util
from pathlib import Path
import plistlib
import re
import unittest

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("icloud_signing", ROOT / "scripts/prepare-macos-icloud-signing.py")
SIGNING = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(SIGNING)


class MacOSICloudSigningTests(unittest.TestCase):
    def setUp(self):
        with (ROOT / "scripts/macos/Libzora.entitlements").open("rb") as stream:
            self.base = plistlib.load(stream)
        self.profile = {
            "ExpirationDate": datetime.now(timezone.utc) + timedelta(days=30),
            "TeamIdentifier": ["ABCDEFGHIJ"],
            "Entitlements": {
                "com.apple.application-identifier": "ABCDEFGHIJ." + SIGNING.BUNDLE_ID,
                "com.apple.developer.team-identifier": "ABCDEFGHIJ",
                "com.apple.developer.icloud-container-identifiers": [SIGNING.CONTAINER],
                "com.apple.developer.ubiquity-container-identifiers": [SIGNING.CONTAINER],
                "com.apple.developer.icloud-services": ["CloudDocuments", "CloudKit"],
                "com.apple.developer.icloud-container-environment": "Production",
            },
        }

    def test_adhoc_and_nested_executables_keep_runtime_but_no_restricted_cloud_entitlements(self):
        runtime, app = SIGNING.prepare(self.base, None)
        self.assertEqual(runtime, app)
        self.assertTrue(app["com.apple.security.cs.allow-jit"])
        self.assertTrue(app["com.apple.security.cs.allow-unsigned-executable-memory"])
        self.assertFalse(any(key.startswith("com.apple.developer.icloud-") for key in app))
        self.assertFalse(any(key.startswith("com.apple.developer.ubiquity-") for key in app))

    def test_apple_signin_is_only_added_to_main_app_when_profile_authorizes_it(self):
        key = "com.apple.developer.applesignin"
        base = dict(self.base, **{key: ["Default"]})
        for profile in (None, self.profile):
            runtime, app = SIGNING.prepare(base, profile)
            self.assertNotIn(key, runtime)
            self.assertNotIn(key, app)
        profile = copy.deepcopy(self.profile)
        profile["Entitlements"][key] = ["Default"]
        runtime, app = SIGNING.prepare(self.base, profile)
        self.assertNotIn(key, runtime)
        self.assertEqual(["Default"], app[key])
        for invalid in (True, "Default", ["Unsupported"]):
            profile["Entitlements"][key] = invalid
            _, app = SIGNING.prepare(base, profile)
            self.assertNotIn(key, app)

    def test_distribution_profile_adds_exact_app_team_and_cloud_authorization(self):
        original = copy.deepcopy(self.base)
        runtime, app = SIGNING.prepare(self.base, self.profile)
        self.assertEqual(original, self.base)
        self.assertNotIn("com.apple.application-identifier", runtime)
        self.assertEqual("ABCDEFGHIJ." + SIGNING.BUNDLE_ID, app["com.apple.application-identifier"])
        self.assertEqual("Production", app["com.apple.developer.icloud-container-environment"])
        self.assertEqual([SIGNING.CONTAINER], app["com.apple.developer.ubiquity-container-identifiers"])

    def test_early_profile_check_requires_the_selected_team_and_container(self):
        SIGNING.check_signing_scope(self.profile, 'production', 'ABCDEFGHIJ')
        with self.assertRaises(ValueError):
            SIGNING.check_signing_scope(self.profile, 'production', 'KLMNOPQRST')
        with self.assertRaises(ValueError):
            SIGNING.check_signing_scope(self.profile, 'full-beta', 'ABCDEFGHIJ')

    def test_beta_and_production_emit_exactly_one_container_for_dual_profiles(self):
        beta = SIGNING.BETA_CONTAINER
        with self.assertRaisesRegex(ValueError, re.escape(beta)):
            SIGNING.prepare(self.base, self.profile, beta=True)
        for key in SIGNING.CLOUD_KEYS[:2]:
            self.profile["Entitlements"][key].append(beta)
        for flag, expected in [(True, beta), (False, SIGNING.CONTAINER)]:
            _, app = SIGNING.prepare(self.base, self.profile, beta=flag)
            for key in SIGNING.CLOUD_KEYS[:2]:
                self.assertEqual([expected], app[key])

    def test_apple_wildcard_cloud_services_authorize_cloud_documents(self):
        for services in ("*", ["*"]):
            profile = copy.deepcopy(self.profile)
            profile["Entitlements"]["com.apple.developer.icloud-services"] = services
            _, app = SIGNING.prepare(self.base, profile)
            self.assertEqual(["CloudDocuments", "CloudKit"], app["com.apple.developer.icloud-services"])

    def test_legacy_widget_group_requires_matching_mac_distribution_profile(self):
        profile = copy.deepcopy(self.profile)
        profile["Platform"] = ["OSX"]
        profile["Entitlements"]["com.apple.application-identifier"] += ".widgets"
        profile["Entitlements"]["com.apple.security.application-groups"] = [SIGNING.DEFAULT_APP_GROUP]
        widget = SIGNING.prepare_widget_entitlements({}, SIGNING.DEFAULT_APP_GROUP, profile)
        self.assertEqual("ABCDEFGHIJ." + SIGNING.BUNDLE_ID + ".widgets", widget["com.apple.application-identifier"])
        self.assertEqual("ABCDEFGHIJ", widget["com.apple.developer.team-identifier"])
        wildcard_profile = copy.deepcopy(profile)
        wildcard_profile["Entitlements"]["com.apple.security.application-groups"] = ["ABCDEFGHIJ.*"]
        SIGNING.prepare_widget_entitlements({}, "ABCDEFGHIJ." + SIGNING.DEFAULT_APP_GROUP, wildcard_profile)
        for key, value in (
            ("com.apple.application-identifier", "ABCDEFGHIJ.other.app"),
            ("com.apple.security.application-groups", ["group.other.app"]),
        ):
            invalid = copy.deepcopy(profile)
            invalid["Entitlements"][key] = value
            with self.assertRaises(ValueError):
                SIGNING.prepare_widget_entitlements({}, SIGNING.DEFAULT_APP_GROUP, invalid)
        profile["Platform"] = ["iOS"]
        with self.assertRaises(ValueError):
            SIGNING.prepare_widget_entitlements({}, SIGNING.DEFAULT_APP_GROUP, profile)

    def test_wrong_app_expiry_container_service_and_environment_are_rejected(self):
        invalid = []
        profile = copy.deepcopy(self.profile); profile["ExpirationDate"] = datetime.now(timezone.utc) - timedelta(days=1); invalid.append(profile)
        for key, value in (
            ("com.apple.application-identifier", "ABCDEFGHIJ.other.app"),
            ("com.apple.developer.icloud-container-identifiers", ["iCloud.other.app"]),
            ("com.apple.developer.ubiquity-container-identifiers", []),
            ("com.apple.developer.icloud-services", ["CloudKit"]),
            ("com.apple.developer.icloud-container-environment", "Development"),
            ("get-task-allow", True),
            ("com.apple.security.get-task-allow", True),
            ("com.apple.developer.team-identifier", "OTHERTEAM"),
        ):
            profile = copy.deepcopy(self.profile); profile["Entitlements"][key] = value; invalid.append(profile)
        for profile in invalid:
            with self.subTest(profile=profile):
                with self.assertRaises(ValueError): SIGNING.prepare(self.base, profile)

    def test_widget_app_group_uses_team_prefix_when_signed_and_default_for_adhoc(self):
        self.assertIsNone(SIGNING.extract_team_id(None, "-", None))
        self.assertEqual(SIGNING.DEFAULT_APP_GROUP, SIGNING.resolve_widget_app_group(None, "-"))

        identity = "Developer ID Application: Test Developer (XYZ1234567)"
        self.assertEqual("XYZ1234567", SIGNING.extract_team_id(None, identity, None))
        self.assertEqual(
            "XYZ1234567." + SIGNING.DEFAULT_APP_GROUP,
            SIGNING.resolve_widget_app_group(None, identity),
        )
        self.assertEqual(
            "ABCDEFGHIJ." + SIGNING.DEFAULT_APP_GROUP,
            SIGNING.resolve_widget_app_group(self.profile, identity),
        )
        self.assertEqual(
            "CUSTOMTEAM.group.custom",
            SIGNING.resolve_widget_app_group(self.profile, identity, explicit_group="CUSTOMTEAM.group.custom"),
        )

        with (ROOT / "src/Libzora.Widgets/LibzoraWidgets.macOS.entitlements").open("rb") as stream:
            widget_base = plistlib.load(stream)
        updated = SIGNING.prepare_widget_entitlements(widget_base, "ABCDEFGHIJ." + SIGNING.DEFAULT_APP_GROUP)
        self.assertTrue(updated["com.apple.security.app-sandbox"])
        self.assertEqual(
            ["ABCDEFGHIJ." + SIGNING.DEFAULT_APP_GROUP],
            updated["com.apple.security.application-groups"],
        )


if __name__ == "__main__":
    unittest.main()
