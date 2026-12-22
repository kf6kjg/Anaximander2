"""Checks of the measurement code on synthetic inputs with known answers. Run: python3 -m unittest discover -s eng/fidelity -p 'test_*.py'"""
import contextlib
import io
import json
import shutil
import struct
import tempfile
import unittest
from pathlib import Path

import numpy as np
from PIL import Image

import fidmetrics as m
import measure
from fidcolour import ciede2000, srgb_to_lab
from fidglb import Terrain, read_terrain


def smooth_tile(size=128, seed=3):
    """A deterministic smooth colour field, so bilinear resampling error stays small."""
    rng = np.random.default_rng(seed)
    coarse = rng.uniform(40, 200, size=(9, 9, 3))
    rows = np.linspace(0, 8, size)
    return m.bilinear(coarse, rows[:, None] * np.ones((1, size)), np.ones((size, 1)) * rows[None, :])


def spec(**changes):
    base = {"name": "t", "region": [1, 1], "eye": [128, 128, 300], "heading": 0, "pitchDown": 90, "fov": 60}
    return {**base, **changes}


def render(tile, camera, width, height, ground_z=0.0, heights=None):
    """What a straight-down camera sees of a flat (or height-field) region painted with `tile`: the test's own forward model."""
    rays = camera.rays(width, height)
    with np.errstate(divide="ignore", invalid="ignore"):
        t = (ground_z - camera.eye[2]) / rays[..., 2]
    x, y = camera.eye[0] + t * rays[..., 0], camera.eye[1] + t * rays[..., 1]
    return m.tile_sample(tile, np.clip(x, 0, 255.999), np.clip(y, 0, 255.999)), (x >= 0) & (x < 256) & (y >= 0) & (y < 256)


def glb_bytes(positions, terrain_indices, water_indices, png):
    """A minimal ADR 0058 terrain content: terrain and water primitives sharing one vertex array, plus the drape image."""
    blob = b""
    views, accessors = [], []

    def add(data, kind, component, count, **extra):
        nonlocal blob
        blob += b"\0" * (-len(blob) % 4)
        views.append({"buffer": 0, "byteOffset": len(blob), "byteLength": len(data)})
        accessors.append({"bufferView": len(views) - 1, "componentType": component, "count": count, "type": kind, **extra})
        blob += data

    add(np.asarray(positions, dtype="<f4").tobytes(), "VEC3", 5126, len(positions))
    add(np.asarray(terrain_indices, dtype="<u2").tobytes(), "SCALAR", 5123, len(terrain_indices))
    add(np.asarray(water_indices, dtype="<u2").tobytes(), "SCALAR", 5123, len(water_indices))
    blob += b"\0" * (-len(blob) % 4)
    views.append({"buffer": 0, "byteOffset": len(blob), "byteLength": len(png)})
    blob += png
    blob += b"\0" * (-len(blob) % 4)
    document = {"asset": {"version": "2.0"}, "meshes": [{"primitives": [
        {"attributes": {"POSITION": 0}, "indices": 1}, {"attributes": {"POSITION": 0}, "indices": 2}]}],
        "accessors": accessors, "bufferViews": views, "buffers": [{"byteLength": len(blob)}], "images": [{"bufferView": len(views) - 1}]}
    text = json.dumps(document).encode()
    text += b" " * (-len(text) % 4)
    body = struct.pack("<I4s", len(text), b"JSON") + text + struct.pack("<I4s", len(blob), b"BIN\0") + blob
    return struct.pack("<4sII", b"glTF", 2, 12 + len(body)) + body


def ramp_terrain_glb(slope=10.0, water=5.0, size=256):
    """Height = slope * x / size on a 3 x 3 vertex grid (an exact plane); a water quad at `water`; a solid drape."""
    positions, grid = [], np.linspace(0, size, 3)
    for gy in grid:
        for gx in grid:
            positions.append([gx, slope * gx / size, -gy])
    indices = []
    for row in range(2):
        for col in range(2):
            a = row * 3 + col
            indices += [a, a + 1, a + 3, a + 1, a + 4, a + 3]
    quad = [[0, water, 0], [size, water, 0], [size, water, -size], [0, water, -size]]
    positions += quad
    buffer = io.BytesIO()
    Image.new("RGB", (4, 4), (10, 20, 30)).save(buffer, "PNG")
    return glb_bytes(positions, indices, [9, 10, 11, 9, 11, 12], buffer.getvalue())


