#!/usr/bin/env python3
"""Structural regressions for the independently maintained iOS layered B icon.

Run: python3 scripts/test_ios_layered_icon.py
Native appearance/export validation additionally requires Icon Composer or ACTool.
"""
from pathlib import Path
import json
import unittest
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
DOCUMENT = ROOT / "scripts/ios/Libzora.icon"
SVG_NS = "{http://www.w3.org/2000/svg}"


class IOSLayeredIconTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.config = json.loads((DOCUMENT / "icon.json").read_text(encoding="utf-8"))

    def test_ios_uses_its_own_document_without_changing_the_icon_name(self):
        project = ET.parse(ROOT / "src/Libzora.Mobile.iOS/Libzora.Mobile.iOS.csproj").getroot()
        self.assertEqual(project.find(".//AppIcon").text, "Libzora")
        assets = project.findall(".//ImageAsset")
        document = next(item for item in assets if item.get("Include") == "../../scripts/ios/Libzora.icon/**/*")
        self.assertEqual(document.get("Link"), "Libzora.icon/%(RecursiveDir)%(Filename)%(Extension)")
        self.assertFalse(any("scripts/macos/Libzora.icon" in item.get("Include", "") for item in assets))
        self.assertTrue(any(item.get("Remove") == "Assets.xcassets/AppIcon.appiconset/**" for item in assets))

    def test_front_and_back_are_separate_depth_groups(self):
        groups = self.config["groups"]
        self.assertEqual([group["name"] for group in groups], ["Front page", "Back page"])
        self.assertEqual([len(group["layers"]) for group in groups], [2, 2])
        for group in groups:
            # Icon Composer's list is front-to-back: ink must be above its white page.
            self.assertTrue(group["layers"][0]["name"].endswith(" / Ink"))
            self.assertTrue(group["layers"][1]["name"].endswith(" / Glass"))
            self.assertTrue(group["specular"])
            self.assertTrue(group["translucency"]["enabled"])
            self.assertGreater(group["translucency"]["value"], 0)
            self.assertGreater(group["shadow"]["opacity"], 0)
        self.assertGreater(groups[0]["shadow"]["opacity"], groups[1]["shadow"]["opacity"])

    def test_all_four_layers_are_local_sharp_vectors_without_baked_effects(self):
        names = [layer["image-name"] for group in self.config["groups"] for layer in group["layers"]]
        self.assertEqual(len(names), len(set(names)))
        self.assertEqual(set(names), {file.name for file in (DOCUMENT / "Assets").iterdir()})
        for name in names:
            with self.subTest(layer=name):
                self.assertEqual(Path(name).name, name)
                self.assertEqual(Path(name).suffix, ".svg")
                svg = ET.parse(DOCUMENT / "Assets" / name).getroot()
                self.assertEqual(svg.get("viewBox"), "0 0 1024 1024")
                self.assertEqual(svg.get("width"), "1024")
                self.assertEqual(svg.get("height"), "1024")
                self.assertEqual(svg.tag, SVG_NS + "svg")
                paths = list(svg)
                self.assertEqual(len(paths), 1)
                path = paths[0]
                self.assertEqual(path.tag, SVG_NS + "path")
                self.assertEqual(path.get("fill-rule"), "evenodd")
                self.assertTrue(path.get("d", "").startswith("M "))
                self.assertEqual(set(path.attrib), {"fill", "fill-rule", "d"})
                self.assertIn(path.get("fill"), {"#0D0D0D", "#FFFFFF"})
                # Only filled paths: no filters, raster images, feathering, gradients or scripts.
                self.assertEqual({item.tag for item in svg.iter()}, {SVG_NS + "svg", SVG_NS + "path"})

    def test_default_dark_and_mono_styles_remain_monochrome(self):
        fills = list(self.config["fill-specializations"])
        for group in self.config["groups"]:
            for layer in group["layers"]:
                fills.extend(layer["fill-specializations"])
                self.assertEqual(layer["position"], {"scale": 1, "translation-in-points": [0, 0]})
                appearances = {item.get("appearance", "default") for item in layer["fill-specializations"]}
                self.assertEqual(appearances, {"default", "dark", "tinted"})
        for item in fills:
            values = [float(value) for value in item["value"]["solid"].removeprefix("srgb:").split(",")]
            self.assertEqual(values[0], values[1])
            self.assertEqual(values[1], values[2])
            self.assertEqual(values[3], 1)
        self.assertEqual(self.config["fill-specializations"][0]["value"]["solid"], "srgb:1.000000,1.000000,1.000000,1.0")

    def test_macos_document_matches_ios_layered_b_icon(self):
        macos_doc = ROOT / "scripts/macos/Libzora.icon"
        macos = json.loads((macos_doc / "icon.json").read_text(encoding="utf-8"))
        self.assertEqual(macos, self.config)
        expected = {layer["image-name"] for group in self.config["groups"] for layer in group["layers"]}
        self.assertEqual({file.name for file in (macos_doc / "Assets").iterdir()}, expected)
        for name in expected:
            self.assertEqual((macos_doc / "Assets" / name).read_bytes(), (DOCUMENT / "Assets" / name).read_bytes())


if __name__ == "__main__":
    unittest.main()
