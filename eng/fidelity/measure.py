#!/usr/bin/env python3
"""Land and water fidelity measurements.

Deterministic and offline: it reads a map folder's 2D tiles and 3D tileset, screenshots named after camera presets
(eng/fidelity/presets.json, made by eng/map-demo/view3d-presets.js) and optionally the same-named Firestorm shots, and prints JSON. It
never writes to the map folder or contacts a grid. Needs Pillow and numpy.

  measure.py tile-stats  --maps DIR                          detail energy and band altitudes of every region's 2D tile
  measure.py compare     --maps DIR --preset NAME --image F  CIEDE2000 of a straight-down shot against the 2D tile or the 3D drape
                                                             (--source tile|drape, --mask land|water|all; --camera JSON overrides preset fields;
                                                             --sparkles leaves the tile's baked glint out of the score)
  measure.py water-pitch --shots DIR [--reference DIR] [--maps DIR]  mean colour of the preset's open-water patch per camera pitch
  measure.py depth-colour --maps DIR --region X,Y            the 2D tile's water colour by depth
  measure.py bed-contrast --spec FILE                        contrast of a bed feature at known depths, from a JSON list
  measure.py baseline    --maps DIR --shots DIR --out DIR    everything above that needs no Firestorm reference, written as JSON files

See docs/fidelity-capture.md for how the shots are taken.
"""
import argparse
import json
import re
import sys
from pathlib import Path

import numpy as np
from PIL import Image

from fidcolour import ciede2000, srgb_to_lab
from fidglb import read_terrain
import fidmetrics as metrics

HERE = Path(__file__).resolve().parent


def load_presets():
    return {entry["name"]: entry for entry in json.loads((HERE / "presets.json").read_text())}


def load_rgb(path):
    return np.asarray(Image.open(path).convert("RGB"))


def region_tile(maps, x, y):
    for extension in ("png", "jpg", "jpeg"):
        path = Path(maps) / f"map-1-{x}-{y}-objects.{extension}"
        if path.is_file():
            return path
    return None


def terrain_files(maps):
    """{(x, y): path of the region's terrain glb} from the tileset index (the terrain content is the first of a node's contents)."""
    index = json.loads((Path(maps) / "3d" / "tileset.json").read_text())
    found = {}

    def walk(node):
        uris = [c["uri"] for c in node.get("contents", [])] or ([node["content"]["uri"]] if node.get("content") else [])
        match = re.fullmatch(r"1-([0-9]+)-([0-9]+)-[0-9a-f]{16}\.glb", uris[0]) if uris else None
        if match:
            found[(int(match[1]), int(match[2]))] = Path(maps) / "3d" / uris[0]
        for child in node.get("children", []):
            walk(child)

    walk(index["root"])
    return found


def region_tiles(maps):
    regions = set()
    for path in Path(maps).glob("map-1-*-*-objects.*"):
        match = re.fullmatch(r"map-1-([0-9]+)-([0-9]+)-objects\.(png|jpe?g)", path.name)
        if match:
            regions.add((int(match[1]), int(match[2])))
    return sorted(regions)


def rounded(value, places=4):
    if isinstance(value, dict):
        return {key: rounded(item, places) for key, item in value.items()}
    if isinstance(value, (list, tuple)):
        return [rounded(item, places) for item in value]
    if isinstance(value, (float, np.floating)):
        return None if not np.isfinite(value) else round(float(value), places)
    if isinstance(value, np.integer):
        return int(value)
    return value


def dump(value):
    text = json.dumps(rounded(value), indent=1, sort_keys=True)
    return re.sub(r"\[\s+([^\[\]{}]*?)\s+\]", lambda m: "[" + re.sub(r"\s+", " ", m[1]) + "]", text) + "\n"


