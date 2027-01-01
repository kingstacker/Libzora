#!/usr/bin/env python3
"""Offline tests for the exact dry-run and confirmation entry points."""
import hashlib
import json
import os
import plistlib
import re
import runpy
from unittest.mock import patch
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent


class ReleaseFlow(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="libzora-release-tests-")
        self.root = Path(self.tmp.name)
        self.repo = self.root / "fixture"
        self.repo.mkdir()
        (self.repo / "scripts").mkdir()
        project = self.repo / "src" / "Libzora.Mobile.iOS" / "Libzora.Mobile.iOS.csproj"
        project.parent.mkdir(parents=True)
        project.write_text("<Project><PropertyGroup><ApplicationDisplayVersion>1.2.3</ApplicationDisplayVersion><ApplicationVersion>27</ApplicationVersion></PropertyGroup></Project>")
        self.script = self.repo / "scripts" / "client-release.py"
        shutil.copyfile(HERE / self.script.name, self.script)
        subprocess.run(["git", "init", "-q", str(self.repo)], check=True)
        self.git("add", ".")
        self.git("commit", "-qm", "fixtures")
        self.path = self.root / "plan.json"
        self.receipt = self.root / "receipt.json"

    def tearDown(self):
        self.tmp.cleanup()

    def git(self, *args):
        return subprocess.check_output(["git", "-C", str(self.repo),
            "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", *args], text=True).strip()

    def cli(self, *args, env=None, data=None):
        return subprocess.run([sys.executable, "-I", str(self.script), *map(str, args)],
            text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE, input=data, env=env, check=False)

    def production(self, *channels):
        flags = [flag for channel in channels for flag in ("--channel", channel)]
        result = self.cli("plan", "--environment", "production", "--version", "1.2.3", "--build", 27,
            "--rollback", "1.2.2", *flags, "--out", self.path)
        self.assertEqual(0, result.returncode, result.stderr)
        raw = self.path.read_bytes()
        return json.loads(raw), hashlib.sha256(raw).hexdigest()

    def verify(self, digest, channel="desktop-stable", tag="v1.2.3", env=None):
        return self.cli("verify-ci", "--digest", digest, "--sha", self.git("rev-parse", "HEAD"),
                        "--tag", tag, "--channel", channel, data=self.path.read_text(), env=env)

    def test_default_dry_run_never_publishes_even_if_old_upload_environment_is_present(self):
        result = self.cli("plan", "--out", self.path, env=dict(os.environ, UPLOAD_TO_TESTFLIGHT="1"))
        self.assertEqual(0, result.returncode, result.stderr)
        plan = json.loads(self.path.read_bytes())
        self.assertEqual(("beta", ["beta"], False), (plan["environment"], plan["channels"], plan["publish_performed"]))
        self.assertEqual("https://sandbox.libzora.org", plan["account_vps"])
        self.assertEqual("com.kingstacker.libzora", plan["ios"]["bundle_id"])
        self.assertEqual("iCloud.com.kingstacker.libzora.beta", plan["ios"]["cloudkit_container"])
        self.assertEqual("https://uploads-beta.libzora.org", plan["worker_upload"])
        self.assertEqual("sha256:91fab9c0d2ea23ede832789790026185d471d94f09342e1773b3bc25dc18859a", plan["r2_bucket"])
        self.assertTrue(plan["ios"]["testflight"])
        rejected = self.cli("plan", "--environment", "qa", "--out", self.root / "qa.json")
        self.assertEqual(2, rejected.returncode)
        self.assertTrue(plan["ios"]["internal_only"])
        self.assertFalse(plan["ios"]["submit_for_app_review"])
        self.assertFalse(self.receipt.exists())

    def test_stable_beta_is_desktop_only_and_bound_to_the_reviewed_environment(self):
        args = ('plan', '--environment', 'stable-beta', '--version', '1.1.9', '--build', 71,
                '--rollback', '1.1.8', '--channel', 'desktop-stable', '--out', self.path)
        self.assertNotEqual(0, self.cli(*args, '--channel', 'ios-app-store-review').returncode)
        self.assertNotEqual(0, self.cli(*args, '--channel', 'beta').returncode)
        self.assertEqual(0, self.cli(*args).returncode)
        raw = self.path.read_bytes()
        plan = json.loads(raw)
        self.assertIsNone(plan['ios'])
        self.assertFalse(plan['enable_china'])
        self.assertEqual('international-only', plan['region'])
        self.assertEqual('client-production', plan['desktop']['github_environment'])
        self.assertEqual('iCloud.com.kingstacker.libzora.beta', plan['desktop']['cloudkit_container'])
        self.assertEqual('full-beta', plan['desktop']['account_channel'])
        self.assertEqual('https://sandbox.libzora.org', plan['account_vps'])
        self.assertEqual('https://uploads-beta.libzora.org', plan['worker_upload'])
        self.assertEqual(PREFLIGHT['POLICY']['PINNED']['beta'][2], plan['r2_bucket'])
        check = ('verify-ci', '--environment', 'stable-beta', '--sha', self.git('rev-parse', 'HEAD'),
                 '--tag', 'v1.1.9', '--channel', 'desktop-stable')
        digest = hashlib.sha256(raw).hexdigest()
        self.assertEqual(0, self.cli(*check, '--digest', digest, data=raw.decode()).returncode)
        self.assertNotEqual(0, self.verify(digest, tag='v1.1.9').returncode)
        plan['account_vps'] = 'https://api.libzora.org'
        forged = PREFLIGHT['POLICY']['canonical'](plan)
        self.assertNotEqual(0, self.cli(*check, '--digest', hashlib.sha256(forged).hexdigest(), data=forged.decode()).returncode)

    def test_production_never_selects_testflight(self):
        result = self.cli("plan", "--environment", "production", "--version", "1.2.3", "--build", 27,
                          "--rollback", "1.2.2", "--channel", "ios-testflight-internal", "--out", self.path)
        self.assertEqual(2, result.returncode)
        self.assertFalse(self.path.exists())

    def test_production_requires_explicit_scope_and_immutable_plan(self):
        refused = self.cli("plan", "--environment", "production", "--out", self.path)
        self.assertEqual(2, refused.returncode)
        plan, digest = self.production("desktop-stable", "ios-app-store-review")
        self.assertEqual("https://api.libzora.org", plan["account_vps"])
        endpoints = (HERE.parent / "src/Libzora.Infrastructure/OfficialCloudEndpoints.cs").read_text()
        runtime_pin = re.search(r'ProductionR2BucketSha256 = "([0-9A-F]{64})"', endpoints)[1]
        self.assertEqual("sha256:" + runtime_pin.lower(), plan["r2_bucket"])
        self.assertTrue(plan["ios"]["submit_for_app_review"])
        self.assertFalse(plan["ios"]["testflight"])
        self.assertEqual(0, self.verify(digest).returncode)
        self.assertNotEqual(0, self.verify(digest, channel="windows-stable").returncode)
        self.assertNotEqual(0, self.verify(digest, tag="v1.2.4").returncode)
        self.assertNotEqual(0, self.verify("0" * 64).returncode)
        original = plan["r2_bucket"]
        plan["r2_bucket"] = "sha256:" + "0" * 64
        substituted = (json.dumps(plan, sort_keys=True, separators=(",", ":")) + "\n").encode()
        self.path.write_bytes(substituted)
        self.assertNotEqual(0, self.verify(hashlib.sha256(substituted).hexdigest()).returncode)
        plan["r2_bucket"] = original
        plan["account_vps"] = "https://sandbox.libzora.org"
        raw = (json.dumps(plan, sort_keys=True, separators=(",", ":")) + "\n").encode()
        self.path.write_bytes(raw)
        self.assertNotEqual(0, self.verify(digest).returncode)
        self.assertNotEqual(0, self.verify(hashlib.sha256(raw).hexdigest()).returncode)

    def test_expired_or_modified_source_refused_even_with_a_valid_digest(self):
        plan, digest = self.production("desktop-stable")
        plan["created_unix"] = int(time.time()) - 4000
        plan["expires_unix"] = plan["created_unix"] + 2700
        raw = (json.dumps(plan, sort_keys=True, separators=(",", ":")) + "\n").encode()
        self.path.write_bytes(raw)
        self.assertIn("expired", self.verify(hashlib.sha256(raw).hexdigest()).stderr)
        self.path.unlink()
        _, digest = self.production("desktop-stable")
        (self.repo / "changed").write_text("new immutable source")
        self.git("add", ".")
        self.git("commit", "-qm", "change source")
        self.assertNotEqual(0, self.verify(digest).returncode)

    def test_piped_confirmation_environment_and_yes_are_not_approval(self):
        _, digest = self.production("desktop-stable")
        args = ("confirm", "production", self.path, "--digest", digest, "--receipt", self.receipt)
        reply = self.cli(*args, data=f"CONFIRM PRODUCTION {digest}\n",
                         env=dict(os.environ, RELEASE_CONFIRMED="1"))
        self.assertIn("interactive terminal", reply.stderr)
        self.assertNotEqual(0, self.cli(*args, "--yes").returncode)
        self.assertNotEqual(0, self.verify(digest, env=dict(os.environ, LIBZORA_ENABLE_OFFICIAL_CLOUD_QA="1")).returncode)
        self.assertFalse(self.receipt.exists())

    @unittest.skipIf(os.name == "nt", "a POSIX pseudoterminal is used only in this offline fixture")
    def test_interactive_confirmation_writes_only_a_local_handoff(self):
        import errno
        import pty
        import select

        _, digest = self.production("desktop-stable")
        command = [sys.executable, "-I", str(self.script), "confirm", "production", str(self.path),
                   "--digest", digest, "--receipt", str(self.receipt)]
        pid, fd = pty.fork()
        if pid == 0:
            os.execv(sys.executable, command)
        transcript = b""
        entered = False
        deadline = time.monotonic() + 8
        while time.monotonic() < deadline:
            if not select.select([fd], [], [], 0.1)[0]:
                continue
            try:
                chunk = os.read(fd, 4096)
            except OSError as error:
                if error.errno != errno.EIO:
                    raise
                break
            if not chunk:
                break
            transcript += chunk
            if b"type exactly:" in transcript and not entered:
                # Tests only: the owner still approves separately in the GitHub environment.
                os.write(fd, f"CONFIRM PRODUCTION {digest}\n".encode())
                entered = True
        os.close(fd)
        _, status = os.waitpid(pid, 0)
        self.assertTrue(entered)
        self.assertEqual(0, status, transcript.decode(errors="replace"))
        self.assertEqual(digest, json.loads(self.receipt.read_bytes())["plan_sha256"])
        self.assertFalse(json.loads(self.receipt.read_bytes())["publish_performed"])

    def test_exact_ios_artifact_version_and_qa_markers_even_across_chunk_boundaries(self):
        ipa = self.root / "fixture.ipa"
        bundle, version = "com.kingstacker.libzora", "1.2.3"

        def package(identifier, marker=b"", settings=b"{}", deployment="production"):
            with zipfile.ZipFile(ipa, "w") as fixture:
                fixture.writestr("Payload/Libzora.app/Info.plist", plistlib.dumps({
                    "CFBundleIdentifier": identifier, "CFBundleDisplayName": "Libzora",
                    "CFBundleShortVersionString": version, "CFBundleVersion": "27", "LibzoraAccountDeployment": deployment,
                }))
                fixture.writestr("Payload/Libzora.app/executable", b"x" * (128 * 1024 - 7) + marker)
                fixture.writestr("Payload/Libzora.app/appsettings.json", settings)

        def verify(build=27):
            return self.cli("scan-production", ipa, "--platform", "ios", "--version", version, "--build", build)

        package(bundle)
        self.assertEqual(0, verify().returncode)
        self.assertNotEqual(0, verify(build=28).returncode)
        package(bundle, deployment="apple-storekit-sandbox")
        self.assertNotEqual(0, verify().returncode)
        package(bundle, deployment="development")
        self.assertNotEqual(0, verify().returncode)
        package("com.kingstacker.libzora.sync25r2isolated")
        self.assertNotEqual(0, verify().returncode)
        package(bundle, "sandbox.libzora.org".encode("utf-16-le"))
        self.assertIn("cannot prove", verify().stdout)
        package(bundle, settings=b'{"AccountEndpoint":"https://sandbox.libzora.org"}')
        self.assertIn("contains a QA", verify().stderr)
        package(bundle, b"LIBZORA_OFFICIAL_CLOUD_SANDBOX")
        self.assertIn("contains a QA", verify().stderr)

    def test_old_automatic_publication_entry_points_are_closed(self):
        workflow_dir = HERE.parent / ".github" / "workflows"
        text = (workflow_dir / "release.yml").read_text()
        self.assertNotRegex(text, r"(?m)^  push:")
        self.assertIn("inputs.deployment == 'beta' && 'client-beta' || 'client-production'", text)
        self.assertIn("inputs.mode == 'publish'", text)
        self.assertIn("needs: [prepare, review]", text)
        self.assertIn("scripts/client-release.py verify-ci", text)
        for name in ("dev-build.yml", "windows-release.yml"):
            self.assertNotIn("contents: write", (workflow_dir / name).read_text())
        ios = (HERE / "build-ios-testflight.sh").read_text()
        self.assertNotIn("altool --upload-app", ios)
        self.assertIn("-p:ApplicationId=com.kingstacker.libzora", ios)
        self.assertIn("-p:LibzoraOfficialCloudSandbox=false", ios)


