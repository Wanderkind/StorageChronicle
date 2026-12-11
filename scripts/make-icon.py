"""Generate the StorageChronicle application icon.

Draws a storage cylinder (stacked snapshots) with an amber clock badge
(history over time) on a deep blue-teal tile. Each icon size is drawn at
4x and downsampled; sizes of 24 px and below use a simplified, bolder
variant so the shape stays legible.

Usage (from the repository root):
    python scripts/make-icon.py

Writes StorageChronicle.App/Assets/StorageChronicle.ico and a 512 px
PNG preview next to it. Requires Pillow.
"""
import math
from pathlib import Path

from PIL import Image, ImageDraw

OUT_DIR = Path(__file__).resolve().parent.parent / "StorageChronicle.App" / "Assets"
ICO_SIZES = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]
SUPERSAMPLE = 4

TILE_TOP = (30, 58, 138)        # indigo
TILE_BOTTOM = (14, 116, 144)    # teal
DISK_TOP = (240, 249, 251)
DISK_SIDE = (182, 217, 227)
DISK_EDGE = (11, 46, 64)
AMBER = (245, 158, 11)
AMBER_DARK = (217, 119, 6)
INK = (15, 30, 60)
WHITE = (255, 255, 255)


def lerp(a, b, t):
    return tuple(round(x + (y - x) * t) for x, y in zip(a, b))


def tile(size, radius):
    """Rounded square with a vertical gradient."""
    gradient = Image.new("RGBA", (size, size))
    draw = ImageDraw.Draw(gradient)
    for y in range(size):
        draw.line([(0, y), (size, y)], fill=lerp(TILE_TOP, TILE_BOTTOM, y / (size - 1)) + (255,))
    mask = Image.new("L", (size, size), 0)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, size - 1, size - 1], radius=radius, fill=255)
    out = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    out.paste(gradient, (0, 0), mask)
    return out


def cylinder(draw, cx, top, width, ell_h, segments, seg_h, gap, edge):
    """Database-style cylinder made of stacked slabs, drawn bottom-up."""
    left, right = cx - width / 2, cx + width / 2
    for i in reversed(range(segments)):
        y = top + i * (seg_h + gap)
        # side band: bottom ellipse + body rectangle
        draw.ellipse([left, y + seg_h - ell_h / 2, right, y + seg_h + ell_h / 2],
                     fill=DISK_SIDE, outline=DISK_EDGE, width=edge)
        draw.rectangle([left, y, right, y + seg_h], fill=DISK_SIDE)
        draw.line([(left, y), (left, y + seg_h)], fill=DISK_EDGE, width=edge)
        draw.line([(right, y), (right, y + seg_h)], fill=DISK_EDGE, width=edge)
        # top face
        draw.ellipse([left, y - ell_h / 2, right, y + ell_h / 2],
                     fill=DISK_TOP, outline=DISK_EDGE, width=edge)


def clock_badge(draw, cx, cy, r, ring, hands, simple):
    draw.ellipse([cx - r - ring, cy - r - ring, cx + r + ring, cy + r + ring], fill=WHITE)
    # darker rim around the amber face for depth
    draw.ellipse([cx - r, cy - r, cx + r, cy + r], fill=AMBER_DARK)
    draw.ellipse([cx - r * 0.9, cy - r * 0.9, cx + r * 0.9, cy + r * 0.9], fill=AMBER)
    # hands: 12 o'clock and about 4 o'clock
    draw.line([(cx, cy), (cx, cy - r * 0.62)], fill=INK, width=hands)
    draw.line([(cx, cy), (cx + r * 0.48, cy + r * 0.28)], fill=INK, width=hands)
    dot = hands * 0.9
    draw.ellipse([cx - dot, cy - dot, cx + dot, cy + dot], fill=INK)
    if not simple:
        for k in range(12):  # hour ticks
            a = math.radians(k * 30)
            inner = r * (0.72 if k % 3 == 0 else 0.78)
            x1, y1 = cx + math.sin(a) * inner, cy - math.cos(a) * inner
            x2, y2 = cx + math.sin(a) * r * 0.86, cy - math.cos(a) * r * 0.86
            draw.line([(x1, y1), (x2, y2)], fill=INK, width=max(1, hands // 3))


def render(size):
    s = size * SUPERSAMPLE
    simple = size <= 24
    img = tile(s, radius=round(s * 0.22))
    draw = ImageDraw.Draw(img)
    if simple:
        cylinder(draw, cx=s * 0.42, top=s * 0.24, width=s * 0.58, ell_h=s * 0.16,
                 segments=2, seg_h=s * 0.20, gap=s * 0.05, edge=max(1, round(s * 0.03)))
        clock_badge(draw, cx=s * 0.70, cy=s * 0.70, r=s * 0.21, ring=s * 0.05,
                    hands=max(2, round(s * 0.055)), simple=True)
    else:
        cylinder(draw, cx=s * 0.43, top=s * 0.22, width=s * 0.56, ell_h=s * 0.15,
                 segments=3, seg_h=s * 0.13, gap=s * 0.045, edge=max(1, round(s * 0.018)))
        clock_badge(draw, cx=s * 0.70, cy=s * 0.70, r=s * 0.19, ring=s * 0.035,
                    hands=max(2, round(s * 0.032)), simple=False)
    return img.resize((size, size), Image.LANCZOS)


def main():
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    images = [render(n) for n in ICO_SIZES]
    ico = OUT_DIR / "StorageChronicle.ico"
    images[-1].save(ico, format="ICO", sizes=[(n, n) for n in ICO_SIZES],
                    append_images=images[:-1])
    render(512).save(OUT_DIR / "StorageChronicle-512.png")
    print(f"wrote {ico} ({', '.join(map(str, ICO_SIZES))} px)")


if __name__ == "__main__":
    main()
