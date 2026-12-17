"""Land and water fidelity metrics (section 4).

Everything here is deterministic numpy arithmetic on images and on a region's height field; nothing needs a grid. Coordinates are a
region's local metres (x east, y north, z up) and an image row 0 is north for a 2D tile. Colours are stored sRGB, compared as CIEDE2000
in Lab (colour.py).
"""
import math

import numpy as np

from fidcolour import ciede2000, lab_to_srgb, srgb_to_lab

REGION = 256.0
BANDS = ((1.0, 2.0), (2.0, 4.0), (4.0, 8.0), (8.0, 12.0))  # wavelengths in metres: the 1-12 m band, split


def bilinear(image, rows, cols):
    """Bilinear samples of image (H, W, C) at fractional pixel-centre coordinates (clamped at the edges)."""
    height, width = image.shape[:2]
    r = np.clip(rows, 0, height - 1)
    c = np.clip(cols, 0, width - 1)
    r0, c0 = np.floor(r).astype(np.intp), np.floor(c).astype(np.intp)
    r1, c1 = np.minimum(r0 + 1, height - 1), np.minimum(c0 + 1, width - 1)
    fr, fc = (r - r0)[..., None], (c - c0)[..., None]
    return (image[r0, c0] * (1 - fr) * (1 - fc) + image[r0, c1] * (1 - fr) * fc
            + image[r1, c0] * fr * (1 - fc) + image[r1, c1] * fr * fc)


def tile_sample(tile, lx, ly):
    """A 2D region tile (covers 256 m, row 0 north) sampled at region-local (lx, ly)."""
    height, width = tile.shape[:2]
    return bilinear(np.asarray(tile, dtype=np.float64), (REGION - ly) / REGION * height - 0.5, lx / REGION * width - 0.5)


def height_sample(heights, lx, ly):
    """A 1 m height grid (row 0 north, 256 x 256) sampled at region-local (lx, ly)."""
    size = heights.shape[0]
    scale = size / REGION
    return bilinear(heights[..., None], (REGION - ly) * scale - 0.5, lx * scale - 0.5)[..., 0]


def ground_grid(step):
    """Region-local (lx, ly) of every sample centre of a step-metre grid over the region, row 0 north."""
    n = int(round(REGION / step))
    centres = (np.arange(n) + 0.5) * step
    lx, ly = np.meshgrid(centres, REGION - centres)
    return lx, ly


class Camera:
    """A pinhole camera from a preset (eng/fidelity/presets.json): eye in a region's local metres, heading clockwise from north, pitch
    below the horizon, vertical field of view. `region` is the region whose local frame the world coordinates use."""

    def __init__(self, spec, region=None):
        self.spec = spec
        region = tuple(region or spec["region"])
        offset = [(spec["region"][i] - region[i]) * REGION for i in (0, 1)]
        self.eye = np.array([spec["eye"][0] + offset[0], spec["eye"][1] + offset[1], spec["eye"][2]], dtype=np.float64)
        h, p = math.radians(spec["heading"]), math.radians(spec["pitchDown"])
        self.forward = np.array([math.sin(h) * math.cos(p), math.cos(h) * math.cos(p), -math.sin(p)])
        self.right = np.array([math.cos(h), -math.sin(h), 0.0])
        self.up = np.cross(self.right, self.forward)
        self.tan_half = math.tan(math.radians(spec.get("fov", 60.0)) / 2)

    def rays(self, width, height):
        """Unit-less ray directions (H, W, 3) through every pixel centre."""
        aspect = width / height
        x = ((2 * (np.arange(width) + 0.5) / width) - 1) * aspect * self.tan_half
        y = (1 - 2 * (np.arange(height) + 0.5) / height) * self.tan_half
        gx, gy = np.meshgrid(x, y)
        return self.forward + gx[..., None] * self.right + gy[..., None] * self.up

    def project(self, points, width, height):
        """Pixel-centre coordinates (cols, rows) and depth of world points (..., 3)."""
        rel = points - self.eye
        depth = rel @ self.forward
        safe = np.where(depth > 1e-9, depth, np.nan)
        aspect = width / height
        cols = ((rel @ self.right) / (safe * self.tan_half * aspect) + 1) / 2 * width - 0.5
        rows = (1 - (rel @ self.up) / (safe * self.tan_half)) / 2 * height - 0.5
        return cols, rows, depth


