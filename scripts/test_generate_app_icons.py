#!/usr/bin/env python3
"""Regression checks for Libzora's analytical open-book icon and all exports.

Requires Pillow. Run: python3 scripts/test_generate_app_icons.py
"""
import contextlib
from io import StringIO
import json
import math
from pathlib import Path
import runpy
import struct
import tempfile
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

from PIL import Image, PngImagePlugin

API = runpy.run_path(str(Path(__file__).with_name("generate_app_icons.py")))
ROOT = API["ROOT"]
CANVAS = API["CANVAS"]
IOS = next(t for t in API["TEMPLATES"] if t.path.endswith("AppIcon.png"))
TOUCH = next(t for t in API["TEMPLATES"] if t.path == API["TOUCH_ICON"])
TRAY = next(t for t in API["TEMPLATES"] if t.kind == "solid-stencil")
ANDROID_FG = next(t for t in API["TEMPLATES"] if t.path.endswith("app_icon_foreground.png"))


def _to_mark_coords(point):
    return API["transform_point"](point, API["MARK_SCALE"], API["MARK_OFFSET"])


STROKE_SAMPLES = tuple(_to_mark_coords(pt) for pt in (
    (244.5, 550.0),  # back-page left vertical stroke
    (517.7, 280.0),  # back-page right vertical stroke
    (380.0, 620.0),  # shared center spine stroke
    (667.8, 520.0),  # front-page right vertical stroke
    (580.0, 792.0),  # shared horizontal bottom stroke
    (760.0, 635.2),  # L-foot top horizontal stroke
))
WINDOW_AND_MARGIN_SAMPLES = tuple(_to_mark_coords(pt) for pt in (
    (312.0, 550.0),  # back-page interior window
    (520.0, 620.0),  # front-page interior window
    (760.0, 710.0),  # inside L-foot toe
)) + (
    (40.0, 40.0),    # top-left outer whitespace
    (984.0, 984.0),  # bottom-right outer whitespace
)


def pixel_at(image, point):
    return image.getpixel(tuple(round(value * image.width / CANVAS) for value in point))


def ink_components(image):
    remaining = {
        (x, y)
        for y in range(image.height)
        for x in range(image.width)
        if image.getpixel((x, y))[3] > 200 and max(image.getpixel((x, y))[:3]) < 160
    }
    components = []
    while remaining:
        queue = [remaining.pop()]
        count = 0
        while queue:
            x, y = queue.pop()
            count += 1
            for dx in (-1, 0, 1):
                for dy in (-1, 0, 1):
                    if dx or dy:
                        neighbour = (x + dx, y + dy)
                        if neighbour in remaining:
                            remaining.remove(neighbour)
                            queue.append(neighbour)
        components.append(count)
    return components


