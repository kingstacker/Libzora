#!/usr/bin/env python3
"""Offline tests for release upload, public verification, cutover and retention."""
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import Mock, patch

spec = importlib.util.spec_from_file_location('mirror', Path(__file__).with_name('download-mirror.py'))
publisher_spec = importlib.util.spec_from_file_location('publisher', Path(__file__).with_name('publish-components.py'))
publisher = importlib.util.module_from_spec(publisher_spec)
publisher_spec.loader.exec_module(publisher)
m = importlib.util.module_from_spec(spec)
spec.loader.exec_module(m)


def fixture(tag):
    files = {name: name.encode() for name in m.packages(tag)}
    files[m.SUMS] = ''.join(f'{hashlib.sha256(files[name]).hexdigest()}  {name}\n'
                            for name in sorted(files)).encode()
    assets = [dict(name=name, size=len(data), state='uploaded', digest='sha256:' + hashlib.sha256(data).hexdigest())
              for name, data in {**files, m.MANIFEST: b'{}'}.items()]
    release = dict(tag_name=tag, draft=False, prerelease='-dev.' in tag, published_at='2026-01-01T00:00:00Z',
                   body='<!-- libzora-release-notes:zh-CN -->\n## 中文\n稳定版\n'
                        '<!-- libzora-release-notes:en-US -->\n## English\nStable', assets=assets)
    return release, files


def response(data, ranged=False):
    stream = io.BytesIO(data[:1] if ranged else data)
    stream.headers = {'Content-Range': f'bytes 0-0/{len(data)}'} if ranged else {}
    stream.status = 206 if ranged else 200
    return stream


