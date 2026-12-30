#!/usr/bin/env python3
"""Prepare a candidate converter, or publish only reviewed, pinned public assets."""
from __future__ import annotations

import argparse
import importlib.util
import json
import shutil
import tempfile
from pathlib import Path


def module(name):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(name + '.py'))
    loaded = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(loaded)
    return loaded


bundle = module('bundle-calibre-converter')


def prepare(rid: str, source: Path, folder: Path) -> None:
    # Upstream pins are reviewed first. Never update the trusted lock in place.
    lock = json.loads(bundle.LOCK.read_text(encoding='utf-8'))
    if lock['version'] != bundle.VERSION:
        raise ValueError('Update Calibre version and original input pins first')
    source = bundle.local_file(source, lock['files'][bundle.RID_INPUTS[rid]])
    folder.mkdir(parents=True, exist_ok=True)
    target = folder / bundle.archive_name(rid)
    with tempfile.TemporaryDirectory() as tmp:
        work = Path(tmp)
        archive = bundle.build_archive(rid, source, work)
        bundle.verify_linux(archive, rid, work)
        with archive.open('rb') as src, target.open('xb') as dst:
            shutil.copyfileobj(src, dst)
    print(json.dumps({'builderSha256': bundle.builder_digest(), 'candidate': bundle.entry(target)}))


def publish(folder: Path, store) -> None:
    files = bundle.read_lock()
    # No directory enumeration, installers, signed apps, private keys or full
    # upstream binaries. Source and the original plugin precede the converters.
    names = [bundle.SOURCE, bundle.PLUGIN, *(bundle.archive_name(rid) for rid in bundle.RID_INPUTS)]
    with tempfile.TemporaryDirectory() as tmp:
        staged = Path(tmp)
        for name in names:
            source = folder / name
            if source.is_symlink() or not source.is_file():
                raise ValueError(f'Missing or non-regular asset: {name}')
            shutil.copyfile(source, staged / name)
            bundle.local_file(staged / name, files[name])
        for name in names:
            pin = files[name]
            key = bundle.key(name, pin)
            existing = store.call('list-objects-v2', '--prefix', key).get('Contents', [])
            if not any(item['Key'] == key for item in existing):
                store.put(key, staged / name)  # If-None-Match: *; never replace or delete.
            with tempfile.TemporaryDirectory() as check:
                bundle.download(f'{bundle.MIRROR}/{key}', Path(check) / name, pin)
            print(f'Verified {name}')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest='action', required=True)
    build = commands.add_parser('prepare')
    build.add_argument('--rid', required=True, choices=bundle.RID_INPUTS)
    build.add_argument('--input', required=True, type=Path)
    build.add_argument('--output', required=True, type=Path)
    upload = commands.add_parser('publish')
    upload.add_argument('--directory', required=True, type=Path)
    args = parser.parse_args()
    if args.action == 'prepare':
        prepare(args.rid, args.input, args.output)
    else:
        publish(args.directory, module('download-mirror').R2())


if __name__ == '__main__':
    main()
