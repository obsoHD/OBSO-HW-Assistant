"""Builds src/ObsoHwAssistant/Assets/app.ico (exe, window and installer icon).

The original CPU Mode bar chart in OBSO colours, drawn like a Windows 11 icon:
a dark squircle tile, three flat bars and one lavender-to-violet gradient.

Every size is drawn on its own pixel grid (geometry rounded to whole pixels of that size,
rendered 8x and box-filtered down), so small icons stay crisp instead of being blurry
reductions of the 256 px art.
"""
import sys
import numpy as np
from PIL import Image, ImageFilter

SS = 8  # supersampling factor


def hex_rgb(h):
    h = h.lstrip("#")
    return np.array([int(h[i:i + 2], 16) for i in (0, 2, 4)], dtype=np.float64)


TILE_TOP, TILE_BOTTOM = hex_rgb("2B2932"), hex_rgb("141317")
BAR_A, BAR_B = hex_rgb("C9B8FF"), hex_rgb("7A35F0")  # lavender -> OBSO violet


def squircle_mask(n, x0, y0, x1, y1, exp=5.0):
    """Superellipse |x|^e + |y|^e <= 1 inside the box, as a float mask on an n x n canvas."""
    yy, xx = np.mgrid[0:n, 0:n].astype(np.float64) + 0.5
    cx, cy = (x0 + x1) / 2, (y0 + y1) / 2
    rx, ry = (x1 - x0) / 2, (y1 - y0) / 2
    v = np.abs((xx - cx) / rx) ** exp + np.abs((yy - cy) / ry) ** exp
    return (v <= 1.0).astype(np.float64)


def rrect_mask(n, x0, y0, x1, y1, r):
    yy, xx = np.mgrid[0:n, 0:n].astype(np.float64) + 0.5
    r = max(0.0, min(r, (x1 - x0) / 2, (y1 - y0) / 2))
    qx = np.maximum(np.maximum(x0 + r - xx, xx - (x1 - r)), 0)
    qy = np.maximum(np.maximum(y0 + r - yy, yy - (y1 - r)), 0)
    inside = (xx >= x0) & (xx <= x1) & (yy >= y0) & (yy <= y1)
    return (inside & (qx * qx + qy * qy <= r * r + 1e-9)).astype(np.float64)


def over(dst_rgb, dst_a, src_rgb, src_a):
    """Porter-Duff source-over with straight alpha (arrays HxWx3 and HxW)."""
    out_a = src_a + dst_a * (1 - src_a)
    safe = np.where(out_a > 0, out_a, 1)
    out_rgb = (src_rgb * src_a[..., None] + dst_rgb * (dst_a * (1 - src_a))[..., None]) / safe[..., None]
    return out_rgb, out_a