class MirrorTests(unittest.TestCase):
    tag = 'v2.1.0'

    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.release, self.files = fixture(self.tag)
        for name, data in self.files.items():
            (self.root / name).write_bytes(data)
        self.remote = {}
        self.store = Mock()
        self.store.keys.side_effect = lambda: set(self.remote)
        self.store.put.side_effect = lambda key, path: self.remote.update({key: path.read_bytes()})
        for name, value in [('read_json', Mock(return_value=self.release)), ('public', Mock(side_effect=self.public))]:
            context = patch.object(m, name, value)
            context.start()
            self.addCleanup(context.stop)

    def public(self, url, **headers):
        self.assertTrue(url.startswith(m.DIRECT + '/'))
        key = url[len(m.DIRECT) + 1:]
        if key not in self.remote:
            raise FileNotFoundError(key)
        return response(self.remote[key], headers.get('Range') == 'bytes=0-0')

    def publish(self):
        m.publish(self.store, self.root, self.tag)

    def test_verified_incremental_upload_and_atomic_stable_cutover(self):
        (self.root / 'extra.txt').write_text('not public')
        self.publish()
        self.assertEqual(list(self.remote)[-1], f'{self.tag}/{m.SUMS}')
        self.assertEqual(len(self.remote), 9)
        self.publish()
        self.assertEqual(self.store.put.call_count, 9)
        m.refresh(self.root, 'stable')
        target = self.root / m.MANIFEST
        current = json.loads(target.read_bytes())
        self.assertTrue(m.points_to_mirror(current, self.tag))
        self.assertEqual({item['name'] for item in current['assets']}, set(self.files) | {m.MANIFEST})
        self.assertFalse((self.root / 'dl').exists())
        self.assertEqual((current['body'], current['body_en']), ('稳定版', 'Stable'))
        manifest = next(a for a in current['assets'] if a['name'] == m.MANIFEST)
        self.assertTrue(manifest['browser_download_url'].startswith(m.GITHUB))
        self.assertNotIn('mirror_urls', manifest)
        m.public.reset_mock()
        m.refresh(self.root, 'stable')
        m.public.assert_not_called()
        m.refresh(self.root, 'stable', github_only=True)
        self.assertNotIn(m.DIRECT, target.read_text())

    def converter_files(self):
        folder = self.root / 'components'
        folder.mkdir()
        files = {}
        for rid in ('win-x64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64'):
            ext = 'zip' if rid == 'win-x64' else 'tar.xz'
            files[f'calibre-converter-9.21.0-{rid}.{ext}'] = ('final-' + rid).encode()
            files[f'calibre-source-9.21.0-{rid}.zip'] = ('source-' + rid).encode()
        files['CALIBRE-SHA256SUMS.txt'] = ''.join(
            f'{hashlib.sha256(content).hexdigest()}  {name}\n' for name, content in sorted(files.items())).encode()
        self.component_release = dict(self.release, assets=[])
        m.read_json.side_effect = {f'{m.API}/tags/{self.tag}': self.release,
                                   f'{m.COMPONENT_API}/tags/{self.tag}': self.component_release}.__getitem__
        for name, data in files.items():
            (folder / name).write_bytes(data)
            self.component_release['assets'].append(dict(name=name, size=len(data), state='uploaded',
                                                digest='sha256:' + hashlib.sha256(data).hexdigest()))
        self.store.call.side_effect = lambda op, option, key: {
            'Contents': [{'Key': key}] if key in self.remote else []}
        return folder

    def test_mirrors_final_converters_only_and_reuses_immutable_objects(self):
        folder = self.converter_files()
        (folder / 'calibre-pretrimmed-9.21.0-osx-x64.tar.xz').write_bytes(b'not a release')
        keys = {f'calibre/9.21.0/{hashlib.sha256(p.read_bytes()).hexdigest()}/{p.name}': p.read_bytes()
                for p in folder.glob('calibre-converter-*')}
        first = next(iter(keys))
        self.remote[first] = keys[first]
        m.publish(self.store, self.root, self.tag, folder)
        self.assertEqual(9 + 4, self.store.put.call_count)
        self.assertEqual(keys, {k: v for k, v in self.remote.items() if k.startswith('calibre/')})
        m.publish(self.store, self.root, self.tag, folder)
        self.assertEqual(9 + 4, self.store.put.call_count)
        self.remote[first] = b'corrupt'
        with self.assertRaises(ValueError):
            m.publish_converters(self.store, folder, self.component_release, self.tag)
        self.assertEqual(9 + 4, self.store.put.call_count)

    def test_incomplete_or_modified_converter_set_refused_before_component_upload(self):
        folder = self.converter_files()
        source = next(folder.glob('calibre-source-*'))
        original = source.read_bytes()
        source.write_bytes(b'unreviewed')
        with self.assertRaises(ValueError):
            m.publish_converters(self.store, folder, self.component_release, self.tag)
        source.write_bytes(original)
        self.component_release['assets'].pop()  # No published component checksums.
        with self.assertRaises(ValueError):
            m.publish_converters(self.store, folder, self.component_release, self.tag)
        self.store.put.assert_not_called()

    def test_components_require_exact_repository_tag_channel_and_inventory(self):
        folder = self.converter_files()
        self.assertEqual(m.COMPONENT_REPO, 'kingstacker/Libzora-components')
        for change in (dict(tag_name='v2.1.1'), dict(prerelease=True), dict(draft=True),
                       dict(assets=self.component_release['assets'] + self.release['assets'])):
            with self.assertRaises(ValueError):
                m.verify_components(folder, {**self.component_release, **change}, self.tag)
        self.store.put.assert_not_called()

    def test_independent_mirror_repair_never_publishes_desktop_assets(self):
        folder = self.converter_files()
        for tag in ('v1.1.11', 'v9.21.0-r1/other', 'latest'):
            with self.assertRaises(ValueError):
                m.mirror_components(self.store, folder, tag)
        m.read_json.assert_not_called()
        for tag in ('v1.1.11-dev.1', 'v9.21.0-r2'):
            m.read_json.side_effect = {f'{m.COMPONENT_API}/tags/{tag}': dict(
                self.component_release, tag_name=tag, prerelease='-dev.' in tag)}.__getitem__
            m.mirror_components(self.store, folder, tag)
        self.assertEqual(self.store.put.call_count, 5)
        self.assertTrue(all(k.startswith('calibre/') for k in self.remote))
        self.store.keys.assert_not_called()

    def test_existing_1_1_10_mirror_retry_uses_original_combined_release(self):
        self.tag = 'v1.1.10'
        self.release, files = fixture(self.tag)
        for name, content in files.items():
            (self.root / name).write_bytes(content)
        folder = self.converter_files()
        self.release['assets'].extend(self.component_release['assets'])
        m.publish(self.store, self.root, self.tag, folder)
        m.read_json.assert_called_once_with(f'{m.API}/tags/{self.tag}')
        self.assertEqual(self.store.put.call_count, 14)

    def test_only_explicit_new_component_revisions_can_publish(self):
        folder = self.converter_files()
        sums = (folder / m.COMPONENT_SUMS).read_bytes()
        (folder / m.COMPONENT_SUMS).unlink()
        tag = 'v9.21.0-r2'
        env = dict(GH_TOKEN='fixture', GITHUB_REPOSITORY=m.REPO, GITHUB_EVENT_NAME='workflow_dispatch',
                   GITHUB_REF='refs/heads/dev', GITHUB_ACTOR='kingstacker', GITHUB_SHA='a' * 40,
                   COMPONENT_TAG=tag, COMPONENT_CONFIRMATION='PUBLISH ' + tag,
                   REVIEWED_DIGEST=hashlib.sha256(sums).hexdigest())
        release = dict(self.component_release, id=99, tag_name=tag, prerelease=False)
        lock = dict(files={p['name']: {} for p in release['assets']})
        with patch.dict(os.environ, env, clear=True), patch.object(publisher, 'gh') as gh, \
                patch.object(publisher, 'check_destination', return_value='b' * 40), \
                patch.object(publisher, 'api') as api, \
                patch.object(publisher, 'candidate', return_value=(lock, sums)), \
                patch.dict(publisher.COMPONENTS, validate=lambda v: v):
            for override in [dict(GH_TOKEN=''), dict(GITHUB_EVENT_NAME='pull_request'),
                             dict(REVIEWED_DIGEST='bad'), dict(GITHUB_REF='refs/heads/master'),
                             dict(GITHUB_ACTOR='other'), dict(COMPONENT_CONFIRMATION='')]:
                with patch.dict(os.environ, override), self.assertRaises(ValueError):
                    publisher.publish(folder)
            gh.assert_not_called()
            api.assert_not_called()
            api.side_effect = [{}, {'object': {'sha': 'b' * 40}}, release]
            self.assertEqual(publisher.publish(folder)['releaseId'], 99)
            args = gh.call_args.args
            self.assertEqual(args[:6], ('release', 'create', tag, '--repo', m.COMPONENT_REPO, '--verify-tag'))
            self.assertNotIn('--prerelease', args)
            self.assertEqual(set(args[-11:]), {str(p) for p in folder.iterdir()})
            self.assertEqual(api.call_args.args, (f'/releases/tags/{tag}',))
            self.assertIn('sha=' + 'b' * 40, api.call_args_list[0].args)
            with self.assertRaises(ValueError):
                m.inventory(release, tag, set(lock['files']))  # Not a desktop release.
            with self.assertRaises(ValueError):
                m.verify_components(folder, dict(release, prerelease=True), tag)
            with self.assertRaises(ValueError):
                m.verify_components(folder, dict(release, assets=release['assets'][:-1]), tag)
        for invalid in ['v1.1.11', 'v1.1.11-dev.1', 'v9.21.0-r1', 'v9.21.0-r02', 'v9.21.0-r2/extra']:
            with self.assertRaises(ValueError):
                publisher.revision(invalid)

    def test_component_destination_refuses_collisions_and_wrong_repo(self):
        repo = dict(id=publisher.REPO_ID, full_name=m.COMPONENT_REPO, private=False, archived=False,
                    default_branch='main')
        head = {'object': {'sha': 'b' * 40}}
        for replies in [[dict(repo, id=0)], [dict(repo, private=True)],
                        [repo, head, [{'ref': 'refs/tags/' + self.tag}], [[]]],
                        [repo, head, [], [[], [{'tag_name': self.tag, 'draft': True}]]]]:
            with patch.object(publisher, 'api', side_effect=replies), self.assertRaises(ValueError):
                publisher.check_destination(self.tag)

    def test_no_upload_of_modified_packages_or_incomplete_releases(self):
        name = next(iter(self.files))
        (self.root / name).write_bytes(b'changed')
        with self.assertRaises(ValueError):
            self.publish()
        (self.root / name).write_bytes(self.files[name])
        self.release['assets'].pop(0)
        with self.assertRaises(ValueError):
            self.publish()
        self.store.put.assert_not_called()

    def test_corrupt_existing_key_is_not_overwritten_or_promoted(self):
        name = sorted(m.packages(self.tag))[0]
        self.remote[f'{self.tag}/{name}'] = b'X' * len(self.files[name])
        with self.assertRaises(ValueError):
            self.publish()
        self.store.put.assert_not_called()
        self.assertNotIn(f'{self.tag}/{m.SUMS}', self.remote)

    def test_range_failure_or_bad_checksum_never_advertises_mirror(self):
        def no_ranges(url, **headers):
            return self.public(url)
        m.public.side_effect = no_ranges
        with self.assertRaises(ValueError):
            self.publish()
        self.assertNotIn(f'{self.tag}/{m.SUMS}', self.remote)
        self.remote.update({f'{self.tag}/{k}': v for k, v in self.files.items()})
        m.refresh(self.root, 'stable')
        target = self.root / m.MANIFEST
        self.assertNotIn(m.DIRECT, target.read_text())
        m.public.side_effect = self.public
        self.remote[f'{self.tag}/{m.SUMS}'] = b'wrong'
        m.refresh(self.root, 'stable')
        self.assertFalse(m.points_to_mirror(json.loads(target.read_bytes()), self.tag))
        self.remote[f'{self.tag}/{m.SUMS}'] = self.files[m.SUMS]
        m.refresh(self.root, 'stable')
        self.assertTrue(m.points_to_mirror(json.loads(target.read_bytes()), self.tag))

    def test_draft_rollback_and_invalid_inventory_preserve_snapshot(self):
        m.refresh(self.root, 'stable', True)
        target = self.root / m.MANIFEST
        saved = target.read_bytes()
        for invalid in [dict(self.release, draft=True), dict(self.release, prerelease=True),
                        dict(self.release, assets=[]), fixture('v1.9.9')[0]]:
            m.read_json.return_value = invalid
            with self.assertRaises(ValueError):
                m.refresh(self.root, 'stable')
            self.assertEqual(target.read_bytes(), saved)
        for tag in ['../v1.0.0', 'v2.0.0-rc.1', 'v2.0.1-dev.0', 'v1.0.0\n']:
            with self.assertRaises(ValueError):
                m.version(tag)

    def test_dev_uses_numeric_version_order_separate_manifest_and_no_notes(self):
        tag = 'v2.1.1-dev.10'
        release, files = fixture(tag)
        self.remote.update({f'{tag}/{k}': v for k, v in files.items()})
        m.read_json.return_value = [self.release, fixture('v2.1.1-dev.9')[0], release, dict(release, draft=True)]
        m.refresh(self.root, 'dev')
        data = json.loads((self.root / 'update-manifest-dev.json').read_bytes())
        self.assertTrue(m.points_to_mirror(data, tag))
        self.assertEqual((data['body'], data['body_en']), ('', ''))
        self.assertFalse((self.root / m.MANIFEST).exists())

    def test_pruning_requires_public_cutover_and_only_expires_exact_channel_keys(self):
        def keys(tag):
            return {f'{tag}/{name}' for name in m.packages(tag) | {m.SUMS}}
        for tag in [self.tag, 'v2.0.10', 'v2.0.9', 'v2.0.8', 'v2.2.0-dev.1', 'v2.2.0-dev.2']:
            self.remote.update(dict.fromkeys(keys(tag)))
        self.remote['v2.0.8/keep-me'] = None
        self.remote['v1.0.0/partial'] = None
        self.assertEqual(set(m.expired(self.remote, 'v2.2.0-dev.2')), keys('v2.2.0-dev.1'))
        with self.assertRaises(ValueError):
            list(m.expired(self.remote, 'v2.0.10'))
        self.remote.update({f'{self.tag}/{k}': v for k, v in self.files.items()})
        current = m.snapshot(self.release, self.tag, True)
        m.read_json.side_effect = lambda url: current if url.endswith(m.MANIFEST) else {'assets': [], 'tag_name': 'v2.0.10'}
        with patch.object(m.time, 'sleep'), self.assertRaises(ValueError):
            m.prune(self.store, self.tag)
        self.store.call.assert_not_called()
        m.read_json.side_effect = None
        m.read_json.return_value = current
        m.prune(self.store, self.tag)
        self.assertEqual({call.args for call in self.store.call.call_args_list},
                         {('delete-object', '--key', key) for key in keys('v2.0.8')})

    def test_bucket_pin_and_conditional_writes(self):
        settings = dict(DOWNLOAD_R2_ACCOUNT_ID='a' * 32, DOWNLOAD_R2_BUCKET='test-only',
                        DOWNLOAD_R2_BUCKET_SHA256=hashlib.sha256(b'test-only').hexdigest(),
                        AWS_ACCESS_KEY_ID='placeholder', AWS_SECRET_ACCESS_KEY='placeholder')
        with patch.dict(m.os.environ, settings), patch.object(m.subprocess, 'run') as run:
            run.return_value = Mock(returncode=0, stdout=b'{}')
            m.R2().put('v1.2.3/file', self.root / 'file')
            args = run.call_args.args[0]
            self.assertEqual(args[args.index('--if-none-match') + 1], '*')
            self.assertNotIn('placeholder', args)
            m.os.environ['DOWNLOAD_R2_BUCKET'] = 'not-the-download-bucket'
            with self.assertRaises(ValueError):
                m.R2()


if __name__ == '__main__':
    unittest.main()
