#!/usr/bin/env python3
"""Generate Libzora's minimalist open-book icon from one analytical geometry model.

One canonical genus-2 boundary model—three non-overlapping closed contours
(outer silhouette, back-page window, front-page window) built from straight
segments, circular fillets, analytical parallel offsets, and exact line-line
intersections—drives the flat supersampled raster/ICO exports across Windows,
Linux, Android, Website, legacy iOS fallback, and desktop menu-bar/tray glyphs.

Apple's macOS and iOS main app icons are independently maintained as layered
Icon Composer documents (``scripts/macos/Libzora.icon`` and
``scripts/ios/Libzora.icon``). On macOS with Xcode 26+, ``--sync-macos-dock``
re-renders ``src/Libzora.App/Assets/Icons/libzora-dock.png`` directly from
``scripts/macos/Libzora.icon`` via ``actool`` and ``iconutil`` so loose Debug
executables match the bundled ``Libzora.icns`` artwork.

Requires Pillow 11.3.0 for reproducible raster output.
Install: python3 -m pip install Pillow==11.3.0
Run: python3 scripts/generate_app_icons.py
Check: python3 scripts/generate_app_icons.py --check
Sync macOS Debug Dock icon (macOS + Xcode 26+): python3 scripts/generate_app_icons.py --sync-macos-dock
Preview elsewhere: python3 scripts/generate_app_icons.py --output /tmp/icons
"""
from __future__ import annotations

import argparse
from dataclasses import dataclass
from functools import lru_cache
from io import BytesIO
import math
from pathlib import Path
import subprocess
import tempfile
from typing import Union

from PIL import Image, ImageChops, ImageDraw

ROOT = Path(__file__).resolve().parents[1]
CANVAS = 1024
SUPERSAMPLE = 4
Point = tuple[float, float]

# Desktop & macOS rounded-square plate geometry inside the 1024x1024 canvas.
# macOS uses an 824x824 rounded-square plate centered in 1024 (100px margin, r=185);
# desktop/web flat icons fill the 948x948 canvas plate while keeping the same 22.5% corner ratio.
PLATE_ORIGIN = 38.0
PLATE_SIZE = 948.0
PLATE_RADIUS = 213.0
PLATE_SCALE = PLATE_SIZE / CANVAS

MACOS_PLATE_ORIGIN = 100.0
MACOS_PLATE_SIZE = 824.0
MACOS_PLATE_RADIUS = 185.0
MACOS_PLATE_SCALE = MACOS_PLATE_SIZE / CANVAS

# Balanced optical framing inside the 1024x1024 canvas (~60.5% ink bbox; L 20.7% / R 18.8% / T 19.5% / B 20.1% margins).
MARK_SCALE = 1.0
MARK_OFFSET: Point = (-16.0, 10.0)

# Flat minimalist palette calibrated to the reference icon.
INK = (13, 13, 13)
INK_HEX = "#0D0D0D"
PLATE_RGB = (255, 255, 255)
DARK_PLATE_RGB = (18, 19, 21)
DARK_INK = (245, 245, 247)
TINTED_INK = (255, 255, 255)

# Canonical 1024x1024 full-bleed centerline geometry of the open book + L page.
BACK_LEFT_X = 244.5
BACK_RIGHT_X = 517.7
FRONT_LEFT_X = 380.0
FRONT_RIGHT_X = 667.8
L_TIP_X = 842.0
L_BR_CORNER_X = 778.9

BACK_TL_Y = 334.7
BACK_TR_Y = 186.8
BACK_BL_Y = 706.7
FRONT_TL_Y = 437.0
FRONT_TR_Y = 297.7
L_FOOT_TOP_Y = 635.2
BOTTOM_Y = 792.0

STROKE_WIDTH = 32.8
HALF_STROKE = STROKE_WIDTH / 2.0

R_BACK_TL = 109.0
R_BACK_TR = 28.6
R_BACK_BL = 89.2
R_SPINE_BOT = 23.6
R_FRONT_TL = 91.1
R_FRONT_TR = 23.9
R_L_ELBOW = 19.0
R_L_TIP = 21.5
R_L_BR = 137.7


