#!/usr/bin/env python3
"""Publish reviewed desktop packages to R2, or refresh public metadata on the VPS."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time
from urllib.request import Request, urlopen

REPO = 'kingstacker/Libzora'
COMPONENT_REPO = 'kingstacker/Libzora-components'
COMPONENT_API = f'https://api.github.com/repos/{COMPONENT_REPO}/releases'
COMPONENT_SUMS = 'CALIBRE-SHA256SUMS.txt'
API = f'https://api.github.com/repos/{REPO}/releases'
GITHUB = f'https://github.com/{REPO}/releases'
DIRECT = 'https://dl.libzora.org'
SITE = 'https://libzora.org'
SUMS = 'SHA256SUMS.txt'
MANIFEST = 'update-manifest.json'
TAG = re.compile(r'v(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})(?:-dev\.([1-9][0-9]{0,8}))?')


def version(tag):
    match = TAG.fullmatch(tag)
    if not match:
        raise ValueError('Invalid desktop tag')
    return tuple(map(int, match.groups('0')))


def manifest_name(tag):
    return 'update-manifest-dev.json' if version(tag)[3] else MANIFEST


def packages(tag):
    version(tag)
    v = tag[1:]
    return {f'Libzora-{v}-{suffix}' for suffix in (
        'win-x64-setup.exe', 'win-x64-portable.zip', 'osx-arm64.dmg', 'osx-x64.dmg',
        'linux-arm64.tar.gz', 'linux-x64.tar.gz')} | {f'libzora_{v}_{arch}.deb' for arch in ('arm64', 'amd64')}


def public(url, **headers):
    request = Request(url, headers={'User-Agent': 'release-mirror', 'Accept-Encoding': 'identity', **headers})
    response = urlopen(request, timeout=40)
    if response.url != url or response.headers.get('Content-Encoding', 'identity') != 'identity':
        response.close()
        raise ValueError('Unexpected redirect or content encoding')
    return response


def read_json(url):
    with public(url) as response:
        return json.loads(response.read(16 * 1024 * 1024))


def inventory(release, tag, names=None, *, component=False):
    if names is None:
        names = packages(tag) | {SUMS, MANIFEST}
    revision = component and re.fullmatch(r'v[0-9]+\.[0-9]+\.[0-9]+-r[1-9][0-9]{0,5}', tag)
    prerelease = False if revision else bool(version(tag)[3])
    if (release['tag_name'] != tag or release['draft'] or not release['published_at']
            or release['prerelease'] is not prerelease):
        raise ValueError('Not a published release in the requested channel')
    assets = {}
    for asset in release['assets']:
        name = asset['name']
        if name not in names:
            continue
        if (name in assets or asset['state'] != 'uploaded' or asset['size'] <= 0
                or not re.fullmatch(r'sha256:[0-9a-f]{64}', asset.get('digest') or '')):
            raise ValueError('Missing or invalid GitHub asset digest or size')
        assets[name] = asset
    if set(assets) != names:
        raise ValueError('Incomplete GitHub desktop inventory')
    return assets


def verify_range(url, size):
    with public(url, Range='bytes=0-0') as response:
        if (response.status != 206 or response.headers.get('Content-Range') != f'bytes 0-0/{size}'
                or len(response.read(2)) != 1):
            raise ValueError('Invalid public byte range or package size')


def verify_bytes(stream, asset):
    digest = hashlib.sha256()
    total = 0
    while chunk := stream.read(1024 * 1024):
        total += len(chunk)
        if total > asset['size']:
            raise ValueError('Oversized package')
        digest.update(chunk)
    if total != asset['size'] or 'sha256:' + digest.hexdigest() != asset['digest']:
        raise ValueError(f"GitHub digest mismatch: {asset['name']}")


def snapshot(release, tag, mirrored):
    assets = inventory(release, tag)
    if mirrored:
        # The checksum is written last by publish(). Never take links, release
        # notes or version numbers from the public bucket.
        with public(f'{DIRECT}/{tag}/{SUMS}') as response:
            verify_bytes(response, assets[SUMS])
        for name in sorted(packages(tag)):
            verify_range(f'{DIRECT}/{tag}/{name}', assets[name]['size'])
    files = []
    for name, asset in assets.items():
        github = f'{GITHUB}/download/{tag}/{name}'
        item = {'name': name, 'size': asset['size'], 'browser_download_url': github}
        if mirrored and name != MANIFEST:
            item.update(browser_download_url=f'{DIRECT}/{tag}/{name}', mirror_urls=[github])
        files.append(item)
    notes = '' if release['prerelease'] else release.get('body') or ''
    english = ''
    zh, en = '<!-- libzora-release-notes:zh-CN -->', '<!-- libzora-release-notes:en-US -->'
    if zh in notes and en in notes.split(zh, 1)[1]:
        notes, english = notes.split(zh, 1)[1].split(en, 1)
        notes = notes.strip().removeprefix('## 中文').strip()
        english = english.strip().removeprefix('## English').strip()
    return dict(tag_name=tag, name=f'Libzora {tag}', published_at=release['published_at'],
                prerelease=release['prerelease'], draft=False, html_url=f'{GITHUB}/tag/{tag}',
                body=notes, body_en=english, assets=files)


def points_to_mirror(current, tag):
    files = {a['name']: a for a in current['assets']}
    return current['tag_name'] == tag and all(
        files.get(name, {}).get('browser_download_url') == f'{DIRECT}/{tag}/{name}'
        and files[name].get('mirror_urls') == [f'{GITHUB}/download/{tag}/{name}']
        for name in packages(tag) | {SUMS})


def write_atomic(target, data):
    if target.exists() and target.read_bytes() == data:
        return
    target.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=target.parent, delete=False) as stream:
        tmp = Path(stream.name)
        try:
            stream.write(data)
            stream.flush()
            tmp.chmod(0o644)
            tmp.replace(target)
        finally:
            tmp.unlink(missing_ok=True)


def refresh(directory, channel, github_only=False):
    if channel == 'stable':
        release = read_json(f'{API}/latest')
    else:
        candidates = [r for r in read_json(f'{API}?per_page=100') if r['prerelease'] and not r['draft']
                      and TAG.fullmatch(r['tag_name']) and version(r['tag_name'])[3]]
        release = max(candidates, key=lambda r: version(r['tag_name']))
    tag = release['tag_name']
    if bool(version(tag)[3]) != (channel == 'dev'):
        raise ValueError('Channel mismatch')
    target = directory / manifest_name(tag)
    if target.exists():
        previous = json.loads(target.read_bytes())
        if version(previous['tag_name']) > version(tag):
            raise ValueError('Refusing to roll back metadata')
        if (previous['tag_name'] == tag and not github_only and points_to_mirror(previous, tag)
                and {a['name'] for a in previous['assets']} == packages(tag) | {SUMS, MANIFEST}):
            return  # Published tags are immutable. Do not re-probe every package on each cron run.
    payload = snapshot(release, tag, False)
    if not github_only:
        try:
            payload = snapshot(release, tag, True)
        except (OSError, ValueError):
            # An older stable manifest is authoritative even for an up-to-date client.
            # Keep new GitHub releases discoverable while the optional mirror catches up.
            print(f'{tag}: mirror not ready; using GitHub only', file=sys.stderr)
    write_atomic(target, (json.dumps(payload, ensure_ascii=False, indent=2) + '\n').encode())
    print(f'Checked {target.name} for {tag}')


class R2:
    """Use the runner's AWS CLI v2; never pass access keys as arguments or print CLI diagnostics."""
    def __init__(self):
        account = os.environ['DOWNLOAD_R2_ACCOUNT_ID']
        self.bucket = os.environ['DOWNLOAD_R2_BUCKET']
        if (not re.fullmatch('[a-f0-9]{32}', account) or not re.fullmatch('[a-z0-9][a-z0-9-]{1,61}[a-z0-9]', self.bucket)
                or hashlib.sha256(self.bucket.encode()).hexdigest() != os.environ['DOWNLOAD_R2_BUCKET_SHA256']
                or not os.environ.get('AWS_ACCESS_KEY_ID') or not os.environ.get('AWS_SECRET_ACCESS_KEY')):
            raise ValueError('Check the dedicated download bucket settings and credentials')
        self.endpoint = f'https://{account}.r2.cloudflarestorage.com'

    def call(self, operation, *args):
        env = dict(os.environ, AWS_REQUEST_CHECKSUM_CALCULATION='when_required', AWS_EC2_METADATA_DISABLED='true')
        result = subprocess.run(['aws', 's3api', operation, '--no-cli-pager', '--output', 'json', '--region', 'auto',
                                 '--endpoint-url', self.endpoint, '--bucket', self.bucket, *args],
                                env=env, capture_output=True, timeout=600)
        if result.returncode:
            raise ValueError(f'R2 {operation} failed; check bucket access, immutable keys and AWS CLI v2')
        return json.loads(result.stdout or b'{}')

    def keys(self):
        return {item['Key'] for item in self.call('list-objects-v2', '--prefix', 'v').get('Contents', [])}

    def put(self, key, path):
        self.call('put-object', '--key', key, '--body', str(path), '--if-none-match', '*',
                  '--content-type', 'text/plain' if path.name == SUMS else 'application/octet-stream',
                  '--cache-control', 'public, max-age=2592000, immutable')


