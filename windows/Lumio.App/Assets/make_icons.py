"""Draws the Lumio mark (a lit sheet lifting off a screen) and writes svg, ico and png files.
Run: python make_icons.py      Needs Pillow."""
from pathlib import Path
from PIL import Image, ImageDraw, ImageChops
import struct, io

HERE = Path(__file__).resolve().parent
DESIGN = HERE.parents[2] / "design"
GRID = 64.0
SCREEN = (10, 111, 105)     # the screen left behind
SHEET = (57, 197, 187)      # the lit sheet
EDGE = (196, 244, 239)      # light on its upper edge

# Corner points and radii on the 64 grid. The sheet shares its lower left with the screen and leans away.
SCREEN_PTS = [(5, 22), (49, 22), (49, 57), (5, 57)]
SHEET_PTS = [(22.5, 6), (61, 6), (50.5, 42), (12, 42)]


def rounded(points, radius):
    """Returns (line-to, control, end) triples: each corner becomes a quadratic curve."""
    out = []
    n = len(points)
    for i in range(n):
        (px, py), (cx, cy), (nx, ny) = points[i - 1], points[i], points[(i + 1) % n]
        a = ((px - cx) ** 2 + (py - cy) ** 2) ** 0.5
        b = ((nx - cx) ** 2 + (ny - cy) ** 2) ** 0.5
        out.append(((cx + (px - cx) * radius / a, cy + (py - cy) * radius / a), (cx, cy),
                    (cx + (nx - cx) * radius / b, cy + (ny - cy) * radius / b)))
    return out


def svg_path(corners):
    d = []
    for i, (s, c, e) in enumerate(corners):
        d.append(f"{'M' if i == 0 else 'L'}{s[0]:.2f} {s[1]:.2f}Q{c[0]:.2f} {c[1]:.2f} {e[0]:.2f} {e[1]:.2f}")
    return "".join(d) + "Z"


def polygon(corners, k):
    pts = []
    for s, c, e in corners:
        for i in range(17):
            t = i / 16
            pts.append((k * ((1 - t) ** 2 * s[0] + 2 * t * (1 - t) * c[0] + t * t * e[0]),
                        k * ((1 - t) ** 2 * s[1] + 2 * t * (1 - t) * c[1] + t * t * e[1])))
    return pts


def grow(points, by):
    """Moves every edge outwards, used for the gap between sheet and screen."""
    n, lines = len(points), []
    for i in range(n):
        (x1, y1), (x2, y2) = points[i], points[(i + 1) % n]
        l = ((x2 - x1) ** 2 + (y2 - y1) ** 2) ** 0.5
        nx, ny = (y2 - y1) / l, -(x2 - x1) / l
        lines.append((x1 + nx * by, y1 + ny * by, x2 - x1, y2 - y1))
    out = []
    for i in range(n):
        x1, y1, dx1, dy1 = lines[i - 1]
        x2, y2, dx2, dy2 = lines[i]
        t = ((x2 - x1) * dy2 - (y2 - y1) * dx2) / (dx1 * dy2 - dy1 * dx2)
        out.append((x1 + dx1 * t, y1 + dy1 * t))
    return out


def render(size, gap, edge=True):
    ss = 16 if size <= 64 else 4
    px = size * ss
    k = px / GRID
    mask = lambda pts, r: _fill(px, polygon(rounded(pts, r), k))
    screen = ImageChops.subtract(mask(SCREEN_PTS, 8), mask(grow(SHEET_PTS, gap), 7 + gap))
    sheet = mask(SHEET_PTS, 7)
    img = Image.new("RGBA", (px, px), SCREEN + (0,))
    img.paste(Image.new("RGBA", (px, px), SCREEN + (255,)), mask=screen)
    img.paste(Image.new("RGBA", (px, px), SHEET + (255,)), mask=sheet)
    if edge:
        lower = [(x - 0.29 * 2.2 * 1, y + 2.6) for x, y in SHEET_PTS]
        lit = ImageChops.subtract(sheet, mask(lower, 7))
        top = Image.new("L", (px, px), 0)
        ImageDraw.Draw(top).rectangle([0, 0, px, int(14 * k)], fill=255)
        img.paste(Image.new("RGBA", (px, px), EDGE + (255,)), mask=ImageChops.multiply(lit, top))
    # Premultiplied box filter keeps edges free of dark fringes.
    return img.convert("RGBa").resize((size, size), Image.BOX).convert("RGBA")


def _fill(px, pts):
    m = Image.new("L", (px, px), 0)
    ImageDraw.Draw(m).polygon(pts, fill=255)
    return m


def write_ico(path, images):
    head, body, offset = struct.pack("<HHH", 0, 1, len(images)), b"", 6 + 16 * len(images)
    for im in images:
        buf = io.BytesIO()
        im.save(buf, "PNG", optimize=True)
        data, s = buf.getvalue(), im.width % 256
        head += struct.pack("<BBBBHHII", s, s, 0, 0, 1, 32, len(data), offset)
        body += data
        offset += len(data)
    path.write_bytes(head + body)


def main():
    gap = 3
    sheet, screen = rounded(SHEET_PTS, 7), rounded(SCREEN_PTS, 8)
    cut = rounded(grow(SHEET_PTS, gap), 7 + gap)
    c = lambda rgb: "#%02X%02X%02X" % rgb
    (HERE / "lumio.svg").write_text(f'''<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64">
  <mask id="m"><path fill="#fff" d="M0 0H64V64H0Z"/><path d="{svg_path(cut)}"/></mask>
  <path fill="{c(SCREEN)}" mask="url(#m)" d="{svg_path(screen)}"/>
  <path fill="{c(SHEET)}" d="{svg_path(sheet)}"/>
</svg>
''', encoding="utf-8")
    small = lambda s: 5 if s <= 20 else 4 if s <= 32 else 3
    write_ico(HERE / "lumio.ico", [render(s, small(s), s >= 48) for s in (16, 20, 24, 32, 40, 48, 64, 96, 128, 256)])
    for s in (32, 64, 256):
        render(s, small(s), s >= 48).save(HERE / f"lumio-{s}.png")
    DESIGN.mkdir(exist_ok=True)
    render(1024, 3).save(DESIGN / "icon-1024.png")


if __name__ == "__main__":
    main()