class AppIconGenerationTests(unittest.TestCase):
    def test_fillets_are_tangent_continuous_and_offset_radii_stay_positive(self):
        half_stroke = API["HALF_STROKE"]
        radii = (
            API["R_BACK_TL"], API["R_BACK_TR"], API["R_BACK_BL"], API["R_SPINE_BOT"],
            API["R_FRONT_TL"], API["R_FRONT_TR"], API["R_L_ELBOW"], API["R_L_TIP"], API["R_L_BR"],
        )
        for radius in radii:
            self.assertGreater(radius - half_stroke, 2.0)

        contours = API["build_contours"](scale=1.0)
        self.assertEqual(len(contours), 3)
        for contour in contours:
            arcs = [data for kind, data in contour if kind == "arc"]
            self.assertTrue(arcs)
            for arc in arcs:
                self.assertGreater(arc.radius, 2.0)
                cx, cy = arc.center
                end_angle = arc.start_angle + arc.sweep_angle
                expected_start = (cx + arc.radius * math.cos(arc.start_angle), cy + arc.radius * math.sin(arc.start_angle))
                expected_end = (cx + arc.radius * math.cos(end_angle), cy + arc.radius * math.sin(end_angle))
                for actual, expected in ((arc.start, expected_start), (arc.end, expected_end)):
                    self.assertAlmostEqual(actual[0], expected[0], places=6)
                    self.assertAlmostEqual(actual[1], expected[1], places=6)

    def test_mark_proportions_and_clean_white_windows(self):
        mark = API["masters"]()["mark"]
        box = mark.getchannel("A").getbbox()
        self.assertIsNotNone(box)
        width_ratio = (box[2] - box[0]) / mark.width
        height_ratio = (box[3] - box[1]) / mark.height
        self.assertGreaterEqual(width_ratio, 0.58)
        self.assertLessEqual(width_ratio, 0.63)
        self.assertGreaterEqual(height_ratio, 0.58)
        self.assertLessEqual(height_ratio, 0.63)
        margins = (
            box[0] / mark.width,
            (mark.width - box[2]) / mark.width,
            box[1] / mark.height,
            (mark.height - box[3]) / mark.height,
        )
        for margin in margins:
            self.assertGreaterEqual(margin, 0.18)
            self.assertLessEqual(margin, 0.22)

        ios = API["render_icon"](IOS)
        for point in STROKE_SAMPLES:
            self.assertEqual(pixel_at(ios, point), API["INK"])
        for point in WINDOW_AND_MARGIN_SAMPLES:
            self.assertEqual(pixel_at(ios, point), API["PLATE_RGB"])

    def test_ios_icon_has_zero_clipped_pixels_under_rounded_mask(self):
        ios = API["render_icon"](IOS)
        width, height = ios.size
        corner_radius = 0.225 * width
        half_w = width / 2.0
        half_h = height / 2.0
        pixels = ios.load()
        clipped_circular = 0
        clipped_super5 = 0
        clipped_super4 = 0
        for y in range(height):
            for x in range(width):
                if min(pixels[x, y]) >= 255:
                    continue
                cx = x + 0.5
                cy = y + 0.5
                dx = max(0.0, corner_radius - cx, cx - (width - corner_radius))
                dy = max(0.0, corner_radius - cy, cy - (height - corner_radius))
                if math.hypot(dx, dy) > corner_radius:
                    clipped_circular += 1
                nx = abs(cx - half_w) / half_w
                ny = abs(cy - half_h) / half_h
                if nx ** 5 + ny ** 5 > 1.0:
                    clipped_super5 += 1
                if nx ** 4 + ny ** 4 > 1.0:
                    clipped_super4 += 1
        self.assertEqual(clipped_circular, 0)
        self.assertEqual(clipped_super5, 0)
        self.assertEqual(clipped_super4, 0)

    def test_macos_dock_icon_uses_824_plate_margins_and_clean_png_chunks(self):
        dock_path = ROOT / API["MACOS_DOCK_ICON"]
        raw = dock_path.read_bytes()
        self.assertTrue(raw.startswith(b"\x89PNG\r\n\x1a\n"))
        pos = 8
        chunk_types = set()
        while pos < len(raw):
            length, ctype = struct.unpack(">I4s", raw[pos:pos + 8])
            chunk_types.add(ctype.decode("ascii"))
            pos += 12 + length
        self.assertTrue(chunk_types.isdisjoint({"eXIf", "tEXt", "iTXt", "zTXt"}))

        with Image.open(dock_path) as dock:
            dock = dock.copy()
        self.assertEqual((dock.size, dock.mode), ((1024, 1024), "RGBA"))
        plate_box = dock.getchannel("A").point(lambda v: 255 if v >= 200 else 0).getbbox()
        self.assertEqual(plate_box, (100, 100, 924, 924))
        plate_w = plate_box[2] - plate_box[0]
        plate_h = plate_box[3] - plate_box[1]
        for point in ((100, 100), (924, 100), (924, 924), (100, 924)):
            self.assertEqual(dock.getpixel(point)[3], 0)
        # The Apple tile is off-white, independent of the flat platform palette.
        self.assertEqual(dock.getpixel((512, 140)), (244, 244, 244, 255))
        self.assertLess(dock.getpixel((342, 520))[0], 244)  # frosted back page
        self.assertGreater(dock.getpixel((550, 520))[0], 244)  # brighter front page

        ink_coords = [
            (x, y)
            for y in range(dock.height)
            for x in range(dock.width)
            if dock.getpixel((x, y))[3] > 200 and max(dock.getpixel((x, y))[:3]) < 128
        ]
        ix0 = min(x for x, _ in ink_coords)
        ix1 = max(x for x, _ in ink_coords) + 1
        iy0 = min(y for _, y in ink_coords)
        iy1 = max(y for _, y in ink_coords) + 1
        self.assertGreaterEqual((ix1 - ix0) / plate_w, 0.58)
        self.assertLessEqual((ix1 - ix0) / plate_w, 0.63)
        self.assertGreaterEqual((iy1 - iy0) / plate_h, 0.58)
        self.assertLessEqual((iy1 - iy0) / plate_h, 0.63)
        tile_margins = (
            (ix0 - plate_box[0]) / plate_w,
            (plate_box[2] - ix1) / plate_w,
            (iy0 - plate_box[1]) / plate_h,
            (plate_box[3] - iy1) / plate_h,
        )
        for margin in tile_margins:
            self.assertGreaterEqual(margin, 0.18)
            self.assertLessEqual(margin, 0.22)

    def test_macos_icon_document_matches_ios_layered_porcelain_icon(self):
        macos_doc = ROOT / API["MACOS_ICON_DOCUMENT"]
        ios_doc = ROOT / API["IOS_ICON_DOCUMENT"]
        macos_config = json.loads((macos_doc / "icon.json").read_text(encoding="utf-8"))
        ios_config = json.loads((ios_doc / "icon.json").read_text(encoding="utf-8"))
        self.assertEqual(macos_config, ios_config)

        expected_svgs = {
            "01-Back-Glass.svg",
            "02-Back-Ink.svg",
            "03-Front-Glass.svg",
            "04-Front-Ink.svg",
        }
        macos_assets = {p.name for p in (macos_doc / "Assets").iterdir() if p.is_file()}
        self.assertEqual(macos_assets, expected_svgs)
        for name in expected_svgs:
            self.assertEqual(
                (macos_doc / "Assets" / name).read_bytes(),
                (ios_doc / "Assets" / name).read_bytes(),
            )

        release_script = (ROOT / "scripts/build-macos-release.sh").read_text(encoding="utf-8")
        self.assertIn('icon_source="$repo_root/scripts/macos/Libzora.icon"', release_script)
        self.assertIn('cp "$icon_output/Libzora.icns" "$app_root/Contents/Resources/Libzora.icns"', release_script)
        self.assertIn('cp "$icon_output/Assets.car" "$app_root/Contents/Resources/Assets.car"', release_script)

    def test_macos_sync_uses_repo_source_and_strips_export_metadata(self):
        calls = []

        def render_export(command, *, check):
            self.assertTrue(check)
            calls.append(command)
            if command[:2] == ["xcrun", "actool"]:
                self.assertEqual(Path(command[-1]), ROOT / API["MACOS_ICON_DOCUMENT"])
                compiled = Path(command[command.index("--compile") + 1])
                (compiled / "Libzora.icns").write_bytes(b"icns")
                (compiled / "Assets.car").write_bytes(b"catalog")
            else:
                self.assertEqual(command[0], "iconutil")
                iconset = Path(command[command.index("--output") + 1])
                iconset.mkdir()
                metadata = PngImagePlugin.PngInfo()
                metadata.add_text("Comment", "tool metadata")
                Image.new("RGBA", (1024, 1024), "white").save(
                    iconset / "icon_512x512@2x.png", pnginfo=metadata,
                    exif=b"Exif\x00\x00MM\x00*\x00\x00\x00\x08\x00\x00\x00\x00\x00\x00",
                )

        with tempfile.TemporaryDirectory(prefix="libzora-dock-sync-test-") as directory:
            with patch("subprocess.run", side_effect=render_export), contextlib.redirect_stdout(StringIO()):
                target = API["sync_macos_dock_icon"](Path(directory))
            self.assertEqual(target, Path(directory) / API["MACOS_DOCK_ICON"])
            with Image.open(target) as image:
                self.assertEqual((image.size, image.mode), ((1024, 1024), "RGBA"))
                self.assertEqual(image.info, {})
        self.assertEqual(len(calls), 2)

    def test_macos_sync_rejects_incomplete_actool_output(self):
        with tempfile.TemporaryDirectory(prefix="libzora-dock-sync-test-") as directory:
            with patch("subprocess.run") as run:
                with self.assertRaisesRegex(RuntimeError, "Libzora.icns and Assets.car"):
                    API["sync_macos_dock_icon"](Path(directory))
            self.assertEqual(run.call_count, 1)
            self.assertFalse((Path(directory) / API["MACOS_DOCK_ICON"]).exists())

    def test_macos_sync_and_read_only_check_are_mutually_exclusive(self):
        with patch("sys.argv", ["generate_app_icons.py", "--check", "--sync-macos-dock"]):
            with contextlib.redirect_stderr(StringIO()), self.assertRaises(SystemExit) as raised:
                API["main"]()
        self.assertEqual(raised.exception.code, 2)

    def test_flat_generation_preserves_both_apple_layered_documents_and_dock(self):
        with tempfile.TemporaryDirectory(prefix="libzora-layered-preservation-") as directory:
            root = Path(directory)
            paths = [root / API["MACOS_DOCK_ICON"]]
            for name in ("MACOS_ICON_DOCUMENT", "IOS_ICON_DOCUMENT"):
                paths.extend([root / API[name] / "icon.json", root / API[name] / "Assets/Ink.svg"])
            for path in paths:
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b"independently maintained")
            with contextlib.redirect_stdout(StringIO()):
                API["generate"](root)
                self.assertEqual(API["generate"](root, check=True), [])
            for path in paths:
                self.assertEqual(path.read_bytes(), b"independently maintained")

    def test_ios_and_touch_icons_are_opaque_rgb_on_pure_white(self):
        for template, size in ((IOS, 1024), (TOUCH, 180)):
            with self.subTest(path=template.path):
                result = API["render_icon"](template)
                self.assertEqual((result.size, result.mode), ((size, size), "RGB"))
                for point in STROKE_SAMPLES:
                    pixel = pixel_at(result, point)
                    if size == 1024:
                        self.assertEqual(pixel, API["INK"])
                    else:
                        for actual, expected in zip(pixel, API["INK"]):
                            self.assertLessEqual(abs(actual - expected), 8)
                for point in WINDOW_AND_MARGIN_SAMPLES:
                    self.assertEqual(pixel_at(result, point), API["PLATE_RGB"])

    def test_tray_is_a_solid_black_silhouette_with_clear_margins(self):
        result = API["render_icon"](TRAY)
        self.assertEqual((result.size, result.mode), ((128, 128), "RGBA"))
        self.assertTrue(all(pixel[:3] == (0, 0, 0) for pixel in result.getdata()))
        for point in STROKE_SAMPLES:
            self.assertGreater(pixel_at(result, point)[3], 240)
        for point in WINDOW_AND_MARGIN_SAMPLES[:-2]:
            self.assertGreater(pixel_at(result, point)[3], 240)
        for point in WINDOW_AND_MARGIN_SAMPLES[-2:]:
            self.assertEqual(pixel_at(result, point)[3], 0)

    def test_android_adaptive_foreground_stays_inside_safe_zone_on_white_background(self):
        result = API["render_icon"](ANDROID_FG)
        self.assertEqual((result.size, result.mode), ((256, 256), "RGBA"))
        alpha = result.getchannel("A")
        max_radius = max(
            math.hypot(x + 0.5 - result.width / 2.0, y + 0.5 - result.height / 2.0)
            for y in range(result.height)
            for x in range(result.width)
            if alpha.getpixel((x, y)) > 0
        )
        self.assertLessEqual(max_radius, 33.0 / 108.0 * result.width)
        colors_xml = (ROOT / "src/Libzora.Mobile.Android/Resources/values/colors.xml").read_text(encoding="utf-8")
        self.assertIn("#FFFFFFFF", colors_xml)

    def test_stroke_stays_connected_at_small_launcher_sizes(self):
        for size in (32, 64, 128, 256):
            with self.subTest(size=size):
                result = API["render_icon"](API["IconTemplate"]("test", size))
                components = ink_components(result)
                self.assertEqual(len(components), 1)
                self.assertGreater(components[0], 10)

    def test_plate_corners_and_platform_padding_are_preserved(self):
        desktop = API["render_icon"](API["IconTemplate"]("test", 1024))
        for point in ((38, 38), (986, 38), (986, 986), (38, 986)):
            self.assertEqual(desktop.getpixel(point)[3], 0)
        self.assertEqual(desktop.getpixel((512, 50)), (*API["PLATE_RGB"], 255))

        for template in API["TEMPLATES"]:
            with self.subTest(path=template.path):
                result = API["render_icon"](template)
                self.assertEqual(result.size, (template.size, template.size))
                self.assertEqual(result.mode, "RGB" if template.opaque else "RGBA")
                if template.scale != 1:
                    bounds = result.getchannel("A").getbbox()
                    self.assertGreater(bounds[0], 0)
                    self.assertLess(bounds[2], template.size)

    def test_ico_exports_keep_every_existing_frame(self):
        for path, _, sizes in API["ICO_VARIANTS"]:
            with self.subTest(path=path), Image.open(ROOT / path) as icon:
                self.assertEqual(icon.ico.sizes(), {(size, size) for size in sizes})

    def test_windows_tray_frames_preserve_solid_mark_and_contrast(self):
        for white, name in ((False, "WINDOWS_TRAY_ICON"), (True, "WINDOWS_TRAY_WHITE_ICON")):
            path, _, sizes = next(entry for entry in API["ICO_VARIANTS"] if entry[0] == API[name])
            with Image.open(ROOT / path) as icon:
                for size in sizes:
                    with self.subTest(white=white, size=size):
                        frame = icon.ico.getimage((size, size))
                        expected = API["render_windows_tray_frame"](size, white=white)
                        self.assertTrue(API["same_pixels"](frame, expected))
                        solid = API["render_icon"](API["IconTemplate"]("test", size, "solid-stencil"))
                        self.assertEqual(frame.getchannel("A").tobytes(), solid.getchannel("A").tobytes())
                        # Filled page windows; the tiny L toe is antialiased.
                        for point in WINDOW_AND_MARGIN_SAMPLES[:-2]:
                            self.assertGreater(pixel_at(frame, point)[3], 128)
                        for point in WINDOW_AND_MARGIN_SAMPLES[-2:]:
                            self.assertEqual(pixel_at(frame, point)[3], 0)
                        rgb = (255, 255, 255) if white else (0, 0, 0)
                        self.assertTrue(all(p[:3] == rgb for p in frame.getdata() if p[3] > 0))

    def test_windows_window_and_tray_use_native_ico_resources(self):
        chrome = (ROOT / "src/Libzora.App/MainWindow.LibraryChrome.cs").read_text(encoding="utf-8")
        self.assertIn('OperatingSystem.IsWindows() ? "Libzora.ico" : "libzora.png"', chrome)
        tray = (ROOT / "src/Libzora.App/MainWindow.Tray.cs").read_text(encoding="utf-8")
        self.assertIn('OperatingSystem.IsWindows()\n                    ? CreateWindowsTrayIcon()', tray)
        self.assertIn('dark ? "tray-windows-white.ico" : "tray-windows.ico"', tray)
        self.assertIn('_systemTrayTheme?.IsDarkBackground', tray)
        self.assertIn('_systemTrayTheme.Changed += SystemTrayThemeChanged', tray)
        self.assertIn('_systemTrayTheme.Changed -= SystemTrayThemeChanged', tray)
        lifecycle = (ROOT / "src/Libzora.App/MainWindow.LibraryLifecycle.cs").read_text(encoding="utf-8")
        self.assertIn('DisposeSystemTrayTheme();', lifecycle)
        adapter = (ROOT / "src/Libzora.Platform.Windows/WindowsSystemTrayTheme.cs").read_text(encoding="utf-8")
        self.assertIn('_key?.GetValue("SystemUsesLightTheme")', adapter)
        self.assertIn('RegNotifyChangeKeyValue', adapter)
        self.assertIn('MacOSProperties.SetIsTemplateIcon(_trayIcon, true)', tray)

        head = ET.parse(ROOT / "src/Libzora.Desktop.Windows/Libzora.Desktop.Windows.csproj").getroot()
        self.assertEqual(head.find(".//ApplicationIcon").text.replace("\\", "/"), "../Libzora.App/Assets/Icons/Libzora.ico")
        published = next(item for item in head.findall(".//Content") if item.attrib.get("Link") == "Assets\\Libzora.ico")
        self.assertEqual(published.find("CopyToPublishDirectory").text, "PreserveNewest")
        app = ET.parse(ROOT / "src/Libzora.App/Libzora.App.csproj").getroot()
        self.assertTrue(any(item.attrib["Include"] == "Assets\\Icons\\*" for item in app.findall(".//AvaloniaResource")))

    def test_generation_is_template_free_and_byte_deterministic(self):
        with tempfile.TemporaryDirectory(prefix="libzora-icon-test-") as directory, contextlib.redirect_stdout(StringIO()):
            root = Path(directory)
            API["generate"](root)
            before = {str(path.relative_to(root)): path.read_bytes() for path in root.rglob("*") if path.is_file()}
            API["generate"](root)
            after = {str(path.relative_to(root)): path.read_bytes() for path in root.rglob("*") if path.is_file()}
            self.assertEqual(before, after)
            self.assertEqual(API["generate"](root, check=True), [])

            target = root / API["DESKTOP_ICON"]
            with Image.open(target) as icon:
                changed = icon.copy()
            changed.putpixel((128, 128), (255, 0, 0, 255))
            changed.save(target)
            self.assertEqual(API["generate"](root, check=True), [API["DESKTOP_ICON"]])

    def test_checker_reports_missing_and_stale_exports(self):
        with tempfile.TemporaryDirectory(prefix="libzora-icon-test-") as directory, contextlib.redirect_stdout(StringIO()):
            root = Path(directory)
            missing = API["generate"](root, check=True)
            self.assertEqual(
                set(missing),
                {template.path for template in API["TEMPLATES"]}
                | {path for path, _, _ in API["ICO_VARIANTS"]},
            )
            API["generate"](root)
            self.assertFalse((root / API["MACOS_ICON_DOCUMENT"]).exists())
            self.assertFalse((root / API["MACOS_DOCK_ICON"]).exists())

    def test_all_checked_in_exports_match_the_generator(self):
        self.assertEqual(API["generate"](ROOT, check=True), [])


if __name__ == "__main__":
    unittest.main()