@dataclass(frozen=True)
class FilletArc:
    """Directed circular arc between two tangent points."""

    start: Point
    end: Point
    center: Point
    radius: float
    start_angle: float
    sweep_angle: float


ContourItem = tuple[str, Union[Point, FilletArc]]
Contour = tuple[ContourItem, ...]


def compute_fillet(p0: Point, vertex: Point, p2: Point, radius: float) -> FilletArc:
    """Compute the exact circular fillet tangent to segments p0->vertex and vertex->p2."""
    ux1, uy1 = p0[0] - vertex[0], p0[1] - vertex[1]
    ux2, uy2 = p2[0] - vertex[0], p2[1] - vertex[1]
    len1 = math.hypot(ux1, uy1)
    len2 = math.hypot(ux2, uy2)
    u1 = (ux1 / len1, uy1 / len1)
    u2 = (ux2 / len2, uy2 / len2)
    dot = max(-1.0, min(1.0, u1[0] * u2[0] + u1[1] * u2[1]))
    half_angle = math.acos(dot) / 2.0
    t_dist = radius / math.tan(half_angle)
    c_dist = radius / math.sin(half_angle)
    bx, by = u1[0] + u2[0], u1[1] + u2[1]
    b_len = math.hypot(bx, by)
    center = (vertex[0] + bx / b_len * c_dist, vertex[1] + by / b_len * c_dist)
    start = (vertex[0] + u1[0] * t_dist, vertex[1] + u1[1] * t_dist)
    end = (vertex[0] + u2[0] * t_dist, vertex[1] + u2[1] * t_dist)
    a1 = math.atan2(start[1] - center[1], start[0] - center[0])
    a2 = math.atan2(end[1] - center[1], end[0] - center[0])
    sweep = (a2 - a1 + math.pi) % (2.0 * math.pi) - math.pi
    return FilletArc(start, end, center, radius, a1, sweep)


def offset_arc(arc: FilletArc, side: int, half_stroke: float) -> FilletArc:
    """Offset a circular fillet by +/- half_stroke along its left normal (side=+1/-1)."""
    # In screen coords (Y down), a CW arc (sweep > 0) bends right around its center,
    # so the left side (+1) lies at radius + half_stroke. A CCW arc bends left,
    # so its left side lies at radius - half_stroke.
    offset_radius = arc.radius + side * half_stroke if arc.sweep_angle > 0 else arc.radius - side * half_stroke
    if offset_radius <= 0.5:
        raise ValueError(f"Degenerate offset arc radius {offset_radius:.3f}")
    cx, cy = arc.center
    end_angle = arc.start_angle + arc.sweep_angle
    start = (cx + offset_radius * math.cos(arc.start_angle), cy + offset_radius * math.sin(arc.start_angle))
    end = (cx + offset_radius * math.cos(end_angle), cy + offset_radius * math.sin(end_angle))
    return FilletArc(start, end, arc.center, offset_radius, arc.start_angle, arc.sweep_angle)


def reverse_arc(arc: FilletArc) -> FilletArc:
    return FilletArc(
        arc.end,
        arc.start,
        arc.center,
        arc.radius,
        arc.start_angle + arc.sweep_angle,
        -arc.sweep_angle,
    )


def shift_line(a: Point, b: Point, distance: float) -> tuple[Point, Point]:
    """Shift line a->b by `distance` along its left normal in Y-down coordinates."""
    dx, dy = b[0] - a[0], b[1] - a[1]
    length = math.hypot(dx, dy)
    nx, ny = dy / length * distance, -dx / length * distance
    return ((a[0] + nx, a[1] + ny), (b[0] + nx, b[1] + ny))


def line_intersect(p1: Point, p2: Point, q1: Point, q2: Point) -> Point:
    """Return exact intersection of lines p1-p2 and q1-q2."""
    x1, y1 = p1
    x2, y2 = p2
    x3, y3 = q1
    x4, y4 = q2
    denom = (x1 - x2) * (y3 - y4) - (y1 - y2) * (x3 - x4)
    if abs(denom) < 1e-12:
        raise ValueError("Parallel lines have no intersection")
    t = ((x1 - x3) * (y3 - y4) - (y1 - y3) * (x3 - x4)) / denom
    return (x1 + t * (x2 - x1), y1 + t * (y2 - y1))


