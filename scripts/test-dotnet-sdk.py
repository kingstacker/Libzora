#!/usr/bin/env python3
"""Offline regressions for the exact SDK/workload lock and CI initialization."""

import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
PIN = json.loads((ROOT / "global.json").read_text())["sdk"]


class DotnetSdkTests(unittest.TestCase):
    def check_guard(self, sdk, workload, *, include_workload=True):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            pin = dict(PIN)
            if not include_workload:
                pin.pop("workloadVersion")
            (root / "global.json").write_text(json.dumps({"sdk": pin}, indent=2))
            dotnet = root / "dotnet"
            dotnet.write_text(
                '#!/bin/sh\n'
                'if [ "$1" = "--version" ]; then\n'
                '  printf "%s\\n" "$TEST_SDK"\n'
                'elif [ "$1" = "workload" ] && [ "$2" = "--version" ]; then\n'
                '  printf "%s\\n" "$TEST_WORKLOAD"\n'
                'else\n  exit 99\nfi\n')
            dotnet.chmod(0o755)
            return subprocess.run(
                ["bash", "-c", 'source "$1"; require_repo_dotnet_sdk "$2"',
                 "sdk-test", str(ROOT / "scripts/dotnet-sdk.sh"), str(root)],
                env={**os.environ, "PATH": str(root) + os.pathsep + os.environ["PATH"],
                     "TEST_SDK": sdk, "TEST_WORKLOAD": workload},
                capture_output=True, text=True, check=False)

    def test_exact_sdk_and_workload_pass(self):
        self.assertEqual(self.check_guard(PIN["version"], PIN["workloadVersion"]).returncode, 0)

    def test_old_or_future_sdk_is_rejected(self):
        for sdk in ("10.0.400", "10.0.406"):
            with self.subTest(sdk=sdk):
                result = self.check_guard(sdk, PIN["workloadVersion"])
                self.assertEqual(result.returncode, 2)
                self.assertIn("from global.json", result.stderr)

    def test_old_or_future_workload_is_rejected(self):
        for workload in ("10.0.403", "10.0.406"):
            with self.subTest(workload=workload):
                result = self.check_guard(PIN["version"], workload)
                self.assertEqual(result.returncode, 2)
                self.assertIn("dotnet workload restore Libzora.sln", result.stderr)

    def test_uninstalled_workload_is_rejected(self):
        result = self.check_guard(PIN["version"], PIN["workloadVersion"] + " (not installed)")
        self.assertEqual(result.returncode, 2)
        self.assertIn("dotnet workload restore Libzora.sln", result.stderr)

    def test_missing_workload_pin_is_rejected(self):
        result = self.check_guard(PIN["version"], PIN["workloadVersion"], include_workload=False)
        self.assertEqual(result.returncode, 2)
        self.assertIn("Could not read .NET workload version", result.stderr)

    def test_reproducible_sdk_selection(self):
        self.assertEqual(PIN["rollForward"], "disable")
        self.assertIs(PIN["allowPrerelease"], False)
        self.assertEqual(PIN["version"], PIN["workloadVersion"])

    def test_each_ci_sdk_setup_initializes_desktop_manifests(self):
        for path in sorted((ROOT / ".github/workflows").glob("*.yml")):
            text = path.read_text()
            setup_count = text.count("uses: actions/setup-dotnet@")
            with self.subTest(workflow=path.name):
                self.assertEqual(text.count("global-json-file: global.json"), setup_count)
                self.assertEqual(text.count("run: dotnet workload restore Libzora.sln"), setup_count)
                self.assertNotIn("dotnet workload restore Libzora.Mobile.sln", text)
                for job_section in text.split("uses: actions/setup-dotnet@")[1:]:
                    self.assertLess(job_section.index("Cache NuGet packages"),
                                    job_section.index("run: dotnet workload restore Libzora.sln"))


if __name__ == "__main__":
    unittest.main()