def tile_stats(maps, regions=None):
    glbs = terrain_files(maps) if (Path(maps) / "3d" / "tileset.json").is_file() else {}
    out = {}
    # With a tileset, only the regions it holds terrain for: the ocean ring's flat tiles say nothing about terrain.
    for x, y in regions or (sorted(glbs) if glbs else region_tiles(maps)):
        path = region_tile(maps, x, y)
        if path is None:
            continue
        tile = load_rgb(path)
        entry = {"tile": path.name, "tile_pixels": list(tile.shape[:2]), **metrics.tile_detail(tile)}
        if (x, y) in glbs:
            terrain = read_terrain(glbs[(x, y)])
            heights, water = terrain.heights(), terrain.water_height
            entry["water_height"] = water
            entry["height_range"] = [float(np.nanmin(heights)), float(np.nanmax(heights))]
            entry["land_fraction"] = float((heights >= water).mean()) if water is not None else 1.0
            entry["bands"] = metrics.band_altitudes(tile, heights, water)
        out[f"{x},{y}"] = entry
    return out


def compare(maps, preset, image, mask, label="", source="tile", box=None, camera=None, sparkles=None):
    spec = {**load_presets()[preset], **(camera or {})}  # `camera` overrides the preset's fields (for example a near-orthographic shot of another region)
    region = tuple(spec["region"])
    path = region_tile(maps, *region)
    glbs = terrain_files(maps)
    if path is None or region not in glbs:
        raise SystemExit(f"no 2D tile or 3D terrain for region {region[0]},{region[1]} in {maps}")
    terrain = read_terrain(glbs[region])
    shot = load_rgb(image)
    # "tile": the published 2D map tile (haze and fog included). "drape": the 3D tileset's own terrain image, which has no haze, so a 3D
    # shot can be checked for rendering faithfulness apart from the 2D/3D lighting difference.
    reference = np.asarray(terrain.drape()) if source == "drape" else load_rgb(path)
    result = metrics.compare_topdown(reference, shot, metrics.Camera(spec), terrain.heights(), terrain.water_height, mask=mask, box=box, sparkles=sparkles)
    return {"preset": preset, "image": Path(image).name, "image_pixels": [shot.shape[1], shot.shape[0]], "label": label,
            "source": source, "box": box, **({"camera": camera} if camera else {}), **result}


def water_pitch(shots, reference=None, maps=None):
    """Per pitch, the mean colour of each preset's water patch (page and, if given, reference). With `maps` the region's terrain hides
    patch pixels that a bank stands in front of."""
    presets = load_presets()
    glbs = terrain_files(maps) if maps else {}
    rows = []
    for name, spec in sorted(presets.items(), key=lambda item: (item[1]["pitchDown"], item[0])):
        if "water" not in spec:
            continue
        row = {"preset": name, "pitch_down": spec["pitchDown"]}
        heights = read_terrain(glbs[tuple(spec["region"])]).heights() if tuple(spec["region"]) in glbs else None
        means = {}
        for label, folder in (("page", shots), ("reference", reference)):
            if folder is None or not (Path(folder) / f"{name}.png").is_file():
                continue
            patch = metrics.water_patch(load_rgb(Path(folder) / f"{name}.png"), metrics.Camera(spec), spec["water"], heights)
            row[label] = patch
            means[label] = patch.get("mean_lab")
        if means.get("page") is not None and means.get("reference") is not None:
            row["de2000_page_vs_reference"] = float(ciede2000(np.array(means["page"]), np.array(means["reference"])))
        rows.append(row)
    return rows


def bed_contrast(spec_path):
    entries = json.loads(Path(spec_path).read_text())
    base = Path(spec_path).parent
    rows = []
    for entry in sorted(entries, key=lambda e: e["depth"]):
        result = metrics.bed_contrast(load_rgb(base / entry["image"]), entry["feature"], entry["background"])
        rows.append({"depth_m": entry["depth"], "image": entry["image"], **result})
    if rows and rows[0]["delta_e2000"] > 0:
        for row in rows:
            row["relative_to_shallowest"] = row["delta_e2000"] / rows[0]["delta_e2000"]
    return rows


def depth_colour(maps, region):
    glbs = terrain_files(maps)
    path = region_tile(maps, *region)
    if path is None or tuple(region) not in glbs:
        raise SystemExit(f"no 2D tile or 3D terrain for region {region[0]},{region[1]} in {maps}")
    terrain = read_terrain(glbs[tuple(region)])
    if terrain.water_height is None:
        raise SystemExit("the region has no water")
    return metrics.depth_colour(load_rgb(path), terrain.heights(), terrain.water_height)


