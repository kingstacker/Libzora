#!/usr/bin/env python3
"""Check compiled channel inputs offline, including native code and signing metadata."""
from pathlib import Path
import plistlib
import re
import runpy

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
    require(ios + 'NativeUI/NativeStoreKitPolicy.swift', f'case "{beta}": return environment == "sandbox"')
    require(ios + 'NativeUI/NativeCloudStoreKitPolicy.swift', f'scope.serverUrl == "{beta}"')
    container = 'iCloud.com.kingstacker.libzora.beta'
    for name in (ios + 'Info.FullBeta.plist', 'src/Libzora.Desktop.MacOS/Info.Beta.plist'):
        info = plistlib.loads((root / name).read_bytes())
        if list(info['NSUbiquitousContainers']) != [container] or info['LibzoraAccountDeployment'] != 'full-beta':
            raise ValueError(f'Unexpected Beta deployment in {name}')
    entitlements = plistlib.loads((root / ios / 'Entitlements.FullBeta.plist').read_bytes())
    for key in ('icloud', 'ubiquity'):
        if entitlements[f'com.apple.developer.{key}-container-identifiers'] != [container]:
            raise ValueError('Unexpected Beta entitlement')
    for name in ('scripts/build-ios-full-beta.py', 'scripts/verify-ios-ipa.py', 'scripts/prepare-macos-icloud-signing.py',
                 'scripts/client-release.py', 'src/Libzora.Infrastructure/IICloudSyncFileSystem.cs',
                 'src/Libzora.Platform.Common/Apple/LibzoraContainer.h', ios + 'IOSMobileHost.cs'):
        require(name, f'"{container}"')
    require('scripts/build-macos-release.sh', f'cloud_container={container}\n')


if __name__ == '__main__':
    check()
