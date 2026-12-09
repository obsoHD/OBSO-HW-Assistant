"""Builds src/ObsoHwAssistant/Assets/app.ico (exe, window and installer icon).

The original CPU Mode bar chart, redrawn in the OBSO Digital style: a steel-dark
tile like the knight's armour, a violet rim, and three rising bars in the OBSO
violets with a soft neon glow. Sizes up to 24 px use a simpler drawing with
fatter bars so they stay readable.

    python tools/make-app-icon.py                       # writes the icon
    python tools/make-app-icon.py <out.ico> <preview-dir> # also writes previews

Needs Pillow. The tray icon is drawn live by Tray/IconArt.cs, not from this file.
"""
import sys
from PIL import Image, ImageDraw, ImageFilter

S = 1024  # master size; every icon size is downsampled from it


def lerp(a, b, t):
    return tuple(round(a[i] + (b[i] - a[i]) * t) for i in range(len(a)))


def vgrad(w, h, top, bottom):
    g = Image.new("RGBA", (w, h))
    px = g.load()
    for y in range(h):
        c = lerp(top, bottom, y / max(1, h - 1))
        for x in range(w):
            px[x, y] = c
    return g


def rounded_mask(w, h, r, box=None):
    m = Image.new("L", (w, h), 0)
    ImageDraw.Draw(m).rounded_rectangle(box or (0, 0, w - 1, h - 1), r, fill=255)
    return m


def master(small=False):
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    inset = 24
    r = 230
    tile_box = (inset, inset, S - 1 - inset, S - 1 - inset)

    # Steel-dark tile, like the knight's armour: a touch lighter at the top.
    tile = vgrad(S, S, (44, 42, 50, 255), (16, 15, 19, 255))
    img.paste(tile, (0, 0), rounded_mask(S, S, r, tile_box))

    # Violet rim, brighter at the top-left like the logo's shield edge.
    rim = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(rim)
    d.rounded_rectangle(tile_box, r, outline=(139, 61, 255, 255), width=12 if not small else 28)
    shade = vgrad(S, S, (255, 255, 255, 255), (255, 255, 255, 110))
    rim.putalpha(Image.composite(rim.getchannel("A"), Image.new("L", (S, S), 0), shade.getchannel("A").point(lambda a: a)))
    img = Image.alpha_composite(img, rim)

    # Three rising bars, violet neon: lavender -> violet -> deep violet glow.
    bars = [
        (230, 600, (201, 166, 255), (139, 92, 246)),
        (430, 430, (181, 140, 255), (124, 58, 237)),
        (630, 250, (167, 112, 255), (109, 40, 217)),
    ]
    bw, bottom, br = 170, 800, 52
    if small:
        # Fewer, fatter pixels at 16-24 px: wider, taller bars and less rounding.
        bars = [(150, 560, *bars[0][2:]), (400, 360, *bars[1][2:]), (650, 160, *bars[2][2:])]
        bw, bottom, br = 220, 870, 40
    glow = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    gd = ImageDraw.Draw(glow)
    for x, top, c1, _ in bars:
        gd.rounded_rectangle((x - 20, top - 20, x + bw + 20, bottom + 20), br + 20, fill=c1 + (150,))
    glow = glow.filter(ImageFilter.GaussianBlur(46))
    if not small:
        img = Image.alpha_composite(img, glow)

    for x, top, c1, c2 in bars:
        h = bottom - top
        bar = vgrad(bw, h, c1 + (255,), c2 + (255,))
        layer = Image.new("RGBA", (S, S), (0, 0, 0, 0))
        layer.paste(bar, (x, top), rounded_mask(bw, h, br))
        img = Image.alpha_composite(img, layer)
        # Glossy highlight down the left edge of each bar.
        hl = Image.new("RGBA", (S, S), (0, 0, 0, 0))
        ImageDraw.Draw(hl).rounded_rectangle((x + 22, top + 22, x + 48, bottom - 40), 13, fill=(255, 255, 255, 70))
        if not small:
            img = Image.alpha_composite(img, hl)
    return img


def build(out_ico, preview_dir=None):
    big, small = master(False), master(True)
    sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
    frames = [(small if s <= 24 else big).resize((s, s), Image.LANCZOS) for s in sizes]
    frames[-1].save(out_ico, format="ICO", sizes=[(s, s) for s in sizes], append_images=frames[:-1])
    if preview_dir:
        sheet = Image.new("RGBA", (sum(sizes) + 20 * len(sizes) + 20, 300), (20, 20, 19, 255))
        x = 20
        for f in frames:
            sheet.paste(f, (x, 280 - f.size[1]), f)
            x += f.size[0] + 20
        sheet.save(preview_dir + "/sheet.png")
        big.resize((256, 256), Image.LANCZOS).save(preview_dir + "/new256.png")


if __name__ == "__main__":
    out = sys.argv[1] if len(sys.argv) > 1 else "src/ObsoHwAssistant/Assets/app.ico"
    build(out, sys.argv[2] if len(sys.argv) > 2 else None)
