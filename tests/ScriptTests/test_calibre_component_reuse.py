"""Offline tests for the final converter lock, not the build-input cache."""
import base64
import copy
import json
import os
from pathlib import Path
import runpy
import subprocess
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile

SCRIPTS = Path(__file__).resolve().parents[2] / 'scripts'
C = runpy.run_path(str(SCRIPTS / 'calibre-components.py'))
B = C['BUNDLE']


class ReuseTests(unittest.TestCase):
    def setUp(self):
        self.lock = C['read_lock']()
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)

    def test_all_platforms_reuse_after_desktop_version_changes(self):
        plugin = self.root / B.PLUGIN
        plugin.write_bytes(b'original plugin')
        inputs = B.read_lock()
        inputs[B.PLUGIN] = {'size': plugin.stat().st_size, 'sha256': B.digest(plugin)}
        with patch.dict(os.environ, LIBZORA_KFX_INPUT=str(plugin)), patch.object(B, 'read_lock', return_value=inputs), \
                patch.object(B, 'resolve', side_effect=AssertionError('unexpected download')), \
                patch.object(B, 'build_payload', side_effect=AssertionError('unexpected converter build')):
            for rid in (*B.RID_INPUTS, 'osx-universal'):
                original = None
                for build in ('1.1.11', '1.2.0-dev.3', '2.0.0'):
                    payload = self.root / rid / build
                    resources = payload / 'Contents/Resources' if rid.startswith('osx-') else payload
                    resources.mkdir(parents=True)
                    C['stage'](self.lock, rid, payload, build)
                    local = resources / 'CalibreConverter'
                    self.assertEqual({p.name for p in local.iterdir()}, {'manifest.json', 'LICENSE', B.PLUGIN})
                    self.assertEqual((local / B.PLUGIN).read_bytes(), plugin.read_bytes())
                    path = local / 'manifest.json'
                    C['verify_manifest'](self.lock, rid, path)
                    if original is not None:
                        self.assertEqual(path.read_bytes(), original)
                    original = path.read_bytes()
                    manifest = json.loads(original)
                    self.assertEqual(manifest['releaseTag'], self.lock['releaseTag'])
                    self.assertEqual(len(manifest['files']), 3 if rid == 'osx-universal' else 2)
                    for entry in manifest['files']:
                        self.assertEqual(list(entry), ['name', 'size', 'sha256'])
                    for entry in manifest['files'][:-1]:
                        self.assertTrue(entry['name'].startswith('calibre-converter-'))
                        self.assertEqual(entry['sha256'], self.lock['files'][entry['name']]['sha256'])
                    if rid == 'win-x64':
                        with ZipFile(payload / 'portable.zip', 'w') as z:
                            z.writestr('CalibreConverter/manifest.json', original)
                        C['verify_manifest'](self.lock, rid, payload / 'portable.zip')
                    manifest['releaseTag'] = 'v' + build
                    path.write_text(json.dumps(manifest))
                    with self.assertRaises(ValueError):
                        C['verify_manifest'](self.lock, rid, path)
                    self.assertFalse((payload.parent / 'components').exists())

    def test_tampered_lock_and_recipe_fail_closed(self):
        for key, value in [('revision', 0), ('version', '0.0.1'), ('recipe', {}),
                           ('releaseTag', 'latest'), ('releaseTag', 'v1.1.11-dev.1/../other'), ('files', {})]:
            with self.subTest(key=key), self.assertRaises(ValueError):
                C['validate']({**self.lock, key: value})
        for name in self.lock['files']:
            lock = copy.deepcopy(self.lock)
            lock['files'][name]['sha256'] = '0' * 64
            with self.subTest(name=name), self.assertRaises(ValueError):
                C['validate'](lock)
        with patch.object(B, 'builder_digest', return_value='changed'), self.assertRaises(ValueError):
            C['read_lock']()

    def test_remote_is_evidence_not_the_source_of_download_pins(self):
        for independent in (False, True):
            lock = copy.deepcopy(self.lock)
            if independent:
                lock.update(revision=2, releaseTag=f"v{lock['version']}-r2", releaseId=777)
            C['validate'](lock)
            tag = lock['releaseTag']
            repo = C['MIRROR']['COMPONENT_REPO']
            release = dict(id=lock['releaseId'], tag_name=tag, draft=False, published_at='2027-01-01',
                           prerelease='-dev.' in tag, assets=[
                dict(name=name, size=pin['size'], digest='sha256:' + pin['sha256'], state='uploaded',
                     browser_download_url=f'https://github.com/{repo}/releases/download/{tag}/{name}')
                for name, pin in lock['files'].items()])
            with patch.object(C['subprocess'], 'check_output', return_value=json.dumps(release)) as read:
                C['verify_release'](lock)
                self.assertEqual(read.call_args.args[0][-1], f'repos/{repo}/releases/tags/{tag}')
                for changes in [dict(draft=True), dict(id=0), dict(prerelease=not release['prerelease']),
                                dict(assets=release['assets'][:-1]), dict(assets=release['assets'] + [{}])]:
                    read.return_value = json.dumps({**release, **changes})
                    with self.assertRaises((KeyError, ValueError)):
                        C['verify_release'](lock)
                for changes in [dict(size=0), dict(digest='sha256:' + 'f' * 64),
                                dict(browser_download_url='https://example.invalid/asset')]:
                    bad = copy.deepcopy(release)
                    bad['assets'][1].update(changes)
                    read.return_value = json.dumps(bad)
                    with self.assertRaises(ValueError):
                        C['verify_release'](lock)

    def test_public_feed_signature_and_independent_upgrade_guard(self):
        feed = runpy.run_path(str(SCRIPTS / 'calibre-update-feed.py'))
        envelope = (SCRIPTS.parent / 'tests/Fixtures/Calibre-9.21.0-r1.signed.json').read_bytes()
        data = feed['verify'](envelope)
        self.assertEqual(data['releaseTag'], 'v1.1.11-dev.1')
        self.assertEqual(len(data['files']), 5)
        self.assertLess(feed['sequence'](data), feed['sequence']({**data, 'revision': 2}))
        self.assertLess(feed['sequence'](data), feed['sequence']({**data, 'version': '9.22.0'}))
        tampered = json.loads(envelope)
        tampered['payload'] = base64.b64encode(feed['canonical']({**data, 'revision': 2})).decode()
        with self.assertRaises(subprocess.CalledProcessError):
            feed['verify'](json.dumps(tampered))
        with patch.object(subprocess, 'check_output', return_value=json.dumps(dict(
                content=base64.b64encode(envelope).decode(), sha='b' * 40))), self.assertRaises(ValueError):
            feed['publish'](envelope)

    def test_signs_only_the_locked_converter_files_with_a_compatible_minimum(self):
        feed = runpy.run_path(str(SCRIPTS / 'calibre-update-feed.py'))
        with self.assertRaises(ValueError):
            feed['payload'](self.lock, 'latest')
        candidate = feed['payload'](self.lock, '1.1.11')
        self.assertEqual(len(candidate['files']), 5)
        self.assertTrue(all(item['name'].startswith('calibre-converter-') for item in candidate['files']))
        key = subprocess.check_output(['openssl', 'ecparam', '-name', 'prime256v1', '-genkey', '-noout'])
        public = self.root / 'test-public.txt'
        public.write_bytes(subprocess.run(['openssl', 'ec', '-pubout'], input=key,
                                         capture_output=True, check=True).stdout)
        envelope = feed['sign'](candidate, key, public)
        self.assertEqual(feed['verify'](envelope, public), candidate)
        with self.assertRaises(subprocess.CalledProcessError):
            feed['verify'](envelope)

    def test_bad_local_plugin_cannot_be_bundled(self):
        plugin = self.root / B.PLUGIN
        plugin.write_bytes(b'broken')
        with patch.dict(os.environ, LIBZORA_KFX_INPUT=str(plugin)), self.assertRaises(ValueError):
            C['stage'](self.lock, 'linux-x64', self.root, '1.1.11')
        self.assertFalse((self.root / 'CalibreConverter').exists())


if __name__ == '__main__':
    unittest.main()
