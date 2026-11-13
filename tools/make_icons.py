#!/usr/bin/env python3
"""Generate every ReaderDeck app icon from one design.

The design is a *deck* of pages (two blue cards fanned behind a white page)
with a red reader's bookmark ribbon. Every shape is a polygon in a 1024 x 1024
space, written both as SVG paths and as anti-aliased rasters (Pillow, 4x
supersampled), so all formats match.

Two variants:
  glyph  shapes only           -> Windows .ico/.png, Linux .svg
  plate  glyph on a squircle   -> macOS .icns; Android adaptive icon
         (Android: separate background, foreground and monochrome layers)

Sizes of 32 px and below use a simplified drawing (fewer, thicker lines) so the
icon stays readable in the taskbar and title bars.

    tools/.venv/Scripts/python.exe -I tools/make_icons.py      (Windows)
    tools/.venv/bin/python -I tools/make_icons.py              (macOS / Linux)
"""
from __future__ import annotations

import math
from pathlib import Path

from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
S = 1024.0  # design space

# palette
CARD_BACK = (44, 91, 214)      # deep blue
CARD_MID = (110, 156, 242)     # light blue
PAGE = (255, 255, 255)
PAGE_EDGE = (196, 205, 220)
FOLD = (221, 228, 239)
HEADING = (96, 108, 128)
BODY = (192, 200, 213)
RIBBON = (226, 56, 47)
RIBBON_DARK = (164, 34, 27)
SHADOW = (20, 30, 60)
PLATE_TOP = (253, 254, 255)
PLATE_BOTTOM = (214, 224, 241)
PLATE_EDGE = (190, 202, 222)


# ---------------------------------------------------------------- geometry

def arc(cx: float, cy: float, r: float, a0: float, a1: float, n: int = 12) -> list[tuple[float, float]]:
    return [(cx + r * math.cos(math.radians(a0 + (a1 - a0) * i / n)),
             cy + r * math.sin(math.radians(a0 + (a1 - a0) * i / n))) for i in range(n + 1)]


def rounded_rect(x0, y0, x1, y1, r, fold: float = 0.0) -> list[tuple[float, float]]:
    """Clockwise outline (y down); `fold` cuts the top-right corner diagonally."""
    pts = arc(x0 + r, y0 + r, r, 180, 270)
    if fold:
        pts += [(x1 - fold, y0), (x1, y0 + fold)]
    else:
        pts += arc(x1 - r, y0 + r, r, 270, 360)
    pts += arc(x1 - r, y1 - r, r, 0, 90)
    pts += arc(x0 + r, y1 - r, r, 90, 180)
    return pts


def rotated(pts, deg: float, cx: float, cy: float):
    a = math.radians(deg)
    c, s = math.cos(a), math.sin(a)
    return [(cx + (x - cx) * c - (y - cy) * s, cy + (x - cx) * s + (y - cy) * c) for x, y in pts]


def moved(pts, dx: float, dy: float):
    return [(x + dx, y + dy) for x, y in pts]


def scaled(pts, k: float, cx: float, cy: float, tx: float, ty: float):
    """Scale around (cx, cy), then place that point at (tx, ty)."""
    return [(tx + (x - cx) * k, ty + (y - cy) * k) for x, y in pts]


def capsule(x0, y, x1, h):
    return rounded_rect(x0, y, x1, y + h, h / 2)


def glyph(small: bool) -> list[tuple[list, tuple, float]]:
    """(polygon, rgb, opacity) in paint order, design space."""
    # front page and the two cards behind it (same size, fanned up and right)
    px0, py0, px1, py1, pr, fold = 150, 220, 670, 900, 44, 140
    pcx, pcy = (px0 + px1) / 2, (py0 + py1) / 2
    card = rounded_rect(px0, py0, px1, py1, pr)
    shapes = [
        (rotated(moved(card, 130, -50), 16, pcx + 130, pcy - 50), CARD_BACK, 1.0),
        (rotated(moved(card, 65, -25), 8, pcx + 65, pcy - 25), CARD_MID, 1.0),
        (moved(rounded_rect(px0, py0, px1, py1, pr, fold), 0, 18), SHADOW, 0.16),
    ]
    edge = 14 if small else 8
    shapes += [
        (rounded_rect(px0, py0, px1, py1, pr, fold), PAGE_EDGE, 1.0),
        (rounded_rect(px0 + edge, py0 + edge, px1 - edge, py1 - edge, pr - edge, fold - edge * 0.6), PAGE, 1.0),
        ([(px1 - fold, py0), (px1 - fold, py0 + fold), (px1, py0 + fold)], PAGE_EDGE, 1.0),
        ([(px1 - fold + edge, py0 + edge * 2.4), (px1 - fold + edge, py0 + fold - edge),
          (px1 - edge * 2.4, py0 + fold - edge)], FOLD, 1.0),
    ]
    # text lines
    if small:
        for y, x1 in [(420, 560), (540, 600), (660, 520), (780, 580)]:
            shapes.append((capsule(220, y, x1, 64), BODY, 1.0))
    else:
        shapes.append((capsule(320, 300, 540, 44), HEADING, 1.0))
        shapes.append((capsule(320, 368, 470, 28), BODY, 1.0))
        for y, x1 in [(480, 600), (550, 560), (620, 610), (690, 500), (760, 580), (830, 450)]:
            shapes.append((capsule(220, y, x1, 30), BODY, 1.0))
    # bookmark ribbon tucked over the top edge
    rx0, rx1, rtop, rbot, notch = (196, 300, 196, 500, 56) if small else (210, 290, 200, 450, 44)
    shapes.append(([(rx0, rtop), (rx1, rtop), (rx1, py0 + 2), (rx0, py0 + 2)], RIBBON_DARK, 1.0))
    shapes.append(([(rx0, py0), (rx1, py0), (rx1, rbot), ((rx0 + rx1) / 2, rbot - notch), (rx0, rbot)], RIBBON, 1.0))
    return shapes


