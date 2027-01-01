#!/usr/bin/env python3
"""Build a lock candidate and publish an explicitly requested independent converter revision."""
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import subprocess
import sys

COMPONENTS = runpy.run_path(str(Path(__file__).with_name('calibre-components.py')))
MIRROR = COMPONENTS['MIRROR']
PREFLIGHT = runpy.run_path(str(Path(__file__).with_name('release-preflight.py')))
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


def revision(tag):
    version = COMPONENTS['BUNDLE'].VERSION
    match = re.fullmatch(r'v' + re.escape(version) + r'-r([1-9][0-9]{0,5})', tag)
    old = json.loads(COMPONENTS['LOCK'].read_bytes())
    if not match or (version == old['version'] and int(match[1]) <= old['revision']):
        raise ValueError('Use a new component tag v<Calibre version>-r<N>.')
    return int(match[1])


def context():
    tag = os.environ['COMPONENT_TAG']
    revision(tag)
    if (os.environ.get('GITHUB_REPOSITORY') != MIRROR['REPO']
            or os.environ.get('GITHUB_EVENT_NAME') != 'workflow_dispatch'
            or os.environ.get('GITHUB_REF') != 'refs/heads/dev'
            or os.environ.get('GITHUB_ACTOR') != MIRROR['REPO'].split('/')[0]
            or not re.fullmatch('[0-9a-f]{40}', os.environ['GITHUB_SHA'])
            or os.environ.get('COMPONENT_CONFIRMATION') != 'PUBLISH ' + tag):
        raise ValueError('Invalid independent component dispatch.')
    return tag


def candidate(folder, tag):
    # Verify corresponding sources before any write, and bind checksums to the new tag.
    sums = PREFLIGHT['component_checksums'](tag[1:], folder).encode()
    files = {name: {'size': (folder / name).stat().st_size, 'sha256': digest}
             for digest, name in (line.split('  ') for line in sums.decode().splitlines())}
    files[SUMS] = {'size': len(sums), 'sha256': hashlib.sha256(sums).hexdigest()}
    lock = dict(version=COMPONENTS['BUNDLE'].VERSION, revision=revision(tag), releaseTag=tag,
                recipe=COMPONENTS['recipe'](), files=files)
    COMPONENTS['validate']({**lock, 'releaseId': 1})  # No remote release ID until publication.
    return lock, sums


def publish(folder):
    tag = context()
    sha = os.environ['GITHUB_SHA']
    lock, sums = candidate(folder, tag)
    if not os.environ.get('GH_TOKEN') or hashlib.sha256(sums).hexdigest() != os.environ['REVIEWED_DIGEST']:
        raise ValueError('Missing component token or changed component checksums.')
    (folder / SUMS).write_bytes(sums)
    names = lock['files']
    head = check_destination(tag)
    # Tag the component repo's own commit, not a SHA belonging only to the app repo.
    api('/git/refs', '--method', 'POST', '-f', f'ref=refs/tags/{tag}', '-f', f'sha={head}')
    if api(f'/git/ref/tags/{tag}')['object']['sha'] != head:
        raise ValueError('Component tag does not match the checked revision.')
    notes = (f'Optional Calibre converters and corresponding source for Libzora. '
             f'For the desktop app, see https://github.com/{MIRROR["REPO"]}/releases.\n\n'
             f'Build recipes: https://github.com/{MIRROR["REPO"]}/commit/{sha}\n\n'
             f'Verify downloads with `{SUMS}`. Each `calibre-source-*` archive contains the '
             'matching source, build scripts and license.')
    gh('release', 'create', tag, '--repo', REPO, '--verify-tag', '--title', f'Calibre {tag}',
       '--notes', notes, *(str(folder / name) for name in sorted(names)))
    release = api(f'/releases/tags/{tag}')
    MIRROR['verify_components'](folder, release, tag)
    return COMPONENTS['validate']({**lock, 'releaseId': release['id']})


def main():
    folder = Path('obj/release-components')
    tag = context()
    if sys.argv[1:] == ['check']:
        if not re.fullmatch(PREFLIGHT['BASE'], os.environ['MINIMUM_LIBZORA']):
            raise ValueError('Use a numeric minimum Libzora version.')
        COMPONENTS['BUNDLE'].read_lock()
        check_destination(tag)
    elif sys.argv[1:] == ['review']:
        _, sums = candidate(folder, tag)
        print(sums.decode(), end='')
        with open(os.environ['GITHUB_OUTPUT'], 'a', encoding='utf-8') as stream:
            print('digest=' + hashlib.sha256(sums).hexdigest(), file=stream)
    elif sys.argv[1:] == ['publish']:
        lock = publish(folder)
        with Path('obj/calibre-components.lock.json').open('x', encoding='utf-8') as f:
            json.dump(lock, f, indent=2)
            f.write('\n')
        print(f'Verified component release https://github.com/{REPO}/releases/tag/{tag}')
    elif sys.argv[1:] == ['mirror']:
        MIRROR['mirror_components'](MIRROR['R2'](), folder, tag)
    else:
        raise ValueError('Expected check, review, publish, or mirror.')


if __name__ == '__main__':
    try:
        main()
    except (KeyError, OSError, ValueError, subprocess.SubprocessError) as exc:
        sys.exit(str(exc) if type(exc) is ValueError else
                 'Component operation failed. Check scoped access, tag and drafts before retrying.')
