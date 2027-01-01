#!/usr/bin/env python3
"""Sign the reviewed component feed separately from packaging and GitHub write access."""
import argparse
import base64
import json
import os
from pathlib import Path
import re
import runpy
import subprocess
import tempfile

HERE = Path(__file__).resolve().parent
PUBLIC = HERE / 'calibre-update-public.txt'
COMPONENTS = runpy.run_path(str(HERE / 'calibre-components.py'))
REPO = COMPONENTS['MIRROR']['COMPONENT_REPO']
FEED = 'calibre-manifest.json'
ENDPOINT = f'repos/{REPO}/contents/{FEED}'
VERSION = r'(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})'


def payload(lock, minimum):
    if not re.fullmatch(VERSION, minimum):
        raise ValueError('Use a numeric minimum Libzora version.')
    COMPONENTS['validate'](lock)
    names = COMPONENTS['MIRROR']['component_names']()[1]
    return dict(schema=1, component='libzora-calibre', version=lock['version'], revision=lock['revision'],
                releaseTag=lock['releaseTag'], minimumLibzora=minimum,
                files=[dict(name=n, **lock['files'][n]) for n in sorted(names)])


def canonical(data):
    return json.dumps(data, sort_keys=True, separators=(',', ':'), ensure_ascii=True).encode('ascii')


def verify(envelope, public=PUBLIC):
    data = json.loads(envelope)
    body = base64.b64decode(data['payload'], validate=True)
    signature = base64.b64decode(data['signature'], validate=True)
    with tempfile.TemporaryDirectory() as temp:
        sig = Path(temp) / 'signature'
        sig.write_bytes(signature)
        subprocess.run(['openssl', 'dgst', '-sha256', '-verify', str(public), '-signature', str(sig)],
                       input=body, check=True, capture_output=True)
    return json.loads(body)


def sign(document, key, public=PUBLIC):
    body = canonical(document)
    # Only public data goes on disk. Do not put the private key into argv or child environments.
    with tempfile.TemporaryDirectory() as temp:
        path = Path(temp) / 'payload.json'
        path.write_bytes(body)
        signature = subprocess.run(['openssl', 'dgst', '-sha256', '-sign', '/dev/stdin', str(path)],
                                   input=key, capture_output=True, check=True).stdout
    envelope = canonical(dict(payload=base64.b64encode(body).decode(),
                              signature=base64.b64encode(signature).decode())) + b'\n'
    if verify(envelope, public) != document:
        raise ValueError('Signature verification failed.')
    return envelope


def sequence(document):
    if (document['schema'] != 1 or document['component'] != 'libzora-calibre'
            or not re.fullmatch(VERSION, document['version'])):
        raise ValueError('Invalid component feed.')
    return (*map(int, document['version'].split('.')), document['revision'])


def publish(envelope):
    # Bootstrap is a separate one-time operation. Never create a missing feed during an update.
    new = verify(envelope)
    current = json.loads(subprocess.check_output(['gh', 'api', ENDPOINT + '?ref=main']))
    old = verify(base64.b64decode(current['content']))
    if sequence(new) <= sequence(old):
        raise ValueError('Refusing to roll back or overwrite a component revision.')
    message = f"Release Calibre {new['version']}-r{new['revision']} manifest"
    message += "\n\nCo-Authored-By: Claude Code <noreply@anthropic.com>"
    update = dict(branch='main', message=message, sha=current['sha'], content=base64.b64encode(envelope).decode())
    subprocess.run(['gh', 'api', '--silent', '--method', 'PUT', ENDPOINT, '--input', '-'],
                   input=canonical(update), check=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('operation', choices=['sign', 'publish'])
    args = parser.parse_args()
    private = os.environ.pop('CALIBRE_FEED_SIGNING_KEY', '')
    tag = runpy.run_path(str(HERE / 'publish-components.py'))['context']()
    lock = COMPONENTS['validate'](json.loads(Path('obj/calibre-components.lock.json').read_bytes()))
    if tag != lock['releaseTag'] or os.environ['REVIEWED_DIGEST'] != lock['files']['CALIBRE-SHA256SUMS.txt']['sha256']:
        raise ValueError('Component revision or review changed.')
    COMPONENTS['verify_release'](lock)
    data = payload(lock, os.environ['MINIMUM_LIBZORA'])
    path = Path('obj') / FEED
    if args.operation == 'sign':
        if not private:
            raise ValueError('Missing protected component signing key.')
        with path.open('xb') as output:
            output.write(sign(data, private.encode('ascii')))
    else:
        envelope = path.read_bytes()
        if verify(envelope) != data:
            raise ValueError('Signed document does not match reviewed components.')
        publish(envelope)


if __name__ == '__main__':
    main()