class CameraTests(unittest.TestCase):
    def test_a_ray_through_a_pixel_hits_the_point_that_projects_back_to_it(self):
        camera = m.Camera(spec(eye=[40, 60, 120], heading=70, pitchDown=35))
        width, height = 320, 180
        rays = camera.rays(width, height)
        for row, col in ((0, 0), (90, 160), (179, 319), (30, 250)):
            point = camera.eye + 50.0 * rays[row, col]
            cols, rows, depth = camera.project(point[None], width, height)
            self.assertAlmostEqual(float(cols[0]), col, places=6)
            self.assertAlmostEqual(float(rows[0]), row, places=6)
            self.assertGreater(depth[0], 0)

    def test_straight_down_has_north_up_and_east_right_and_a_vertical_field_of_view_of_fov(self):
        camera = m.Camera(spec())
        cols, rows, _ = camera.project(np.array([[128.0, 128 + 10, 0], [128 + 10, 128.0, 0]]), 160, 90)
        self.assertLess(rows[0], 44.5)  # north of the centre is higher in the image
        self.assertGreater(cols[1], 79.5)  # east is to the right
        # 60 degrees vertical at 300 m sees 2 * 300 * tan(30) metres top to bottom.
        top = camera.eye + camera.rays(160, 90)[0, 80] * (300 / 1.0)
        self.assertAlmostEqual(float(top[1] - 128), 300 * np.tan(np.radians(30)) * (1 - 1 / 90), delta=0.5)

    def test_regions_are_offset_when_the_frame_is_another_region(self):
        camera = m.Camera(spec(region=[2, 1], eye=[10, 20, 30]), region=(1, 1))
        np.testing.assert_allclose(camera.eye, [266, 20, 30])


class DetailEnergyTests(unittest.TestCase):
    def sine(self, wavelength, amplitude, n=512, step=0.5):
        x = (np.arange(n) + 0.5) * step
        return amplitude * np.sin(2 * np.pi * x / wavelength)[None, :] * np.ones((n, 1))

    def test_a_sine_lands_in_its_band_with_rms_amplitude(self):
        energy = m.detail_energy(self.sine(5.0, 10.0) + 50, 0.5)
        self.assertAlmostEqual(energy["4-8"], 10 / np.sqrt(2), delta=0.4)
        self.assertLess(energy["1-2"] + energy["2-4"] + energy["8-12"], 0.5)
        self.assertAlmostEqual(energy["1-12"], energy["4-8"], delta=0.5)

    def test_flat_and_slow_fields_have_no_detail(self):
        self.assertEqual(m.detail_energy(np.full((256, 256), 70.0), 0.5)["1-12"], 0.0)
        self.assertLess(m.detail_energy(self.sine(60.0, 20.0), 0.5)["1-12"], 0.6)

    def test_the_band_follows_the_wavelength(self):
        for wavelength, band in ((1.5, "1-2"), (3.0, "2-4"), (10.0, "8-12")):
            energy = m.detail_energy(self.sine(wavelength, 8.0), 0.5)
            self.assertEqual(max(("1-2", "2-4", "4-8", "8-12"), key=energy.get), band, wavelength)


