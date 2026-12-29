#!/usr/bin/env python3
"""Check compiled channel inputs offline, including native code and signing metadata."""
from pathlib import Path
import plistlib
import re
import runpy
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]


def check(root=ROOT):
    def read(name):
        return (root / name).read_text(encoding='utf-8')

    def require(name, *fragments):
        text = read(name)
        if any(fragment not in text for fragment in fragments):
            raise ValueError(f'Channel configuration mismatch in {name}')

    plan = runpy.run_path(str(root / 'scripts/client-release.py'))
    beta, worker, bucket = plan['PINNED']['beta']
    prod, prod_worker, prod_bucket = plan['PINNED']['production']
    if (beta, worker, prod, prod_worker) != ('https://sandbox.libzora.org', 'https://uploads-beta.libzora.org',
                                            'https://api.libzora.org', 'https://uploads.libzora.org'):
        raise ValueError('Unexpected account or upload origin')
    if bucket == prod_bucket or not all(re.fullmatch('sha256:[0-9a-f]{64}', x) for x in (bucket, prod_bucket)):
        raise ValueError('Expected distinct Beta and production R2 pins')
    require('src/Libzora.Core/AccountServerEndpoints.cs', f'AppleStoreKitSandboxServerUrl = "{beta}"',
            f'InternationalDefaultServerUrl = "{prod}"')
    require('src/Libzora.Infrastructure/OfficialCloudEndpoints.cs',
            '? AccountServerEndpoints.AppleStoreKitSandboxServerUrl : AccountServerEndpoints.InternationalDefaultServerUrl',
            f'BetaR2BucketSha256 = "{bucket[7:].upper()}"', f'ProductionR2BucketSha256 = "{prod_bucket[7:].upper()}"',
            f'Worker(bool sandbox) => sandbox ? "{worker[8:]}" : "{prod_worker[8:]}"')
    ios = 'src/Libzora.Mobile.iOS/'
    require('src/Libzora.Infrastructure/AccountRegionPaths.cs',
            'ProductionSessionFile = "account-session-production.json"',
            'FullBetaSessionFile = "account-session-full-beta.json"')
    require(ios + 'NativeUI/NativeStoreKitPolicy.swift', f'case "{beta}": return environment == "sandbox"',
            f'case "{prod}": return environment == "production"')
    require(ios + 'NativeUI/NativeStoreKit.swift', 'transaction.environment.rawValue.lowercased()',
            'offer.acceptsEnvironment(Self.receiptEnvironment(transaction))')
    require(ios + 'NativeUI/NativeCloudStoreKitPolicy.swift', f'scope.serverUrl == "{beta}"',
            'transactionEnvironment == "sandbox"')
    project = ET.fromstring(read(ios + 'Libzora.Mobile.iOS.csproj'))
    app = 'com.kingstacker.libzora'
    if project.findtext('.//ApplicationId') != app or project.findtext('.//WidgetBundleId') != app + '.widgets':
        raise ValueError('Unexpected iOS application or widget identity')
    require('scripts/prepare-ios-testflight-signing.py', f'DEFAULT_APP_BUNDLE_ID = "{app}"',
            f'DEFAULT_WIDGET_BUNDLE_ID = "{app}.widgets"', f'DEFAULT_ICLOUD_CONTAINER = "iCloud.{app}"')
    mac = 'src/Libzora.Desktop.MacOS/'
    for is_beta in (True, False):
        container = 'iCloud.' + app + ('.beta' if is_beta else '')
        mode = 'full-beta' if is_beta else 'production'
        def plist(name):
            return plistlib.loads((root / name).read_bytes())
        manifest = plist(ios + ('Info.FullBeta.plist' if is_beta else 'Info.AccountProduction.plist'))
        cloud = manifest if is_beta else plist(ios + 'Info.ICloud.plist')
        desktop = plist(mac + ('Info.Beta.plist' if is_beta else 'Info.plist'))
        if (manifest.get('LibzoraAccountDeployment') != mode
                or desktop.get('CFBundleIdentifier') != 'io.github.kingstacker.libzora'
                or desktop.get('LibzoraAccountDeployment', 'production') != mode
                or any(list(info.get('NSUbiquitousContainers', {})) != [container] for info in (cloud, desktop))):
            raise ValueError(f'Unexpected Apple deployment for {mode}')
        for name in (['Entitlements.FullBeta.plist'] if is_beta else ['Entitlements.plist', 'Entitlements.All.plist']):
            entitlements = plist(ios + name)
            if ('aps-environment' in entitlements or 'com.apple.developer.aps-environment' in entitlements
                    or entitlements.get('com.apple.security.application-groups') != ['group.' + app]
                    or any(entitlements.get(f'com.apple.developer.{key}-container-identifiers') != [container]
                           for key in ('icloud', 'ubiquity'))):
                raise ValueError(f'Unexpected Apple signing scope for {mode}')
        for name in ('scripts/verify-ios-ipa.py', 'scripts/prepare-macos-icloud-signing.py',
                     'scripts/client-release.py', 'src/Libzora.Infrastructure/IICloudSyncFileSystem.cs',
                     'src/Libzora.Platform.Common/Apple/LibzoraContainer.h', ios + 'IOSMobileHost.cs'):
            require(name, f'"{container}"')
        require('scripts/build-macos-release.sh', f'cloud_container={container}\n', f'account_deployment={mode}\n')
    require('scripts/build-ios-full-beta.py', '"iCloud.com.kingstacker.libzora.beta"',
            '"-p:LibzoraFullBeta=true"', '"-p:LibzoraProductionAccounts=false"')
    require('scripts/build-ios-testflight.sh', '-p:LibzoraFullBeta=false', '-p:LibzoraProductionAccounts=true')


if __name__ == '__main__':
    check()
