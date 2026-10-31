"""Generates the app icon designs: assets/icon-<design>.svg, icon-<design>-small.svg and src/app.ico.

Standard library only, so it runs anywhere with Python 3:

    python assets/build_icon.py            writes every SVG, and app.ico from ACTIVE_DESIGN
    python assets/build_icon.py wink       same, but app.ico comes from the named design

Each design has a full drawing and a simplified one for sizes up to 24px, because thin
details turn to mush at 16px.
"""
import math
import struct
import sys
import zlib
from pathlib import Path

ROOT = Path(__file__).resolve().parent
ICO_PATH = ROOT.parent / "src" / "app.ico"

ACTIVE_DESIGN = "wink"

VIEWBOX = 256
WHITE = (255, 255, 255)
TEAL = (0x0F, 0x76, 0x6E)
GREEN = (0x4A, 0xDE, 0x80)
ROW = (0x3F, 0x3F, 0x46)


def rect(x, y, width, height, radius=0):
    return ("rect", x, y, width, height, radius)


def bar(center_x, center_y, width, half_height):
    return rect(center_x - width / 2, center_y - half_height, width, half_height * 2, width / 2)


def line(left, top, width, height):
    return rect(left, top, width, height, height / 2)


def stroke(x1, y1, x2, y2, width):
    return ("stroke", x1, y1, x2, y2, width)


def polygon(*points):
    return ("polygon", points)


def bars(center_y, width, color, *columns):
    return [(bar(x, center_y, width, half), color, 1.0) for x, half in columns]


def pixel_arrow(x, center_y, block, color, opacity=1.0, right=False):
    """A blocky < or >, like the direction arrows in Minecraft's subtitles."""
    steps = [2, 1, 0, 1, 2]
    if right:
        steps = [2 - step for step in steps]
    return [(rect(x + step * block, center_y + (row - 2.5) * block, block, block), color, opacity)
            for row, step in enumerate(steps)]


# Shapes are (geometry, color, opacity), painted in order over the background gradient.
DESIGNS = {
    # A: a sound wave above two subtitle lines
    "wave": {
        "colors": ((0x4F, 0x46, 0xE5), (0x06, 0xB6, 0xD4)),
        "full": {
            "background": rect(12, 12, 232, 232, 52),
            "shapes": [
                *bars(92, 14, WHITE, (56, 14), (80, 30), (104, 48), (128, 58), (152, 42), (176, 26), (200, 12)),
                (line(49, 166, 158, 18), WHITE, 1.0),
                (line(81, 196, 94, 14), WHITE, 0.65),
            ],
        },
        "small": {
            "background": rect(4, 4, 248, 248, 56),
            "shapes": [
                *bars(92, 40, WHITE, (64, 30), (128, 62), (192, 40)),
                (line(44, 176, 168, 44), WHITE, 1.0),
            ],
        },
    },
    # B: a speech bubble holding a sound wave and a subtitle line
    "bubble": {
        "colors": ((0x34, 0xD3, 0x99), (0x0F, 0x76, 0x6E)),
        "full": {
            "background": rect(12, 12, 232, 232, 52),
            "shapes": [
                (rect(36, 44, 184, 128, 32), WHITE, 1.0),
                (polygon((76, 160), (76, 214), (132, 166)), WHITE, 1.0),
                *bars(92, 12, TEAL, (84, 12), (106, 26), (128, 34), (150, 22), (172, 10)),
                (line(72, 138, 112, 12), TEAL, 1.0),
            ],
        },
        "small": {
            "background": rect(4, 4, 248, 248, 56),
            "shapes": [
                (rect(28, 36, 200, 144, 40), WHITE, 1.0),
                (polygon((68, 164), (68, 232), (136, 172)), WHITE, 1.0),
                *bars(108, 30, TEAL, (78, 24), (128, 46), (178, 30)),
            ],
        },
    },
    # C: Minecraft-style caption rows with blocky direction arrows
    "pixel": {
        "colors": ((0x27, 0x27, 0x2A), (0x09, 0x09, 0x0B)),
        "full": {
            "background": rect(12, 12, 232, 232, 36),
            "shapes": [
                (rect(32, 44, 192, 48), ROW, 1.0),
                *pixel_arrow(42, 68, 6, GREEN),
                (rect(84, 62, 44, 12), WHITE, 1.0),
                (rect(136, 62, 72, 12), WHITE, 1.0),
                (rect(32, 104, 192, 48), ROW, 0.8),
                (rect(48, 122, 60, 12), WHITE, 0.8),
                (rect(116, 122, 40, 12), WHITE, 0.8),
                *pixel_arrow(184, 128, 6, GREEN, 0.8, right=True),
                (rect(32, 164, 192, 48), ROW, 0.5),
                (rect(62, 182, 132, 12), WHITE, 0.4),
            ],
        },
        "small": {
            "background": rect(4, 4, 248, 248, 40),
            "shapes": [
                (rect(24, 40, 208, 80), ROW, 1.0),
                *pixel_arrow(36, 80, 12, GREEN),
                (rect(90, 66, 128, 28), WHITE, 1.0),
                (rect(24, 136, 208, 80), ROW, 0.8),
                (rect(38, 162, 128, 28), WHITE, 0.8),
                *pixel_arrow(184, 176, 12, GREEN, 0.8, right=True),
            ],
        },
    },
    # D: a winking -_^ face whose mouth is a sound wave
    "wink": {
        "colors": ((0xF9, 0x73, 0x16), (0xEC, 0x48, 0x99)),
        "full": {
            "background": rect(12, 12, 232, 232, 52),
            "shapes": [
                (stroke(58, 98, 106, 98, 16), WHITE, 1.0),
                (stroke(150, 112, 174, 80, 16), WHITE, 1.0),
                (stroke(174, 80, 198, 112, 16), WHITE, 1.0),
                *bars(172, 13, WHITE, (84, 12), (106, 26), (128, 38), (150, 24), (172, 12)),
            ],
        },
        "small": {
            "background": rect(4, 4, 248, 248, 56),
            "shapes": [
                (stroke(44, 88, 104, 88, 32), WHITE, 1.0),
                (stroke(146, 112, 176, 64, 30), WHITE, 1.0),
                (stroke(176, 64, 206, 112, 30), WHITE, 1.0),
                *bars(182, 32, WHITE, (78, 18), (128, 42), (178, 26)),
            ],
        },
    },
}


