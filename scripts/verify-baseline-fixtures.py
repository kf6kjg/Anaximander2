#!/usr/bin/env python3
"""Validate fixture integrity and reference decodes, not the application port."""
import hashlib
import json
import math
from pathlib import Path
import struct
import unittest
from PIL import Image

FIXTURES = Path(__file__).resolve().parents[1] / 'tests/fixtures/baseline'

class BaselineFixtures(unittest.TestCase):
    def test_integrity(self):
        manifest = json.loads((FIXTURES / 'manifest.json').read_text())
        for name, digest in manifest['sha256'].items():
            with self.subTest(file=name):
                self.assertEqual(hashlib.sha256((FIXTURES / name).read_bytes()).hexdigest(), digest)

    def test_terrain_layout(self):
        data = (FIXTURES / 'terrain.f64le').read_bytes()
        self.assertEqual(len(data), 256 * 256 * 8)
        # Independent corner/interior witnesses detect stride and axis transposition.
        for x, y, expected in [(0, 0, 10), (0, 255, 41.875), (255, 0, 137.5),
                               (255, 255, 169.375), (13, 29, 20.125)]:
            self.assertEqual(struct.unpack_from('<d', data, 8 * (x * 256 + y))[0], expected)

    def test_linked_geometry(self):
        prim = json.loads((FIXTURES / 'linked-prim.json').read_text())
        # Independent planar rotation oracle for the Z-only fixture.
        root, child, expected = prim['root'], prim['child'], prim['expected']
        def angle(q):
            return 2 * math.atan2(q[2], q[3])
        def rotate(x, y, theta):
            return (x * math.cos(theta) - y * math.sin(theta),
                    x * math.sin(theta) + y * math.cos(theta))
        dx, dy = rotate(*child['position'][:2], angle(root['rotationXYZW']))
        pos = [root['groupPosition'][0] + dx, root['groupPosition'][1] + dy,
               root['groupPosition'][2] + child['position'][2]]
        for actual, target in zip(pos, expected['worldPosition']):
            self.assertAlmostEqual(actual, target)
        theta = angle(root['rotationXYZW']) + angle(child['rotationXYZW'])
        for actual, target in zip([0, 0, math.sin(theta / 2), math.cos(theta / 2)], expected['worldRotationXYZW']):
            self.assertAlmostEqual(actual, target)
        sx, sy, _ = child['scale']
        for corner, target in zip([(-sx/2, -sy/2), (-sx/2, sy/2), (sx/2, sy/2), (sx/2, -sy/2)], expected['topFaceXY']):
            x, y = rotate(*corner, theta)
            self.assertAlmostEqual(pos[0] + x, target[0])
            self.assertAlmostEqual(pos[1] + y, target[1])

    def test_north_is_image_top(self):
        with Image.open(FIXTURES / 'quadrants-expected.png') as parent:
            self.assertEqual(parent.size, (16, 16))
            for key, point, color in [('nw', (2, 2), (255, 0, 0)), ('ne', (10, 2), (0, 255, 0)),
                                      ('sw', (2, 10), (0, 0, 255)), ('se', (10, 10), (255, 255, 0))]:
                self.assertEqual(parent.getpixel(point), color)
                with Image.open(FIXTURES / (key + '.png')) as tile:
                    self.assertEqual(tile.size, (8, 8))
                    self.assertEqual(tile.tobytes(), bytes(color) * 64)

    def test_texture_decode(self):
        with Image.open(FIXTURES / 'texture-source.png') as source:
            original = source.tobytes()
        for ext in ('jpg', 'jp2'):
            with self.subTest(codec=ext), Image.open(FIXTURES / ('texture.' + ext)) as texture:
                self.assertEqual(texture.size, (8, 8))
                rgb = texture.convert('RGB').tobytes()
                self.assertEqual(rgb, (FIXTURES / ('texture-' + ext + '-decoded.rgb')).read_bytes())
                self.assertLessEqual(max(abs(a - b) for a, b in zip(rgb, original)), 2 if ext == 'jpg' else 0)

    def test_overlay_alpha(self):
        with Image.open(FIXTURES / 'overlay.png') as overlay:
            background = Image.new('RGBA', overlay.size, (0, 0, 255, 255))
            blended = Image.alpha_composite(background, overlay)
            self.assertEqual(blended.tobytes(), bytes([0, 0, 255, 255, 128, 0, 127, 255,
                                                      0, 255, 0, 255, 0, 0, 255, 255]))

if __name__ == '__main__':
    unittest.main(verbosity=2)