def bbox(shapes):
    xs = [x for p, _, _ in shapes for x, _ in p]
    ys = [y for p, _, _ in shapes for _, y in p]
    return min(xs), min(ys), max(xs), max(ys)


def centered(shapes, k: float, tx: float = S / 2, ty: float = S / 2):
    """Scales the drawing by k and centres its bounding box on (tx, ty)."""
    x0, y0, x1, y1 = bbox(shapes)
    cx, cy = (x0 + x1) / 2, (y0 + y1) / 2
    return [(scaled(p, k, cx, cy, tx, ty), c, o) for p, c, o in shapes]


PLATE = rounded_rect(100, 100, 924, 924, 185)  # Apple icon grid: 824 body, ~185 corner


# ---------------------------------------------------------------- raster

def render(shapes, size: int, plate: bool = False, supersample: int = 4) -> Image.Image:
    big = size * supersample
    k = big / S
    img = Image.new("RGBA", (big, big), (0, 0, 0, 0))

    def paint(poly, rgb, opacity):
        mask = Image.new("L", (big, big), 0)
        ImageDraw.Draw(mask).polygon([(x * k, y * k) for x, y in poly], fill=round(255 * opacity))
        layer = Image.new("RGBA", (big, big), rgb + (0,))
        layer.putalpha(mask)
        img.alpha_composite(layer)

    if plate:
        grad = Image.linear_gradient("L").resize((big, big))
        top = Image.new("RGBA", (big, big), PLATE_TOP + (255,))
        bottom = Image.new("RGBA", (big, big), PLATE_BOTTOM + (255,))
        fill = Image.composite(bottom, top, grad)
        paint(PLATE, PLATE_EDGE, 1.0)
        inner = Image.new("L", (big, big), 0)
        ImageDraw.Draw(inner).polygon([(x * k, y * k) for x, y in rounded_rect(106, 106, 918, 918, 179)], fill=255)
        fill.putalpha(inner)
        img.alpha_composite(fill)
    for poly, rgb, opacity in shapes:
        paint(poly, rgb, opacity)
    return img.resize((size, size), Image.LANCZOS)


def silhouette(shapes, size: int) -> Image.Image:
    """Monochrome layer (Android themed icons): white, detail punched out."""
    img = render(shapes, size)
    out = Image.new("RGBA", img.size, (255, 255, 255, 0))
    a = img.getchannel("A")
    # body lines, ribbon and cards stay visible as lighter tones
    lum = img.convert("L")
    alpha = Image.eval(lum, lambda v: 255 if v > 235 else (110 if v > 150 else 200))
    out.putalpha(Image.composite(alpha, Image.new("L", img.size, 0), a))
    return out


# ---------------------------------------------------------------- svg

def hexcolor(rgb) -> str:
    return "#%02x%02x%02x" % rgb


def svg(shapes, plate: bool = False, size: int = 128) -> str:
    def path(poly):
        return "M" + " L".join(f"{x:.1f} {y:.1f}" for x, y in poly) + " Z"

    out = [f'<svg xmlns="http://www.w3.org/2000/svg" width="{size}" height="{size}" viewBox="0 0 1024 1024">',
           "  <title>ReaderDeck</title>"]
    if plate:
        out += ['  <defs><linearGradient id="plate" x1="0" y1="0" x2="0" y2="1">'
                f'<stop offset="0" stop-color="{hexcolor(PLATE_TOP)}"/>'
                f'<stop offset="1" stop-color="{hexcolor(PLATE_BOTTOM)}"/></linearGradient></defs>',
                f'  <path d="{path(PLATE)}" fill="{hexcolor(PLATE_EDGE)}"/>',
                f'  <path d="{path(rounded_rect(106, 106, 918, 918, 179))}" fill="url(#plate)"/>']
    for poly, rgb, opacity in shapes:
        op = "" if opacity >= 1 else f' fill-opacity="{opacity:g}"'
        out.append(f'  <path d="{path(poly)}" fill="{hexcolor(rgb)}"{op}/>')
    out.append("</svg>")
    return "\n".join(out) + "\n"


