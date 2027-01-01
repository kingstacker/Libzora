"""Exercise the desktop release split using offline inputs and a mock macOS signer."""
import argparse
import hashlib
import importlib.util
import io
import json
from contextlib import ExitStack, redirect_stdout
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile


SCRIPTS = Path(__file__).resolve().parents[2] / "scripts"


def load(script):
    spec = importlib.util.spec_from_file_location(script, SCRIPTS / f"{script}.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


SPLIT = load("split-calibre-components")
MERGE = load("merge-calibre-bundles")
BUNDLE = SPLIT.BUNDLE


class SplitCalibreComponents(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.output = self.root / "release"
        self.components = self.output / "components"
        self.symbols = self.root / "symbols"
        self.cache = self.root / "cache"
        pins = {}
        for name in BUNDLE.read_lock():
            data = name.encode()
            sha = hashlib.sha256(data).hexdigest()
            pins[name] = {"size": len(data), "sha256": sha}
            (self.cache / sha).mkdir(parents=True)
            (self.cache / sha / name).write_bytes(data)
        stack = ExitStack()
        self.addCleanup(stack.close)
        stack.enter_context(patch.object(BUNDLE, "read_lock", return_value=pins))
        stack.enter_context(patch.object(BUNDLE, "download", side_effect=AssertionError("unexpected download")))
        stack.enter_context(patch.object(BUNDLE, "verify_linux"))
        stack.enter_context(patch.object(BUNDLE.BUILDER, "build_macos", side_effect=self.sign))
        stack.enter_context(patch.object(SPLIT, "SYMBOLS", self.symbols))
        stack.enter_context(redirect_stdout(io.StringIO()))

    @staticmethod
    def sign(source, arch, version, output, *args, **kwargs):
        signed = output / f"calibre-converter-{version}-osx-{arch}.tar.xz"
        signed.write_bytes(b"signed:" + source.read_bytes())
        return {"output_path": str(signed)}

    def prepare(self, rid):
        bundle = self.root / rid / "bundle"
        payload = self.root / rid / "payload"
        resources = payload / "Contents/Resources" if rid.startswith("osx-") else payload
        resources.mkdir(parents=True)
        for arch in (("osx-x64", "osx-arm64") if rid == "osx-universal" else (rid,)):
            stage = bundle.parent / arch if arch.startswith("osx-") else bundle
            BUNDLE.build_payload(argparse.Namespace(rid=arch, output=stage, cache=self.cache,
                                                    input=None, source=None, kfx_input=None))
            if stage != bundle:
                MERGE.merge(stage, bundle)
        manifest = json.loads((bundle / "manifest.json").read_bytes())
        for item in manifest["files"]:
            item["url"] = "/dl/calibre/" + item["name"]
        (bundle / "manifest.json").write_text(json.dumps(manifest))
        return bundle, payload, resources / "CalibreConverter", manifest

    def test_all_rids_keep_exact_entries_and_publish_matching_source(self):
        for rid in ("win-x64", "linux-x64", "linux-arm64", "osx-x64", "osx-arm64", "osx-universal"):
            with self.subTest(rid=rid):
                bundle, payload, local, manifest = self.prepare(rid)
                version = "1.1.10-dev.1" if rid.startswith("osx-") else "1.1.10"
                SPLIT.split(bundle, payload, self.output, rid, version)
                manifest["releaseTag"] = "v" + version
                self.assertEqual(json.loads((local / "manifest.json").read_bytes()), manifest)
                self.assertEqual({p.name for p in local.iterdir()}, {"manifest.json", BUNDLE.PLUGIN, "LICENSE"})
                self.assertEqual((local / "LICENSE").read_bytes(), SPLIT.LICENSE.read_bytes())
                self.assertEqual((local / BUNDLE.PLUGIN).read_bytes(), (bundle / BUNDLE.PLUGIN).read_bytes())
                for arch in (("osx-x64", "osx-arm64") if rid == "osx-universal" else (rid,)):
                    extension = "zip" if arch == "win-x64" else "tar.xz"
                    name = f"calibre-converter-9.21.0-{arch}.{extension}"
                    self.assertEqual((self.components / name).read_bytes(), (bundle / name).read_bytes())
                    with ZipFile(self.components / f"calibre-source-9.21.0-{arch}.zip") as archive:
                        entries = [i for i in manifest["files"] if i["name"] in (name, BUNDLE.PLUGIN)]
                        self.assertEqual(json.loads(archive.read("manifest.json")), {**manifest, "files": entries})
                        self.assertEqual(archive.read(BUNDLE.PLUGIN), (local / BUNDLE.PLUGIN).read_bytes())
                        self.assertEqual(archive.read("LICENSE"), SPLIT.LICENSE.read_bytes())
                        for path in (bundle / "CorrespondingSource").iterdir():
                            self.assertEqual(archive.read(f"CorrespondingSource/{path.name}"), path.read_bytes())
                        self.assertNotIn(name, archive.namelist())
                        if arch.startswith("osx-"):
                            self.assertIn("CorrespondingSource/macos/CalibreConverter.entitlements", archive.namelist())
        self.assertEqual(len(list(self.components.iterdir())), 10)

    def test_release_gate_accepts_exact_output_of_all_five_builds(self):
        gate = load("release-preflight")
        (self.root / "calibre-bundles.lock.json").write_text(json.dumps({
            "version": BUNDLE.VERSION, "files": BUNDLE.read_lock()}))
        for rid in BUNDLE.RID_INPUTS:
            bundle, payload, _, _ = self.prepare(rid)
            SPLIT.split(bundle, payload, self.output, rid, "1.1.10")
        with patch.object(gate, "HERE", self.root):
            sums = gate.component_checksums("1.1.10", self.components)
            self.assertEqual(len(sums.splitlines()), 10)
            for row in sums.splitlines():
                digest, filename = row.split("  ")
                self.assertEqual(digest, hashlib.sha256((self.components / filename).read_bytes()).hexdigest())

    def test_packaged_manifest_must_match_the_same_build_and_release(self):
        for rid in BUNDLE.RID_INPUTS:
            with self.subTest(rid=rid):
                bundle, payload, local, _ = self.prepare(rid)
                SPLIT.split(bundle, payload, self.output, rid, "1.1.10")
                path = local / "manifest.json"
                SPLIT.verify_packaged_manifest(path, self.output, rid, "1.1.10")
                if rid == "win-x64":
                    portable = self.root / "portable.zip"
                    with ZipFile(portable, "w") as archive:
                        archive.writestr(r"CalibreConverter\manifest.json", path.read_bytes())
                    SPLIT.verify_packaged_manifest(portable, self.output, rid, "1.1.10")
                with self.assertRaisesRegex(ValueError, "release component"):
                    SPLIT.verify_packaged_manifest(path, self.output, rid, "1.1.11")
                original = path.read_bytes()
                manifest = json.loads(original)
                converter, = [entry for entry in manifest["files"] if entry["name"] != BUNDLE.PLUGIN]
                converter["sha256"] = "0" * 64
                path.write_bytes(SPLIT.manifest_bytes(manifest))
                with self.assertRaisesRegex(ValueError, "corresponding source"):
                    SPLIT.verify_packaged_manifest(path, self.output, rid, "1.1.10")
                path.write_bytes(original)
                component = self.components / converter["name"]
                component.write_bytes(b"x" * component.stat().st_size)
                with self.assertRaisesRegex(ValueError, "release component"):
                    SPLIT.verify_packaged_manifest(path, self.output, rid, "1.1.10")

    def test_symbol_collection_preserves_dependencies_links_and_user_files(self):
        bundle, payload, _, _ = self.prepare("osx-universal")
        diagnostics = ["Contents/MacOS/arm64/Libzora.pdb", "Contents/MacOS/x86_64/Libzora.pdb",
                       "Contents/PlugIns/Widget.dSYM/Contents/Resources/DWARF/Widget", "native.so.debug", "lib.dbg"]
        keep = ["Libzora.dll", "Libzora.McpServer", "libmscordbi.so", "createdump", "data/book.pdb",
                "backups/library.pdb", "plugins/custom/tool.pdb", "regions/intl/data/book.pdb", "Assets/font.pdb"]
        for relative in diagnostics + keep:
            path = payload / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(relative)
        (payload / "mcp").mkdir()
        (payload / "mcp/Libzora.McpServer").symlink_to("../Libzora.McpServer")
        SPLIT.split(bundle, payload, self.output, "osx-universal", "1.1.10-dev.1")
        destination, = self.symbols.iterdir()
        for relative in diagnostics:
            self.assertFalse((payload / relative).exists())
            self.assertEqual((destination / relative).read_text(), relative)
        for relative in keep:
            self.assertEqual((payload / relative).read_text(), relative)
        self.assertTrue((payload / "mcp/Libzora.McpServer").is_symlink())

    def test_bad_bundle_cannot_publish_components_or_modify_payload(self):
        rid = "linux-arm64"
        bundle, payload, local, manifest = self.prepare(rid)
        for relative in (manifest["files"][0]["name"], BUNDLE.PLUGIN, f"CorrespondingSource/{BUNDLE.SOURCE}",
                         "CorrespondingSource/calibre-bundles.lock.json", "CorrespondingSource/README.txt"):
            with self.subTest(relative=relative):
                path = bundle / relative
                original = path.read_bytes()
                path.write_bytes(b"x" * len(original) if path.name != "README.txt" else b"")
                with self.assertRaises(ValueError):
                    SPLIT.split(bundle, payload, self.output, rid, "1.1.10")
                path.write_bytes(original)
                self.assertFalse(local.exists())
                self.assertFalse(list(self.components.glob("*")))
        with self.assertRaisesRegex(ValueError, "inventory"):
            SPLIT.split(bundle, payload, self.output, "linux-x64", "1.1.10")
        with self.assertRaisesRegex(ValueError, "separate"):
            SPLIT.split(bundle, payload, payload, rid, "1.1.10")
        manifest["files"][0]["name"] = "../other"
        (bundle / "manifest.json").write_text(json.dumps(manifest))
        with self.assertRaisesRegex(ValueError, "inventory"):
            SPLIT.split(bundle, payload, self.output, rid, "1.1.10")
        self.assertFalse(local.exists())
        self.assertFalse(list(self.components.glob("*")))


if __name__ == "__main__":
    unittest.main()