class CompareTests(unittest.TestCase):
    def setUp(self):
        self.tile = smooth_tile()
        self.camera = m.Camera(spec())
        self.heights = np.zeros((256, 256))

    def compare(self, shot, **extra):
        return m.compare_topdown(self.tile, shot, self.camera, self.heights, None, **extra)

    def test_a_shot_rendered_from_the_tile_matches_it(self):
        shot, inside = render(self.tile, self.camera, 640, 360)
        self.assertTrue(inside[180, 320])
        result = self.compare(shot)
        self.assertEqual(result["visible_area_selected_m2"], 65536.0)
        self.assertLess(result["pixel_de"]["p95"], 0.6)
        self.assertLess(result["cell_de"]["p95"], 0.3)
        self.assertLess(result["region_mean_de"], 0.1)
        self.assertEqual(result["cells"], 1024)

    def test_a_colour_cast_is_measured_as_that_cast(self):
        shot, _ = render(self.tile, self.camera, 640, 360)
        cast = np.clip(shot + np.array([12.0, -6.0, 9.0]), 0, 255)
        result = self.compare(cast)
        expected = float(np.median(ciede2000(srgb_to_lab(self.tile.reshape(-1, 3)), srgb_to_lab(np.clip(self.tile.reshape(-1, 3) + [12, -6, 9], 0, 255)))))
        self.assertAlmostEqual(result["pixel_de"]["median"], expected, delta=0.3)
        self.assertGreater(result["region_mean_de"], 2.0)

    def test_a_misregistered_camera_scores_worse(self):
        shot, _ = render(self.tile, self.camera, 640, 360)
        off = m.Camera(spec(eye=[128 + 6, 128, 300]))
        good = self.compare(shot)["cell_de"]["median"]
        bad = m.compare_topdown(self.tile, shot, off, self.heights, None)["cell_de"]["median"]
        self.assertGreater(bad, 5 * good + 1.0)

    def test_heights_move_the_registration(self):
        # A raised plateau seen from 300 m appears displaced; with the heights supplied the comparison still registers it.
        heights = np.full((256, 256), 40.0)
        shot, _ = render(self.tile, m.Camera(spec(eye=[100, 100, 300])), 640, 360, ground_z=40.0)
        right = m.compare_topdown(self.tile, shot, m.Camera(spec(eye=[100, 100, 300])), heights, None)["cell_de"]["median"]
        wrong = m.compare_topdown(self.tile, shot, m.Camera(spec(eye=[100, 100, 300])), np.zeros((256, 256)), None)["cell_de"]["median"]
        self.assertLess(right, 0.4)
        self.assertGreater(wrong, right + 0.5)

    def test_masks_and_boxes_select_land_water_and_area(self):
        heights = np.zeros((256, 256))
        heights[:, 128:] = 10.0   # east half is land, west half is under water at 5 m
        shot, _ = render(self.tile, self.camera, 640, 360)
        land = m.compare_topdown(self.tile, shot, self.camera, heights, 5.0, mask="land")
        water = m.compare_topdown(self.tile, shot, self.camera, heights, 5.0, mask="water")
        boxed = m.compare_topdown(self.tile, shot, self.camera, heights, 5.0, mask="land", box=[128, 0, 192, 64])
        self.assertAlmostEqual(land["region_area_selected_m2"], 128 * 256)
        self.assertAlmostEqual(water["region_area_selected_m2"], 128 * 256)
        self.assertAlmostEqual(boxed["visible_area_selected_m2"], 64 * 64)

    def test_deterministic(self):
        shot, _ = render(self.tile, self.camera, 320, 180)
        self.assertEqual(measure.dump(self.compare(shot)), measure.dump(self.compare(shot)))


