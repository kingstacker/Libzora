#!/usr/bin/env python3
"""Offline tests for the exact dry-run and confirmation entry points."""
import hashlib
import json
import os
import plistlib
import re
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
                # Tests only: production GitHub authorization is a separate reviewer.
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
        for name in ("release.yml", "windows-release.yml"):
            text = (workflow_dir / name).read_text()
            self.assertNotRegex(text, r"(?m)^  push:")
            self.assertIn("inputs.deployment == 'production'", text)
            self.assertIn("environment: client-production", text)
            self.assertIn("rule.prevent_self_review === true", text)
            self.assertIn("scripts/client-release.py verify-ci", text)
        ios = (HERE / "build-ios-testflight.sh").read_text()
        self.assertNotIn("altool --upload-app", ios)
        self.assertIn("-p:ApplicationId=com.kingstacker.libzora", ios)
        self.assertIn("-p:LibzoraOfficialCloudSandbox=false", ios)


if __name__ == "__main__":
    unittest.main()
