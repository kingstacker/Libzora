#!/usr/bin/env python3
"""Offline dispatch checks. Never signs, opens credentials, contacts a service or changes Git."""
from __future__ import annotations

import argparse
import os
from pathlib import Path
import re
import runpy
import subprocess
import sys

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
POLICY = runpy.run_path(str(HERE / 'client-release.py'))
BRANCH = {'beta': 'refs/heads/dev', 'production': 'refs/heads/master', 'stable-beta': 'refs/heads/master'}
NUMBER = r'(?:0|[1-9][0-9]{0,4})'
BASE = rf'{NUMBER}\.{NUMBER}\.{NUMBER}'


def validate(deployment, version, ref, mode='dry-run', confirmation=''):
    if deployment not in BRANCH or ref != BRANCH[deployment]:
        raise ValueError('Development Beta requires dev. Stable releases require master. Tags are forbidden.')
    if mode not in ('dry-run', 'package', 'publish'):
        raise ValueError('Unknown release action.')
    suffix = r'-dev\.[1-9][0-9]{0,8}' if deployment == 'beta' else ''
    if not re.fullmatch(BASE + suffix, version) or max(map(int, version.split('-')[0].split('.'))) > 65534:
        raise ValueError('Use X.Y.Z-dev.N for development Beta or X.Y.Z for stable releases, without v or leading zeros.')
    qualifier = ' BETA-ACCOUNTS' if deployment == 'stable-beta' else ''
    expected = f'{mode.upper()}{qualifier} {version}' if deployment != 'beta' and mode != 'dry-run' else ''
    if confirmation != expected:
        raise ValueError('Stable releases require the exact action, account choice and version. Otherwise leave confirmation empty.')
    forbidden = (*POLICY['OVERRIDES'], 'LibzoraProductionAccounts', 'LibzoraDesktopFixture', 'LibzoraDesktopMode')
    if {name.lower() for name in forbidden}.intersection(key.lower() for key in os.environ) or os.getenv('UPLOAD_TO_TESTFLIGHT', '0') != '0':
        raise ValueError('Remove deployment, endpoint, fixture and upload overrides.')
    if (ROOT / '.libzora-private-beta.json').exists():
        raise ValueError('Use the reviewed source tree without private staging.')
    runpy.run_path(str(HERE / 'check-beta-config.py'))['check'](ROOT)


def notes(version, source):
    text = source.read_text(encoding='utf-8')
    sections = re.split(r'^##[ \t]+', text, flags=re.M)[1:]
    matching = [s.partition('\n')[2].strip() for s in sections
                if re.match(rf'^\[?v?{re.escape(version)}\]?(?:[ \t(:]|\n|$)', s)]
    if len(matching) != 1 or not matching[0]:
        raise ValueError('Expected exactly one nonempty matching section in each stable changelog.')
    return matching[0] + '\n'


def checksums(version, folder):
    names = {f'Libzora-{version}-{suffix}' for suffix in (
        'win-x64-setup.exe', 'win-x64-portable.zip', 'osx-arm64.dmg', 'osx-x64.dmg',
        'linux-arm64.tar.gz', 'linux-x64.tar.gz')}
    names.update(f'libzora_{version}_{arch}.deb' for arch in ('arm64', 'amd64'))
    if {p.name for p in folder.iterdir()} != names:
        raise ValueError('Unexpected or missing desktop packages.')
    lines = []
    for name in sorted(names):
        path = folder / name
        if path.is_symlink() or not path.is_file() or not path.stat().st_size:
            raise ValueError('Expected nonempty regular package files.')
        with path.open('rb') as stream:
            lines.append(f"{POLICY['package_sha'](stream)}  {name}\n")
    return ''.join(lines)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--deployment', choices=BRANCH, required=True)
    parser.add_argument('--version', required=True)
    parser.add_argument('--ref', help='Simulate a target branch locally. Actions always uses its actual ref.')
    parser.add_argument('--actions', action='store_true', help='Require an immutable workflow dispatch checkout')
    parser.add_argument('--packages', type=Path, help='Check exact desktop package inventory and print SHA256SUMS')
    parser.add_argument('--notes', choices=('zh-CN', 'en-US'))
    args = parser.parse_args()
    mode, confirmation = 'dry-run', ''
    if args.actions:
        if args.ref or os.getenv('GITHUB_EVENT_NAME') != 'workflow_dispatch':
            raise ValueError('Only manual dispatch is allowed.')
        ref = os.environ['GITHUB_REF']
        mode, confirmation = os.environ['RELEASE_MODE'], os.environ['RELEASE_CONFIRMATION']
        if POLICY['source_sha']() != os.environ['GITHUB_SHA'] or os.environ['WORKFLOW_SHA'] != os.environ['GITHUB_SHA']:
            raise ValueError('Workflow and checkout must match the reviewed source SHA.')
    else:
        ref = args.ref or subprocess.check_output(['git', '-C', str(ROOT), 'symbolic-ref', 'HEAD'], text=True).strip()
    validate(args.deployment, args.version, ref, mode, confirmation)
    if args.packages:
        print(checksums(args.version, args.packages), end='')
        return
    if args.notes:
        if args.deployment == 'beta':
            raise ValueError('Development releases have no change notes.')
        print(notes(args.version, ROOT / ('CHANGELOG.md' if args.notes == 'zh-CN' else 'CHANGELOG.en.md')), end='')
        return
    if args.deployment != 'beta':
        for name in ('CHANGELOG.md', 'CHANGELOG.en.md'):
            try:
                notes(args.version, ROOT / name)
            except (OSError, ValueError):
                if mode == 'publish':
                    raise ValueError(f'Stable publication requires a single nonempty section in {name}.') from None
                print(f'Pending before publication: prepare {name} for {args.version}.')
    beta = args.deployment != 'production'
    api, worker, bucket = POLICY['PINNED']['beta' if beta else 'production']
    print(f"{mode} | {args.deployment} | {ref} | v{args.version}")
    print(f'International: {api} | {worker} | {bucket}')
    print('macOS Developer ID + notarization | iCloud.com.kingstacker.libzora' + ('.beta' if beta else ''))
    if args.deployment == 'stable-beta':
        print('Stable desktop only. International Beta accounts. No iOS handoff or mainland China service.')
    else:
        print('iOS local only: Apple Distribution | ' + ('internal TestFlight' if beta else 'separate App Store build'))
    print('Static checks only. Credentials and signing are checked during packaging.')
    if args.actions:
        with open(os.environ['GITHUB_OUTPUT'], 'a', encoding='utf-8') as output:
            print(f'tag=v{args.version}', file=output)
            print(f"source_sha={os.environ['GITHUB_SHA']}", file=output)
            print(f"build={str(mode != 'dry-run').lower()}", file=output)
            print(f"publish={str(mode == 'publish').lower()}", file=output)
            print('channel=' + ('full-beta' if beta else 'production'), file=output)


if __name__ == '__main__':
    try:
        main()
    except (KeyError, OSError, ValueError, subprocess.SubprocessError) as error:
        sys.exit(str(error) if isinstance(error, ValueError) else 'Cannot validate release inputs.')
