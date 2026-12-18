"""Draws assets/attention.ico: the tray icon's blue disc with a white "!", in every size Windows asks for.

Run: python assets/make-icon.py   (needs Pillow)
"""
from pathlib import Path
from PIL import Image, ImageDraw

BLUE = (0x2F, 0x81, 0xF7, 255)   # AccentBrush in App.xaml, and the tray icon's "unread" colour
DARK = (0x1F, 0x6F, 0xEB, 255)
SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]


def draw(size: int) -> Image.Image:
    scale = 8                      # draw large, then shrink: smooth edges at every size
    s = size * scale
    image = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(image)
    pad = s * 0.03
    d.ellipse([pad, pad, s - pad, s - pad], fill=BLUE, outline=DARK, width=max(1, round(s * 0.03)))

    # The "!" is two shapes, not a font glyph, so it looks the same on every PC. It is a little wider at small sizes.
    half = s * (0.085 if size <= 24 else 0.07)
    cx = s / 2
    d.rounded_rectangle([cx - half, s * 0.20, cx + half, s * 0.60], radius=half, fill="white")
    dot = half * 1.15
    d.ellipse([cx - dot, s * 0.72 - dot, cx + dot, s * 0.72 + dot], fill="white")
    return image.resize((size, size), Image.LANCZOS)


if __name__ == "__main__":
    target = Path(__file__).with_name("attention.ico")
    images = [draw(size) for size in SIZES]
    images[-1].save(target, format="ICO", append_images=images[:-1], sizes=[(n, n) for n in SIZES])
    print(f"wrote {target} ({target.stat().st_size} bytes)")