def expired(keys, tag):
    dev = bool(version(tag)[3])
    ready = set()
    for key in keys:
        candidate, _, name = key.partition('/')
        if name != SUMS or not TAG.fullmatch(candidate) or bool(version(candidate)[3]) != dev:
            continue
        ready.add(candidate)
    complete = {t for t in ready if all(f'{t}/{file}' in keys for file in packages(t))}
    if tag not in complete or max(ready, key=version) != tag:
        raise ValueError('Current release not the newest complete mirror; skipping retention')
    retained = sorted(complete, key=version, reverse=True)[:1 if dev else 3]
    for old in sorted(ready, key=version):
        if version(old) >= version(retained[-1]):
            continue
        # Only exact inventory keys. Removing the marker last makes interrupted deletes retryable.
        for name in sorted(packages(old)):
            if f'{old}/{name}' in keys:
                yield f'{old}/{name}'
        yield f'{old}/{SUMS}'


def prune(store, tag):
    # Never remove the previous working mirror before both public readers have switched.
    for attempt in range(21):
        try:
            urls = [manifest_name(tag)] if version(tag)[3] else [MANIFEST, '_release.json']
            for path in urls:
                if not points_to_mirror(read_json(f'{SITE}/{path}'), tag):
                    break
            else:
                for key in expired(store.keys(), tag):
                    store.call('delete-object', '--key', key)
                return
        except (OSError, KeyError, json.JSONDecodeError):
            pass
        if attempt < 20:
            time.sleep(15)
    raise ValueError('Website has not switched to the verified release; previous mirrors retained')