PREFLIGHT = runpy.run_path(str(HERE / 'release-preflight.py'))


class DispatchChecks(unittest.TestCase):
    def test_ref_version_confirmation_and_overrides(self):
        validate = PREFLIGHT['validate']
        beta = ('beta', '1.1.9-dev.4', 'refs/heads/dev')
        prod = ('production', '1.1.9', 'refs/heads/master')
        validate(*beta)
        validate(*prod)
        validate(*prod, 'package', 'PACKAGE 1.1.9')
        validate(*prod, 'publish', 'PUBLISH 1.1.9')
        stable = ('stable-beta', '1.1.9', 'refs/heads/master')
        validate(*stable)
        validate(*stable, 'package', 'PACKAGE BETA-ACCOUNTS 1.1.9')
        validate(*stable, 'publish', 'PUBLISH BETA-ACCOUNTS 1.1.9')
        for bad in [(*stable[:2], beta[2]), (stable[0], beta[1], stable[2]),
                    (*stable, 'publish', 'PUBLISH 1.1.9'), (*prod, 'publish', 'PUBLISH BETA-ACCOUNTS 1.1.9')]:
            with self.subTest(args=bad), self.assertRaises(ValueError):
                validate(*bad)
        for args in [(*prod, 'publish'), (*prod, 'package', 'PUBLISH 1.1.9'), (*prod, 'publish', 'PUBLISH 1.1.8'),
                     (*beta, 'publish', 'PUBLISH 1.1.9'), ('beta', prod[1], beta[2]), ('production', beta[1], prod[2]),
                     (*prod[:2], beta[2]), (*beta[:2], prod[2]), (*prod[:2], 'refs/tags/v1.1.9'),
                     ('production', '01.1.1', prod[2]), ('beta', '1.2.3-dev.0', beta[2]),
                     ('beta', '1.2.3-dev.1\nnew=1', beta[2]), ('production', '65535.2.3', prod[2])]:
            with self.subTest(args=args), self.assertRaises(ValueError):
                validate(*args)
        for key in ('LibzoraProductionAccounts', 'libzoradesktopmode', 'LIBZORA_ACCOUNT_SERVER_INTERNATIONAL', 'UPLOAD_TO_TESTFLIGHT'):
            with patch.dict(os.environ, {key: 'fixture'}), self.assertRaises(ValueError):
                validate(*beta)

    def test_actions_outputs_and_immutable_checkout(self):
        with tempfile.TemporaryDirectory() as work:
            output = Path(work) / 'out'
            sha = 'a' * 40
            args = ['preflight', '--actions', '--deployment', 'beta', '--version', '1.1.9-dev.1']
            env = dict(GITHUB_EVENT_NAME='workflow_dispatch', GITHUB_REF='refs/heads/dev', RELEASE_MODE='dry-run',
                       RELEASE_CONFIRMATION='', GITHUB_SHA=sha, WORKFLOW_SHA=sha, GITHUB_OUTPUT=str(output))
            with patch.dict(os.environ, env), patch.object(sys, 'argv', args), patch.dict(PREFLIGHT['POLICY'], source_sha=lambda: sha):
                PREFLIGHT['main']()
                self.assertIn('build=false\npublish=false', output.read_text())
                os.environ['RELEASE_MODE'] = 'package'
                PREFLIGHT['main']()
                self.assertIn('build=true\npublish=false', output.read_text())
                os.environ['WORKFLOW_SHA'] = 'b' * 40
                with self.assertRaises(ValueError):
                    PREFLIGHT['main']()

    def test_local_ios_handoff_dry_run_and_scoped_recipes(self):
        ios = runpy.run_path(str(HERE / 'package-ios.py'))
        recipe = ios['recipe']
        sha = 'a' * 40
        beta = ('beta', '1.1.9-dev.4', '31', sha, None, 'out')
        production = ('production', '1.1.9', '32', sha, '1.1.8', 'out')
        with self.assertRaises(ValueError):
            recipe(*beta, False)
        with self.assertRaises(ValueError):
            recipe(*production, True)
        self.assertIn('--archive-internal-only', recipe(*beta, True))
        self.assertEqual(['--app-store', '1.1.9', '32', 'out', '--official-cloud'], recipe(*production, False)[2:])
        args = ['package-ios', '--deployment', 'production', '--source', sha, '--version', '1.1.9',
                '--build', '32', '--rollback', '1.1.8']
        with (patch.object(sys, 'argv', args), patch.dict(ios['POLICY'], source_sha=lambda: sha),
              patch.object(subprocess, 'check_output', return_value='refs/heads/master'),
              patch.object(subprocess, 'run') as run):
            ios['main']()
            args[4] = 'b' * 40
            with self.assertRaises(ValueError):
                ios['main']()
            run.assert_not_called()

    def test_converter_assets_require_exact_pairs_and_corresponding_source(self):
        check = PREFLIGHT['component_checksums']
        with tempfile.TemporaryDirectory() as work:
            root = Path(work)
            folder = root / 'components'
            folder.mkdir()
            content = b'fixture source'
            pin = {'size': len(content), 'sha256': hashlib.sha256(content).hexdigest()}
            lock = {'version': '9.21.0', 'files': {'calibre-9.21.0.tar.xz': pin, 'kfx-input-bundled.zip': pin}}
            (root / 'calibre-bundles.lock.json').write_text(json.dumps(lock))
            for rid in ('linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64', 'win-x64'):
                ext = 'zip' if rid == 'win-x64' else 'tar.xz'
                tool = folder / f'calibre-converter-9.21.0-{rid}.{ext}'
                tool.write_bytes(b'fixture')
                meta = {'name': tool.name, 'size': 7, 'sha256': hashlib.sha256(b'fixture').hexdigest()}
                source = folder / f'calibre-source-9.21.0-{rid}.zip'
                with zipfile.ZipFile(source, 'w') as z:
                    z.writestr('manifest.json', json.dumps({'version': '9.21.0', 'releaseTag': 'v1.1.10', 'files': [meta]}))
                    for f in ('README.txt', 'calibre-bundles.lock.json', 'build-calibre-converter.py', 'bundle-calibre-converter.py'):
                        z.writestr('CorrespondingSource/' + f, b'fixture')
                    z.writestr('CorrespondingSource/calibre-9.21.0.tar.xz', content)
                    for f in ('SHA256SUMS.txt', 'LICENSE', 'kfx-input-bundled.zip'):
                        z.writestr(f, content)
                    if rid.startswith('osx-'):
                        z.writestr('CorrespondingSource/macos/CalibreConverter.entitlements', content)
            with patch.dict(check.__globals__, HERE=root):
                self.assertEqual(10, len(check('1.1.10', folder).splitlines()))
                with self.assertRaises(ValueError):
                    check('1.1.10-dev.1', folder)
                tool.write_bytes(b'changed')
                with self.assertRaises(ValueError):
                    check('1.1.10', folder)
                tool.write_bytes(b'fixture')
                pin['sha256'] = '0' * 64
                (root / 'calibre-bundles.lock.json').write_text(json.dumps(lock))
                with self.assertRaises(ValueError):
                    check('1.1.10', folder)
                source.unlink()
                with self.assertRaises(ValueError):
                    check('1.1.10', folder)

    def test_release_sections_and_exact_inventory(self):
        with tempfile.TemporaryDirectory() as work:
            folder = Path(work)
            log = folder / 'log'
            section = '## 1.1.9 (date)\n- ready\n### More\n- details\n'
            log.write_text(section + '## 1.1.8\n- old')
            self.assertEqual('- ready\n### More\n- details\n', PREFLIGHT['notes']('1.1.9', log))
            for invalid in (section * 2, '## 1.1.90\n- wrong', '## 1.1.9\n## 1.1.8\n- old', '## 1.1.9-dev.1\n- preview'):
                log.write_text(invalid)
                with self.assertRaises(ValueError):
                    PREFLIGHT['notes']('1.1.9', log)
            log.unlink()
            check = PREFLIGHT['checksums']
            for suffix in ('win-x64-setup.exe', 'win-x64-portable.zip', 'osx-arm64.dmg', 'osx-x64.dmg',
                           'linux-x64.tar.gz', 'linux-arm64.tar.gz'):
                (folder / ('Libzora-1.1.9-' + suffix)).write_bytes(b'fixture')
            for arch in ('amd64', 'arm64'):
                (folder / f'libzora_1.1.9_{arch}.deb').write_bytes(b'fixture')
            original = check('1.1.9', folder)
            self.assertEqual(8, len(original.splitlines()))
            extra = folder / 'unexpected.ipa'
            extra.touch()
            with self.assertRaises(ValueError):
                check('1.1.9', folder)
            extra.unlink()
            dmg = folder / 'Libzora-1.1.9-osx-arm64.dmg'
            dmg.write_bytes(b'different')
            self.assertNotEqual(original, check('1.1.9', folder))
            dmg.unlink()
            with self.assertRaises(ValueError):
                check('1.1.9', folder)
            dmg.symlink_to('Libzora-1.1.9-osx-x64.dmg')
            with self.assertRaises(ValueError):
                check('1.1.9', folder)


if __name__ == "__main__":
    unittest.main()
