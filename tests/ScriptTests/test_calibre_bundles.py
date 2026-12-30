"""Offline regressions for the desktop converter lock, cache and publication boundary."""
import argparse
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import Mock, patch
from urllib.error import HTTPError


ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location('prepare', ROOT / 'scripts/prepare-calibre-bundles.py')
PREP = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(PREP)
B = PREP.bundle


class CalibreBundles(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.cache = self.root / 'cache'
        self.work = self.root / 'work'
        self.work.mkdir()
        self.rid = 'linux-x64'
        self.name = B.archive_name(self.rid)
        self.files = {name: {'size': len(name), 'sha256': hashlib.sha256(name.encode()).hexdigest()}
                      for name in B.read_lock()}
        self.args = argparse.Namespace(output=self.root / 'package', cache=self.cache,
                                       input=None, source=None, kfx_input=None, rid=self.rid)

    def cached(self, name):
        return self.cache / self.files[name]['sha256'] / name

    def fetch(self, url, path, pin):
        self.assertEqual(pin, self.files[path.name])
        self.assertEqual(url, f'{B.MIRROR}/{B.key(path.name, pin)}')
        path.write_bytes(path.name.encode())

    def test_lock_inventory_and_recipe(self):
        self.assertEqual(len(B.read_lock()), 11)
        self.assertNotIn('libzora.org/calibre.json', Path(B.__file__).read_text())
        with patch.object(B, 'builder_digest', return_value='changed'):
            with self.assertRaisesRegex(ValueError, 'recipe changed'):
                B.read_lock()
        for rid in B.RID_INPUTS:
            self.assertLessEqual(B.read_lock()[B.archive_name(rid)]['size'], 256 * 1024 * 1024)

    def test_first_mirror_then_offline_cache_still_checks_linux_bundle(self):
        with patch.object(B, 'read_lock', return_value=self.files), patch.object(B, 'verify_linux') as verify, \
                patch.object(B, 'build_archive', side_effect=AssertionError), \
                patch.object(B, 'download', side_effect=self.fetch) as download:
            B.build_payload(self.args)
            self.assertEqual(download.call_count, 3)
            self.args.output = self.root / 'second'
            B.build_payload(self.args)
            self.assertEqual(download.call_count, 3)
            self.assertEqual(verify.call_count, 2)
        manifest = json.loads((self.args.output / 'manifest.json').read_bytes())
        self.assertEqual([x['name'] for x in manifest['files']], [self.name, B.PLUGIN])
        self.assertEqual((self.args.output / 'CorrespondingSource' / B.SOURCE).read_bytes(), B.SOURCE.encode())
        self.assertTrue((self.args.output / 'CorrespondingSource' / B.LOCK.name).is_file())

    def test_bad_cache_replaced_and_corrupt_download_never_falls_back(self):
        cached = self.cached(self.name)
        cached.parent.mkdir(parents=True)
        cached.write_bytes(b'x' * len(self.name))
        with patch.object(B, 'download', side_effect=self.fetch):
            B.resolve(self.name, self.files, self.cache, self.work)
        self.assertEqual(cached.read_bytes(), self.name.encode())
        for data in (b'x' * len(B.SOURCE), b'x' * (1 + len(B.SOURCE))):
            with tempfile.TemporaryDirectory() as stage, patch.object(B.urllib.request, 'build_opener') as opener:
                opener.return_value.open.return_value = io.BytesIO(data)
                with self.assertRaises(ValueError):
                    B.resolve(B.SOURCE, self.files, self.cache, Path(stage))
                self.assertEqual(opener.return_value.open.call_count, 1)
                self.assertFalse(self.cached(B.SOURCE).exists())
        with self.assertRaisesRegex(ValueError, 'redirect'):
            B.NoRedirect().redirect_request(None, None, 302, '', {}, 'https://other.invalid')

    def test_unavailable_mirror_uses_pinned_upstream_and_caches_only_matching_build(self):
        def upstream(url, path, pin):
            if url.startswith(B.MIRROR):
                raise HTTPError(url, 404, 'missing', {}, None)
            self.assertIn(url, [f'{B.UPSTREAM}/{B.SOURCE}', f'{B.UPSTREAM}/{B.RID_INPUTS[self.rid]}',
                                'https://plugins.calibre-ebook.com/291290.zip'])
            self.assertEqual(pin, self.files[path.name])
            path.write_bytes(path.name.encode())

        def build(rid, source, output):
            self.assertEqual(source.read_bytes(), B.RID_INPUTS[rid].encode())
            path = output / self.name
            path.write_bytes(self.name.encode())
            return path

        with patch.object(B, 'read_lock', return_value=self.files), patch.object(B, 'verify_linux'), \
                patch.object(B, 'download', side_effect=upstream), patch.object(B, 'build_archive', side_effect=build):
            B.build_payload(self.args)
            self.assertEqual(self.cached(self.name).read_bytes(), self.name.encode())
            self.assertFalse(self.cached(B.RID_INPUTS[self.rid]).exists())

    def test_macos_pretrimmed_asset_never_shipped_before_signing(self):
        self.args.rid = 'osx-arm64'
        def sign(source, arch, version, output, *args, **kwargs):
            self.assertTrue(kwargs['pretrimmed'])
            self.assertEqual(source.name, B.archive_name(self.args.rid))
            signed = output / f'calibre-converter-{version}-osx-{arch}.tar.xz'
            signed.write_bytes(b'signed')
            return {'output_path': str(signed)}
        with patch.object(B, 'read_lock', return_value=self.files), patch.object(B, 'download', side_effect=self.fetch), \
                patch.object(B.BUILDER, 'build_macos', side_effect=sign) as signer:
            B.build_payload(self.args)
            signer.assert_called_once()
        self.assertFalse((self.args.output / B.archive_name(self.args.rid)).exists())
        self.assertEqual(next(self.args.output.glob('*.tar.xz')).read_bytes(), b'signed')

    def test_publisher_only_accepts_complete_reviewed_set_and_skips_existing(self):
        for name in self.files:
            (self.root / name).write_bytes(name.encode())
        (self.root / 'unrelated.txt').write_bytes(b'ignore')
        store = Mock()
        existing = B.key(B.SOURCE, self.files[B.SOURCE])
        store.call.return_value = {'Contents': [{'Key': existing}]}
        with patch.object(B, 'read_lock', return_value=self.files), patch.object(B, 'download', side_effect=self.fetch) as read:
            (self.root / self.name).write_bytes(b'bad')
            with self.assertRaisesRegex(ValueError, 'SHA-256'):
                PREP.publish(self.root, store)
            store.put.assert_not_called()
            (self.root / self.name).write_bytes(self.name.encode())
            PREP.publish(self.root, store)
            self.assertEqual(read.call_count, 7)
            self.assertEqual({call.args[1].name for call in store.put.call_args_list},
                             {B.PLUGIN, *(B.archive_name(rid) for rid in B.RID_INPUTS)})


if __name__ == '__main__':
    unittest.main()
