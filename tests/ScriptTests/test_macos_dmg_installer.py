#!/usr/bin/env python3
"""Regression tests for the single-icon macOS installer DMG tooling."""
import importlib.util
import hashlib
import io
import json
import os
from contextlib import redirect_stdout
from pathlib import Path
import plistlib
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET
from unittest.mock import patch
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[2]


def load_module(name: str, relative_path: str):
    spec = importlib.util.spec_from_file_location(name, ROOT / relative_path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


BACKGROUND = load_module("dmg_background", "scripts/macos/make-dmg-background.py")
DSSTORE = load_module("dmg_dsstore", "scripts/macos/make-dmg-dsstore.py")
ACTIONS_BUILD = load_module("macos_actions_build", "scripts/macos/actions-build.py")
MERGE_MCP = load_module("merge_mcp_payload", "scripts/merge-mcp-payload.py")


def parse_dsstore(data: bytes) -> dict[tuple[str, bytes], tuple[bytes, object]]:
    magic_prefix, bud_magic, root_off, root_size, root_off2 = struct.unpack(">I4sIII", data[:20])
    assert magic_prefix == 1
    assert bud_magic == b"Bud1"
    assert root_off == root_off2

    buf = data[4:]
    num_blocks = struct.unpack(">I", buf[root_off : root_off + 4])[0]
    addrs = struct.unpack(f">{num_blocks}I", buf[root_off + 8 : root_off + 8 + 4 * num_blocks])

    toc_pos = root_off + 8 + 4 * 256
    num_toc = struct.unpack(">I", buf[toc_pos : toc_pos + 4])[0]
    toc_pos += 4
    tocs = {}
    for _ in range(num_toc):
        nlen = buf[toc_pos]
        toc_pos += 1
        tname = buf[toc_pos : toc_pos + nlen].decode("ascii")
        toc_pos += nlen
        blk_id = struct.unpack(">I", buf[toc_pos : toc_pos + 4])[0]
        toc_pos += 4
        tocs[tname] = blk_id

    dsdb_off = addrs[tocs["DSDB"]] & ~0x1F
    root_node, levels, nrecs, nnodes, _ = struct.unpack(">5I", buf[dsdb_off : dsdb_off + 20])
    assert levels == 0 and nnodes == 1

    node_off = addrs[root_node] & ~0x1F
    next_id, count = struct.unpack(">II", buf[node_off : node_off + 8])
    assert next_id == 0 and count == nrecs

    pos = node_off + 8
    entries: dict[tuple[str, bytes], tuple[bytes, object]] = {}
    for _ in range(count):
        nchars = struct.unpack(">I", buf[pos : pos + 4])[0]
        pos += 4
        name = buf[pos : pos + 2 * nchars].decode("utf-16-be")
        pos += 2 * nchars
        code, dtype = struct.unpack(">4s4s", buf[pos : pos + 8])
        pos += 8
        if dtype == b"long":
            value = struct.unpack(">I", buf[pos : pos + 4])[0]
            pos += 4
        elif dtype == b"type":
            value = buf[pos : pos + 4]
            pos += 4
        elif dtype == b"blob":
            blen = struct.unpack(">I", buf[pos : pos + 4])[0]
            pos += 4
            value = buf[pos : pos + blen]
            pos += blen
        else:
            raise AssertionError(f"Unexpected type {dtype!r}")
        entries[(name, code)] = (dtype, value)
    return entries


class MacOSDmgInstallerTests(unittest.TestCase):
    def test_actions_signing_selects_certificate_digest_when_names_are_duplicated(self):
        name = "Developer ID Application: Test Developer (ABCDEFGHIJ)"
        first, second = "A" * 40, "B" * 40
        listing = f'  1) {first} "{name}"\n  2) {second} "{name}"\n'
        with patch.object(ACTIONS_BUILD.sys, "stdin", io.StringIO(listing)):
            with self.assertRaisesRegex(ValueError, "Select one"):
                ACTIONS_BUILD.select_identity("")
        with patch.object(ACTIONS_BUILD.sys, "stdin", io.StringIO(listing)), redirect_stdout(io.StringIO()) as output:
            ACTIONS_BUILD.select_identity(second)
        self.assertEqual(output.getvalue().strip(), f"{second} {name}")

    def test_actions_bundle_check_accepts_flat_and_contents_widget_layouts(self):
        with tempfile.TemporaryDirectory() as tmp:
            installer = Path(tmp) / " .app"
            app = installer / "Contents/Helpers/Libzora.app"
            widget = app / "Contents/PlugIns/LibzoraWidgets.appex"
            for bundle, identifier, executable in (
                (installer, "io.github.kingstacker.libzora.installer", "LibzoraInstaller"),
                (app, "io.github.kingstacker.libzora", "Libzora"),
                (widget, "io.github.kingstacker.libzora.widgets", "LibzoraWidgets"),
            ):
                contents = bundle if bundle == widget else bundle / "Contents"
                contents.mkdir(parents=True)
                (contents / "Info.plist").write_bytes(plistlib.dumps({
                    "CFBundleIdentifier": identifier,
                    "CFBundleExecutable": executable,
                    "CFBundleShortVersionString": "1.1.8",
                }))
            with patch.object(ACTIONS_BUILD.subprocess, "check_output", side_effect=[
                "arm64", "arm64", "arm64 x86_64",
                "arm64", "arm64", "arm64 x86_64",
            ]) as lipo:
                ACTIONS_BUILD.check_bundles(installer, "1.1.8-dev.1", "arm64")
                self.assertEqual(lipo.call_args.args[0][-1], widget.resolve() / "LibzoraWidgets")
                (widget / "Contents").mkdir()
                (widget / "Info.plist").rename(widget / "Contents/Info.plist")
                ACTIONS_BUILD.check_bundles(installer, "1.1.8-dev.1", "arm64")
                self.assertEqual(lipo.call_args.args[0][-1], widget.resolve() / "Contents/MacOS/LibzoraWidgets")

    def test_actions_artifact_rejects_mismatched_digest_and_unexpected_files(self):
        with tempfile.TemporaryDirectory() as tmp:
            archive = Path(tmp) / "artifact.zip"
            disk = Path(tmp) / "Libzora-1.1.8-dev.2-osx-arm64.dmg"
            with ZipFile(archive, "w") as files:
                files.writestr(disk.name, b"expected dmg")
            digest = "sha256:" + hashlib.sha256(archive.read_bytes()).hexdigest()
            with self.assertRaisesRegex(ValueError, "digest"):
                ACTIONS_BUILD.extract_disk(archive, "sha256:" + "0" * 64, disk)
            self.assertFalse(disk.exists())
            ACTIONS_BUILD.extract_disk(archive, digest, disk)
            self.assertEqual(disk.read_bytes(), b"expected dmg")

            with ZipFile(archive, "a") as files:
                files.writestr("../unexpected", b"unexpected")
            digest = "sha256:" + hashlib.sha256(archive.read_bytes()).hexdigest()
            with self.assertRaisesRegex(ValueError, "single"):
                ACTIONS_BUILD.extract_disk(archive, digest, disk)

    def test_actions_signing_rejects_runs_from_forks_or_other_commits(self):
        with tempfile.TemporaryDirectory() as tmp:
            run_path = Path(tmp) / "run.json"
            run = {
                "event": "workflow_dispatch",
                "status": "completed",
                "conclusion": "success",
                "path": ".github/workflows/dev-build.yml",
                "head_sha": "1" * 40,
                "head_repository": {"full_name": "other/Libzora"},
            }
            run_path.write_text(json.dumps(run))
            with self.assertRaisesRegex(ValueError, "requested repository"):
                ACTIONS_BUILD.select_run(run_path, None, "kingstacker/Libzora", "")

            run["head_repository"]["full_name"] = "kingstacker/Libzora"
            run_path.write_text(json.dumps(run))
            with self.assertRaisesRegex(ValueError, "expected"):
                ACTIONS_BUILD.select_run(run_path, None, "kingstacker/Libzora", "2" * 40)

    def test_background_dimensions_and_single_center_geometry(self):
        self.assertEqual(BACKGROUND.WIDTH, 520)
        self.assertEqual(BACKGROUND.HEIGHT, 360)
        self.assertEqual((BACKGROUND.ICON_CENTER_X, BACKGROUND.ICON_CENTER_Y), (260.0, 154.0))

    def test_dsstore_encodes_centered_single_icon_and_background_alias(self):
        with tempfile.TemporaryDirectory() as tmp:
            vol = Path(tmp) / "Libzora"
            (vol / ".background").mkdir(parents=True)
            (vol / ".background" / "background.png").write_bytes(b"\x89PNG\r\n\x1a\n")
            (vol / " .app").mkdir()

            raw = DSSTORE.create_dmg_dsstore(vol)
            parsed = parse_dsstore(raw)

            self.assertEqual(parsed[(".", b"vSrn")], (b"long", 1))
            self.assertEqual(parsed[(".", b"vstl")], (b"type", b"icnv"))

            bwsp = plistlib.loads(parsed[(".", b"bwsp")][1])
            self.assertFalse(bwsp["ShowToolbar"])
            self.assertFalse(bwsp["ShowSidebar"])
            self.assertFalse(bwsp["ShowStatusBar"])
            self.assertEqual(bwsp["WindowBounds"], "{{100, 100}, {520, 388}}")

            icvp = plistlib.loads(parsed[(".", b"icvp")][1])
            self.assertEqual(icvp["iconSize"], 128.0)
            self.assertEqual(icvp["backgroundType"], 2)
            self.assertIn(b"background.png", icvp["backgroundImageAlias"])

            iloc_x, iloc_y = struct.unpack(">II", parsed[(" .app", b"Iloc")][1][:8])
            self.assertEqual((iloc_x, iloc_y), (260, 154))

    @unittest.skipUnless(sys.platform == "darwin", "macOS toolchain required")
    def test_native_installer_compiles_signs_and_installs_embedded_app(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            # 1. Build a minimal signed embedded Libzora.app
            embedded_app = root / "src" / "Libzora.app"
            (embedded_app / "Contents" / "MacOS").mkdir(parents=True)
            main_c = root / "app.c"
            main_c.write_text('''#include <stdio.h>
#include <stdlib.h>
#include <string.h>
int main(int argc, char **argv) {
    if (argc != 2 || strcmp(argv[1], "--install-bundled-converter") != 0) return 2;
    const char *path = getenv("LIBZORA_INSTALLER_PROBE");
    if (!path) return 3;
    FILE *file = fopen(path, "w");
    if (!file) return 4;
    fputs("converter prepared during install", file);
    fclose(file);
    return 0;
}
''', encoding="utf-8")
            subprocess.run(
                ["clang", str(main_c), "-o", str(embedded_app / "Contents" / "MacOS" / "Libzora")],
                check=True,
            )
            with (embedded_app / "Contents" / "Info.plist").open("wb") as fp:
                plistlib.dump(
                    {
                        "CFBundleIdentifier": "io.github.kingstacker.libzora",
                        "CFBundleExecutable": "Libzora",
                        "CFBundleName": "Libzora",
                        "CFBundlePackageType": "APPL",
                        "CFBundleShortVersionString": "1.2.3",
                        "CFBundleVersion": "1.2.3",
                    },
                    fp,
                )
            subprocess.run(["codesign", "--force", "--sign", "-", str(embedded_app / "Contents" / "MacOS" / "Libzora")], check=True, capture_output=True)
            subprocess.run(["codesign", "--force", "--sign", "-", str(embedded_app)], check=True, capture_output=True)

            # 2. Build Install Libzora.app with LibzoraInstaller.swift
            installer_app = root / "Install Libzora.app"
            (installer_app / "Contents" / "MacOS").mkdir(parents=True)
            (installer_app / "Contents" / "Helpers").mkdir(parents=True)
            sdk = subprocess.check_output(["xcrun", "--sdk", "macosx", "--show-sdk-path"], text=True).strip()
            arch = subprocess.check_output(["uname", "-m"], text=True).strip()
            if arch == "arm64":
                target = "arm64-apple-macos12.0"
            else:
                target = "x86_64-apple-macos12.0"
            subprocess.run(
                [
                    "xcrun", "--sdk", "macosx", "swiftc",
                    "-sdk", sdk, "-target", target, "-swift-version", "5",
                    "-module-cache-path", str(root / "mc"),
                    "-framework", "AppKit", "-framework", "Foundation",
                    str(ROOT / "scripts/macos/LibzoraInstaller.swift"),
                    "-o", str(installer_app / "Contents" / "MacOS" / "LibzoraInstaller"),
                ],
                check=True,
            )
            with (installer_app / "Contents" / "Info.plist").open("wb") as fp:
                plistlib.dump(
                    {
                        "CFBundleIdentifier": "io.github.kingstacker.libzora.installer",
                        "CFBundleExecutable": "LibzoraInstaller",
                        "CFBundleName": "Install Libzora",
                        "CFBundlePackageType": "APPL",
                        "CFBundleShortVersionString": "1.2.3",
                        "CFBundleVersion": "1.2.3",
                    },
                    fp,
                )
            subprocess.run(["ditto", str(embedded_app), str(installer_app / "Contents" / "Helpers" / "Libzora.app")], check=True)
            ent = str(ROOT / "scripts/macos/LibzoraInstaller.entitlements")
            subprocess.run(["codesign", "--force", "--entitlements", ent, "--sign", "-", str(installer_app / "Contents" / "MacOS" / "LibzoraInstaller")], check=True, capture_output=True)
            subprocess.run(["codesign", "--force", "--entitlements", ent, "--sign", "-", str(installer_app)], check=True, capture_output=True)

            subprocess.run(["codesign", "--verify", "--deep", "--strict", str(installer_app)], check=True, capture_output=True)
            subprocess.run(["codesign", "--verify", "--deep", "--strict", str(installer_app / "Contents" / "Helpers" / "Libzora.app")], check=True, capture_output=True)

            # 3. Install over an existing app directory and verify result
            dest_apps = root / "Applications"
            dest_app = dest_apps / "Libzora.app"
            (dest_app / "Contents").mkdir(parents=True)
            (dest_app / "Contents" / "stale-marker.txt").write_text("old", encoding="utf-8")

            probe = root / "converter-install-probe.txt"
            subprocess.run(
                [
                    str(installer_app / "Contents" / "MacOS" / "LibzoraInstaller"),
                    "--install-to", str(dest_app),
                    "--no-launch", "--no-eject",
                ],
                check=True,
                env={**os.environ, "LIBZORA_INSTALLER_PROBE": str(probe)},
            )
            self.assertEqual(probe.read_text(), "converter prepared during install")
            self.assertFalse((dest_app / "Contents" / "stale-marker.txt").exists())
            self.assertFalse((dest_apps / "Libzora.app.libzora-old").exists())
            self.assertTrue((dest_app / "Contents" / "MacOS" / "Libzora").is_file())
            subprocess.run(["codesign", "--verify", "--deep", "--strict", str(dest_app)], check=True, capture_output=True)

    def test_merge_mcp_payload_deduplicates_shared_files_and_keeps_compat_symlink(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            app_payload = root / "app"
            mcp_publish = root / "mcp-publish"
            (app_payload / "Assets" / "Fonts").mkdir(parents=True)
            (mcp_publish / "Assets" / "Fonts").mkdir(parents=True)
            (mcp_publish / "ThirdParty").mkdir(parents=True)

            (app_payload / "Libzora").write_bytes(b"desktop-host")
            (app_payload / "System.Private.CoreLib.dll").write_bytes(b"shared-corelib")
            (app_payload / "Assets" / "Fonts" / "KingHwaOldSong-v3.0.ttf").write_bytes(b"font-bytes")
            (app_payload / "Microsoft.ML.OnnxRuntime.dll").write_bytes(b"ort-1.27.1")
            (app_payload / "libonnxruntime.dylib").write_bytes(b"dylib-1.27.1")

            (mcp_publish / "System.Private.CoreLib.dll").write_bytes(b"shared-corelib")
            (mcp_publish / "Assets" / "Fonts" / "KingHwaOldSong-v3.0.ttf").write_bytes(b"font-bytes")
            (mcp_publish / "Microsoft.ML.OnnxRuntime.dll").write_bytes(b"ort-1.23.2")
            (mcp_publish / "libonnxruntime.dylib").write_bytes(b"dylib-1.23.2")
            (mcp_publish / "Libzora.McpServer").write_bytes(b"mcp-host")
            (mcp_publish / "Libzora.McpServer.dll").write_bytes(b"mcp-managed")
            (mcp_publish / "Microsoft.AspNetCore.Http.dll").write_bytes(b"aspnetcore-http")
            (mcp_publish / "ThirdParty" / "notice.txt").write_text("notice", encoding="utf-8")
            (mcp_publish / "LICENSE").write_text("license", encoding="utf-8")

            stats = MERGE_MCP.merge_mcp_payload(app_payload, mcp_publish)
            self.assertEqual(stats["added_files"], 3)
            self.assertEqual(stats["deduplicated_files"], 4)
            self.assertEqual((app_payload / "Microsoft.ML.OnnxRuntime.dll").read_bytes(), b"ort-1.27.1")
            self.assertEqual((app_payload / "libonnxruntime.dylib").read_bytes(), b"dylib-1.27.1")
            self.assertEqual((app_payload / "Libzora.McpServer").read_bytes(), b"mcp-host")
            self.assertEqual((app_payload / "Libzora.McpServer.dll").read_bytes(), b"mcp-managed")
            self.assertEqual((app_payload / "Microsoft.AspNetCore.Http.dll").read_bytes(), b"aspnetcore-http")
            self.assertFalse((app_payload / "ThirdParty").exists())
            self.assertFalse((app_payload / "LICENSE").exists())

            compat_link = app_payload / "mcp" / "Libzora.McpServer"
            self.assertTrue(compat_link.is_symlink())
            self.assertEqual(os.readlink(compat_link), "../Libzora.McpServer")
            self.assertEqual(compat_link.resolve(), (app_payload / "Libzora.McpServer").resolve())

    def test_merge_mcp_payload_rejects_unexpected_conflicting_file(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            app_payload = root / "app"
            mcp_publish = root / "mcp-publish"
            app_payload.mkdir()
            mcp_publish.mkdir()
            (app_payload / "Libzora.Infrastructure.dll").write_bytes(b"app-infra")
            (mcp_publish / "Libzora.McpServer").write_bytes(b"mcp-host")
            (mcp_publish / "Libzora.Infrastructure.dll").write_bytes(b"mcp-infra")
            with self.assertRaisesRegex(ValueError, "Conflicting file"):
                MERGE_MCP.merge_mcp_payload(app_payload, mcp_publish)

    def test_merge_mcp_payload_rejects_incompatible_deps_versions(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            app_payload = root / "app"
            mcp_publish = root / "mcp-publish"
            app_payload.mkdir()
            mcp_publish.mkdir()
            (mcp_publish / "Libzora.McpServer").write_bytes(b"mcp-host")
            (app_payload / "Libzora.deps.json").write_text(
                json.dumps({"targets": {".NETCoreApp,Version=v10.0": {"Microsoft.ML.OnnxRuntime/1.27.1": {}, "Shared.Pkg/1.0.0": {}}}}),
                encoding="utf-8",
            )
            (mcp_publish / "Libzora.McpServer.deps.json").write_text(
                json.dumps({"targets": {".NETCoreApp,Version=v10.0": {"Microsoft.ML.OnnxRuntime/1.23.2": {}, "Shared.Pkg/2.0.0": {}}}}),
                encoding="utf-8",
            )
            with self.assertRaisesRegex(ValueError, "Shared\\.Pkg"):
                MERGE_MCP.merge_mcp_payload(app_payload, mcp_publish)

    def test_merge_mcp_payload_rejects_pkcs_runtime_pack_bytes_at_same_version(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            app_payload, mcp_publish = root / "app", root / "mcp"
            app_payload.mkdir()
            mcp_publish.mkdir()
            (mcp_publish / "Libzora.McpServer").write_bytes(b"mcp-host")
            (app_payload / "System.Security.Cryptography.Pkcs.dll").write_bytes(b"nuget-il")
            (mcp_publish / "System.Security.Cryptography.Pkcs.dll").write_bytes(b"runtime-pack-r2r")
            target = ".NETCoreApp,Version=v10.0/linux-x64"
            (app_payload / "Libzora.deps.json").write_text(json.dumps({"targets": {target: {
                "System.Security.Cryptography.Pkcs/10.0.16": {"runtime": {
                    "lib/net10.0/System.Security.Cryptography.Pkcs.dll": {"assemblyVersion": "10.0.0.0"}}}}}}))
            (mcp_publish / "Libzora.McpServer.deps.json").write_text(json.dumps({"targets": {target: {
                "runtimepack.Microsoft.AspNetCore.App.Runtime.linux-x64/10.0.16": {"runtime": {
                    "System.Security.Cryptography.Pkcs.dll": {"assemblyVersion": "10.0.0.0"}}}}}}))
            self.assertNotIn("System.Security.Cryptography.Pkcs.dll", MERGE_MCP.ALLOWED_APP_PRECEDENCE_FILES)
            self.assertNotIn("System.Security.Cryptography.Pkcs", MERGE_MCP.ALLOWED_VERSION_DIFFERENCE_PACKAGES)
            with self.assertRaisesRegex(ValueError, "Conflicting file.*System.Security.Cryptography.Pkcs.dll"):
                MERGE_MCP.merge_mcp_payload(app_payload, mcp_publish)
            self.assertEqual((app_payload / "System.Security.Cryptography.Pkcs.dll").read_bytes(), b"nuget-il")

    def test_merge_mcp_payload_deduplicates_aligned_pkcs_package(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            app_payload, mcp_publish = root / "app", root / "mcp"
            app_payload.mkdir()
            mcp_publish.mkdir()
            (mcp_publish / "Libzora.McpServer").write_bytes(b"mcp-host")
            deps = json.dumps({"targets": {".NETCoreApp,Version=v10.0/linux-x64": {
                "System.Security.Cryptography.Pkcs/10.0.16": {}}}})
            for directory, name in ((app_payload, "Libzora.deps.json"),
                                    (mcp_publish, "Libzora.McpServer.deps.json")):
                (directory / name).write_text(deps)
                (directory / "System.Security.Cryptography.Pkcs.dll").write_bytes(b"shared-patched-pkcs")
            stats = MERGE_MCP.merge_mcp_payload(app_payload, mcp_publish)
            self.assertEqual(stats["deduplicated_files"], 1)
            self.assertEqual((app_payload / "System.Security.Cryptography.Pkcs.dll").read_bytes(), b"shared-patched-pkcs")
            self.assertEqual((app_payload / "mcp/Libzora.McpServer").resolve(), (app_payload / "Libzora.McpServer").resolve())

    def test_merge_mcp_payload_project_prefers_the_shared_pinned_pkcs_package(self):
        mcp = ET.parse(ROOT / "src/Libzora.McpServer/Libzora.McpServer.csproj").getroot()
        infrastructure = ET.parse(ROOT / "src/Libzora.Infrastructure/Libzora.Infrastructure.csproj").getroot()
        package = "System.Security.Cryptography.Pkcs"
        mcp_pin = mcp.find(f".//PackageReference[@Include='{package}']")
        infrastructure_pin = infrastructure.find(f".//PackageReference[@Include='{package}']")
        self.assertIsNotNone(mcp_pin)
        self.assertIsNotNone(infrastructure_pin)
        self.assertEqual(mcp_pin.get("Version"), "10.0.16")
        self.assertEqual(mcp_pin.get("Version"), infrastructure_pin.get("Version"))
        preference = mcp.find(".//Target[@Name='PreferSharedPkcsPackage']")
        self.assertIsNotNone(preference)
        self.assertEqual(preference.get("AfterTargets"), "ResolveTargetingPackAssets")
        self.assertEqual(preference.get("Condition"), "'$(SelfContained)' == 'true'")
        self.assertEqual(preference.findtext("./PropertyGroup/PackageConflictPreferredPackages"),
                         package + ";$(PackageConflictPreferredPackages)")

    def test_font_resources_are_not_duplicated_in_app_and_mobile_assemblies(self):
        app_csproj = (ROOT / "src/Libzora.App/Libzora.App.csproj").read_text(encoding="utf-8")
        self.assertNotIn('<AvaloniaResource Include="Assets\\Fonts\\*" />', app_csproj)
        mobile_csproj = (ROOT / "src/Libzora.Mobile/Libzora.Mobile.csproj").read_text(encoding="utf-8")
        self.assertNotIn("KingHwaOldSong-v3.0.ttf", mobile_csproj)
        android_csproj = (ROOT / "src/Libzora.Mobile.Android/Libzora.Mobile.Android.csproj").read_text(encoding="utf-8")
        self.assertIn("KingHwaOldSong-v3.0.ttf", android_csproj)

    def test_macos_scripts_notarize_dmg_once_and_parallelize_local_signing(self):
        scripts = [
            ROOT / "scripts/macos/distribution.sh",
            ROOT / "scripts/build-macos-release.sh",
            ROOT / "scripts/sign-macos-build.sh",
            ROOT / "scripts/build-linux-release.sh",
        ]
        subprocess.run(["bash", "-n", *(str(s) for s in scripts)], check=True)
        linux_script = (ROOT / "scripts/build-linux-release.sh").read_text(encoding="utf-8")
        self.assertIn('scripts/merge-mcp-payload.py', linux_script)

        build_script = (ROOT / "scripts/build-macos-release.sh").read_text(encoding="utf-8")
        self.assertNotIn('notarize_macos_artifact "$app_root"', build_script)
        self.assertNotIn('notarize_macos_artifact "$installer_root"', build_script)
        self.assertIn('sign_and_notarize_macos_dmg "$dmg_path"', build_script)

        sign_script = (ROOT / "scripts/sign-macos-build.sh").read_text(encoding="utf-8")
        self.assertIn("submit_macos_notarization", sign_script)
        self.assertIn("wait_and_staple_macos_notarization", sign_script)
        self.assertNotIn('notarize_macos_artifact "$app_root"', sign_script)
        self.assertNotIn('notarize_macos_artifact "$installer_root"', sign_script)

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            bin_dir = root / "bin"
            work_root = root / "work"
            results_dir = root / "results"
            bin_dir.mkdir()
            work_root.mkdir()
            dmg_path = root / "Libzora-test.dmg"
            dmg_path.write_bytes(b"fake-dmg")
            xcrun_log = root / "xcrun.log"

            xcrun_mock = bin_dir / "xcrun"
            xcrun_mock.write_text(
                f"""#!{sys.executable}
import json, os, sys
from pathlib import Path

args = sys.argv[1:]
with open(os.environ["MOCK_XCRUN_LOG"], "a", encoding="utf-8") as fp:
    fp.write(json.dumps(args) + "\\n")

if args[:2] == ["notarytool", "submit"]:
    print(json.dumps({{"id": "sub-1234", "status": "In Progress"}}))
elif args[:2] == ["notarytool", "wait"]:
    print(json.dumps({{"id": "sub-1234", "status": "Accepted"}}))
elif args[:2] in (["stapler", "staple"], ["stapler", "validate"]):
    pass
else:
    sys.exit(f"Unexpected xcrun call: {{args}}")
""",
                encoding="utf-8",
            )
            xcrun_mock.chmod(0o755)

            bash_cmd = """
set -euo pipefail
work_root="$1"
dmg_path="$2"
source "$3"
notary_key_path=""
notary_profile="libzora-notary"
submit_macos_notarization "$dmg_path" "$work_root/sub.id"
IFS= read -r sub_id < "$work_root/sub.id"
wait_and_staple_macos_notarization "$dmg_path" "$sub_id"
"""
            env = {
                **os.environ,
                "PATH": f"{bin_dir}:{os.environ['PATH']}",
                "MOCK_XCRUN_LOG": str(xcrun_log),
                "APPLE_NOTARY_RESULTS_DIR": str(results_dir),
            }
            subprocess.run(
                ["bash", "-c", bash_cmd, "--", str(work_root), str(dmg_path), str(ROOT / "scripts/macos/distribution.sh")],
                env=env,
                check=True,
                capture_output=True,
                text=True,
            )

            recorded = [json.loads(line) for line in xcrun_log.read_text(encoding="utf-8").splitlines()]
            self.assertEqual(
                recorded,
                [
                    ["notarytool", "submit", str(dmg_path), "--keychain-profile", "libzora-notary", "--output-format", "json"],
                    ["notarytool", "wait", "sub-1234", "--keychain-profile", "libzora-notary", "--output-format", "json"],
                    ["stapler", "staple", str(dmg_path)],
                    ["stapler", "validate", str(dmg_path)],
                ],
            )
            result_json = json.loads((results_dir / "sub-1234.json").read_text(encoding="utf-8"))
            self.assertEqual(result_json, {"id": "sub-1234", "status": "Accepted"})


if __name__ == "__main__":
    unittest.main()
