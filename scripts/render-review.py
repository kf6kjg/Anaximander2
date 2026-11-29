#!/usr/bin/env python3
"""Build an inspectable report from brief-04 native test output and independent fixtures.

Requires the same Pillow prerequisite as the baseline scripts. Never reads operator maps.
"""
import argparse
import html
import json
import shutil
from pathlib import Path
from PIL import Image, ImageChops, ImageDraw

parser = argparse.ArgumentParser()
parser.add_argument('directory', type=Path, help='ANAX_RENDER_REVIEW_DIR used by the tests')
parser.add_argument('--before', type=Path, help='Disposable prior-commit renders for side-by-side comparison')
args = parser.parse_args()
folder = args.directory.resolve()
fixtures = Path(__file__).resolve().parents[1] / 'tests/fixtures/baseline'
metrics = {}
for extension in ('jp2', 'jpg'):
    actual = Image.open(folder / f'texture.{extension}.png').convert('RGB')
    reference = Image.frombytes('RGB', (8, 8), (fixtures / f'texture-{extension}-decoded.rgb').read_bytes())
    reference.save(folder / f'texture.{extension}-reference.png')
    delta = ImageChops.difference(actual, reference)
    metrics[f'{extension}DecodeMaxChannelDelta'] = max(c[1] for c in delta.getextrema())

# This is a geometry reference rasterized by Pillow, not a legacy GDI+ screenshot.
scene = Image.open(folder / 'terrain-linked-prim.png').convert('RGB')
reference = Image.new('RGB', scene.size, (165, 137, 118))
prim = json.loads((fixtures / 'linked-prim.json').read_text())
points = [(int(x * 2), 512 - int(y * 2)) for x, y in prim['expected']['topFaceXY']]
ImageDraw.Draw(reference).polygon(points, fill=(84, 0, 0))
reference.save(folder / 'terrain-linked-prim-reference.png')
delta = ImageChops.difference(scene, reference)
metrics['scenePixelsDifferentFromPillowPolygon'] = sum(pixel != (0, 0, 0) for pixel in (delta.get_flattened_data() if hasattr(delta, 'get_flattened_data') else delta.getdata()))
for name, image in [('scene-crop', scene), ('scene-reference-crop', reference), ('scene-difference-crop', delta)]:
    image.crop((180, 238, 214, 274)).resize((272, 288), Image.Resampling.NEAREST).save(folder / f'{name}.png')

expected = Image.new('RGB', (256, 256), (128, 0, 127))
ImageDraw.Draw(expected).rectangle((0, 0, 255, 127), fill=(200, 200, 200))
expected.save(folder / 'north-up-water-reference.png')
actual = Image.open(folder / 'north-up-water-overlay.png').convert('RGB')
metrics['waterOverlayMaxChannelDelta'] = max(c[1] for c in ImageChops.difference(actual, expected).getextrema())
shutil.copyfile(fixtures / 'quadrants-expected.png', folder / 'quadrants-reference.png')
actual = Image.open(folder / 'zoom-raw.png').convert('RGB')
expected = Image.open(folder / 'quadrants-reference.png').convert('RGB')
metrics['rawQuadrantsMaxChannelDelta'] = max(c[1] for c in ImageChops.difference(actual, expected).getextrema())
(folder / 'comparisons.json').write_text(json.dumps(metrics, indent=2) + '\n')

figures = [
    ('terrain-linked-prim.png', 'Native terrain plus linked prim, at 512 px'),
    ('scene-crop.png', 'Native rotated prim, nearest-neighbor enlargement'),
    ('scene-reference-crop.png', 'Independent geometry with Pillow polygon coverage'),
    ('scene-difference-crop.png', 'Polygon coverage differences, native vs Pillow'),
    ('north-up-water-overlay.png', 'North-up terrain and premultiplied water overlay'),
    ('north-up-water-reference.png', 'Independent water/land reference'),
    ('ocean-overlay.png', 'Ocean source-over overlay'),
    ('zoom-quadrants.png', 'Public zoom tile, north at top'),
    ('zoom-raw.png', 'Lossless full-resolution quadrant cache'),
    ('quadrants-reference.png', 'Brief-01 independent quadrant reference'),
    ('zoom-partial-raw.png', 'Partial update with preserved distant magenta region'),
]
for pattern in ('visibility-*.png', 'parametric-*.png', 'texture-detail-*.png', 'sculpt-*.png', 'mesh-*.png', 'environment-*.png'):
    for path in sorted(folder.glob(pattern)):
        figures.append((path.name, path.stem.replace('-', ' ')))
if args.before:
    prior = args.before.resolve() / 'parametric-shapes-before.png'
    if prior.is_file():
        shutil.copyfile(prior, folder / prior.name)
        if not any(name == prior.name for name, _ in figures):
            figures.append((prior.name, 'Oriented bounds from the starting commit, in a disposable workspace'))
body = ''.join(f'<figure><img src="{name}" alt="{html.escape(label)}"><figcaption>{html.escape(label)}</figcaption></figure>'
               for name, label in figures)
(folder / 'index.html').write_text('''<!doctype html><meta charset="utf-8"><title>Anaximander Linux rendering fixtures</title>
<style>body{font:16px system-ui;max-width:1200px;margin:2rem auto;padding:0 1rem;background:#fafafa;color:#222}
main{display:flex;flex-wrap:wrap;gap:1rem}figure{margin:0;padding:1rem;background:white;border:1px solid #ccc;max-width:512px}
img{max-width:100%;image-rendering:pixelated}figcaption{max-width:32rem}pre{white-space:pre-wrap}</style>
<h1>Linux rendering fixture review</h1><p>Generated synthetic fixtures only. The geometry reference uses Pillow;
there is no captured legacy GDI+ render. Polygon boundary coverage may differ; geometry and interior colors are asserted by tests.
JPEG decoder tolerance is 2 channels, flat JPEG output 3, and analytic linear resampling 1. PNG raw quadrants and opaque/overlay pixels are exact.</p>
<pre>''' + html.escape(json.dumps(metrics, indent=2)) + '</pre><main>' + body + '</main>\n')
print(json.dumps(metrics, indent=2))
print(folder / 'index.html')