class SparkleTests(unittest.TestCase):
    """The water seam scores base colour only, so the 2D tile's baked sparkles are left out of the score."""

    def setUp(self):
        # A 512 px tile of flat, depth-shaded water (a smooth gradient: the local median must not take it for glint), and the page's shot of the
        # same water without sparkles; then the tile with a scatter of sparkles, each a bright core with a JPEG-like skirt.
        ramp = np.linspace(60, 90, 512)
        self.clean = np.stack([np.full((512, 512), 20.0), ramp[None, :] * np.ones((512, 1)), np.full((512, 512), 140.0)], axis=-1)
        self.sparkly = self.clean.copy()
        rng = np.random.default_rng(7)
        self.centres = [(int(r), int(c)) for r, c in rng.integers(20, 492, size=(300, 2))]
        for r, c in self.centres:
            self.sparkly[r, c] = [255, 255, 235]
            for dr, dc, weight in ((0, 1, 0.5), (0, -1, 0.5), (1, 0, 0.5), (-1, 0, 0.5), (1, 1, 0.25), (-1, -1, 0.25), (1, -1, 0.25), (-1, 1, 0.25)):
                self.sparkly[r + dr, c + dc] = self.clean[r + dr, c + dc] * (1 - weight) + np.array([255, 255, 235]) * weight
        self.camera = m.Camera(spec(eye=[128, 128, 300]))
        self.heights = np.full((256, 256), -5.0)   # all under water at 0 m
        self.shot, _ = render(self.clean, self.camera, 640, 360)

    def score(self, tile, **extra):
        return m.compare_topdown(tile, self.shot, self.camera, self.heights, 0.0, mask="water", **extra)

    def test_the_mask_finds_every_sparkle_and_its_halo_and_nothing_else(self):
        found = m.sparkle_mask(self.sparkly)
        self.assertTrue(all(found[r + dr, c + dc] for r, c in self.centres for dr in (-3, 0, 3) for dc in (-3, 0, 3)))
        # Away from every sparkle (more than the grown halo plus the median window) nothing is masked.
        near = np.zeros_like(found)
        for r, c in self.centres:
            near[max(0, r - 12):r + 13, max(0, c - 12):c + 13] = True
        self.assertFalse(found[~near].any())
        # No more than the grown 3 x 3 blobs' area (9 x 9 each), and most of it (the blobs overlap a little).
        self.assertLessEqual(found.sum(), len(self.centres) * 81)
        self.assertGreater(found.sum(), len(self.centres) * 60)

    def test_flat_water_and_its_depth_gradient_are_not_masked(self):
        self.assertFalse(m.sparkle_mask(self.clean).any())
        result = self.score(self.clean, sparkles={})
        self.assertEqual(result["sparkles"]["left_out_m2"], 0.0)
        self.assertEqual(result["visible_area_selected_m2"], self.score(self.clean)["visible_area_selected_m2"])
        self.assertLess(result["region_mean_de"], 0.1)

    def test_leaving_the_sparkles_out_scores_the_base_colour(self):
        plain = self.score(self.sparkly)
        masked = self.score(self.sparkly, sparkles={})
        self.assertGreater(plain["region_mean_de"], 0.2)      # the sparkles show as a difference without the mask
        self.assertLess(masked["region_mean_de"], 0.1)        # and are gone with it
        self.assertLess(masked["region_mean_de"], plain["region_mean_de"] / 3)
        self.assertGreater(masked["sparkles"]["left_out_m2"], 0.0)
        self.assertLess(masked["sparkles"]["left_out_fraction"], 0.2)   # the mask leaves most of the water in
        self.assertAlmostEqual(masked["visible_area_selected_m2"] + masked["sparkles"]["left_out_m2"], plain["visible_area_selected_m2"], delta=1.0)

    def test_a_base_colour_difference_still_shows_with_the_sparkles_left_out(self):
        darker = np.clip(self.shot - 12.0, 0, 255)
        result = m.compare_topdown(self.sparkly, darker, self.camera, self.heights, 0.0, mask="water", sparkles={})
        self.assertGreater(result["region_mean_de"], 2.0)

    def test_without_the_option_the_score_is_unchanged(self):
        self.assertNotIn("sparkles", self.score(self.sparkly))

    def test_the_command_line_takes_the_option(self):
        with tempfile.TemporaryDirectory() as folder:
            parsed = []
            original = measure.compare
            measure.compare = lambda *args, **kwargs: parsed.append((args, kwargs)) or {}
            try:
                for extra in ([], ["--sparkles", "--sparkle-threshold", "10", "--sparkle-grow", "2"]):
                    with contextlib.redirect_stdout(io.StringIO()):
                        measure.main(["compare", "--maps", folder, "--preset", "water-down-1010-1000", "--image", "x.png", "--mask", "water", *extra])
            finally:
                measure.compare = original
        self.assertIsNone(parsed[0][0][-1])
        self.assertEqual(parsed[1][0][-1], {"threshold": 10.0, "window": 13, "grow": 2})


