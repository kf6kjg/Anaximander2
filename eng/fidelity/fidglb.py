"""Read a region's terrain tile (ADR 0058) from the 3D tileset: its height field, its water level and its drape image.

The terrain content is one glTF binary with two primitives that share a vertex array: the terrain mesh and a two-triangle water quad.
With the page's water (ADR 0068) each primitive has its own vertices and image 0 is the bed (submerged ground lit, not fogged).
glTF axes are x east, y up and z = -north, in region-local metres, so region-local (x, y) is (x, -z) and the height is y.
Only the standard library, numpy and Pillow are used, and Node for a KTX2 drape (ADR 0096).
"""
import io
import json
import struct
import subprocess
from pathlib import Path

import numpy as np
from PIL import Image

KTX2 = bytes((0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A))
_COMPONENT = {5121: "<u1", 5123: "<u2", 5125: "<u4", 5126: "<f4"}
_WIDTH = {"SCALAR": 1, "VEC2": 2, "VEC3": 3, "VEC4": 4}


class Terrain:
    def __init__(self, positions, terrain_indices, water_indices, image_bytes, water_positions=None):
        self.positions = positions            # (n, 3) float32, glTF axes
        self.terrain_indices = terrain_indices
        self.water_indices = water_indices
        self.image_bytes = image_bytes
        self.water_positions = positions if water_positions is None else water_positions  # own vertices since ADR 0068

    @property
    def water_height(self):
        """Height of the water quad, or None when the tile has no water primitive."""
        if self.water_indices is None or len(self.water_indices) == 0:
            return None
        return float(self.water_positions[self.water_indices][:, 1].mean())

    def drape(self):
        if self.image_bytes and self.image_bytes.startswith(KTX2):
            # A KTX2 drape (ADR 0096), by the 3D page's own transcoder.
            done = subprocess.run(["node", str(Path(__file__).with_name("ktx2-rgba.mjs"))], input=self.image_bytes, capture_output=True, timeout=60)
            if done.returncode != 0:
                raise ValueError(f"The KTX2 drape cannot be read ({done.stderr.decode(errors='replace').strip()[-200:]}). It needs Node and `python3 eng/vendor-basis.py`.")
            width, height = struct.unpack_from("<II", done.stdout)
            return Image.frombytes("RGBA", (width, height), done.stdout[8:]).convert("RGB")
        return Image.open(io.BytesIO(self.image_bytes)).convert("RGB") if self.image_bytes else None

    def heights(self, size=256, step=1.0):
        """Terrain height on a size/step grid, row 0 = north, sample centres (the interpolated mesh surface)."""
        n = int(round(size / step))
        grid = np.full((n, n), np.nan)
        tri = self.terrain_indices.reshape(-1, 3)
        x, y, h = self.positions[:, 0].astype(np.float64), -self.positions[:, 2].astype(np.float64), self.positions[:, 1].astype(np.float64)
        for a, b, c in tri:
            xs, ys, hs = (x[[a, b, c]], y[[a, b, c]], h[[a, b, c]])
            c0, c1 = max(0, int(np.floor(xs.min() / step - 0.5))), min(n - 1, int(np.ceil(xs.max() / step - 0.5)))
            r0, r1 = max(0, int(np.floor((size - ys.max()) / step - 0.5))), min(n - 1, int(np.ceil((size - ys.min()) / step - 0.5)))
            if c1 < c0 or r1 < r0:
                continue
            cols, rows = np.meshgrid(np.arange(c0, c1 + 1), np.arange(r0, r1 + 1))
            px, py = (cols + 0.5) * step, size - (rows + 0.5) * step
            det = (ys[1] - ys[2]) * (xs[0] - xs[2]) + (xs[2] - xs[1]) * (ys[0] - ys[2])
            if det == 0:
                continue
            l0 = ((ys[1] - ys[2]) * (px - xs[2]) + (xs[2] - xs[1]) * (py - ys[2])) / det
            l1 = ((ys[2] - ys[0]) * (px - xs[2]) + (xs[0] - xs[2]) * (py - ys[2])) / det
            l2 = 1 - l0 - l1
            inside = (l0 >= -1e-9) & (l1 >= -1e-9) & (l2 >= -1e-9)
            grid[rows[inside], cols[inside]] = (l0 * hs[0] + l1 * hs[1] + l2 * hs[2])[inside]
        return grid


def read_terrain(path):
    with open(path, "rb") as stream:
        data = stream.read()
    magic, version, _length = struct.unpack("<4sII", data[:12])
    if magic != b"glTF" or version != 2:
        raise ValueError(f"{path} is not a glTF 2 binary")
    offset, document, blob = 12, None, b""
    while offset < len(data):
        size, kind = struct.unpack("<I4s", data[offset:offset + 8])
        chunk = data[offset + 8:offset + 8 + size]
        if kind == b"JSON":
            document = json.loads(chunk)
        elif kind == b"BIN\x00":
            blob = chunk
        offset += 8 + size
    views, accessors = document["bufferViews"], document["accessors"]

    def accessor(index):
        spec = accessors[index]
        view = views[spec["bufferView"]]
        width = _WIDTH[spec["type"]]
        array = np.frombuffer(blob, dtype=_COMPONENT[spec["componentType"]], count=spec["count"] * width,
                              offset=view.get("byteOffset", 0) + spec.get("byteOffset", 0))
        return array.reshape(-1, width) if width > 1 else array

    # Output before ADR 0078 carried skirts: a primitive of their own with _ANAXSKIRT, last in the tile; they are neither terrain nor water.
    primitives = [p for p in document["meshes"][0]["primitives"] if "_ANAXSKIRT" not in p["attributes"]]
    positions = accessor(primitives[0]["attributes"]["POSITION"]).astype(np.float32)
    terrain = accessor(primitives[0]["indices"]).astype(np.int64)
    water = accessor(primitives[1]["indices"]).astype(np.int64) if len(primitives) > 1 else None
    own = len(primitives) > 1 and primitives[1]["attributes"]["POSITION"] != primitives[0]["attributes"]["POSITION"]
    water_positions = accessor(primitives[1]["attributes"]["POSITION"]).astype(np.float32) if own else None
    image = None
    if document.get("images"):
        view = views[document["images"][0]["bufferView"]]
        image = bytes(blob[view.get("byteOffset", 0):view.get("byteOffset", 0) + view["byteLength"]])
    return Terrain(positions, terrain, water, image, water_positions)