# ---------------------------------------------------------------- outputs

def main() -> None:
    full, small = glyph(False), glyph(True)
    # glyph variant: fill the canvas with a small margin
    g_full, g_small = centered(full, 0.92 * S / max(bbox(full)[2] - bbox(full)[0], bbox(full)[3] - bbox(full)[1])), None
    k_small = 0.98 * S / max(bbox(small)[2] - bbox(small)[0], bbox(small)[3] - bbox(small)[1])
    g_small = centered(small, k_small)

    def g(size):
        return g_small if size <= 32 else g_full

    # plate variant: glyph inside the 824 px plate body
    p_full = centered(full, 0.68 * S / (bbox(full)[3] - bbox(full)[1]))

    written = []

    def save(img: Image.Image, rel: str, **kw):
        p = ROOT / rel
        p.parent.mkdir(parents=True, exist_ok=True)
        img.save(p, **kw)
        written.append(rel)

    def write(text: str, rel: str):
        p = ROOT / rel
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(text, encoding="utf-8", newline="\n")
        written.append(rel)

    # master files
    write(svg(g_full), "assets/icon/readerdeck.svg")
    write(svg(p_full, plate=True), "assets/icon/readerdeck-plate.svg")
    save(render(g_full, 1024), "assets/icon/readerdeck-1024.png")
    save(render(p_full, 1024, plate=True), "assets/icon/readerdeck-plate-1024.png")

    # Windows: exe / taskbar / installer icon, and the PNG shown in the app
    ico_sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
    imgs = {s: render(g(s), s) for s in ico_sizes}
    save(imgs[256], "windows/src/ReaderDeck.App/Assets/ReaderDeck.ico", format="ICO",
         sizes=[(s, s) for s in ico_sizes], append_images=[imgs[s] for s in ico_sizes if s != 256])
    save(imgs[256], "windows/src/ReaderDeck.App/Assets/ReaderDeck.png")

    # Linux: scalable app icon (hicolor/scalable/apps)
    write(svg(g_full), "linux/app/data/icons/local.readerdeck.ReaderDeck.svg")

    # macOS: app bundle icon
    icns_sizes = [16, 32, 64, 128, 256, 512, 1024]
    icns = {s: render(p_full, s, plate=True) for s in icns_sizes}
    save(icns[1024], "macos/Resources/ReaderDeck.icns", format="ICNS",
         append_images=[icns[s] for s in icns_sizes if s != 1024])

    # Android adaptive icon: 108 dp layers; keep the drawing inside the 66 dp safe zone
    fg = centered(full, (60 / 108) * S / (bbox(full)[3] - bbox(full)[1]))
    res = "android/app/src/main/res"
    for name, px in [("mdpi", 108), ("hdpi", 162), ("xhdpi", 216), ("xxhdpi", 324), ("xxxhdpi", 432)]:
        save(render(fg, px), f"{res}/mipmap-{name}/ic_launcher_foreground.png")
        save(silhouette(fg, px), f"{res}/mipmap-{name}/ic_launcher_monochrome.png")
    adaptive = ('<?xml version="1.0" encoding="utf-8"?>\n'
                '<adaptive-icon xmlns:android="http://schemas.android.com/apk/res/android">\n'
                '    <background android:drawable="@drawable/ic_launcher_background" />\n'
                '    <foreground android:drawable="@mipmap/ic_launcher_foreground" />\n'
                '    <monochrome android:drawable="@mipmap/ic_launcher_monochrome" />\n'
                '</adaptive-icon>\n')
    write(adaptive, f"{res}/mipmap-anydpi-v26/ic_launcher.xml")
    write(adaptive, f"{res}/mipmap-anydpi-v26/ic_launcher_round.xml")
    write('<?xml version="1.0" encoding="utf-8"?>\n'
          '<!-- ReaderDeck launcher background: the icon plate gradient (tools/make_icons.py) -->\n'
          '<shape xmlns:android="http://schemas.android.com/apk/res/android" android:shape="rectangle">\n'
          f'    <gradient android:angle="270" android:startColor="#ff{hexcolor(PLATE_TOP)[1:]}"'
          f' android:endColor="#ff{hexcolor(PLATE_BOTTOM)[1:]}" />\n'
          '</shape>\n', f"{res}/drawable/ic_launcher_background.xml")

    for w in written:
        print("  wrote", w)


if __name__ == "__main__":
    main()