def transform_point(point: Point, scale: float = 1.0, offset: Point = (0.0, 0.0)) -> Point:
    """Scale and translate a 1024-canvas point around the canvas center."""
    half_canvas = CANVAS / 2.0
    return (
        half_canvas + offset[0] + (point[0] - half_canvas) * scale,
        half_canvas + offset[1] + (point[1] - half_canvas) * scale,
    )


def build_contours(scale: float = 1.0, offset: Point = (0.0, 0.0)) -> tuple[Contour, Contour, Contour]:
    """Return the three genus-2 contours: (outer_cw, back_hole_ccw, front_hole_ccw)."""
    half_stroke = HALF_STROKE * scale

    def pt(x: float, y: float) -> Point:
        return transform_point((x, y), scale, offset)

    v_btl = pt(BACK_LEFT_X, BACK_TL_Y)
    v_btr = pt(BACK_RIGHT_X, BACK_TR_Y)
    v_bbl = pt(BACK_LEFT_X, BACK_BL_Y)
    v_bbr = pt(FRONT_LEFT_X, BOTTOM_Y)
    v_ftl = pt(FRONT_LEFT_X, FRONT_TL_Y)
    v_ftr = pt(FRONT_RIGHT_X, FRONT_TR_Y)
    v_elbow = pt(FRONT_RIGHT_X, L_FOOT_TOP_Y)
    v_tip = pt(L_TIP_X, L_FOOT_TOP_Y)
    v_br = pt(L_BR_CORNER_X, BOTTOM_Y)

    t_bjoin = (BACK_RIGHT_X - FRONT_LEFT_X) / (FRONT_RIGHT_X - FRONT_LEFT_X)
    v_bjoin = pt(BACK_RIGHT_X, FRONT_TL_Y + t_bjoin * (FRONT_TR_Y - FRONT_TL_Y))

    f_bbr = compute_fillet(v_br, v_bbr, v_bbl, R_SPINE_BOT * scale)
    f_bbl = compute_fillet(v_bbr, v_bbl, v_btl, R_BACK_BL * scale)
    f_btl = compute_fillet(v_bbl, v_btl, v_btr, R_BACK_TL * scale)
    f_btr = compute_fillet(v_btl, v_btr, v_bjoin, R_BACK_TR * scale)
    f_ftl = compute_fillet(v_bbr, v_ftl, v_ftr, R_FRONT_TL * scale)
    f_ftr = compute_fillet(v_ftl, v_ftr, v_elbow, R_FRONT_TR * scale)
    f_elbow = compute_fillet(v_ftr, v_elbow, v_tip, R_L_ELBOW * scale)
    f_tip = compute_fillet(v_elbow, v_tip, v_br, R_L_TIP * scale)
    f_br = compute_fillet(v_tip, v_br, v_bbr, R_L_BR * scale)

    ft_out_a, ft_out_b = shift_line(v_ftl, v_ftr, +half_stroke)
    br_out_a, br_out_b = shift_line(v_btr, v_bjoin, +half_stroke)
    br_in_a, br_in_b = shift_line(v_btr, v_bjoin, -half_stroke)
    pt_outer_notch = line_intersect(br_out_a, br_out_b, ft_out_a, ft_out_b)
    pt_bhole_tr_notch = line_intersect(br_in_a, br_in_b, ft_out_a, ft_out_b)

    bb_in_a, bb_in_b = shift_line(v_bbr, v_bbl, -half_stroke)
    fl_out_a, fl_out_b = shift_line(v_bbr, v_ftl, +half_stroke)
    pt_bhole_br_notch = line_intersect(bb_in_a, bb_in_b, fl_out_a, fl_out_b)
    pt_fhole_bl = (v_bbr[0] + half_stroke, v_bbr[1] - half_stroke)

    outer: Contour = (
        ("arc", offset_arc(f_bbr, +1, half_stroke)),
        ("arc", offset_arc(f_bbl, +1, half_stroke)),
        ("arc", offset_arc(f_btl, +1, half_stroke)),
        ("arc", offset_arc(f_btr, +1, half_stroke)),
        ("pt", pt_outer_notch),
        ("arc", offset_arc(f_ftr, +1, half_stroke)),
        ("arc", offset_arc(f_elbow, +1, half_stroke)),
        ("arc", offset_arc(f_tip, +1, half_stroke)),
        ("arc", offset_arc(f_br, +1, half_stroke)),
    )
    back_hole: Contour = (
        ("pt", pt_bhole_br_notch),
        ("arc", offset_arc(f_ftl, +1, half_stroke)),
        ("pt", pt_bhole_tr_notch),
        ("arc", reverse_arc(offset_arc(f_btr, -1, half_stroke))),
        ("arc", reverse_arc(offset_arc(f_btl, -1, half_stroke))),
        ("arc", reverse_arc(offset_arc(f_bbl, -1, half_stroke))),
    )
    front_hole: Contour = (
        ("pt", pt_fhole_bl),
        ("arc", reverse_arc(offset_arc(f_br, -1, half_stroke))),
        ("arc", reverse_arc(offset_arc(f_tip, -1, half_stroke))),
        ("arc", reverse_arc(offset_arc(f_elbow, -1, half_stroke))),
        ("arc", reverse_arc(offset_arc(f_ftr, -1, half_stroke))),
        ("arc", reverse_arc(offset_arc(f_ftl, -1, half_stroke))),
    )
    return (outer, back_hole, front_hole)


