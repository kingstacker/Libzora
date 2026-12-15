from pathlib import Path
import hashlib
from unittest.mock import patch
import json
import runpy
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
TOOL = runpy.run_path(str(ROOT / "scripts/prepare-private-beta.py"))
SAMPLE = {
    "account_host": "accounts.beta.example.org",
    "worker_host": "uploads.beta.example.org",
    "legacy_worker_host": "uploads.legacy.example.org",
    "icloud_container": "iCloud.example.org.beta",
    "r2_bucket": "synthetic-private-beta",
    "legacy_r2_bucket": "synthetic-private-legacy",
}


class BetaPrepareTests(unittest.TestCase):
    def test_rejects_production_origins_and_fixture_values(self):
        for key, bad in (("account_host", "api.libzora.org"),
                         ("account_host", "https://accounts.beta.example.org"),
                         ("worker_host", "uploads.libzora.org"),
                         ("worker_host", "uploads.beta.example.invalid"),
                         ("worker_host", "127.0.0.1"),
                         ("icloud_container", "iCloud.com.kingstacker.libzora")):
            with self.subTest(key=key, bad=bad), self.assertRaises(ValueError):
                TOOL["validate_bindings"]({**SAMPLE, key: bad})

    def test_private_beta_rejects_bucket_matching_production_pin(self):
        pinned = hashlib.sha256(SAMPLE["r2_bucket"].encode("ascii")).hexdigest()
        with patch.dict(TOOL["validate_bindings"].__globals__, {"PRODUCTION_R2_BUCKET_SHA256": pinned}):
            with self.assertRaisesRegex(ValueError, "Invalid non-production bucket"):
                TOOL["validate_bindings"](SAMPLE)

    def test_prepare_never_writes_real_bindings_inside_the_git_tree_and_checks_integrity(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp) / "repo"
            root.mkdir()
            content = "\n".join(TOOL["TEMPLATES"].values())
            subprocess.run(["git", "init", "--quiet"], cwd=root, check=True)
            for source in TOOL["SOURCES"]:
                p = root / source
                p.parent.mkdir(parents=True, exist_ok=True)
                p.write_text(content)
            subprocess.run(["git", "add", "."], cwd=root, check=True)
            subprocess.run(["git", "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                            "commit", "--quiet", "--no-gpg-sign", "-m", "fixture"],
                           cwd=root, check=True)
            config = Path(tmp) / "local.json"
            config.write_text(json.dumps(SAMPLE))
            out = Path(tmp) / "private-copy"
            TOOL["prepare"](root, out, config)
            TOOL["require_private_beta_tree"](out)
            self.assertFalse((out / ".git").exists())
            for source in TOOL["SOURCES"]:
                self.assertEqual((root / source).read_text(), content)
                self.assertIn(SAMPLE["account_host"], (out / source).read_text())
            self.assertEqual(subprocess.check_output(["git", "status", "--porcelain"], cwd=root), b"")
            (out / TOOL["SOURCES"][0]).write_text(content)
            with self.assertRaises(ValueError):
                TOOL["require_private_beta_tree"](out)
            with self.assertRaises(ValueError):
                TOOL["prepare"](root, root / "unsafe-copy", config)


if __name__ == "__main__":
    unittest.main()