def hex_color(color):
    return "#%02X%02X%02X" % color


def svg_element(geometry, attributes):
    kind = geometry[0]
    if kind == "rect":
        _, x, y, w, h, r = geometry
        corner = f' rx="{r:g}"' if r else ""
        return f'<rect x="{x:g}" y="{y:g}" width="{w:g}" height="{h:g}"{corner} {attributes}/>'
    if kind == "stroke":
        _, x1, y1, x2, y2, width = geometry
        paint = attributes.replace("fill", "stroke")
        return f'<line x1="{x1:g}" y1="{y1:g}" x2="{x2:g}" y2="{y2:g}" stroke-width="{width:g}" stroke-linecap="round" {paint}/>'
    points = " ".join(f"{x:g},{y:g}" for x, y in geometry[1])
    return f'<polygon points="{points}" {attributes}/>'


def write_svg(path, drawing, colors):
    _, x, y, w, h, _ = drawing["background"]
    parts = [
        f'<svg xmlns="http://www.w3.org/2000/svg" width="{VIEWBOX}" height="{VIEWBOX}" viewBox="0 0 {VIEWBOX} {VIEWBOX}">',
        '  <defs>',
        f'    <linearGradient id="bg" gradientUnits="userSpaceOnUse" x1="{x}" y1="{y}" x2="{x + w}" y2="{y + h}">',
        f'      <stop offset="0" stop-color="{hex_color(colors[0])}"/>',
        f'      <stop offset="1" stop-color="{hex_color(colors[1])}"/>',
        '    </linearGradient>',
        '  </defs>',
        "  " + svg_element(drawing["background"], 'fill="url(#bg)"'),
    ]
    for geometry, color, opacity in drawing["shapes"]:
        extra = "" if opacity == 1.0 else f' fill-opacity="{opacity:g}"'
        parts.append("  " + svg_element(geometry, f'fill="{hex_color(color)}"{extra}'))
    parts.append('</svg>\n')
    path.write_text("\n".join(parts), encoding="utf-8")


def distance(px, py, geometry):
    """Signed distance from a point to a shape; negative means inside."""
    kind = geometry[0]
    if kind == "rect":
        _, x, y, w, h, r = geometry
        qx = abs(px - (x + w / 2)) - (w / 2 - r)
        qy = abs(py - (y + h / 2)) - (h / 2 - r)
        return math.hypot(max(qx, 0.0), max(qy, 0.0)) + min(max(qx, qy), 0.0) - r

    if kind == "stroke":
        _, x1, y1, x2, y2, width = geometry
        dx, dy = x2 - x1, y2 - y1
        t = min(1.0, max(0.0, ((px - x1) * dx + (py - y1) * dy) / (dx * dx + dy * dy)))
        return math.hypot(px - x1 - t * dx, py - y1 - t * dy) - width / 2

    points = geometry[1]
    best = float("inf")
    inside = False
    for i, (ax, ay) in enumerate(points):
        bx, by = points[i - 1]
        ex, ey = bx - ax, by - ay
        t = min(1.0, max(0.0, ((px - ax) * ex + (py - ay) * ey) / (ex * ex + ey * ey)))
        best = min(best, math.hypot(px - ax - t * ex, py - ay - t * ey))
        if (ay > py) != (by > py) and px < ax + (py - ay) / (by - ay) * ex:
            inside = not inside
    return -best if inside else best


