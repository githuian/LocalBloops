"""Generates src/Telementor/Assets/Telementor.ico, used by the exe, the tray, the overlay and the installer.

    python3 tools/make-icon.py

Same design as docs/telementor-icon.svg (a throttle trace that reads as a T, with the reference lap as its shadow),
on a rounded tile and drawn at each size. Up to 24 px it's a bolder T without the shadow, which would only blur.
Needs nothing but Python 3.
"""
import math
import struct
import zlib
from pathlib import Path

OUT = Path(__file__).resolve().parent.parent / "src" / "Telementor" / "Assets" / "Telementor.ico"
SIZES = (16, 20, 24, 32, 40, 48, 64, 128, 256)
TILE, SHADOW = (0x19, 0x1D, 0x25), (0x35, 0x60, 0x8F)
GREEN = (0x1F, 0xBF, 0x55), (0x4B, 0xF0, 0x7F)  # left, right


def trace(x0, x1, top, bottom, centre, half, r):
    """Flat out, lift, flat out again: the points of the line, on a 1024 x 1024 canvas."""
    def curve(a, b, c):
        return [tuple((1 - t) ** 2 * p + 2 * t * (1 - t) * q + t * t * s for p, q, s in zip(a, b, c))
                for t in (i / 12 for i in range(13))]
    left, right = centre - half, centre + half
    arc = [(centre - half * math.cos(math.pi * i / 24), bottom - half + half * math.sin(math.pi * i / 24))
           for i in range(25)]
    return ([(x0, top)] + curve((left - r, top), (left, top), (left, top + r)) + arc
            + curve((right, top + r), (right, top), (right + r, top)) + [(x1, top)])


def distance(x, y, points):
    best = 1e18
    for (ax, ay), (bx, by) in zip(points, points[1:]):
        dx, dy = bx - ax, by - ay
        length = dx * dx + dy * dy
        t = 0 if length == 0 else max(0.0, min(1.0, ((x - ax) * dx + (y - ay) * dy) / length))
        best = min(best, (x - ax - t * dx) ** 2 + (y - ay - t * dy) ** 2)
    return math.sqrt(best)


def draw(size):
    """Rows of (r, g, b, a), top to bottom."""
    unit = 1024 / size
    small = size <= 24
    line = trace(130, 894, 300, 810, 512, 122, 60) if small else trace(152, 806, 290, 760, 479, 88, 66)
    width = 132 if small else 92
    shadow = [(x + 68, y + 68) for x, y in line]

    def cover(d):  # share of the pixel inside a shape whose edge is d away (negative: inside)
        return max(0.0, min(1.0, 0.5 - d / unit))

    def over(colour, new, alpha):
        return tuple(c + (n - c) * alpha for c, n in zip(colour, new))

    rows = []
    for py in range(size):
        row = []
        for px in range(size):
            x, y = (px + 0.5) * unit, (py + 0.5) * unit
            qx, qy = abs(x - 512) - 292, abs(y - 512) - 292  # tile: 1024 wide, corners of radius 220
            tile = cover(math.hypot(max(qx, 0), max(qy, 0)) + min(max(qx, qy), 0) - 220)
            colour = TILE
            d = distance(x, y, line)
            if not small:
                colour = over(colour, SHADOW, cover(distance(x, y, shadow) - width / 2))
                gap = d - width / 2 - 22
                if abs(x - 479) < 88 and 290 < y < 760:
                    gap = -unit  # no shadow showing through the middle of the T
                colour = over(colour, TILE, cover(gap))
            t = max(0.0, min(1.0, (x - line[0][0]) / (line[-1][0] - line[0][0])))
            colour = over(colour, over(GREEN[0], GREEN[1], t), cover(d - width / 2))
            row.append(tuple(round(c) for c in colour) + (round(tile * 255),))
        rows.append(row)
    return rows


def png(rows):
    size = len(rows)
    raw = b"".join(b"\0" + b"".join(bytes(p) for p in row) for row in rows)

    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b""))


def dib(rows):
    """Classic 32-bit bitmap, which every icon reader understands: header, bottom-up BGRA, 1-bit mask."""
    size = len(rows)
    mask = bytes((size + 31) // 32 * 4 * size)  # all zero: the alpha channel decides
    pixels = b"".join(bytes((b, g, r, a)) for row in reversed(rows) for r, g, b, a in row)
    return struct.pack("<IiiHHIIiiII", 40, size, size * 2, 1, 32, 0, len(pixels) + len(mask), 0, 0, 0, 0) + pixels + mask


def main():
    images = [png(draw(s)) if s >= 256 else dib(draw(s)) for s in SIZES]
    offset = 6 + 16 * len(SIZES)
    header = struct.pack("<HHH", 0, 1, len(SIZES))
    for size, image in zip(SIZES, images):
        header += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(image), offset)
        offset += len(image)
    OUT.write_bytes(header + b"".join(images))
    print(f"Wrote {OUT} ({offset} bytes, sizes: {', '.join(map(str, SIZES))})")


if __name__ == "__main__":
    main()
