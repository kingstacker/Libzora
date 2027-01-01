#!/usr/bin/env python3
"""Publish only the approved converter inventory, before reserving the desktop tag."""
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import subprocess
import sys

MIRROR = runpy.run_path(str(Path(__file__).with_name('download-mirror.py')))
REPO = MIRROR['COMPONENT_REPO']
REPO_ID = 1520399224
SUMS = MIRROR['COMPONENT_SUMS']


def gh(*args):
    # Never forward the token in argv or emit CLI error bodies/headers into the job log.
    result = subprocess.run(['gh', *args], check=True, capture_output=True, timeout=900)
    return result.stdout


def api(path='', *args):
    return json.loads(gh('api', f'repos/{REPO}{path}', *args))


def check_destination(tag):
    repo = api()
    if (repo['id'] != REPO_ID or repo['full_name'] != REPO or repo['private'] or repo['archived']
            or repo['default_branch'] != 'main'):
        raise ValueError('Unexpected component repository.')
    head = api('/git/ref/heads/main')['object']['sha']
    if not re.fullmatch('[0-9a-f]{40}', head):
        raise ValueError('Invalid component repository head.')
    refs = api(f'/git/matching-refs/tags/{tag}')
    pages = api('/releases?per_page=100', '--paginate', '--slurp')
    if (any(ref['ref'] == f'refs/tags/{tag}' for ref in refs)
            or any(r['tag_name'].removeprefix('v') == tag[1:] for page in pages for r in page)):
        raise ValueError('Component tag, release or draft already exists. Do not overwrite it.')
    return head


def publish(folder, desktop_sums):
    tag = os.environ['RELEASE_TAG']
    major, minor, patch, dev = MIRROR['version'](tag)
    sha = os.environ['RELEASE_SOURCE_SHA']
    if (not os.environ.get('GH_TOKEN') or os.environ.get('GITHUB_REPOSITORY') != MIRROR['REPO']
            or os.environ.get('GITHUB_EVENT_NAME') != 'workflow_dispatch'
            or os.environ.get('GITHUB_REF') != ('refs/heads/dev' if dev else 'refs/heads/master')
            or os.environ.get('GITHUB_SHA') != sha or not re.fullmatch('[0-9a-f]{40}', sha)
            or (major, minor, patch) <= (1, 1, 10)):
        raise ValueError('Invalid component publication context or missing component token.')
    tool, _, names = MIRROR['component_names']()
    if (folder.is_symlink() or {p.name for p in folder.iterdir()} != names
            or any(p.is_symlink() or not p.is_file() for p in folder.iterdir())):
        raise ValueError('Unexpected component files.')
    sums = (folder / SUMS).read_bytes()
    digest = hashlib.sha256(desktop_sums.read_bytes() + sums).hexdigest()
    if digest != os.environ['REVIEWED_DIGEST']:
        raise ValueError('Component checksums are not the reviewed checksums.')
    expected = []
    for name in sorted(names - {SUMS}):
        with (folder / name).open('rb') as stream:
            checksum = hashlib.sha256()
            while chunk := stream.read(1024 * 1024):
                checksum.update(chunk)
            expected.append(f'{checksum.hexdigest()}  {name}\n')
    if ''.join(expected).encode() != sums:
        raise ValueError('Component files changed after review.')

    head = check_destination(tag)
    # Tag the component repo's own commit, not a SHA belonging only to the app repo.
    api('/git/refs', '--method', 'POST', '-f', f'ref=refs/tags/{tag}', '-f', f'sha={head}')
    if api(f'/git/ref/tags/{tag}')['object']['sha'] != head:
        raise ValueError('Component tag does not match the checked revision.')
    notes = (f'Optional Calibre {tool} converters and corresponding source for Libzora {tag}. '
             f'For the desktop app, see https://github.com/{MIRROR["REPO"]}/releases/tag/{tag}.\n\n'
             f'Libzora source: https://github.com/{MIRROR["REPO"]}/commit/{sha}\n\n'
             f'Verify downloads with `{SUMS}`. Each `calibre-source-*` archive contains the '
             'matching source, build scripts and license.')
    gh('release', 'create', tag, '--repo', REPO, '--verify-tag', '--title', f'Libzora {tag} components',
       '--notes', notes, *(['--prerelease'] if dev else []), *(str(folder / name) for name in sorted(names)))
    release = api(f'/releases/tags/{tag}')
    MIRROR['verify_components'](folder, release, tag)
    print(f'Verified {len(names)} assets: https://github.com/{REPO}/releases/tag/{tag}')


if __name__ == '__main__':
    try:
        publish(Path('obj/release-components'), Path('artifacts/SHA256SUMS.txt'))
    except (KeyError, OSError, ValueError, subprocess.SubprocessError) as exc:
        sys.exit(str(exc) if type(exc) is ValueError else
                 'Component publication failed. Check the scoped token, component tag and drafts before retrying.')
