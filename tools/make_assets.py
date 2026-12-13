# -*- coding: utf-8 -*-
"""生成 S5A9 WebView2 登录器用的背景大图与 app.ico（全部本地生成，不联网）。"""
import math, random, os
from PIL import Image, ImageDraw, ImageFilter, ImageFont

OUT = r"D:\deepseek work\launcher\S5A9Launcher.Web"
IMG = os.path.join(OUT, "ui", "img")
os.makedirs(IMG, exist_ok=True)
W, H = 1920, 1200
random.seed(20261210)

FONT_CN = r"C:\Windows\Fonts\msyhbd.ttc"
FONT_NUM = r"C:\Windows\Fonts\bahnschrift.ttf"


def vertical_gradient(size, top, bottom):
    w, h = size
    img = Image.new("RGB", (1, h))
    d = ImageDraw.Draw(img)
    for y in range(h):
        t = y / (h - 1)
        d.point((0, y), tuple(int(top[i] + (bottom[i] - top[i]) * t) for i in range(3)))
    return img.resize((w, h), Image.BILINEAR)


def radial_glow(size, center, radius, color, strength=1.0):
    w, h = size
    small = Image.new("L", (w // 4, h // 4), 0)
    d = ImageDraw.Draw(small)
    cx, cy, r = center[0] / 4, center[1] / 4, radius / 4
    steps = 44
    for i in range(steps, 0, -1):
        rr = r * i / steps
        a = int(255 * strength * (1 - i / steps) ** 2.1)
        d.ellipse([cx - rr, cy - rr, cx + rr, cy + rr], fill=a)
    small = small.filter(ImageFilter.GaussianBlur(radius / 12))
    layer = Image.new("RGB", size, color)
    mask = small.resize(size, Image.BILINEAR)
    return layer, mask


def composite_glow(base, center, radius, color, strength=1.0):
    layer, mask = radial_glow(base.size, center, radius, color, strength)
    return Image.composite(layer, base, mask)


def diagonal_ribbon(base, x0, y0, angle_deg, length, width, color, alpha=90, blur=26):
    w, h = base.size
    layer = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    d = ImageDraw.Draw(layer)
    a = math.radians(angle_deg)
    dx, dy = math.cos(a), math.sin(a)
    nx, ny = -dy, dx
    pts = []
    for sgn in (1, -1):
        off = width / 2 * sgn
        pts.append((x0 + nx * off, y0 + ny * off))
        pts.append((x0 + dx * length + nx * off, y0 + dy * length + ny * off))
    poly = [pts[0], pts[1], pts[3], pts[2]]
    d.polygon(poly, fill=color + (alpha,))
    if blur:
        layer = layer.filter(ImageFilter.GaussianBlur(blur))
    return Image.alpha_composite(base.convert("RGBA"), layer)


def noise(size, amount=7):
    w, h = size
    n = Image.new("L", (w // 2, h // 2))
    px = n.load()
    for y in range(h // 2):
        for x in range(w // 2):
            px[x, y] = 128 + random.randint(-amount, amount)
    return n.resize(size, Image.BILINEAR)


def vignette(img, strength=0.72):
    w, h = img.size
    mask = Image.new("L", (w // 4, h // 4), 0)
    d = ImageDraw.Draw(mask)
    d.ellipse([-w // 8, -h // 8, w // 4 + w // 8, h // 4 + h // 8], fill=255)
    mask = mask.filter(ImageFilter.GaussianBlur(w / 28)).resize((w, h), Image.BILINEAR)
    black = Image.new("RGB", (w, h), (0, 0, 0))
    return Image.composite(img, black, mask.point(lambda v: int(255 - strength * 255 + v * strength)))


def make_dark():
    base = vertical_gradient((W, H), (9, 11, 18), (26, 14, 10))
    base = composite_glow(base, (1360, 280), 1250, (58, 40, 16), 1.0)
    base = composite_glow(base, (420, 900), 1100, (34, 16, 46), 0.9)
    base = composite_glow(base, (980, 620), 900, (90, 64, 26), 0.42)
    base = base.convert("RGBA")

    # 三条金色斜带（主视觉）
    base = diagonal_ribbon(base, -260, 1290, -34, 2600, 300, (232, 196, 132), 22, 42)
    base = diagonal_ribbon(base, -260, 1210, -34, 2600, 120, (243, 214, 158), 34, 20)
    base = diagonal_ribbon(base, -260, 1160, -34, 2600, 10, (255, 240, 205), 120, 4)

    # 右侧巨大的 95 水印
    txt = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(txt)
    try:
        f = ImageFont.truetype(FONT_NUM, 620)
        d.text((1150, 470), "95", font=f, fill=(232, 196, 132, 22), stroke_width=2,
               stroke_fill=(232, 196, 132, 26))
    except Exception:
        pass
    base = Image.alpha_composite(base, txt.filter(ImageFilter.GaussianBlur(1)))

    # 光点
    bokeh = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(bokeh)
    for _ in range(90):
        x, y = random.uniform(0, W), random.uniform(0, H)
        r = random.uniform(1.2, 5.5)
        a = random.randint(18, 70)
        d.ellipse([x - r, y - r, x + r, y + r], fill=(255, 230, 178, a))
    base = Image.alpha_composite(base, bokeh.filter(ImageFilter.GaussianBlur(1.6)))

    base = vignette(base.convert("RGB"), 0.78).convert("RGBA")

    # 细网纹
    grid = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(grid)
    for x in range(0, W, 48):
        d.line([(x, 0), (x, H)], fill=(232, 196, 132, 8), width=1)
    for y in range(0, H, 48):
        d.line([(0, y), (W, y)], fill=(232, 196, 132, 8), width=1)
    base = Image.alpha_composite(base, grid)

    base = base.convert("RGB")
    n = noise(base.size, 6)
    base = Image.blend(base, Image.merge("RGB", (n, n, n)), 0.045)
    base.save(os.path.join(IMG, "bg-dark.png"), optimize=True)
    print("bg-dark.png", base.size)


def make_light():
    base = vertical_gradient((W, H), (250, 244, 232), (226, 210, 184))
    base = composite_glow(base, (1400, 240), 1200, (255, 236, 196), 0.9)
    base = composite_glow(base, (380, 940), 1000, (238, 214, 172), 0.7)
    base = base.convert("RGBA")
    base = diagonal_ribbon(base, -260, 1290, -34, 2600, 300, (168, 122, 46), 26, 46)
    base = diagonal_ribbon(base, -260, 1180, -34, 2600, 90, (186, 138, 54), 34, 16)
    txt = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(txt)
    try:
        f = ImageFont.truetype(FONT_NUM, 620)
        d.text((1150, 470), "95", font=f, fill=(150, 104, 32, 14), stroke_width=2,
               stroke_fill=(150, 104, 32, 18))
    except Exception:
        pass
    base = Image.alpha_composite(base, txt)
    base = vignette(base.convert("RGB"), 0.34).convert("RGBA")
    base = base.convert("RGB")
    n = noise(base.size, 5)
    base = Image.blend(base, Image.merge("RGB", (n, n, n)), 0.03)
    base.save(os.path.join(IMG, "bg-light.png"), optimize=True)
    print("bg-light.png", base.size)


def make_icon():
    """金框 + S5A9 字标的方形图标，多尺寸 ico。"""
    S = 512
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    d.rounded_rectangle([8, 8, S - 8, S - 8], radius=96, fill=(18, 14, 10, 255))
    for i in range(28):
        a = 210 - i * 6
        d.rounded_rectangle([8 + i, 8 + i, S - 8 - i, S - 8 - i], radius=96 - i, outline=(232, 196, 132, max(a, 8)), width=1)
    f = ImageFont.truetype(FONT_NUM, 168)
    text = "S5A9"
    bbox = d.textbbox((0, 0), text, font=f)
    tw, th = bbox[2] - bbox[0], bbox[3] - bbox[1]
    d.text(((S - tw) / 2 - bbox[0], (S - th) / 2 - bbox[1] - 18), text, font=f, fill=(238, 204, 140, 255))
    try:
        fc = ImageFont.truetype(FONT_CN, 54)
    except Exception:
        fc = ImageFont.load_default()
    sub = "再战魔界"
    bb = d.textbbox((0, 0), sub, font=fc)
    d.text(((S - (bb[2] - bb[0])) / 2 - bb[0], S - 132), sub, font=fc, fill=(238, 226, 203, 235))
    sizes = [256, 128, 64, 48, 32, 16]
    icons = [img.resize((s, s), Image.LANCZOS) for s in sizes]
    icons[0].save(os.path.join(OUT, "app.ico"), format="ICO",
                  sizes=[(s, s) for s in sizes])
    icons[0].save(os.path.join(IMG, "logo-mark.png"))
    print("app.ico ok")


make_dark()
make_light()
make_icon()