def contour_to_svg_d(contour: Contour) -> str:
    """Format one closed contour as an analytical SVG path string."""
    def fmt(point: Point) -> str:
        return f"{point[0]:.2f},{point[1]:.2f}"

    first_kind, first_data = contour[0]
    first_point = first_data if first_kind == "pt" else first_data.start
    parts = [f"M {fmt(first_point)}"]
    for index, (kind, data) in enumerate(contour):
        if kind == "pt":
            if index > 0:
                parts.append(f"L {fmt(data)}")
        else:
            if index > 0:
                parts.append(f"L {fmt(data.start)}")
            sweep = 1 if data.sweep_angle > 0 else 0
            parts.append(f"A {data.radius:.2f},{data.radius:.2f} 0 0 {sweep} {fmt(data.end)}")
    parts.append("Z")
    return " ".join(parts)


def contour_to_polygon(contour: Contour, pixel_scale: float = 1.0, steps_per_arc: int = 64) -> list[Point]:
    """Sample a contour into high-resolution screen polygon points."""
    points: list[Point] = []
    for kind, data in contour:
        if kind == "pt":
            points.append((data[0] * pixel_scale, data[1] * pixel_scale))
        else:
            cx, cy = data.center
            for step in range(steps_per_arc + 1):
                angle = data.start_angle + data.sweep_angle * step / steps_per_arc
                points.append((
                    (cx + data.radius * math.cos(angle)) * pixel_scale,
                    (cy + data.radius * math.sin(angle)) * pixel_scale,
                ))
    return points


def mark_svg_document() -> str:
    """Return the canonical 1024x1024 Icon Composer SVG source for the mark."""
    contours = build_contours(scale=MARK_SCALE, offset=MARK_OFFSET)
    path_d = " ".join(contour_to_svg_d(contour) for contour in contours)
    return "\n".join((
        '<?xml version="1.0" encoding="UTF-8"?>',
        f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {CANVAS} {CANVAS}" width="{CANVAS}" height="{CANVAS}">',
        f'  <path fill="{INK_HEX}" fill-rule="evenodd" d="{path_d}" />',
        "</svg>",
        "",
    ))


def rasterize_mark(scale: float, size: int, offset: Point = (0.0, 0.0)) -> Image.Image:
    """Rasterize the genus-2 mark contours cleanly into an L-mode alpha mask at `size`."""
    outer, back_hole, front_hole = build_contours(scale=scale, offset=offset)
    mask = Image.new("L", (size, size), 0)
    draw = ImageDraw.Draw(mask)
    pixel_scale = size / CANVAS
    draw.polygon(contour_to_polygon(outer, pixel_scale), fill=255)
    draw.polygon(contour_to_polygon(back_hole, pixel_scale), fill=0)
    draw.polygon(contour_to_polygon(front_hole, pixel_scale), fill=0)
    return mask


