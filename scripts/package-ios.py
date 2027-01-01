#!/usr/bin/env python3
"""Run the local iOS handoff for one reviewed desktop revision. No export without --out."""
from __future__ import annotations

import argparse
import os
from pathlib import Path
import re
import runpy
import subprocess
import sys
import tempfile

HERE = Path(__file__).resolve().parent
PREFLIGHT = runpy.run_path(str(HERE / 'release-preflight.py'))
POLICY = PREFLIGHT['POLICY']


def recipe(deployment, version, build, source, rollback, out, schema_confirmed):
    if not re.fullmatch('[1-9][0-9]{0,8}', build) or not POLICY['SHA'].fullmatch(source):
        raise ValueError('Expected a positive iOS build number and full reviewed SHA.')
    base = version.split('-')[0]
    python = [sys.executable, '-I']
    if deployment == 'beta':
        if rollback or (out is not None and not schema_confirmed):
            raise ValueError('Confirm the Beta Production CloudKit schema with --beta-schema-confirmed.')
        return [*python, HERE / 'build-ios-full-beta.py', '--version', base, '--build', build,
                '--archive-internal-only', '--beta-schema-confirmed', '--out', out]
    if deployment != 'production' or schema_confirmed or not re.fullmatch(PREFLIGHT['BASE'], rollback or ''):
        raise ValueError('Production requires a previous stable version and cannot use Beta flags.')
    if tuple(map(int, rollback.split('.'))) >= tuple(map(int, version.split('.'))):
        raise ValueError('Rollback version must precede this release.')
    return ['bash', HERE / 'build-ios-testflight.sh', '--app-store', version, build, out, '--official-cloud']


def check_source(args):
    ref = subprocess.check_output(['git', '-C', str(HERE.parent), 'symbolic-ref', 'HEAD'], text=True).strip()
    PREFLIGHT['validate'](args.deployment, args.version, ref)
    if POLICY['source_sha']() != args.source:
        raise ValueError('The local checkout differs from the reviewed Actions revision.')


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument('--deployment', required=True, choices=('beta', 'production'))
    parser.add_argument('--source', required=True)
    parser.add_argument('--version', required=True)
    parser.add_argument('--build', required=True)
    parser.add_argument('--rollback')
    parser.add_argument('--beta-schema-confirmed', action='store_true')
    parser.add_argument('--out', type=Path, help='Opt in to local signed packaging in a fresh directory')
    args = parser.parse_args()
    check_source(args)
    beta = args.deployment == 'beta'
    command = recipe(args.deployment, args.version, args.build, args.source, args.rollback,
                     args.out.resolve() if args.out else None, args.beta_schema_confirmed)
    if not args.out:
        print(f'Validated {args.deployment} {args.version} iOS build {args.build} @ {args.source}. No signing or upload.')
        return
    if os.getenv('CI') or os.getenv('GITHUB_ACTIONS') or sys.platform != 'darwin':
        raise ValueError('Export requires a local signing Mac.')
    if args.out.is_symlink() or args.out.exists() or args.out.resolve().is_relative_to(HERE.parent):
        raise ValueError('Select a new output directory outside the repository.')
    if not beta:
        # Retain the interactive digest check, expiry and clean-source recheck from the plan tool.
        with tempfile.TemporaryDirectory() as scratch:
            plan = Path(scratch) / 'plan.json'
            tool = [sys.executable, '-I', HERE / 'client-release.py']
            subprocess.run([*tool, 'plan', '--environment', 'production', '--version', args.version,
                            '--build', args.build, '--rollback', args.rollback, '--channel', 'ios-app-store-review',
                            '--out', plan], check=True)
            proposal = POLICY['read_plan'](plan)
            if proposal['source_sha'] != args.source:
                raise ValueError('Source changed before approval.')
            subprocess.run([*tool, 'confirm', 'production', plan, '--digest', POLICY['encode_hash'](proposal),
                            '--receipt', Path(scratch) / 'receipt.json'], check=True)
    check_source(args)
    env = dict(os.environ, ENABLE_WIDGETS='true', ENABLE_ICLOUD='true', ENABLE_APPLE_SIGNIN='true',
               ENABLE_ACCOUNT_UI='true')
    subprocess.run(command, check=True, env=env)


if __name__ == '__main__':
    try:
        main()
    except (ValueError, OSError, subprocess.SubprocessError) as error:
        sys.exit(str(error) if isinstance(error, ValueError) else 'Local iOS handoff stopped.')