def render(size):
    n = size * SS
    u = size / 256.0  # one design unit in target pixels

    def px(v):  # design units -> whole target pixels -> supersampled pixels
        return round(v * u) * SS

    rgb = np.zeros((n, n, 3))
    a = np.zeros((n, n))

    # Tile: full bleed at tiny sizes, a small inset above.
    inset = 0 if size <= 24 else max(SS, px(10))
    tile = squircle_mask(n, inset, inset, n - inset, n - inset)
    t = (np.mgrid[0:n, 0:n][0] / n)[..., None]
    tile_rgb = TILE_TOP * (1 - t) + TILE_BOTTOM * t
    rgb, a = over(rgb, a, tile_rgb, tile)

    if size >= 32:
        # Hairline edge: a quiet light rim at the top fading out, a dark one all round.
        line = max(SS, px(1.5))
        inner = squircle_mask(n, inset + line, inset + line, n - inset - line, n - inset - line)
        rim = np.clip(tile - inner, 0, 1)
        fade = np.clip(1 - t[..., 0] * 1.8, 0, 1)
        rgb, a = over(rgb, a, np.ones((n, n, 3)) * 255, rim * 0.10 * fade)
        rgb, a = over(rgb, a, np.zeros((n, n, 3)), rim * 0.35 * (1 - fade))

    # Bars on a whole-pixel grid.
    if size <= 16:
        w, gap, base, hs = 3, 1, 13, (4, 7, 10)
    elif size <= 20:
        w, gap, base, hs = 4, 1, 16, (5, 9, 13)
    elif size <= 24:
        w, gap, base, hs = 4, 2, 19, (6, 10, 15)
    else:
        w = max(2, round(40 * u))
        gap = max(1, round(20 * u))
        base = round(198 * u)
        hs = tuple(round(h * u) for h in (54, 94, 134))
    total = 3 * w + 2 * gap
    x0 = (size - total) // 2 + (1 if (size - total) % 2 and size >= 48 else 0)
    r = 0 if size <= 20 else min(w / 2, 10 * u) * SS

    bars = np.zeros((n, n))
    for i, h in enumerate(hs):
        bx = (x0 + i * (w + gap)) * SS
        bars = np.maximum(bars, rrect_mask(n, bx, (base - h) * SS, bx + w * SS, base * SS, r))

    if size >= 48:
        # A soft contact shadow, barely there: depth without glow.
        sh = Image.fromarray((bars * 255).astype(np.uint8)).filter(ImageFilter.GaussianBlur(6 * u * SS))
        sh = np.roll(np.asarray(sh, dtype=np.float64) / 255, int(4 * u * SS), axis=0)
        rgb, a = over(rgb, a, np.zeros((n, n, 3)), sh * 0.45 * tile)

    # One diagonal gradient across all bars (top-left lavender -> bottom-right violet).
    yy, xx = np.mgrid[0:n, 0:n].astype(np.float64)
    gx0, gx1 = x0 * SS, (x0 + total) * SS
    gy0, gy1 = (base - max(hs)) * SS, base * SS
    g = ((xx - gx0) / (gx1 - gx0) * 0.55 + (yy - gy0) / (gy1 - gy0) * 0.45)
    g = np.clip(g, 0, 1)[..., None]
    bar_rgb = BAR_A * (1 - g) + BAR_B * g
    rgb, a = over(rgb, a, bar_rgb, bars)

    # Box-filter down to the target size.
    rgb_p = (rgb * a[..., None]).reshape(size, SS, size, SS, 3).mean(axis=(1, 3))
    a_d = a.reshape(size, SS, size, SS).mean(axis=(1, 3))
    rgb_d = np.where(a_d[..., None] > 0, rgb_p / np.maximum(a_d, 1e-9)[..., None], 0)
    out = np.dstack([np.clip(rgb_d, 0, 255), np.clip(a_d * 255, 0, 255)]).round().astype(np.uint8)
    return Image.fromarray(out, "RGBA")


SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]


def build(out_ico, preview_dir=None):
    frames = [render(s) for s in SIZES]
    frames[-1].save(out_ico, format="ICO", sizes=[(s, s) for s in SIZES], append_images=frames[:-1])
    if preview_dir:
        for bg_name, bg in (("dark", (32, 32, 32, 255)), ("light", (243, 243, 243, 255))):
            sheet = Image.new("RGBA", (sum(SIZES) + 24 * (len(SIZES) + 1), 300), bg)
            x = 24
            for f in frames:
                sheet.alpha_composite(f, (x, 280 - f.size[1]))
                x += f.size[0] + 24
            sheet.save(f"{preview_dir}/sheet-{bg_name}.png")
        # Small sizes enlarged with nearest-neighbour, to judge the pixels.
        zoom = Image.new("RGBA", (16 * 8 + 24 * 8 + 32 * 8 + 4 * 24, 32 * 8 + 48), (32, 32, 32, 255))
        x = 24
        for f in frames[:1] + frames[2:4]:
            z = f.resize((f.size[0] * 8, f.size[1] * 8), Image.NEAREST)
            zoom.alpha_composite(z, (x, 24))
            x += z.size[0] + 24
        zoom.save(f"{preview_dir}/zoom-small.png")
        frames[-1].save(f"{preview_dir}/icon-256.png")


if __name__ == "__main__":
    # python tools/make-app-icon.py [out.ico] [preview-dir]   (needs Pillow and NumPy)
    out = sys.argv[1] if len(sys.argv) > 1 else "src/ObsoHwAssistant/Assets/app.ico"
    build(out, sys.argv[2] if len(sys.argv) > 2 else None)