def rasterize_mark_solid(scale: float, size: int, offset: Point = (0.0, 0.0)) -> Image.Image:
    """Rasterize the mark as a solid silhouette, filling the page windows for menu-bar glyphs."""
    outer, _back_hole, _front_hole = build_contours(scale=scale, offset=offset)
    mask = Image.new("L", (size, size), 0)
    pixel_scale = size / CANVAS
    ImageDraw.Draw(mask).polygon(contour_to_polygon(outer, pixel_scale), fill=255)
    return mask


def mask_to_colored_rgba(mask: Image.Image, rgb: tuple[int, int, int]) -> Image.Image:
    """Apply `rgb` only where `mask` > 0 and keep zero RGB where fully transparent."""
    image = Image.new("RGBA", mask.size, (*rgb, 255))
    image.putalpha(mask)
    image.paste((0, 0, 0, 0), (0, 0, mask.width, mask.height), mask.point(lambda value: 255 if value == 0 else 0))
    return image


def _render_plated_master(origin: float, plate_size: float, plate_radius: float, size: int) -> Image.Image:
    """Render a flat white rounded-square plate with the mark scaled into its interior."""
    plate_mask = Image.new("L", (size, size), 0)
    plate_bounds = (
        round(origin * SUPERSAMPLE),
        round(origin * SUPERSAMPLE),
        round((origin + plate_size) * SUPERSAMPLE),
        round((origin + plate_size) * SUPERSAMPLE),
    )
    ImageDraw.Draw(plate_mask).rounded_rectangle(
        plate_bounds,
        radius=round(plate_radius * SUPERSAMPLE),
        fill=255,
    )
    plate = Image.new("RGBA", (size, size), (*PLATE_RGB, 255))
    plate.putalpha(plate_mask)

    # Whisper-subtle (~5.5%) inner hairline strictly inside the plate perimeter
    # so the flat white squircle stays crisp on light desktop/web surfaces.
    rim = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    ImageDraw.Draw(rim).rounded_rectangle(
        plate_bounds,
        radius=round(plate_radius * SUPERSAMPLE),
        outline=(0, 0, 0, 14),
        width=round(1.5 * SUPERSAMPLE),
    )
    rim.putalpha(ImageChops.multiply(rim.getchannel("A"), plate_mask))
    plate = Image.alpha_composite(plate, rim)

    plate_scale = plate_size / CANVAS
    mark_mask = rasterize_mark(
        plate_scale * MARK_SCALE,
        size,
        offset=(MARK_OFFSET[0] * plate_scale, MARK_OFFSET[1] * plate_scale),
    )
    return Image.alpha_composite(plate, mask_to_colored_rgba(mark_mask, INK))


@lru_cache(maxsize=1)
def masters() -> dict[str, Image.Image]:
    """Rasterize shared 4x masters once; resize/pad these for each platform."""
    size = CANVAS * SUPERSAMPLE
    flat = _render_plated_master(PLATE_ORIGIN, PLATE_SIZE, PLATE_RADIUS, size)
    fullbleed_mask = rasterize_mark(MARK_SCALE, size, offset=MARK_OFFSET)
    mark = mask_to_colored_rgba(fullbleed_mask, INK)
    stencil = mask_to_colored_rgba(fullbleed_mask, (0, 0, 0))
    solid_stencil = mask_to_colored_rgba(rasterize_mark_solid(MARK_SCALE, size, offset=MARK_OFFSET), (0, 0, 0))
    return {"flat": flat, "mark": mark, "stencil": stencil, "solid-stencil": solid_stencil}


@dataclass(frozen=True)
class IconTemplate:
    path: str
    size: int
    kind: str = "flat"
    scale: float = 1.0
    opaque: bool = False