def verify_local_files(folder, assets, sums):
    if folder.is_symlink() or not folder.is_dir():
        raise ValueError('Invalid release directory')
    for name, asset in assets.items():
        path = folder / name
        if path.is_symlink() or not path.is_file():
            raise ValueError('Missing or non-regular release file')
        with path.open('rb') as stream:
            verify_bytes(stream, asset)
    expected = sorted(f"{asset['digest'][7:]}  {name}" for name, asset in assets.items() if name != sums)
    if sorted((folder / sums).read_text(encoding='ascii').splitlines()) != expected:
        raise ValueError('Checksum file does not match published assets')


def component_names():
    # Never mirror a macOS pretrimmed input. Only allow final files from this published release.
    tool = json.loads(Path(__file__).with_name('calibre-bundles.lock.json').read_bytes())['version']
    if not re.fullmatch(r'[0-9]+\.[0-9]+\.[0-9]+', tool):
        raise ValueError('Invalid converter version')
    rids = ('win-x64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')
    converters = {f'calibre-converter-{tool}-{rid}.' + ('zip' if rid == 'win-x64' else 'tar.xz') for rid in rids}
    sources = {f'calibre-source-{tool}-{rid}.zip' for rid in rids}
    return tool, converters, converters | sources | {COMPONENT_SUMS}