def baseline(maps, shots, out):
    out = Path(out)
    out.mkdir(parents=True, exist_ok=True)
    stats = tile_stats(maps)
    (out / "tile-stats.json").write_text(dump(stats))
    comparisons = []
    # The water box keeps to open water with no prim in it: y 128 to 176 of region 1010,1000 (4 m and 8 m deep).
    for name, mask, box in (("land-down-1040-1010", "land", None), ("land-down-1000-1000", "land", None),
                            ("water-down-1010-1000", "water", [24, 128, 232, 176])):
        image = Path(shots) / f"{name}.png"
        if image.is_file():
            for source in ("tile", "drape"):
                comparisons.append(compare(maps, name, image, mask, label=f"page-vs-{source}", source=source, box=box))
    (out / "page-vs-tile.json").write_text(dump(comparisons))
    (out / "water-depth-1010-1000.json").write_text(dump(depth_colour(maps, (1010, 1000))))
    (out / "water-pitch.json").write_text(dump(water_pitch(shots, maps=maps)))
    return {"tile_stats": len(stats), "comparisons": len(comparisons)}


def main(argv):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)
    p = sub.add_parser("tile-stats"); p.add_argument("--maps", required=True)
    p = sub.add_parser("compare")
    p.add_argument("--maps", required=True); p.add_argument("--preset", required=True); p.add_argument("--image", required=True)
    p.add_argument("--mask", choices=("land", "water", "all"), default="land"); p.add_argument("--label", default="")
    p.add_argument("--source", choices=("tile", "drape"), default="tile", help="what the shot is compared with (default: the 2D tile)")
    p.add_argument("--box", help="x0,y0,x1,y1 in region-local metres: compare only inside this box")
    p.add_argument("--sparkles", action="store_true",
                   help="leave the 2D tile's baked glint out of the score (pixels well above the local water L*, grown for the JPEG halo; the same ground samples are dropped from the shot)")
    p.add_argument("--sparkle-threshold", type=float, default=8.0, help="L* above the local median that counts as a sparkle (default 8)")
    p.add_argument("--sparkle-window", type=int, default=13, help="side in tile pixels of the local-median window (default 13)")
    p.add_argument("--sparkle-grow", type=int, default=3, help="tile pixels the sparkles are grown by, for the JPEG halo (default 3)")
    p.add_argument("--camera", help='JSON object overriding the preset\'s fields, e.g. \'{"region": [1010, 1000], "eye": [128, 128, 4000], "fov": 4}\'')
    p = sub.add_parser("water-pitch"); p.add_argument("--shots", required=True); p.add_argument("--reference"); p.add_argument("--maps")
    p = sub.add_parser("depth-colour"); p.add_argument("--maps", required=True); p.add_argument("--region", required=True, help="X,Y")
    p = sub.add_parser("bed-contrast"); p.add_argument("--spec", required=True)
    p = sub.add_parser("baseline")
    p.add_argument("--maps", required=True); p.add_argument("--shots", required=True); p.add_argument("--out", required=True)
    args = parser.parse_args(argv)
    if args.command == "tile-stats":
        sys.stdout.write(dump(tile_stats(args.maps)))
    elif args.command == "compare":
        sys.stdout.write(dump(compare(args.maps, args.preset, args.image, args.mask, args.label, args.source, [float(v) for v in args.box.split(",")] if args.box else None,
                                  json.loads(args.camera) if args.camera else None,
                                  {"threshold": args.sparkle_threshold, "window": args.sparkle_window, "grow": args.sparkle_grow} if args.sparkles else None)))
    elif args.command == "water-pitch":
        sys.stdout.write(dump(water_pitch(args.shots, args.reference, args.maps)))
    elif args.command == "depth-colour":
        sys.stdout.write(dump(depth_colour(args.maps, [int(v) for v in args.region.split(",")])))
    elif args.command == "bed-contrast":
        sys.stdout.write(dump(bed_contrast(args.spec)))
    else:
        sys.stdout.write(dump(baseline(args.maps, args.shots, args.out)))


if __name__ == "__main__":
    main(sys.argv[1:])