DESKTOP_ICON = "src/Libzora.App/Assets/Icons/libzora.png"
MACOS_DOCK_ICON = "src/Libzora.App/Assets/Icons/libzora-dock.png"
MACOS_ICON_DOCUMENT = "scripts/macos/Libzora.icon"
IOS_ICON_DOCUMENT = "scripts/ios/Libzora.icon"
WINDOWS_TRAY_ICON = "src/Libzora.App/Assets/Icons/tray-windows.ico"
WINDOWS_TRAY_WHITE_ICON = "src/Libzora.App/Assets/Icons/tray-windows-white.ico"
WEBSITE_ICON = "website/assets/libzora.png"
TOUCH_ICON = "website/assets/apple-touch-icon.png"
TEMPLATES = (
    IconTemplate(DESKTOP_ICON, 256),
    IconTemplate("src/Libzora.App/Assets/Icons/tray.png", 128, "solid-stencil"),
    IconTemplate("src/Libzora.Mobile.iOS/Assets.xcassets/AppIcon.appiconset/AppIcon.png", 1024, "mark", opaque=True),
    IconTemplate("src/Libzora.Mobile.Android/Resources/drawable-nodpi/app_icon.png", 256),
    IconTemplate("src/Libzora.Mobile.Android/Resources/drawable-nodpi/app_icon_foreground.png", 256, "mark", 0.64),
    IconTemplate(WEBSITE_ICON, 256),
    IconTemplate(TOUCH_ICON, 180, "mark", opaque=True),
)
ICO_VARIANTS = (
    ("src/Libzora.App/Assets/Icons/Libzora.ico", DESKTOP_ICON, (16, 20, 24, 32, 40, 48, 64, 128, 256)),
    (WINDOWS_TRAY_ICON, "src/Libzora.App/Assets/Icons/tray.png", (16, 20, 24, 32, 40, 48, 64, 128)),
    (WINDOWS_TRAY_WHITE_ICON, "src/Libzora.App/Assets/Icons/tray.png", (16, 20, 24, 32, 40, 48, 64, 128)),
    ("website/favicon.ico", WEBSITE_ICON, (16, 32, 48, 256)),
)


def render_icon(template: IconTemplate) -> Image.Image:
    original = masters()[template.kind]
    length = round(template.size * template.scale)
    if template.kind in ("mark", "stencil", "solid-stencil"):
        # Resample alpha separately so constant RGB edges never pick up dark halos.
        alpha = original.getchannel("A").resize((length, length), Image.Resampling.LANCZOS)
        if template.kind == "stencil":
            # Remove very faint (up to 3/255) ringing in empty/full template areas.
            alpha = alpha.point(lambda value: 0 if value <= 3 else 255 if value >= 252 else value)
        rgb = (0, 0, 0) if template.kind in ("stencil", "solid-stencil") else INK
        image = mask_to_colored_rgba(alpha, rgb)
    else:
        image = original.resize((length, length), Image.Resampling.LANCZOS)
    if template.scale != 1.0:
        padded = Image.new("RGBA", (template.size, template.size), (0, 0, 0, 0))
        offset = (template.size - length) // 2
        padded.alpha_composite(image, (offset, offset))
        image = padded
    if template.opaque:
        base = Image.new("RGBA", image.size, (*PLATE_RGB, 255))
        base.alpha_composite(image)
        image = base.convert("RGB")
    return image


def same_pixels(a: Image.Image, b: Image.Image) -> bool:
    return a.size == b.size and a.mode == b.mode and a.tobytes() == b.tobytes()


def render_windows_tray_frame(size: int, *, white: bool = False) -> Image.Image:
    """A pure white/black solid glyph, retaining the canonical alpha and margins.

    Windows does not tint tray images, so export both colors for the shell
    theme adapter. No plate, outline or change to the brand geometry is needed.
    """
    alpha = masters()["solid-stencil"].getchannel("A").resize((size, size), Image.Resampling.LANCZOS)
    return mask_to_colored_rgba(alpha, (255, 255, 255) if white else (0, 0, 0))


def encode_ico(image: Image.Image, sizes: tuple[int, ...], *, windows_tray: bool = False, white_tray: bool = False) -> bytes:
    data = BytesIO()
    if windows_tray:
        frames = [render_windows_tray_frame(size, white=white_tray) for size in sizes]
        frames[-1].save(data, "ICO", sizes=[(size, size) for size in sizes], append_images=frames[:-1])
    else:
        image.save(data, "ICO", sizes=[(size, size) for size in sizes])
    return data.getvalue()


