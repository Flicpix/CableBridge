"""Generates CableBridge icons: PC .ico, Android mipmaps and notification icon."""
from PIL import Image, ImageDraw, ImageFilter
import os

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
S = 1024


def lerp(a, b, t):
    return tuple(int(round(a[i] + (b[i] - a[i]) * t)) for i in range(3))


def make_gradient(size, c1, c2, diagonal=True):
    small = 128
    g = Image.new("RGB", (small, small))
    px = g.load()
    for y in range(small):
        for x in range(small):
            t = ((x + y) / (2 * small - 2)) if diagonal else (y / (small - 1))
            px[x, y] = lerp(c1, c2, t)
    return g.resize((size, size), Image.BICUBIC)


def draw_icon():
    # Background gradient: deep ocean blue -> indigo
    img = make_gradient(S, (14, 116, 144), (49, 46, 129)).convert("RGBA")

    # Soft radial highlight in the top-left
    highlight = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    hd = ImageDraw.Draw(highlight)
    hd.ellipse((-250, -350, 650, 550), fill=(125, 211, 252, 70))
    highlight = highlight.filter(ImageFilter.GaussianBlur(110))
    img = Image.alpha_composite(img, highlight)

    # Glowing ring
    ring = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    rd = ImageDraw.Draw(ring)
    rd.ellipse((150, 150, S - 150, S - 150), outline=(165, 243, 252, 150), width=34)
    glow = ring.filter(ImageFilter.GaussianBlur(34))
    img = Image.alpha_composite(img, glow)
    img = Image.alpha_composite(img, glow)
    del rd

    d = ImageDraw.Draw(img)

    # Two opposing arrows: top (download / from PC) cyan, bottom (upload) emerald
    cyan = (56, 189, 248, 255)
    cyan_hi = (125, 211, 252, 255)
    green = (52, 211, 153, 255)
    green_hi = (110, 231, 183, 255)

    t = 64  # stroke thickness

    # top arrow pointing right
    y1 = 414
    d.line([(316, y1), (636, y1)], fill=cyan, width=t)
    d.ellipse((316 - t // 2, y1 - t // 2, 316 + t // 2, y1 + t // 2), fill=cyan)
    d.polygon([(596, y1 - 122), (750, y1), (596, y1 + 122)], fill=cyan)
    d.line([(330, y1 - 12), (600, y1 - 12)], fill=cyan_hi, width=14)

    # bottom arrow pointing left
    y2 = 610
    d.line([(388, y2), (708, y2)], fill=green, width=t)
    d.ellipse((708 - t // 2, y2 - t // 2, 708 + t // 2, y2 + t // 2), fill=green)
    d.polygon([(428, y2 - 122), (274, y2), (428, y2 + 122)], fill=green)
    d.line([(424, y2 - 12), (694, y2 - 12)], fill=green_hi, width=14)

    # Rounded-square mask
    mask = Image.new("L", (S, S), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, S - 1, S - 1), radius=236, fill=255)
    out = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    out.paste(img, (0, 0), mask)
    return out


def draw_notification_icon(size=96):
    """White monochrome glyph on transparent background."""
    scale = 4
    W = size * scale
    img = Image.new("RGBA", (W, W), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    white = (255, 255, 255, 255)
    t = int(W * 0.085)
    y1 = int(W * 0.36)
    d.line([(int(W * 0.22), y1), (int(W * 0.62), y1)], fill=white, width=t)
    d.polygon([(int(W * 0.58), y1 - int(W * 0.15)), (int(W * 0.80), y1), (int(W * 0.58), y1 + int(W * 0.15))], fill=white)
    y2 = int(W * 0.64)
    d.line([(int(W * 0.38), y2), (int(W * 0.78), y2)], fill=white, width=t)
    d.polygon([(int(W * 0.42), y2 - int(W * 0.15)), (int(W * 0.20), y2), (int(W * 0.42), y2 + int(W * 0.15))], fill=white)
    return img.resize((size, size), Image.LANCZOS)


def main():
    icon = draw_icon()

    # ---- PC icon (.ico, multi-resolution) ----
    ico_path = os.path.join(ROOT, "pc", "CableBridge", "app.ico")
    os.makedirs(os.path.dirname(ico_path), exist_ok=True)
    sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
    icon.save(ico_path, format="ICO", sizes=[(s, s) for s in sizes])
    print("saved", ico_path)

    # ---- Logo png ----
    logo_path = os.path.join(ROOT, "dist", "logo.png")
    os.makedirs(os.path.dirname(logo_path), exist_ok=True)
    icon.resize((512, 512), Image.LANCZOS).save(logo_path)
    print("saved", logo_path)

    # ---- Android launcher icons ----
    res = os.path.join(ROOT, "android", "app", "res")
    mips = {
        "mipmap-mdpi": 48,
        "mipmap-hdpi": 72,
        "mipmap-xhdpi": 96,
        "mipmap-xxhdpi": 144,
        "mipmap-xxxhdpi": 192,
    }
    for folder, sz in mips.items():
        d = os.path.join(res, folder)
        os.makedirs(d, exist_ok=True)
        p = os.path.join(d, "ic_launcher.png")
        icon.resize((sz, sz), Image.LANCZOS).save(p)
        print("saved", p)

    # ---- Android notification small icon ----
    d = os.path.join(res, "drawable-xxhdpi")
    os.makedirs(d, exist_ok=True)
    p = os.path.join(d, "ic_stat_cablebridge.png")
    draw_notification_icon(96).save(p)
    print("saved", p)


if __name__ == "__main__":
    main()