def verify_components(folder, release, tag):
    _, _, names = component_names()
    assets = inventory(release, tag, names, component=True)
    if tag != 'v1.1.10' and len(release['assets']) != len(names):
        raise ValueError('Unexpected component release assets')
    verify_local_files(folder, assets, COMPONENT_SUMS)
    return assets


def publish_converters(store, folder, release, tag):
    tool, converters, _ = component_names()
    assets = verify_components(folder, release, tag)
    for name in sorted(converters):
        asset = assets[name]
        key = f"calibre/{tool}/{asset['digest'][7:]}/{name}"
        existing = store.call('list-objects-v2', '--prefix', key).get('Contents', [])
        if not any(item['Key'] == key for item in existing):
            store.put(key, folder / name)
        with public(f'{DIRECT}/{key}') as response:
            verify_bytes(response, asset)
        print(f'Verified {key}')


def mirror_components(store, folder, tag):
    tool, _, _ = component_names()
    if tag != 'v1.1.11-dev.1' and not re.fullmatch('v' + re.escape(tool) + r'-r[1-9][0-9]{0,5}', tag):
        raise ValueError('Expected an explicit component revision, not a desktop tag.')
    release = read_json(f'{COMPONENT_API}/tags/{tag}')
    publish_converters(store, folder, release, tag)


def publish(store, folder, tag, components=None):
    version(tag)
    release = read_json(f'{API}/tags/{tag}')
    assets = inventory(release, tag)
    names = [*sorted(packages(tag)), SUMS]
    verify_local_files(folder, {name: assets[name] for name in names}, SUMS)
    keys = store.keys()
    for name in names:
        key = f'{tag}/{name}'
        if key not in keys:
            store.put(key, folder / name)
        url = f'{DIRECT}/{key}'
        with public(url) as response:
            verify_bytes(response, assets[name])
        if name != SUMS:
            verify_range(url, assets[name]['size'])
        print(f'Verified {key}')
    if components is not None:
        # Only the already-shipped 1.1.10 desktop build used a combined Release.
        component_release = release if tag == 'v1.1.10' else read_json(f'{COMPONENT_API}/tags/{tag}')
        publish_converters(store, components, component_release, tag)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    modes = parser.add_subparsers(dest='mode', required=True)
    upload = modes.add_parser('publish')
    upload.add_argument('--tag', required=True)
    upload.add_argument('--packages', type=Path, required=True)
    upload.add_argument('--components', type=Path, help='Historical combined/same-tag releases only')
    components = modes.add_parser('mirror-components', help='Repair a component revision without desktop uploads')
    components.add_argument('--tag', required=True)
    components.add_argument('--directory', type=Path, required=True)
    upload.add_argument('--prune', action='store_true', help='After public cutover, keep three stable or one dev release')
    update = modes.add_parser('refresh')
    update.add_argument('--directory', type=Path, required=True)
    update.add_argument('--channel', choices=['stable', 'dev'], required=True)
    update.add_argument('--github-only', action='store_true', help='Explicit fallback without a mirror')
    args = parser.parse_args()
    if args.mode == 'refresh':
        refresh(args.directory, args.channel, args.github_only)
    elif args.mode == 'mirror-components':
        mirror_components(R2(), args.directory, args.tag)
    else:
        store = R2()
        publish(store, args.packages, args.tag, args.components)
        if args.prune:
            prune(store, args.tag)


if __name__ == '__main__':
    try:
        main()
    except (KeyError, OSError, ValueError, subprocess.SubprocessError) as exc:
        sys.exit(str(exc) if type(exc) is ValueError else 'Download mirror failed; check configuration and public assets.')
