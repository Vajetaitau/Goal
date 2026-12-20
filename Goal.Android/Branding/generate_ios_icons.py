"""Regenerate the original Goal app icon from simple vector geometry (Pillow)."""

import json
from pathlib import Path
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parents[2]
OUTPUT = ROOT / "Goal.iOS" / "Assets.xcassets" / "AppIcon.appiconset"
OUTPUT.mkdir(parents=True, exist_ok=True)
SCALE = 4096 / 108
NAVY, TEAL, PURPLE = "#101B34", "#3CE4CD", "#9D8AF9"
image = Image.new("RGB", (4096, 4096), NAVY)
draw = ImageDraw.Draw(image)


def scaled(point):
    return tuple(round(value * SCALE) for value in point)


def quadratic(start, control, end):
    return [tuple((1-t)**2*start[i] + 2*(1-t)*t*control[i] + t*t*end[i] for i in range(2))
            for t in (step / 80 for step in range(81))]


def cubic(start, first, second, end):
    return [tuple((1-t)**3*start[i] + 3*(1-t)**2*t*first[i] + 3*(1-t)*t*t*second[i] + t**3*end[i]
                  for i in range(2)) for t in (step / 80 for step in range(81))]


def stroke(points, width):
    draw.line([scaled(point) for point in points], fill=NAVY, width=round(width*SCALE), joint="curve")
    radius = width/2
    for x, y in (points[0], points[-1]):
        draw.ellipse([scaled((x-radius, y-radius)), scaled((x+radius, y+radius))], fill=NAVY)


left = quadratic((27, 34), (40, 31), (53, 38)) + [(53, 75)] + quadratic((53, 75), (40, 68), (27, 72))
right = quadratic((55, 38), (68, 31), (81, 34)) + [(81, 72)] + quadratic((81, 72), (68, 68), (55, 75))
draw.polygon([scaled(point) for point in left], fill=TEAL)
draw.polygon([scaled(point) for point in right], fill=PURPLE)
for line in [[(33, 44), (46, 47)], [(33, 53), (46, 56)], [(33, 62), (44, 64)]]:
    stroke(line, 2.7)
question = cubic((64.5, 46), (64.5, 39.5), (75.5, 39.5), (75.5, 46))
question += cubic((75.5, 46), (75.5, 51), (69.5, 51), (69.5, 56))
stroke(question, 3)
draw.ellipse([scaled((67.8, 60.3)), scaled((71.2, 63.7))], fill=NAVY)

master = image.resize((1024, 1024), Image.Resampling.LANCZOS)
master.save(OUTPUT / "AppIcon.png", optimize=True)
entries = [{"idiom": "ios-marketing", "size": "1024x1024", "scale": "1x", "filename": "AppIcon.png"}]
sizes = {"iphone": [(20, 2), (20, 3), (29, 2), (29, 3), (40, 2), (40, 3), (60, 2), (60, 3)],
         "ipad": [(20, 1), (20, 2), (29, 1), (29, 2), (40, 1), (40, 2), (76, 1), (76, 2), (83.5, 2)]}
for idiom, specifications in sizes.items():
    for size, density in specifications:
        pixels = round(size*density)
        name = f"Icon-{pixels}.png"
        master.resize((pixels, pixels), Image.Resampling.LANCZOS).save(OUTPUT / name, optimize=True)
        entries.append({"idiom": idiom, "size": f"{size}x{size}", "scale": f"{density}x", "filename": name})

(OUTPUT / "Contents.json").write_text(json.dumps({"images": entries, "info": {"author": "xcode", "version": 1}}, indent=2) + "\n")
catalog_info = OUTPUT.parent / "Contents.json"
if not catalog_info.exists():
    catalog_info.write_text('{"info":{"author":"xcode","version":1}}\n')
print("Generated opaque native app icons:", OUTPUT)