def render(drawing, colors, size):
    """Returns RGBA bytes, top row first. Edges are anti-aliased from the distance to each shape."""
    scale = VIEWBOX / size
    _, bx, by, bw, bh, _ = drawing["background"]
    pixels = bytearray(size * size * 4)

    for row in range(size):
        py = (row + 0.5) * scale
        for col in range(size):
            px = (col + 0.5) * scale

            alpha = min(1.0, max(0.0, 0.5 - distance(px, py, drawing["background"]) / scale))
            if alpha == 0.0:
                continue

            t = min(1.0, max(0.0, ((px - bx) / bw + (py - by) / bh) / 2))
            color = [a + (b - a) * t for a, b in zip(*colors)]

            for geometry, shape_color, opacity in drawing["shapes"]:
                coverage = opacity * min(1.0, max(0.0, 0.5 - distance(px, py, geometry) / scale))
                if coverage > 0.0:
                    color = [c + (s - c) * coverage for c, s in zip(color, shape_color)]

            i = (row * size + col) * 4
            pixels[i:i + 4] = bytes((round(color[0]), round(color[1]), round(color[2]), round(alpha * 255)))

    return bytes(pixels)


def encode_png(rgba, size):
    def chunk(tag, data):
        body = tag + data
        return struct.pack(">I", len(data)) + body + struct.pack(">I", zlib.crc32(body))

    raw = b"".join(b"\0" + rgba[row * size * 4:(row + 1) * size * 4] for row in range(size))
    return (b"\x89PNG\r\n\x1a\n"
            + chunk(b"IHDR", struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw, 9))
            + chunk(b"IEND", b""))


def encode_dib(rgba, size):
    """The classic ICO frame: BITMAPINFOHEADER, bottom-up BGRA, then an AND mask (unused with alpha)."""
    header = struct.pack("<IiiHHIIiiII", 40, size, size * 2, 1, 32, 0, size * size * 4, 0, 0, 0, 0)
    rows = []
    for row in range(size - 1, -1, -1):
        data = bytearray(rgba[row * size * 4:(row + 1) * size * 4])
        data[0::4], data[2::4] = data[2::4], data[0::4]
        rows.append(bytes(data))
    mask_stride = ((size + 31) // 32) * 4
    return header + b"".join(rows) + bytes(mask_stride * size)


def write_ico(path, frames):
    """frames: (size, encoded bytes), largest first, so anything reading only frame 0 gets the sharpest."""
    directory = struct.pack("<HHH", 0, 1, len(frames))
    offset = 6 + 16 * len(frames)
    entries = b""
    for size, data in frames:
        dimension = 0 if size == 256 else size
        entries += struct.pack("<BBBBHHII", dimension, dimension, 0, 0, 1, 32, len(data), offset)
        offset += len(data)
    path.write_bytes(directory + entries + b"".join(data for _, data in frames))


def main():
    active = sys.argv[1] if len(sys.argv) > 1 else ACTIVE_DESIGN
    if active not in DESIGNS:
        sys.exit(f"Unknown design {active!r}. Choose from: {', '.join(DESIGNS)}")

    for name, design in DESIGNS.items():
        write_svg(ROOT / f"icon-{name}.svg", design["full"], design["colors"])
        write_svg(ROOT / f"icon-{name}-small.svg", design["small"], design["colors"])

    design = DESIGNS[active]
    frames = []
    for size in (256, 128, 64, 48, 40, 32, 24, 20, 16):
        rgba = render(design["full"] if size > 24 else design["small"], design["colors"], size)
        # Large frames are PNG to keep the file small; small frames stay DIB for the widest compatibility.
        frames.append((size, encode_png(rgba, size) if size >= 128 else encode_dib(rgba, size)))
    write_ico(ICO_PATH, frames)
    print(f"wrote {ICO_PATH} from design '{active}' ({ICO_PATH.stat().st_size} bytes)")


if __name__ == "__main__":
    main()
