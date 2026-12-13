#!/usr/bin/env python3
"""Check that the desktop and native account avatar catalogs cannot drift silently."""

import re
import struct
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
IOS = ROOT / "src/Libzora.Mobile.iOS"


class IOSAccountAvatarCatalogTests(unittest.TestCase):
    def test_same_desktop_ids_names_order_and_packaged_artwork(self):
        desktop = (ROOT / "src/Libzora.App/AccountAvatarCatalog.cs").read_text(encoding="utf-8")
        desktop_options = re.findall(r'new\("([a-z]+)", "([^"]+)", Color.Parse', desktop)
        self.assertEqual(len(desktop_options), 12)
        native = (IOS / "NativeUI/NativeAccountAvatar.swift").read_text(encoding="utf-8")
        self.assertEqual(re.findall(r'\.init\(id: "([a-z]+)", label: L\("([^"]+)"\)\)', native),
                         desktop_options)

        # NativeLocalization maps these shared desktop AXAML resources by
        # matching their x:Key before applying mobile JSON overrides.
        resources = ROOT / "src/Libzora.App/Resources"
        key = "{http://schemas.microsoft.com/winfx/2006/xaml}Key"
        chinese = {element.text: element.get(key) for element in ET.parse(resources / "Strings.zh-CN.axaml").iter()
                   if element.text and element.get(key)}
        english = {element.get(key): element.text for element in ET.parse(resources / "Strings.en-US.axaml").iter()
                   if element.text and element.get(key)}
        for label in ["选择头像", "恢复默认", "12 种内置树木头像，仅保存在本机",
                      *(label for _, label in desktop_options)]:
            self.assertRegex(english.get(chinese.get(label), ""), r"[A-Za-z]")

        bridge = (IOS / "IOSNativeFrontend.AccountAvatar.cs").read_text(encoding="utf-8")
        bridge_catalog = bridge.split("AccountAvatarIds =", 1)[1].split(";", 1)[0]
        ids = [name for name, _ in desktop_options]
        self.assertEqual(re.findall(r'"([a-z]+)"', bridge_catalog), ids)

        assets = IOS / "Assets/AccountAvatars"
        self.assertEqual({file.stem for file in assets.glob("*.png")}, set(ids))
        images = [(assets / f"{name}.png").read_bytes() for name in ids]
        self.assertEqual(len(set(images)), 12)
        for image in images:
            self.assertEqual(image[:8], b"\x89PNG\r\n\x1a\n")
            self.assertEqual(struct.unpack(">II", image[16:24]), (192, 192))
        project = (IOS / "Libzora.Mobile.iOS.csproj").read_text(encoding="utf-8")
        self.assertIn('Include="Assets/AccountAvatars/*.png" LogicalName="AccountAvatars/%(Filename)%(Extension)"',
                      project)


if __name__ == "__main__":
    unittest.main()
