"""Same-threshold non-white pixel analysis for studio window captures."""
import json
import sys
from pathlib import Path

from PIL import Image


def percent_non_white(image, left, top, right, bottom):
    width, height = image.size
    left = max(0, left)
    top = max(0, top)
    right = min(width, right)
    bottom = min(height, bottom)
    if right <= left or bottom <= top:
        return 0.0
    pixels = image.load()
    total = 0
    non_white = 0
    for y in range(top, bottom):
        for x in range(left, right):
            r, g, b = pixels[x, y][:3]
            total += 1
            if r < 245 or g < 245 or b < 245:
                non_white += 1
    return round(non_white * 100.0 / total, 2) if total else 0.0


def analyze(path):
    image = Image.open(path).convert("RGB")
    width, height = image.size
    title_bottom = min(44, height)
    return {
        "path": str(path),
        "size": [width, height],
        "titleNonWhite": percent_non_white(image, 1, 0, width - 1, title_bottom),
        "contentNonWhite": percent_non_white(image, 1, title_bottom, width - 1, height),
        "allNonWhite": percent_non_white(image, 0, 0, width, height),
    }


if __name__ == "__main__":
    print(json.dumps([analyze(Path(item)) for item in sys.argv[1:]], ensure_ascii=False, indent=2))