class WaterTests(unittest.TestCase):
    def test_water_patch_recovers_the_painted_colour_and_area(self):
        camera = m.Camera(spec(eye=[60, 128, 60], heading=90, pitchDown=30))
        water = {"height": 20.0, "centre": [128, 128], "radius": 10}
        rays = camera.rays(480, 270)
        t = (20.0 - camera.eye[2]) / rays[..., 2]
        x, y = camera.eye[0] + t * rays[..., 0], camera.eye[1] + t * rays[..., 1]
        shot = np.full((270, 480, 3), 200.0)
        shot[np.hypot(x - 128, y - 128) <= 10] = [80, 120, 200]
        patch = m.water_patch(shot, camera, water)
        np.testing.assert_allclose(patch["mean_rgb"], [80, 120, 200], atol=1e-9)
        self.assertAlmostEqual(patch["std_L"], 0.0, places=9)
        self.assertGreater(patch["pixels"], 1000)

    def test_a_bank_in_front_hides_the_patch(self):
        camera = m.Camera(spec(eye=[60, 128, 40], heading=90, pitchDown=10))
        water = {"height": 20.0, "centre": [128, 128], "radius": 10}
        shot = np.full((270, 480, 3), 100.0)
        open_view = m.water_patch(shot, camera, water, np.zeros((256, 256)))
        banked = np.zeros((256, 256))
        banked[:, 90:100] = 60.0
        self.assertGreater(open_view["pixels"], 0)
        self.assertEqual(m.water_patch(shot, camera, water, banked)["mean_rgb"], None)

    def test_bed_contrast_is_the_ciede2000_of_the_mean_colours(self):
        image = np.full((20, 40, 3), 90.0)
        image[:, :20] = [110, 100, 90]
        result = m.bed_contrast(image, [0, 0, 20, 20], [20, 0, 40, 20])
        expected = float(ciede2000(srgb_to_lab(np.array([110.0, 100, 90])), srgb_to_lab(np.array([90.0, 90, 90]))))
        self.assertAlmostEqual(result["delta_e2000"], expected, places=9)
        self.assertGreater(result["delta_L"], 0)


class DepthTests(unittest.TestCase):
    def test_colour_by_depth_bins_follow_the_heights(self):
        heights = np.tile(np.linspace(19.0, 9.0, 256), (256, 1))   # water at 20 m: depth 1 to 11 m, deeper to the east
        tile = np.zeros((256, 256, 3), dtype=np.uint8)
        tile[:] = np.array([200, 200, 200])
        tile[:, 128:] = [10, 20, 30]
        rows = m.depth_colour(tile, heights, 20.0)
        shallow, deep = rows[0], rows[-1]
        self.assertEqual(shallow["mean_rgb"], [200.0, 200.0, 200.0])
        self.assertEqual(deep["mean_rgb"], [10.0, 20.0, 30.0])
        self.assertTrue(all(row["samples"] >= 50 for row in rows))


class BandTests(unittest.TestCase):
    def test_each_colour_dominates_its_height_range(self):
        heights = np.tile(np.linspace(0.5, 59.5, 256), (256, 1))
        colours = np.array([[60, 80, 40], [90, 100, 50], [130, 110, 80], [200, 200, 200]], dtype=float)
        tile = colours[np.digitize(heights, [15, 30, 45])].astype(np.uint8)
        tile = np.repeat(np.repeat(tile, 2, axis=0), 2, axis=1)  # a 512 px tile
        for given in (colours, None):
            result = m.band_altitudes(tile, heights, None, textures_rgb=given)
            self.assertEqual(len(result["colours"]), 4)
            means = [entry["mean_height"] for entry in result["colours"]]
            for got, want in zip(means, (7.5, 22.5, 37.5, 52.5)):
                self.assertAlmostEqual(got, want, delta=1.0)
            self.assertEqual(result["dominant_colour_by_2m_height"]["10-12"], 0)
            self.assertEqual(result["dominant_colour_by_2m_height"]["34-36"], 2)
            self.assertEqual(result["dominant_colour_by_2m_height"]["56-58"], 3)


class GlbAndCliTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory(prefix="anax-fidelity-test-")
        self.root = Path(self.directory.name)
        (self.root / "3d").mkdir()

    def tearDown(self):
        self.directory.cleanup()

    def write_glb(self, name="1-1040-1010-0123456789abcdef.glb"):
        (self.root / "3d" / name).write_bytes(ramp_terrain_glb())
        (self.root / "3d" / "tileset.json").write_text(json.dumps({"root": {"children": [{"content": {"uri": name}}]}}))
        return self.root / "3d" / name

    @unittest.skipUnless(shutil.which("node") and (Path(__file__).parent.parent / "map-demo/vendor/basis/basisu_transcoder_module_st.wasm").is_file(),
                         "needs Node and python3 eng/vendor-basis.py")
    def test_a_ktx2_drape_is_read_and_a_damaged_one_is_refused(self):
        data = (Path(__file__).parent.parent / "map-demo/testdata/two-colours.ktx2").read_bytes()
        picture = Terrain(None, None, None, data).drape()
        self.assertEqual(picture.size, (16, 8))
        for x, colour in ((1, (20, 30, 120)), (14, (230, 130, 20))):
            self.assertTrue(all(abs(a - b) <= 3 for a, b in zip(picture.getpixel((x, 4)), colour)))
        with self.assertRaises(ValueError):
            Terrain(None, None, None, data[:200]).drape()

    def test_the_terrain_reader_gives_the_plane_the_water_height_and_the_drape(self):
        terrain = read_terrain(self.write_glb())
        self.assertAlmostEqual(terrain.water_height, 5.0)
        heights = terrain.heights()
        self.assertFalse(np.isnan(heights).any())
        self.assertAlmostEqual(float(heights[100, 0]), 10 * 0.5 / 256, places=5)        # x = 0.5 m
        self.assertAlmostEqual(float(heights[200, 255]), 10 * 255.5 / 256, places=4)    # x = 255.5 m
        self.assertEqual(terrain.drape().size, (4, 4))

    def test_the_command_line_pipeline_on_a_synthetic_region(self):
        self.write_glb()
        tile = smooth_tile(512).astype(np.uint8)
        Image.fromarray(tile).save(self.root / "map-1-1040-1010-objects.png")
        presets = measure.load_presets()
        camera = m.Camera(presets["land-down-1040-1010"])
        heights = read_terrain(self.root / "3d" / "1-1040-1010-0123456789abcdef.glb").heights()
        # Render with the ramp's own heights: each pixel's ray against the tilted plane, by fixed-point iteration.
        rays = camera.rays(400, 225)
        x, y = camera.eye[0] + 0 * rays[..., 0], camera.eye[1] + 0 * rays[..., 1]
        for _ in range(8):
            z = m.height_sample(heights, np.clip(x, 0, 255.9), np.clip(y, 0, 255.9))
            t = (z - camera.eye[2]) / rays[..., 2]
            x, y = camera.eye[0] + t * rays[..., 0], camera.eye[1] + t * rays[..., 1]
        shot = m.tile_sample(tile, np.clip(x, 0, 255.9), np.clip(y, 0, 255.9)).round().astype(np.uint8)
        Image.fromarray(shot).save(self.root / "shot.png")
        result = measure.compare(self.root, "land-down-1040-1010", self.root / "shot.png", "land")
        self.assertLess(result["cell_de"]["median"], 1.0)
        self.assertEqual(result["cells"], 512)  # the ramp is above the 5 m water for the east half only
        stats = measure.tile_stats(self.root)
        self.assertEqual(list(stats), ["1040,1010"])
        self.assertIn("1-12", stats["1040,1010"]["detail_energy"])
        self.assertEqual(measure.dump(measure.tile_stats(self.root)), measure.dump(stats))

    def test_the_presets_file_is_the_page_table(self):
        presets = measure.load_presets()
        self.assertIn("water-p30", presets)
        self.assertEqual(presets["water-p30"]["pitchDown"], 30)
        self.assertTrue(all("eyeGrid" in entry for entry in presets.values()))

    def test_the_capture_guide_lists_every_preset_with_its_numbers(self):
        guide = (Path(__file__).resolve().parents[2] / "docs" / "fidelity-capture.md").read_text()
        for name, entry in measure.load_presets().items():
            row = next((line for line in guide.splitlines() if line.startswith(f"| `{name}` |")), None)
            self.assertIsNotNone(row, f"{name} is missing from docs/fidelity-capture.md")
            eye = ", ".join(f"{v:g}" for v in entry["eye"])
            self.assertIn(f"| {eye} | {entry['heading']:g} | {entry['pitchDown']:g} |", row, name)


if __name__ == "__main__":
    unittest.main()
