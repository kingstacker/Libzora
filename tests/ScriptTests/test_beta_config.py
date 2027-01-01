from pathlib import Path
import runpy
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
CHECK = runpy.run_path(str(ROOT / 'scripts/check-beta-config.py'))['check']


class BetaConfigTests(unittest.TestCase):
    def test_checkout_builds_without_external_bindings(self):
        CHECK(ROOT)

    def test_rejects_mixed_origins_and_legacy_placeholders(self):
        read = Path.read_text
        for name, old, new in (
            ('AccountServerEndpoints.cs', 'sandbox.libzora.org', 'sandbox.example.invalid'),
            ('OfficialCloudEndpoints.cs', 'uploads-beta.libzora.org', 'uploads.libzora.org'),
            ('OfficialCloudEndpoints.cs', 'BetaR2BucketSha256', 'MissingBucketPin'),
            ('NativeStoreKitPolicy.swift', 'sandbox.libzora.org', 'api.libzora.org'),
            ('NativeStoreKitPolicy.swift', 'api.libzora.org', 'sandbox.libzora.org'),
            ('AccountRegionPaths.cs', 'account-session-production.json', 'account-session-full-beta.json'),
            ('Libzora.Mobile.iOS.csproj', 'com.kingstacker.libzora.widgets', 'com.example.widgets'),
            ('LibzoraContainer.h', 'iCloud.com.kingstacker.libzora.beta', 'iCloud.com.kingstacker.libzora'),
        ):
            def changed(path, *args, **kwargs):
                text = read(path, *args, **kwargs)
                return text.replace(old, new) if path.name == name else text
            with self.subTest(name=name, old=old), patch.object(Path, 'read_text', changed):
                with self.assertRaises(ValueError):
                    CHECK(ROOT)

    def test_rejects_production_container_in_signed_beta(self):
        read = Path.read_bytes
        for name in ('Info.FullBeta.plist', 'Entitlements.FullBeta.plist', 'Info.Beta.plist'):
            def changed(path):
                body = read(path)
                return body.replace(b'libzora.beta', b'libzora') if path.name == name else body
            with self.subTest(name=name), patch.object(Path, 'read_bytes', changed):
                with self.assertRaises(ValueError):
                    CHECK(ROOT)


    def test_production_cannot_use_beta_containers_or_unconfigured_push(self):
        read = Path.read_bytes
        for name in ('Info.ICloud.plist', 'Entitlements.plist', 'Entitlements.All.plist', 'Info.plist'):
            def changed(path):
                body = read(path)
                return body.replace(b'iCloud.com.kingstacker.libzora', b'iCloud.com.kingstacker.libzora.beta') if path.name == name else body
            with self.subTest(name=name), patch.object(Path, 'read_bytes', changed), self.assertRaises(ValueError):
                CHECK(ROOT)
        def push(path):
            body = read(path)
            return body.replace(b'<dict>', b'<dict><key>aps-environment</key><string>production</string>') if path.name == 'Entitlements.FullBeta.plist' else body
        with patch.object(Path, 'read_bytes', push), self.assertRaises(ValueError):
            CHECK(ROOT)


if __name__ == '__main__':
    unittest.main()
