#!/usr/bin/env python3
"""Offline tests for iOS TestFlight profile, framework manifest, and IPA checks."""

from __future__ import annotations

import copy
from datetime import datetime, timedelta, timezone
import importlib.util
from pathlib import Path
import plistlib
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]


def load_module(name: str, relative_path: str):
    spec = importlib.util.spec_from_file_location(name, ROOT / relative_path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


SIGNING = load_module("ios_testflight_signing", "scripts/prepare-ios-testflight-signing.py")
PLIST_FIXER = load_module("ios_framework_plists", "src/Libzora.Mobile.iOS/fix-ios-framework-plists.py")
IPA_VERIFIER = load_module("ios_ipa_verifier", "scripts/verify-ios-ipa.py")


class IOSTestFlightPackagingTests(unittest.TestCase):
    def setUp(self):
        future = datetime.now(timezone.utc) + timedelta(days=90)
        self.app_profile = {
            "UUID": "11111111-1111-1111-1111-111111111111",
            "Name": "Libzora AppStore",
            "ExpirationDate": future,
            "TeamIdentifier": ["ABCDEFGHIJ"],
            "Entitlements": {
                "application-identifier": "ABCDEFGHIJ.com.kingstacker.libzora",
                "com.apple.developer.team-identifier": "ABCDEFGHIJ",
                "beta-reports-active": True,
                "com.apple.developer.icloud-container-identifiers": ["iCloud.com.kingstacker.libzora"],
                "com.apple.developer.ubiquity-container-identifiers": ["iCloud.com.kingstacker.libzora"],
                "com.apple.developer.icloud-services": ["CloudDocuments", "CloudKit"],
                "com.apple.security.application-groups": ["group.com.kingstacker.libzora"],
            },
        }
        self.widget_profile = {
            "UUID": "22222222-2222-2222-2222-222222222222",
            "Name": "Libzora Widgets AppStore",
            "ExpirationDate": future,
            "TeamIdentifier": ["ABCDEFGHIJ"],
            "Entitlements": {
                "application-identifier": "ABCDEFGHIJ.com.kingstacker.libzora.widgets",
                "com.apple.developer.team-identifier": "ABCDEFGHIJ",
                "beta-reports-active": True,
                "com.apple.security.application-groups": ["group.com.kingstacker.libzora"],
            },
        }

    def test_valid_app_store_profile_pair_passes(self):
        result = SIGNING.validate_ios_testflight_profiles(self.app_profile, self.widget_profile)
        self.assertEqual("11111111-1111-1111-1111-111111111111", result["app_uuid"])
        self.assertEqual("22222222-2222-2222-2222-222222222222", result["widget_uuid"])
        self.assertEqual("ABCDEFGHIJ", result["team_id"])

    def test_apple_icloud_service_wildcard_still_requires_explicit_container(self):
        entitlements = self.app_profile["Entitlements"]
        entitlements["com.apple.developer.icloud-services"] = "*"
        SIGNING.validate_ios_testflight_profiles(self.app_profile, self.widget_profile)

        entitlements["com.apple.developer.ubiquity-container-identifiers"] = ["*"]
        with self.assertRaisesRegex(ValueError, "ubiquity-container-identifiers"):
            SIGNING.validate_ios_testflight_profiles(self.app_profile, self.widget_profile)

    def test_invalid_testflight_profiles_are_rejected(self):
        # Expired
        expired = copy.deepcopy(self.app_profile)
        expired["ExpirationDate"] = datetime.now(timezone.utc) - timedelta(days=1)
        with self.assertRaises(ValueError):
            SIGNING.validate_ios_testflight_profiles(expired, self.widget_profile)

        # Development profile (get-task-allow)
        dev = copy.deepcopy(self.app_profile)
        dev["Entitlements"]["get-task-allow"] = True
        with self.assertRaises(ValueError):
            SIGNING.validate_ios_testflight_profiles(dev, self.widget_profile)

        # Ad Hoc profile (missing beta-reports-active)
        adhoc = copy.deepcopy(self.app_profile)
        del adhoc["Entitlements"]["beta-reports-active"]
        with self.assertRaises(ValueError):
            SIGNING.validate_ios_testflight_profiles(adhoc, self.widget_profile)

        # Team mismatch between main app and widget
        wrong_team_widget = copy.deepcopy(self.widget_profile)
        wrong_team_widget["TeamIdentifier"] = ["OTHERTEAM1"]
        wrong_team_widget["Entitlements"]["com.apple.developer.team-identifier"] = "OTHERTEAM1"
        wrong_team_widget["Entitlements"]["application-identifier"] = "OTHERTEAM1.com.kingstacker.libzora.widgets"
        with self.assertRaises(ValueError):
            SIGNING.validate_ios_testflight_profiles(self.app_profile, wrong_team_widget)

        # Missing iCloud container
        no_icloud = copy.deepcopy(self.app_profile)
        no_icloud["Entitlements"]["com.apple.developer.icloud-container-identifiers"] = []
        with self.assertRaises(ValueError):
            SIGNING.validate_ios_testflight_profiles(no_icloud, self.widget_profile, require_icloud=True)

        # Missing Apple Sign-In when explicitly required
        with self.assertRaises(ValueError):
            SIGNING.validate_ios_testflight_profiles(
                self.app_profile, self.widget_profile, require_apple_signin=True
            )

    def test_framework_plist_normalizer_rewrites_simulator_metadata(self):
        sim_plist = {
            "CFBundleIdentifier": "com.microsoft.libSkiaSharp",
            "CFBundleSupportedPlatforms": ["iPhoneSimulator"],
            "DTPlatformName": "iphonesimulator",
            "DTPlatformVersion": "18.2",
            "DTSDKName": "iphonesimulator18.2",
            "MinimumOSVersion": "11.0",
        }
        updated, changed = PLIST_FIXER.normalize_framework_plist(sim_plist)
        self.assertTrue(changed)
        self.assertEqual(["iPhoneOS"], updated["CFBundleSupportedPlatforms"])
        for key in PLIST_FIXER.SIMULATOR_METADATA_KEYS:
            self.assertNotIn(key, updated)
        self.assertEqual("11.0", updated["MinimumOSVersion"])

        again, changed_again = PLIST_FIXER.normalize_framework_plist(updated)
        self.assertFalse(changed_again)
        self.assertEqual(updated, again)

    def _create_valid_synthetic_app(self, root: Path) -> Path:
        app_dir = root / "Libzora.Mobile.iOS.app"
        app_dir.mkdir(parents=True)
        with (app_dir / "Info.plist").open("wb") as stream:
            plistlib.dump(
                {
                    "CFBundleIdentifier": "com.kingstacker.libzora",
                    "CFBundleExecutable": "Libzora.Mobile.iOS",
                    "CFBundleShortVersionString": "1.1.8",
                    "CFBundleVersion": "16",
                    "MinimumOSVersion": "15.0",
                },
                stream,
            )
        (app_dir / "PrivacyInfo.xcprivacy").write_bytes(
            (ROOT / "src/Libzora.Mobile.iOS/PrivacyInfo.xcprivacy").read_bytes()
        )
        for fw_name, bin_name in IPA_VERIFIER.REQUIRED_FRAMEWORKS:
            fw_dir = app_dir / "Frameworks" / fw_name
            fw_dir.mkdir(parents=True)
            (fw_dir / bin_name).write_bytes(b"binary")
            with (fw_dir / "Info.plist").open("wb") as stream:
                plistlib.dump(
                    {
                        "CFBundleIdentifier": f"test.{bin_name}",
                        "CFBundleExecutable": bin_name,
                        "CFBundleSupportedPlatforms": ["iPhoneOS"],
                        "MinimumOSVersion": "15.0",
                    },
                    stream,
                )
        widget_dir = app_dir / "PlugIns" / "LibzoraWidgets.appex"
        widget_dir.mkdir(parents=True)
        with (widget_dir / "Info.plist").open("wb") as stream:
            plistlib.dump(
                {
                    "CFBundleIdentifier": "com.kingstacker.libzora.widgets",
                    "CFBundleExecutable": "LibzoraWidgets",
                    "CFBundleShortVersionString": "1.1.8",
                    "CFBundleVersion": "16",
                    "DTPlatformName": "iphoneos",
                    "UIRequiredDeviceCapabilities": ["arm64"],
                },
                stream,
            )
        (widget_dir / "PrivacyInfo.xcprivacy").write_bytes(
            (ROOT / "src/Libzora.Widgets/PrivacyInfo.xcprivacy").read_bytes()
        )
        return app_dir

    def test_ipa_verifier_catches_bundle_regressions(self):
        with tempfile.TemporaryDirectory() as tmp:
            app_dir = self._create_valid_synthetic_app(Path(tmp))
            self.assertEqual(
                [],
                IPA_VERIFIER.verify_app_bundle(
                    app_dir,
                    allow_unsigned=True,
                    expect_widgets=True,
                    expect_version="1.1.8",
                    expect_build="16",
                    check_macho=False,
                ),
            )

            # Bare dylib in app root
            (app_dir / "libpdfium.dylib").write_bytes(b"bad")
            errors = IPA_VERIFIER.verify_app_bundle(
                app_dir, allow_unsigned=True, expect_widgets=True, check_macho=False
            )
            self.assertTrue(any("ITMS-90171" in err for err in errors))
            (app_dir / "libpdfium.dylib").unlink()

            # Simulator platform in framework Info.plist
            skia_plist = app_dir / "Frameworks/libSkiaSharp.framework/Info.plist"
            with skia_plist.open("wb") as stream:
                plistlib.dump({"CFBundleSupportedPlatforms": ["iPhoneSimulator"]}, stream)
            errors = IPA_VERIFIER.verify_app_bundle(
                app_dir, allow_unsigned=True, expect_widgets=True, check_macho=False
            )
            self.assertTrue(any("ITMS-90542" in err for err in errors))

    def test_ipa_verifier_rejects_bouncy_castle_runtime_but_allows_license(self):
        with tempfile.TemporaryDirectory() as raw_root:
            app_dir = self._create_valid_synthetic_app(Path(raw_root))
            (app_dir / "BouncyCastle.Cryptography.dll").touch()
            (app_dir / "BouncyCastle.Cryptography.aotdata.arm64").touch()
            (app_dir / "BouncyCastle-LICENSE.html").touch()
            errors = IPA_VERIFIER.verify_app_bundle(app_dir, allow_unsigned=True, check_macho=False)
            self.assertEqual(
                [
                    "Unexpected Bouncy Castle runtime payload: BouncyCastle.Cryptography.aotdata.arm64",
                    "Unexpected Bouncy Castle runtime payload: BouncyCastle.Cryptography.dll",
                ],
                [error for error in errors if "Bouncy Castle" in error],
            )

    def test_ipa_verifier_requires_widget_device_metadata(self):
        with tempfile.TemporaryDirectory() as tmp:
            app_dir = self._create_valid_synthetic_app(Path(tmp))
            widget_plist = app_dir / "PlugIns/LibzoraWidgets.appex/Info.plist"
            metadata = plistlib.loads(widget_plist.read_bytes())
            del metadata["DTPlatformName"]
            del metadata["UIRequiredDeviceCapabilities"]
            widget_plist.write_bytes(plistlib.dumps(metadata))

            errors = IPA_VERIFIER.verify_app_bundle(app_dir, allow_unsigned=True, check_macho=False)
            self.assertTrue(any("ITMS-90507" in error for error in errors))
            self.assertTrue(any("ITMS-90502" in error for error in errors))

    def test_ipa_verifier_checks_apple_signin_entitlement(self):
        from unittest import mock

        plist_without_apple = plistlib.dumps({"beta-reports-active": True})
        plist_with_apple = plistlib.dumps({
            "beta-reports-active": True,
            "com.apple.developer.applesignin": ["Default"],
        })

        def run_with_entitlements(ent_bytes: bytes):
            def fake_run(cmd, *args, **kwargs):
                if cmd[:2] == ["codesign", "--verify"]:
                    return mock.Mock(returncode=0, stdout="", stderr="")
                if cmd[:2] == ["codesign", "-d"]:
                    return mock.Mock(returncode=0, stdout=ent_bytes, stderr=b"")
                raise AssertionError(f"Unexpected command: {cmd}")

            errors: list[str] = []
            with mock.patch.object(IPA_VERIFIER.subprocess, "run", side_effect=fake_run):
                IPA_VERIFIER._verify_signature_and_entitlements(
                    Path("/tmp/fake.app"),
                    "Libzora.Mobile.iOS.app",
                    errors,
                    require_beta_reports=True,
                    require_apple_signin=True,
                )
            return errors

        self.assertEqual([], run_with_entitlements(plist_with_apple))
        missing = run_with_entitlements(plist_without_apple)
        self.assertTrue(any("applesignin" in err for err in missing))


if __name__ == "__main__":
    unittest.main()
