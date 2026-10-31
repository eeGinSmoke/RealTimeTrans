"""Generates the app icon from one set of shapes: icon.svg, icon-small.svg and src/app.ico.

Standard library only, so it runs anywhere with Python 3:  python assets/build_icon.py

The design is a sound wave above two subtitle lines. Sizes up to 24px use a simplified
drawing, because seven thin bars turn to mush at 16px.
"""
import math
import struct
import zlib
from pathlib import Path

ROOT = Path(__file__).resolve().parent
ICO_PATH = ROOT.parent / "src" / "app.ico"

VIEWBOX = 256
START_COLOR = (0x4F, 0x46, 0xE5)  # indigo, top left
END_COLOR = (0x06, 0xB6, 0xD4)    # cyan, bottom right
WHITE = (255, 255, 255)


def bar(center_x, center_y, width, half_height):
    return (center_x - width / 2, center_y - half_height, width, half_height * 2, width / 2)


def line(left, top, width, height):
    return (left, top, width, height, height / 2)


# (x, y, width, height, corner radius), color, opacity
FULL = {
    "background": (12, 12, 232, 232, 52),
    "shapes": [
        *[(bar(x, 92, 14, half), WHITE, 1.0) for x, half in
          [(56, 14), (80, 30), (104, 48), (128, 58), (152, 42), (176, 26), (200, 12)]],
        (line(49, 166, 158, 18), WHITE, 1.0),
        (line(81, 196, 94, 14), WHITE, 0.65),
    ],
}

SMALL = {
    "background": (4, 4, 248, 248, 56),
    "shapes": [
        *[(bar(x, 92, 40, half), WHITE, 1.0) for x, half in [(64, 30), (128, 62), (192, 40)]],
        (line(44, 176, 168, 44), WHITE, 1.0),
    ],
}


def hex_color(color):
    return "#%02X%02X%02X" % color


def write_svg(path, design):
    x, y, w, h, r = design["background"]
    parts = [
        f'<svg xmlns="http://www.w3.org/2000/svg" width="{VIEWBOX}" height="{VIEWBOX}" viewBox="0 0 {VIEWBOX} {VIEWBOX}">',
        '  <defs>',
        f'    <linearGradient id="bg" gradientUnits="userSpaceOnUse" x1="{x}" y1="{y}" x2="{x + w}" y2="{y + h}">',
        f'      <stop offset="0" stop-color="{hex_color(START_COLOR)}"/>',
        f'      <stop offset="1" stop-color="{hex_color(END_COLOR)}"/>',
        '    </linearGradient>',
        '  </defs>',
        f'  <rect x="{x:g}" y="{y:g}" width="{w:g}" height="{h:g}" rx="{r:g}" fill="url(#bg)"/>',
    ]
    for (sx, sy, sw, sh, sr), color, opacity in design["shapes"]:
        extra = "" if opacity == 1.0 else f' fill-opacity="{opacity:g}"'
        parts.append(f'  <rect x="{sx:g}" y="{sy:g}" width="{sw:g}" height="{sh:g}" rx="{sr:g}" fill="{hex_color(color)}"{extra}/>')
    parts.append('</svg>\n')
    path.write_text("\n".join(parts), encoding="utf-8")


def rounded_rect_distance(px, py, rect):
    """Signed distance from a point to a rounded rectangle; negative means inside."""
    x, y, w, h, r = rect
    qx = abs(px - (x + w / 2)) - (w / 2 - r)
    qy = abs(py - (y + h / 2)) - (h / 2 - r)
    outside = math.hypot(max(qx, 0.0), max(qy, 0.0))
    return outside + min(max(qx, qy), 0.0) - r


def render(design, size):
    """Returns RGBA bytes, top row first. Edges are anti-aliased from the distance to each shape."""
    scale = VIEWBOX / size
    bx, by, bw, bh, _ = design["background"]
    pixels = bytearray(size * size * 4)

    for row in range(size):
        py = (row + 0.5) * scale
        for col in range(size):
            px = (col + 0.5) * scale

            alpha = min(1.0, max(0.0, 0.5 - rounded_rect_distance(px, py, design["background"]) / scale))
            if alpha == 0.0:
                continue

            t = min(1.0, max(0.0, ((px - bx) / bw + (py - by) / bh) / 2))
            color = [a + (b - a) * t for a, b in zip(START_COLOR, END_COLOR)]

            for rect, shape_color, opacity in design["shapes"]:
                coverage = opacity * min(1.0, max(0.0, 0.5 - rounded_rect_distance(px, py, rect) / scale))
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
    write_svg(ROOT / "icon.svg", FULL)
    write_svg(ROOT / "icon-small.svg", SMALL)

    frames = []
    for size in (256, 128, 64, 48, 40, 32, 24, 20, 16):
        rgba = render(FULL if size > 24 else SMALL, size)
        # Large frames are PNG to keep the file small; small frames stay DIB for the widest compatibility.
        frames.append((size, encode_png(rgba, size) if size >= 128 else encode_dib(rgba, size)))
        print(f"rendered {size}px")
    write_ico(ICO_PATH, frames)
    print(f"wrote {ICO_PATH} ({ICO_PATH.stat().st_size} bytes)")


if __name__ == "__main__":
    main()