def detail_energy(luma, step, bands=BANDS):
    """Standard deviation of a mean-removed, Hann-windowed square luminance grid inside wavelength bands (in the grid's units).

    Returns {"lo-hi": std} for each band and "1-12" for their union. A band below twice the source's own sample spacing holds only
    interpolation, so callers read the bands against the sources' resolution (a 2 m per pixel tile has nothing under 4 m)."""
    n = luma.shape[0]
    window = np.outer(np.hanning(n), np.hanning(n))
    spectrum = np.fft.fft2((luma - luma.mean()) * window)
    power = np.abs(spectrum) ** 2 / (n * n) ** 2 / np.mean(window ** 2)
    fx = np.fft.fftfreq(n, d=step)
    radial = np.hypot(*np.meshgrid(fx, fx))
    with np.errstate(divide="ignore"):
        wavelength = np.where(radial > 0, 1.0 / radial, np.inf)
    out, total = {}, 0.0
    for lo, hi in bands:
        energy = float(power[(wavelength >= lo) & (wavelength < hi)].sum())
        out[f"{lo:g}-{hi:g}"] = math.sqrt(energy)
        total += energy
    out["1-12"] = math.sqrt(total)
    return out


def cell_means(lab, selected, step, cell):
    """Per-cell mean Lab and sample count on a step-metre grid, cells of `cell` metres; unselected samples are ignored."""
    n = lab.shape[0]
    per = int(round(cell / step))
    cells = n // per
    index = (np.arange(n)[:, None] // per) * cells + (np.arange(n)[None, :] // per)
    flat, keep = index.ravel(), selected.ravel()
    counts = np.bincount(flat[keep], minlength=cells * cells).astype(np.float64)
    sums = np.stack([np.bincount(flat[keep], weights=lab.reshape(-1, 3)[keep, channel], minlength=cells * cells) for channel in range(3)], axis=-1)
    with np.errstate(invalid="ignore", divide="ignore"):
        means = sums / counts[:, None]
    return means, counts, per * per


def summary(values):
    values = np.asarray(values, dtype=np.float64)
    if values.size == 0:
        return {"n": 0, "mean": None, "median": None, "p95": None}
    return {"n": int(values.size), "mean": float(values.mean()), "median": float(np.median(values)), "p95": float(np.percentile(values, 95))}


def local_median(values, window):
    """Median of each window x window neighbourhood of a 2D array (edges reflected); numpy only, in row blocks to bound memory."""
    pad = window // 2
    padded = np.pad(values, pad, mode="reflect")
    out = np.empty_like(values)
    for start in range(0, values.shape[0], 32):
        blocks = np.lib.stride_tricks.sliding_window_view(padded[start:start + 32 + 2 * pad], (window, window))
        out[start:start + 32] = np.median(blocks.reshape(*blocks.shape[:2], -1), axis=-1)
    return out


def sparkle_mask(tile, threshold=8.0, window=13, grow=3):
    """Bool mask (tile resolution) of the glint a 2D tile bakes into its water: pixels whose L* is more than `threshold` above the median L*
    of the window x window pixels round them (so the depth shading is not mistaken for glint), grown by `grow` pixels in every direction
    (a square, Chebyshev radius) to take in the JPEG halo that spreads each sparkle into its neighbours. The owner's rule (2026-12-17) is that
    glint is not compared between 2D and 3D, so a water check scores the base colour with these pixels left out."""
    luma = srgb_to_lab(np.asarray(tile, dtype=np.float64))[..., 0]
    bright = luma - local_median(luma, window) > threshold
    grown = bright.copy()
    padded = np.pad(bright, grow)
    for dy in range(-grow, grow + 1):
        for dx in range(-grow, grow + 1):
            grown |= padded[grow + dy:grow + dy + bright.shape[0], grow + dx:grow + dx + bright.shape[1]]
    return grown


def mask_sample(mask, lx, ly):
    """A tile-resolution bool mask (row 0 north, covers 256 m) looked up at region-local (lx, ly): the tile pixel containing each point."""
    height, width = mask.shape
    rows = np.clip(np.floor((REGION - ly) / REGION * height).astype(np.intp), 0, height - 1)
    cols = np.clip(np.floor(lx / REGION * width).astype(np.intp), 0, width - 1)
    return mask[rows, cols]


def compare_topdown(tile, shot, camera, heights, water_height, mask="land", step=0.5, cell=8.0, min_cell_fraction=0.5, box=None, sparkles=None):
    """CIEDE2000 between a 2D tile and a straight-down (or any) shot of the same region, registered by the camera model.

    Each sample of a step-metre ground grid is looked up in the tile at (x, y) and in the shot at the pixel that sees the terrain point
    (x, y, height). Occlusion is ignored, so use views where nothing stands between the camera and the ground. mask: 'land' (terrain at or
    above the water), 'water' (below it) or 'all'. Returns region-mean colour error, per-pixel error, 8 m cell statistics and the detail
    energy of both sources on the covered grid. `box` [x0, y0, x1, y1] (region-local metres) limits the comparison, for instance to keep
    prims out of it. `sparkles` (a dict of sparkle_mask's arguments, `{}` for its defaults) leaves the 2D tile's baked glint out of the
    score: the ground samples under the sparkle mask are dropped, so the tile and the shot are scored over the same area."""
    lx, ly = ground_grid(step)
    ground = height_sample(heights, lx, ly)
    height_px, width_px = shot.shape[:2]
    cols, rows, depth = camera.project(np.stack([lx, ly, ground], axis=-1), width_px, height_px)
    visible = (depth > 0) & (cols >= 0) & (cols <= width_px - 1) & (rows >= 0) & (rows <= height_px - 1)
    visible &= np.isfinite(cols) & np.isfinite(rows)
    shot_rgb = bilinear(np.asarray(shot, dtype=np.float64), np.nan_to_num(rows), np.nan_to_num(cols))
    tile_rgb = tile_sample(tile, lx, ly)
    wet = ground < water_height if water_height is not None else np.zeros_like(visible)
    chosen = {"land": ~wet, "water": wet, "all": np.ones_like(wet)}[mask]
    if box is not None:
        chosen = chosen & (lx >= box[0]) & (lx < box[2]) & (ly >= box[1]) & (ly < box[3])
    glint = mask_sample(sparkle_mask(tile, **sparkles), lx, ly) if sparkles is not None else np.zeros_like(chosen)
    selected = visible & chosen & ~glint
    lab_tile, lab_shot = srgb_to_lab(tile_rgb), srgb_to_lab(shot_rgb)
    pixel = ciede2000(lab_tile, lab_shot)
    result = {"mask": mask, "step_m": step, "region_area_selected_m2": float(chosen.sum() * step * step),
              "visible_area_selected_m2": float(selected.sum() * step * step)}
    if sparkles is not None:
        counted = visible & chosen
        result["sparkles"] = {**sparkles, "left_out_m2": float((counted & glint).sum() * step * step),
                              "left_out_fraction": float((counted & glint).sum() / max(1, counted.sum()))}
    if not selected.any():
        return {**result, "region_mean_de": None, "pixel_de": summary([]), "cell_de": summary([]), "cells": 0}
    mean_tile, mean_shot = lab_tile[selected].mean(axis=0), lab_shot[selected].mean(axis=0)
    result["region_mean_de"] = float(ciede2000(mean_tile, mean_shot))
    result["mean_lab_tile"] = [float(v) for v in mean_tile]
    result["mean_lab_shot"] = [float(v) for v in mean_shot]
    result["pixel_de"] = summary(pixel[selected])
    mt, count, full = cell_means(lab_tile, selected, step, cell)
    ms, _, _ = cell_means(lab_shot, selected, step, cell)
    enough = count >= min_cell_fraction * full
    cell_de = ciede2000(mt[enough], ms[enough])
    result["cell_de"] = summary(cell_de)
    result["cells"] = int(enough.sum())
    if visible.all() and box is None:
        result["detail_energy_tile"] = detail_energy(lab_tile[..., 0], step)
        result["detail_energy_shot"] = detail_energy(lab_shot[..., 0], step)
    return result


def tile_detail(tile, step=0.5):
    """Detail energy (L* units) of a 2D tile's whole region on a step-metre grid, and its mean colour."""
    lx, ly = ground_grid(step)
    lab = srgb_to_lab(tile_sample(tile, lx, ly))
    return {"detail_energy": detail_energy(lab[..., 0], step), "mean_rgb": [float(v) for v in tile.reshape(-1, 3).mean(axis=0)]}


def band_altitudes(tile, heights, water_height, textures_rgb=None, step=1.0, iterations=12):
    """The heights at which each ground colour dominates, from a tile and the region's heights (land only).

    Without `textures_rgb` the colours are found by k-means in Lab (k = 4), started from the mean colour of each height quartile, which is
    a heuristic: it is exact only when the four textures' lit colours stay distinct. With four stored-sRGB colours the pixels are
    labelled by the nearest one. Returns each colour's share, mean, median and modal height (1 m bins) and the dominant colour per 2 m
    height bin."""
    lx, ly = ground_grid(step)
    ground = height_sample(heights, lx, ly).ravel()
    lab = srgb_to_lab(tile_sample(tile, lx, ly)).reshape(-1, 3)
    land = ground >= (water_height if water_height is not None else -1e9)
    lab, ground = lab[land], ground[land]
    if len(ground) < 100:
        return {"land_samples": int(len(ground)), "colours": []}
    if textures_rgb is not None:
        centres = srgb_to_lab(np.asarray(textures_rgb, dtype=np.float64))
    else:
        edges = np.quantile(ground, [0, 0.25, 0.5, 0.75, 1.0])
        centres = np.stack([lab[(ground >= edges[i]) & (ground <= edges[i + 1])].mean(axis=0) for i in range(4)])
        for _ in range(iterations):
            label = np.argmin(((lab[:, None, :] - centres[None]) ** 2).sum(axis=2), axis=1)
            centres = np.stack([lab[label == k].mean(axis=0) if (label == k).any() else centres[k] for k in range(4)])
    label = np.argmin(((lab[:, None, :] - centres[None]) ** 2).sum(axis=2), axis=1)
    colours = []
    for k in range(4):
        here = ground[label == k]
        if len(here) == 0:
            colours.append({"rgb": [float(v) for v in np.clip(lab_to_srgb(centres[k]), 0, 255)], "share": 0.0})
            continue
        histogram, edges = np.histogram(here, bins=np.arange(math.floor(here.min()), math.ceil(here.max()) + 2))
        colours.append({"rgb": [float(v) for v in np.clip(lab_to_srgb(centres[k]), 0, 255)], "share": float(len(here) / len(ground)),
                        "mean_height": float(here.mean()), "median_height": float(np.median(here)),
                        "modal_height": float(edges[int(np.argmax(histogram))] + 0.5)})
    colours.sort(key=lambda entry: entry.get("mean_height", float("inf")))
    bins = np.floor(ground / 2.0).astype(int)
    dominant = {}
    rank = {k: i for i, k in enumerate(sorted(range(4), key=lambda k: np.mean(ground[label == k]) if (label == k).any() else 1e9))}
    for b in np.unique(bins):
        pick = bins == b
        if pick.sum() >= 200:
            dominant[f"{int(b) * 2}-{int(b) * 2 + 2}"] = int(rank[int(np.bincount(label[pick], minlength=4).argmax())])
    return {"land_samples": int(len(ground)), "colours": colours, "dominant_colour_by_2m_height": dominant,
            "method": "given" if textures_rgb is not None else "kmeans-lab"}


def water_patch(shot, camera, water, heights=None, min_pixels=20):
    """Mean colour of the open-water patch a preset marks, found by casting each pixel's ray onto the flat water plane.

    water = {"height": z, "centre": [x, y], "radius": r} in the camera's region frame. Trees or prims in front of the patch are not
    removed: pick views where the patch is clear, and read the pixel count."""
    height_px, width_px = shot.shape[:2]
    rays = camera.rays(width_px, height_px)
    with np.errstate(divide="ignore", invalid="ignore"):
        t = (water["height"] - camera.eye[2]) / rays[..., 2]
    hit = (rays[..., 2] < 0) & (t > 0)
    x = camera.eye[0] + t * rays[..., 0]
    y = camera.eye[1] + t * rays[..., 1]
    inside = hit & (np.hypot(x - water["centre"][0], y - water["centre"][1]) <= water["radius"])
    if heights is not None and inside.any():
        direction, reach = rays[inside], t[inside]
        clear = np.ones(len(reach), dtype=bool)
        for fraction in np.linspace(0.02, 0.98, 120):
            point = camera.eye + (fraction * reach)[:, None] * direction
            within = (point[:, 0] >= 0) & (point[:, 0] < REGION) & (point[:, 1] >= 0) & (point[:, 1] < REGION)
            ground = height_sample(heights, np.clip(point[:, 0], 0, REGION - 1e-6), np.clip(point[:, 1], 0, REGION - 1e-6))
            clear &= ~(within & (point[:, 2] < ground - 0.05))
        inside[inside] = clear
    out = {"pixels": int(inside.sum())}
    if inside.sum() < min_pixels:
        return {**out, "mean_rgb": None}
    rgb = np.asarray(shot, dtype=np.float64)[inside]
    lab = srgb_to_lab(rgb)
    return {**out, "mean_rgb": [float(v) for v in rgb.mean(axis=0)], "mean_lab": [float(v) for v in lab.mean(axis=0)],
            "std_L": float(lab[:, 0].std())}


def bed_contrast(image, feature, background):
    """Contrast of a bed feature seen through water: CIEDE2000 and L* difference between the mean colours of two pixel boxes
    [x0, y0, x1, y1] (x1 and y1 exclusive)."""
    def mean_lab(box):
        x0, y0, x1, y1 = box
        return srgb_to_lab(np.asarray(image, dtype=np.float64)[y0:y1, x0:x1].reshape(-1, 3)).mean(axis=0)
    a, b = mean_lab(feature), mean_lab(background)
    return {"delta_e2000": float(ciede2000(a, b)), "delta_L": float(a[0] - b[0]), "feature_lab": [float(v) for v in a],
            "background_lab": [float(v) for v in b]}


def depth_colour(tile, heights, water_height, edges=(0.2, 1, 2, 3, 4.5, 6, 9, 14), step=1.0, min_samples=50):
    """Mean tile colour by water depth (water height minus terrain height) on a step-metre grid: how the 2D water saturates with depth.
    Prims and trees in the tile add to the spread, so read the std beside the mean."""
    lx, ly = ground_grid(step)
    depth = water_height - height_sample(heights, lx, ly)
    rgb = tile_sample(tile, lx, ly)
    rows = []
    for lo, hi in zip(edges[:-1], edges[1:]):
        pick = (depth >= lo) & (depth < hi)
        if pick.sum() >= min_samples:
            rows.append({"depth_m": [lo, hi], "samples": int(pick.sum()), "mean_rgb": [float(v) for v in rgb[pick].mean(axis=0)],
                         "std_rgb": [float(v) for v in rgb[pick].std(axis=0)],
                         "mean_lab": [float(v) for v in srgb_to_lab(rgb[pick]).mean(axis=0)]})
    return rows
