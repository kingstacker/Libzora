#!/usr/bin/env python3
"""Read-only desktop packaging from reviewed, independently versioned final components."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import shutil
import subprocess
import tempfile

HERE = Path(__file__).resolve().parent
LOCK = HERE / 'calibre-components.lock.json'
SPLIT = runpy.run_path(str(HERE / 'split-calibre-components.py'))
BUNDLE = SPLIT['BUNDLE']
MIRROR = runpy.run_path(str(HERE / 'download-mirror.py'))
# The original signed release must remain reachable for existing installations.
BOOTSTRAP = ('9.21.0', 1, 'v1.1.11-dev.1', 506385798)


def recipe():
    return {name: hashlib.sha256((HERE / name).read_text(encoding='utf-8').encode()).hexdigest()
            for name in ('calibre-bundles.lock.json', 'bundle-calibre-converter.py',
                         'macos/CalibreConverter.entitlements')}


def validate(lock):
    inputs = BUNDLE.read_lock()  # Includes the trimming recipe digest.
    version, converters, names = MIRROR['component_names']()
    rev, tag, release_id = lock['revision'], lock['releaseTag'], lock['releaseId']
    if (version != lock['version'] or lock['recipe'] != recipe() or type(rev) is not int
            or not 1 <= rev <= 999999 or type(release_id) is not int or release_id <= 0):
        raise ValueError('Calibre recipe or revision changed. Review a new component lock first.')
    if (version, rev, tag, release_id) != BOOTSTRAP and (tag != f'v{version}-r{rev}'
            or (version, rev) == BOOTSTRAP[:2]):
        raise ValueError('Unexpected component tag or bootstrap release.')
    files = lock['files']
    if set(files) != names:
        raise ValueError('Unexpected final component inventory.')
    sums = MIRROR['COMPONENT_SUMS']
    for name, pin in files.items():
        limit = 65536 if name == sums else (256 if name in converters else 160) * 1024 * 1024
        if (set(pin) != {'size', 'sha256'} or type(pin['size']) is not int or not 0 < pin['size'] <= limit
                or not re.fullmatch('[0-9a-f]{64}', pin['sha256'])):
            raise ValueError(f'Invalid component pin: {name}')
        if name in converters and name in inputs and pin != inputs[name]:
            raise ValueError(f'Unexpected final Windows/Linux archive: {name}')
    data = ''.join(f"{files[n]['sha256']}  {n}\n" for n in sorted(names - {sums})).encode()
    if files[sums] != {'size': len(data), 'sha256': hashlib.sha256(data).hexdigest()}:
        raise ValueError('Component checksum pin mismatch.')
    return lock


def read_lock():
    return validate(json.loads(LOCK.read_bytes()))


def verify_release(lock):
    # Never derive executable URLs, hashes or the trusted tag from a remote response.
    tag = lock['releaseTag']
    release = json.loads(subprocess.check_output([
        'gh', 'api', '--hostname', 'github.com',
        f"repos/{MIRROR['COMPONENT_REPO']}/releases/tags/{tag}"], timeout=60))
    assets = MIRROR['inventory'](release, tag, set(lock['files']), component=True)
    if release['id'] != lock['releaseId'] or len(release['assets']) != len(assets):
        raise ValueError('Component release replaced or inventory changed.')
    for name, pin in lock['files'].items():
        asset = assets[name]
        url = f"https://github.com/{MIRROR['COMPONENT_REPO']}/releases/download/{tag}/{name}"
        if (asset['size'] != pin['size'] or asset['digest'] != 'sha256:' + pin['sha256']
                or asset['browser_download_url'] != url):
            raise ValueError(f'Published component differs from the reviewed lock: {name}')


def manifest(lock, rid):
    version = lock['version']
    entries = []
    for arch in SPLIT['UNIVERSAL'] if rid == 'osx-universal' else (rid,):
        name = BUNDLE.archive_name(arch).replace('calibre-pretrimmed-', 'calibre-converter-', 1)
        pin = lock['files'][name]
        entries.append({'name': name, 'size': pin['size'], 'sha256': pin['sha256']})
    plugin = BUNDLE.PLUGIN
    pin = BUNDLE.read_lock()[plugin]
    entries.append({'name': plugin, 'size': pin['size'], 'sha256': pin['sha256']})
    return {'version': version, 'files': entries, 'releaseTag': lock['releaseTag']}


def stage(lock, rid, payload, build):
    if not re.fullmatch(r'[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?', build):
        raise ValueError('Invalid desktop version.')
    resources = payload / 'Contents/Resources' if rid.startswith('osx-') else payload
    local = resources / 'CalibreConverter'
    if (not resources.is_dir() or not resources.resolve().is_relative_to(payload.resolve())
            or local.exists() or local.is_symlink() or SPLIT['SYMBOLS'].resolve().is_relative_to(payload.resolve())):
        raise ValueError('Expected a fresh desktop payload.')
    data = manifest(lock, rid)
    # Only KFX is shipped with the desktop app. Never fetch the converter or its source here.
    pins = BUNDLE.read_lock()
    with tempfile.TemporaryDirectory() as tmp:
        override = os.environ.get('LIBZORA_KFX_INPUT')
        plugin = (BUNDLE.local_file(Path(override), pins[BUNDLE.PLUGIN]) if override else
                  BUNDLE.resolve(BUNDLE.PLUGIN, pins, Path.home() / '.cache/libzora-calibre', Path(tmp)))
        SPLIT['collect_symbols'](payload, f'{build}-{rid}')
        local.mkdir()
        shutil.copyfile(plugin, local / BUNDLE.PLUGIN)
        BUNDLE.local_file(local / BUNDLE.PLUGIN, pins[BUNDLE.PLUGIN])
        shutil.copyfile(SPLIT['LICENSE'], local / 'LICENSE')
        (local / 'manifest.json').write_bytes(SPLIT['manifest_bytes'](data))


def verify_manifest(lock, rid, path):
    if path.suffix == '.zip':
        raw = SPLIT['read_zip_manifest'](path, 'CalibreConverter/manifest.json')
    elif path.is_file() and not path.is_symlink() and 0 < path.stat().st_size <= 65536:
        raw = path.read_bytes()
    else:
        raise ValueError('Invalid packaged manifest.')
    if raw != SPLIT['manifest_bytes'](manifest(lock, rid)):
        raise ValueError('Packaged manifest differs from pinned components.')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument('--payload', type=Path)
    mode.add_argument('--verify-manifest', type=Path)
    mode.add_argument('--check-release', action='store_true')
    parser.add_argument('--rid', choices=[*BUNDLE.RID_INPUTS, 'osx-universal'])
    parser.add_argument('--build')
    args = parser.parse_args()
    lock = read_lock()
    if args.check_release:
        verify_release(lock)
        # Bind both review passes to the exact immutable asset set, not the desktop version.
        print(f"Calibre {lock['version']}-r{lock['revision']} {lock['releaseTag']} / {lock['releaseId']}")
        for name, pin in sorted(lock['files'].items()):
            print(f"{pin['sha256']}  {pin['size']}  {name}")
    elif not args.rid or (args.payload and not args.build):
        parser.error('Payload needs --rid and --build; manifest verification needs --rid.')
    elif args.payload:
        stage(lock, args.rid, args.payload, args.build)
    else:
        verify_manifest(lock, args.rid, args.verify_manifest)


if __name__ == '__main__':
    main()