def sync_macos_dock_icon(root: Path) -> Path:
    """Render macOS Debug Dock PNG from scripts/macos/Libzora.icon via Xcode actool."""
    icon_source = ROOT / MACOS_ICON_DOCUMENT
    if not (icon_source / "icon.json").is_file():
        raise FileNotFoundError(f"Missing macOS Icon Composer source: {icon_source}")
    target = root / MACOS_DOCK_ICON
    with tempfile.TemporaryDirectory(prefix="libzora-macos-icon-") as workdir:
        compiled = Path(workdir) / "compiled"
        compiled.mkdir()
        subprocess.run(
            [
                "xcrun", "actool", "--compile", str(compiled),
                "--platform", "macosx", "--target-device", "mac",
                "--minimum-deployment-target", "12.0",
                "--app-icon", "Libzora", "--standalone-icon-behavior", "all",
                "--output-partial-info-plist", str(compiled / "partial.plist"),
                "--warnings", "--notices", "--errors", str(icon_source),
            ],
            check=True,
        )
        icns_path = compiled / "Libzora.icns"
        if any(not path.is_file() or path.stat().st_size == 0
               for path in (icns_path, compiled / "Assets.car")):
            raise RuntimeError("actool did not produce Libzora.icns and Assets.car; use Xcode 26 or newer.")
        iconset = Path(workdir) / "Libzora.iconset"
        subprocess.run(
            ["iconutil", "--convert", "iconset", "--output", str(iconset), str(icns_path)],
            check=True,
        )
        source_png = iconset / "icon_512x512@2x.png"
        target.parent.mkdir(parents=True, exist_ok=True)
        # Re-encode through Pillow to strip tool EXIF metadata and keep deterministic RGBA PNG output.
        with Image.open(source_png) as rendered:
            if rendered.size != (CANVAS, CANVAS):
                raise RuntimeError("iconutil did not produce a 1024x1024 macOS Dock icon.")
            clean = rendered.convert("RGBA")
            clean.info.clear()
            clean.save(target, "PNG", optimize=True)
    print(f"Updated {MACOS_DOCK_ICON}")
    return target


def generate(root: Path, check: bool = False) -> list[str]:
    images = {template.path: render_icon(template) for template in TEMPLATES}
    stale: list[str] = []
    for path, image in images.items():
        target = root / path
        if check:
            if not target.exists():
                stale.append(path)
                continue
            with Image.open(target) as current:
                if not same_pixels(current, image):
                    stale.append(path)
        else:
            target.parent.mkdir(parents=True, exist_ok=True)
            image.save(target, "PNG", optimize=True)
            print(f"Updated {path}")
    for path, source_path, sizes in ICO_VARIANTS:
        data = encode_ico(images[source_path], sizes,
                          windows_tray=path in (WINDOWS_TRAY_ICON, WINDOWS_TRAY_WHITE_ICON),
                          white_tray=path == WINDOWS_TRAY_WHITE_ICON)
        target = root / path
        if check:
            if not target.exists():
                stale.append(path)
                continue
            with Image.open(target) as current, Image.open(BytesIO(data)) as expected:
                if current.ico.sizes() != expected.ico.sizes() or any(
                    not same_pixels(current.ico.getimage(size), expected.ico.getimage(size))
                    for size in expected.ico.sizes()
                ):
                    stale.append(path)
        else:
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
            print(f"Updated {path}")
    return stale


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=ROOT, help="Export into a separate root for previews")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--check", action="store_true", help="Verify all flat exports without changing files")
    mode.add_argument(
        "--sync-macos-dock",
        action="store_true",
        help="Re-render src/Libzora.App/Assets/Icons/libzora-dock.png from scripts/macos/Libzora.icon via Xcode actool",
    )
    args = parser.parse_args()
    if args.sync_macos_dock:
        sync_macos_dock_icon(args.output)
        return
    stale = generate(args.output, check=args.check)
    if stale:
        for path in stale:
            print(f"Out-of-date icon: {path}")
        raise SystemExit(1)
    if args.check:
        print("All flat icon exports match the canonical open-book geometry model.")


if __name__ == "__main__":
    main()
