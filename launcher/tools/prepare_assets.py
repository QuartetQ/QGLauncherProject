"""Подготовка ассетов лаунчера из ресурсов промо-сайта.

Запуск:  python tools/prepare_assets.py
Требования: pillow, fonttools, brotli.
"""

from __future__ import annotations

import tempfile
import urllib.request
from pathlib import Path

from fontTools.ttLib import TTFont
from fontTools.varLib.instancer import instantiateVariableFont
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parents[1]
SITE = ROOT.parent
SRC_IMG = SITE / "assets" / "img"
OUT_IMG = ROOT / "Assets" / "Images"
OUT_FONT = ROOT / "Assets" / "Fonts"
CACHE = Path(tempfile.gettempdir()) / "ftb-fonts"

FONT_URLS = {
    "oswald-var.ttf": "https://raw.githubusercontent.com/google/fonts/main/ofl/oswald/Oswald%5Bwght%5D.ttf",
    "inter-var.ttf": "https://raw.githubusercontent.com/google/fonts/main/ofl/inter/Inter%5Bopsz,wght%5D.ttf",
    "jetbrains-var.ttf": "https://raw.githubusercontent.com/google/fonts/main/ofl/jetbrainsmono/JetBrainsMono%5Bwght%5D.ttf",
}


def ensure_fonts() -> None:
    CACHE.mkdir(parents=True, exist_ok=True)
    for name, url in FONT_URLS.items():
        dst = CACHE / name
        if not dst.exists():
            print(f"download {name}")
            urllib.request.urlretrieve(url, dst)


def font_instance(src: Path, axes: dict[str, float], out: Path) -> str:
    font = TTFont(src)
    instance = instantiateVariableFont(font, axes, updateFontNames=True)
    instance.save(out)
    family = instance["name"].getDebugName(1)
    print(f"{out.name}: {family}")
    return family or out.stem


def make_fonts() -> None:
    ensure_fonts()
    OUT_FONT.mkdir(parents=True, exist_ok=True)

    font_instance(CACHE / "oswald-var.ttf", {"wght": 600}, OUT_FONT / "oswald-semibold.ttf")
    font_instance(CACHE / "oswald-var.ttf", {"wght": 700}, OUT_FONT / "oswald-bold.ttf")

    for weight, suffix in ((400, "regular"), (500, "medium"), (600, "semibold")):
        font_instance(
            CACHE / "inter-var.ttf",
            {"wght": weight, "opsz": 14},
            OUT_FONT / f"inter-{suffix}.ttf",
        )

    font_instance(CACHE / "jetbrains-var.ttf", {"wght": 400}, OUT_FONT / "jetbrains-mono-regular.ttf")
    font_instance(CACHE / "jetbrains-var.ttf", {"wght": 500}, OUT_FONT / "jetbrains-mono-medium.ttf")


def jpeg(src: Path, out: Path, width: int, quality: int = 88) -> None:
    img = Image.open(src).convert("RGB")
    if img.width > width:
        height = round(img.height * width / img.width)
        img = img.resize((width, height), Image.Resampling.LANCZOS)
    img.save(out, "JPEG", quality=quality, optimize=True, progressive=True)
    print(f"{out.name}: {img.width}x{img.height}, {out.stat().st_size // 1024} KB")


def make_images() -> None:
    OUT_IMG.mkdir(parents=True, exist_ok=True)

    jpeg(SRC_IMG / "hero-night.png", OUT_IMG / "hero-night.jpg", 1920, 90)
    jpeg(SRC_IMG / "church.webp", OUT_IMG / "news-church.jpg", 960, 86)
    jpeg(SRC_IMG / "gallery-02.webp", OUT_IMG / "news-bunker.jpg", 960, 86)
    jpeg(SRC_IMG / "gallery-05.webp", OUT_IMG / "news-village.jpg", 960, 86)
    jpeg(SRC_IMG / "gallery-03.webp", OUT_IMG / "news-cannibal.jpg", 960, 86)

    # Иконка приложения: лаймовый знак на тёмном квадрате со скруглением.
    logo = Image.open(SRC_IMG / "logo-mark.png").convert("RGBA")
    size = 256
    canvas = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    card = Image.new("RGBA", (size, size), (9, 12, 7, 255))
    mask = Image.new("L", (size, size), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, size - 1, size - 1), radius=40, fill=255)
    canvas.paste(card, (0, 0), mask)

    logo_size = 184
    logo = logo.resize((logo_size, logo_size), Image.Resampling.LANCZOS)
    canvas.alpha_composite(logo, ((size - logo_size) // 2, (size - logo_size) // 2))

    icon_png = OUT_IMG / "ftb-icon.png"
    canvas.save(icon_png)
    canvas.save(
        OUT_IMG / "ftb.ico",
        sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)],
    )
    print(f"{icon_png.name} + ftb.ico")


if __name__ == "__main__":
    make_fonts()
    make_images()
