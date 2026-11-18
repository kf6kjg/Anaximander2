#!/usr/bin/env python3
"""Reproduce the CC0 Brief 01 synthetic asset corpus; no application imports."""

from __future__ import annotations

import hashlib
import json
import math
from pathlib import Path
import struct
import uuid
import zlib

from PIL import Image, features

ROOT = Path(__file__).resolve().parent
EXPECTED = {}
HEADER = b"<?llsd/binary?>\n"
SCULPT_ID = uuid.UUID("12345678-9abc-def0-1234-56789abcdef0")
MATERIAL_ID = uuid.UUID("01234567-89ab-cdef-1032-547698badcfe")


def write(name, data):
    path = ROOT / name
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)


def json_write(name, data):
    write(name, (json.dumps(data, indent=2, sort_keys=True, allow_nan=False) + "\n").encode())


def image(name, size, pixels, contract, rgb=False, options=None, lossless=True, bare=False):
    """Write PNG plus JPEG2000. rgb stores three components (pixels still carry alpha 255)."""
    img = Image.new("RGB" if rgb else "RGBA", size)
    img.putdata([p[:3] for p in pixels] if rgb else pixels)
    path = ROOT / name
    path.parent.mkdir(parents=True, exist_ok=True)
    img.save(path.with_suffix(".png"), compress_level=9)
    img.save(path, format="JPEG2000", **(options or dict(irreversible=False, mct=0)))
    with Image.open(path) as decoded:
        decoded.load()
        back = decoded.convert("RGBA")
    if lossless:
        assert back.tobytes() == (img.convert("RGBA") if rgb else img).tobytes(), name
    else:
        errors = [abs(a - b) for a, b in zip(back.tobytes(), img.convert("RGBA").tobytes())]
        contract["lossy_max_abs_error_bytes"] = max(errors)
        contract["lossy_decoder"] = "Pillow/OpenJPEG decode of this file versus the source pixels"
    count = len(pixels)
    sum_alpha = sum(p[3] for p in pixels)
    contract.update({
        "width": size[0], "height": size[1], "rows": "top to bottom",
        "mean_rgba_bytes": [sum(p[c] for p in pixels) / count for c in range(4)],
        "alpha_mean": sum_alpha / (255 * count),
        "opaque_share": sum(p[3] == 255 for p in pixels) / count,
        "alpha_ge_128_share": sum(p[3] >= 128 for p in pixels) / count,
        "mean_premultiplied_rgb_bytes": [sum(p[c] * p[3] for p in pixels) / (255 * count) for c in range(3)],
        "alpha_weighted_visible_rgb_bytes": ([sum(p[c] * p[3] for p in pixels) / sum_alpha for c in range(3)] if sum_alpha else None),
        "pixels": {f"{x},{y}": list(pixels[y * size[0] + x]) for x, y in [(0, 0), (size[0]-1, 0), (0, size[1]-1), (size[0]-1, size[1]-1), (size[0]//2, size[1]//2)]},
    })
    if not lossless:
        # Exact-pixel probes would be false for a lossy file; keep the source values under another name.
        contract["source_pixels"] = contract.pop("pixels")
    EXPECTED[name] = contract


def llsd(value):
    """Binary LLSD network-order lengths/reals; insertion-order maps."""
    if isinstance(value, bool):
        return b"1" if value else b"0"
    if isinstance(value, int):
        return b"i" + struct.pack(">i", value)
    if isinstance(value, float):
        return b"r" + struct.pack(">d", value)
    if isinstance(value, bytes):
        return b"b" + struct.pack(">i", len(value)) + value
    if isinstance(value, str):
        raw = value.encode()
        return b"s" + struct.pack(">i", len(raw)) + raw
    if isinstance(value, list):
        return b"[" + struct.pack(">i", len(value)) + b"".join(map(llsd, value)) + b"]"
    if isinstance(value, dict):
        body = []
        for key, item in value.items():
            raw = key.encode()
            body.append(b"k" + struct.pack(">i", len(raw)) + raw + llsd(item))
        return b"{" + struct.pack(">i", len(value)) + b"".join(body) + b"}"
    raise TypeError(value)


def ushorts(values):
    return struct.pack("<" + "H" * len(values), *values)


def face(points, triangles, z=0.125):
    return {
        "PositionDomain": {"Min": [-0.5, -0.5, z], "Max": [0.5, 0.5, z]},
        "Position": ushorts([component for x, y in points for component in (x, y, 0)]),
        "TexCoord0Domain": {"Min": [0.0, -1.0], "Max": [2.0, 1.0]},
        "TexCoord0": ushorts([component for point in points for component in point]),
        "TriangleList": ushorts([index for triangle in triangles for index in triangle]),
    }


def asset(name, faces=None, low_faces=None, compressed=None, header=None, contract=None):
    high = compressed if compressed is not None else zlib.compress(HEADER + llsd(faces), 9)
    low = zlib.compress(HEADER + llsd(low_faces), 9) if low_faces is not None else b""
    descriptor = header if header is not None else {"high_lod": {"offset": 0, "size": len(high)}}
    if low:
        descriptor["low_lod"] = {"offset": len(high), "size": len(low)}
    encoded_header = HEADER + llsd(descriptor)
    write(name, encoded_header + high + low)
    EXPECTED[name] = {"header_end": len(encoded_header), "compressed_high_bytes": len(high), "compressed_low_bytes": len(low), **(contract or {})}


def varint(value):
    output = bytearray()
    while value >= 128:
        output.append((value & 127) | 128)
        value >>= 7
    output.append(value)
    return bytes(output)


def message(field, payload):
    return varint((field << 3) | 2) + varint(len(payload)) + payload


def material(name, fields):
    # bcl.Guid fixed64 fields copy the two halves of Guid.ToByteArray(), not UUID wire bytes.
    guid = b"\x09" + MATERIAL_ID.bytes_le[:8] + b"\x11" + MATERIAL_ID.bytes_le[8:]
    entry = message(1, guid) + message(2, b"".join(varint(key << 3) + varint(value) for key, value in fields))
    write(name, message(1, entry))
    EXPECTED[name] = {"material_id": str(MATERIAL_ID), "guid_dotnet_bytes_hex": MATERIAL_ID.bytes_le.hex(), "guid_canonical_bytes_hex": MATERIAL_ID.bytes.hex(), "alpha_mode": dict(fields).get(19, 0), "cutoff": dict(fields).get(20, 0)}


def textures():
    image("textures/solid-gray84.jp2", (16, 16), [(84, 84, 84, 255)] * 256, {"purpose": "Uniform transport/geometry process fixture; every sampled mip remains exact RGB84."})
    pixels = [(32, 180, 80, 255) if x % 8 < 2 or y % 8 < 2 else (250, 1, 240, 0) for y in range(64) for x in range(64)]
    image("textures/fence-cutout.jp2", (64, 64), pixels, {"purpose": "Two-pixel bars in each 8x8 cell; holes must remain transparent at sufficient density.", "opaque_fraction_exact": "7/16", "per_8x8_mean_alpha_byte": 111.5625, "bar_rgba": [32, 180, 80, 255], "hole_rgba": [250, 1, 240, 0]})
    palette = [(230, 20, 40, 255), (30, 210, 60, 255), (40, 70, 240, 255), (245, 180, 25, 255)]
    pixels = [palette[(y // 8) * 2 + x // 8] if (x % 4 < 3 and y % 4 < 2) else (15 + 3*x, 25 + 4*y, 35, 255) for y in range(16) for x in range(16)]
    image("textures/asymmetric-repeat.jp2", (16, 16), pixels, {"purpose": "Four unequal colors plus asymmetric dark checker cells; test repeat, signed repeat, offset, rotation and row orientation.", "quadrants_top_left_top_right_bottom_left_bottom_right": [list(p) for p in palette]})
    pixels = []
    for y in range(64):
        for x in range(64):
            bx, by = x // 4, y // 4
            glyph = bx == by or bx + by == 15
            value = 255 if glyph else 1
            gray = value if x % 4 == 0 and y % 4 == 0 else 256-value if x % 4 == 1 and y % 4 == 0 else 128
            pixels.append((gray, gray, gray, 255))
    image("textures/hidden-picture.jp2", (64, 64), pixels, {"purpose": "Sampling each 4x4 block at origin reveals X. Exact block area means are uniformly RGB128.", "every_aligned_4x4_mean_rgba_bytes": [128, 128, 128, 255], "sparse_origin_background_rgb": [1, 1, 1], "sparse_origin_X_rgb": [255, 255, 255]})
    assert all(sum(pixels[(by+y)*64+bx+x][0] for y in range(4) for x in range(4)) == 2048 for by in range(0, 64, 4) for bx in range(0, 64, 4))
    image("textures/alpha-zero-rgb.jp2", (16, 16), [(x*17, y*17, 255-x*17, 0) for y in range(16) for x in range(16)], {"purpose": "Nonzero asymmetric RGB with all alpha zero; contributes no visible color."})
    image("textures/alpha-mask.jp2", (4, 4), [(200, 100, 40, (0, 64, 128, 255)[x]) for y in range(4) for x in range(4)], {"purpose": "Cutoff128 passes exactly half the source samples; mean alpha cannot substitute for coverage.", "cutoff128_coverage": 0.5, "alpha_mean_byte_exact": 111.75, "cutoff255_coverage": 0.25})


def sculpts():
    for n in (16, 32):
        for kind in ("plane", "sphere", "cylinder", "torus"):
            pixels = []
            for y in range(n):
                for x in range(n):
                    u, v = x / n, y / n
                    if kind == "plane":
                        rgb = (round(x * 255/(n-1)), round(y * 255/(n-1)), 32 + (3*x + 5*y) * 15 // (n-1))
                    elif kind == "sphere":
                        theta, phi = 2 * math.pi * u, math.pi * y/(n-1)
                        rgb = tuple(round(255*(c + .5)) for c in (.4*math.sin(phi)*math.cos(theta), .3*math.sin(phi)*math.sin(theta), .45*math.cos(phi)))
                    elif kind == "cylinder":
                        radius = .25 + .12 * y/(n-1)
                        rgb = tuple(round(255*(c + .5)) for c in (radius*math.cos(2*math.pi*u), radius*math.sin(2*math.pi*u), -.4 + .8*y/(n-1)))
                    else:
                        theta, phi = 2*math.pi*u, 2*math.pi*v
                        radius = .28 + .12*math.cos(phi)
                        rgb = tuple(round(255*(c + .5)) for c in (radius*math.cos(theta), .8*radius*math.sin(theta), .18*math.sin(phi)))
                    pixels.append((*rgb, 255))
            contract = {"purpose": "Coordinate data, never color mips or premultiplied RGB.", "coordinate_decode": "byte / 255 - 0.5", "sculpt_type": {"sphere": 1, "torus": 2, "plane": 3, "cylinder": 4}[kind], "wrap_x": kind != "plane", "wrap_y": kind == "torus", "sphere_pole_rule": "sample x=floor(width/2) at y endpoints" if kind == "sphere" else None, "mirror_rule": "negate local X; mirror XOR invert reverses horizontal sampling", "source_endpoint_rule": "wrap periodic axis; clamp unwrapped endpoint to last sample"}
            contract["probe_local_xyz"] = {f"{x},{y}": [c/255-.5 for c in pixels[y*n+x][:3]] for x, y in ((0, 0), (n-1, 0), (0, n-1), (n-1, n-1), (n//2, n//2))}
            contract["row_origin"] = "viewer grid row 0 samples the BOTTOM image row (raw viewer row y = n-1-image_row); pixels/rows above stay top-to-bottom image coordinates"
            if kind == "plane":
                # Use this asymmetric map under all four topology flags to expose
                # a missed pole pinch or endpoint wrap which a smooth sphere hides.
                # Pinned Firestorm llvolume.cpp sculptGenerateMapVertices (3031-3115) samples
                # raw viewer rows y; llimagej2coj.cpp 281-296 (and llimagej2ckdu.cpp 449) store the
                # decoded raw image bottom row first, so image_row = n - 1 - y.
                probes = []
                for topology in (1, 2, 3, 4):
                    for flags in (0, 0x40, 0x80, 0xc0):
                        for s, t in ((0, 0), (0, 8), (4, 0), (4, 4), (4, 8), (8, 0), (8, 8)):
                            reverse = bool(flags & 0x40) != bool(flags & 0x80)
                            x = ((8-t) if reverse else t)*n//8
                            y = s*n//8  # raw viewer row, counted from the bottom image row
                            if topology == 1 and y in (0, n):
                                x = n//2
                            if y == n:
                                y = 0 if topology == 2 else n-1
                                if topology == 1:
                                    x = n//2
                            if x == n:
                                x = n-1 if topology == 3 else 0
                            row = n-1-y  # top-origin image row of the sampled pixel
                            xyz = [c/255-.5 for c in pixels[row*n+x][:3]]
                            if flags & 0x80:
                                xyz[0] = -xyz[0]
                            probes.append({"type_flags": topology | flags, "s": s, "t": t, "viewer_raw_xy": [x, y], "source_xy": [x, row], "local_xyz": xyz})
                contract["topology_grid9_probes"] = probes
                contract["topology_grid9_rule"] = "s is the grid row and t the grid column of a 9x9 grid over the 16x16 map; viewer_raw_xy=(x,y) with y counted from the bottom image row; source_xy=(x,image_row) with image_row=n-1-y, row 0 on top; local_xyz is decoded from that pixel (X negated for mirror)"
            image(f"sculpts/{kind}-{n}.jp2", (n, n), pixels, contract)
    image("sculpts/plane-alpha-zero-16.jp2", (16, 16), [(x*17, y*17, 32+3*x+5*y, 0) for y in range(16) for x in range(16)], {"purpose": "Sculpt alpha must not erase RGB coordinate bytes.", "coordinate_decode": "byte / 255 - 0.5", "sculpt_type": 3})
    # Production-shaped plane maps for the decoder paths real sculpt assets use: three components (RGB,
    # no alpha), a bare codestream with no JP2 wrapper, and irreversible 9/7 lossy coding. Same plane
    # coordinates as plane-16; lossless files decode byte-exact, the lossy one within the recorded error.
    plane = [(x*17, y*17, 32+3*x+5*y, 255) for y in range(16) for x in range(16)]
    shared = {"purpose": "Plane sculpt coordinates identical to plane-16.jp2, stored as noted.", "coordinate_decode": "byte / 255 - 0.5", "sculpt_type": 3, "components": 3}
    image("sculpts/plane-rgb-16.jp2", (16, 16), plane, dict(shared, storage="JP2, 3 components, reversible"), rgb=True, options=dict(irreversible=False, mct=0))
    image("sculpts/plane-bare-16.j2k", (16, 16), plane, dict(shared, storage="bare codestream (no JP2 wrapper), 3 components, reversible"), rgb=True, options=dict(irreversible=False, mct=0, no_jp2=True))
    image("sculpts/plane-lossy-16.jp2", (16, 16), plane, dict(shared, storage="JP2, 3 components, irreversible 9/7 with MCT, 50 dB target"), rgb=True,
          options=dict(irreversible=True, mct=1, quality_mode="dB", quality_layers=[50]), lossless=False)


def meshes():
    points = [(0, 0), (39321, 0), (39321, 65535), (0, 65535), (13107, 22937), (26214, 22937), (26214, 42598), (13107, 42598)]
    triangles = []
    for i in range(4):
        j = (i+1) % 4
        triangles.extend([(i, j, j+4), (i, j+4, i+4)])
    ring = face(points, triangles)
    triangle = face([(45875, 0), (65535, 0), (45875, 19661)], [(0, 1, 2)], .25)
    high = [{"NoGeometry": True}, ring, triangle]
    low = [face([(0, 0), (65535, 0), (65535, 65535), (0, 65535)], [(0, 1, 2), (0, 2, 3)])]
    asset("meshes/high-ring-low-solid.llmesh", high, low, contract={"face_slots": 3, "empty_slots": [0], "rendered_face_ordinals": [1, 2], "vertices": 11, "triangles": 9, "hole_local_xy": [-0.2, 0.0], "low_lod_fills_high_hole": True, "high_ring_z": 0.125, "high_triangle_z": 0.25, "position_domain_decode": "min + sample / 65535 * (max - min)", "uv_domain_min": [0, -1], "uv_domain_max": [2, 1], "ring_position_ushort_xy": points, "ring_triangle_indices": triangles})
    asset("meshes/high-only.llmesh", high, contract={"face_slots": 3, "rendered_face_ordinals": [1, 2], "triangles": 9})
    bad = dict(ring)
    bad["TriangleList"] = ushorts([0, 1, 8])
    asset("meshes/invalid-index.llmesh", [bad], contract={"invalid_reason": "index8 equals vertex_count8"})
    bad = dict(ring)
    bad["PositionDomain"] = {"Min": [float("nan"), -.5, .125], "Max": [.5, .5, .125]}
    asset("meshes/nan-domain.llmesh", [bad], contract={"invalid_reason": "nonfinite PositionDomain.Min.X"})
    bad = dict(ring)
    bad["PositionDomain"] = {"Min": [-1e300, -1e300, -1e300], "Max": [1e300, 1e300, 1e300]}
    bad["Position"] = bad["Position"][:-1]
    asset("meshes/huge-bounds-truncated-position.llmesh", [bad], contract={"invalid_reason": "finite but enormous domains and Position byte count47, not divisible by6; never box fallback"})
    asset("meshes/oversized-descriptor.llmesh", high, header={"high_lod": {"offset": 2147483600, "size": 2147483647}}, contract={"invalid_reason": "descriptor extends beyond input and overflows signed32 sum"})
    asset("meshes/negative-offset.llmesh", high, header={"high_lod": {"offset": -1, "size": 10}}, contract={"invalid_reason": "negative offset"})
    asset("meshes/truncated-zlib.llmesh", compressed=zlib.compress(HEADER + llsd(high), 9)[:-7], contract={"invalid_reason": "truncated zlib stream"})
    payload = HEADER + llsd([{"Padding": b"A" * (2 * 1024 * 1024), "NoGeometry": True}])
    asset("meshes/decompression-bomb.llmesh", compressed=zlib.compress(payload, 9), contract={"inflated_bytes": len(payload), "purpose": "Bounded 2MiB expansion, for injected smaller decode budget; reject before unbounded allocation."})
    write("meshes/unrecognized-encoding.llmesh", b"glTF\x02\x00\x00\x00synthetic-not-LLSD")
    EXPECTED["meshes/unrecognized-encoding.llmesh"] = {"invalid_reason": "unrecognized encoding"}
    # No high LOD: using low LOD would turn omission into unrelated map geometry.
    compressed = zlib.compress(HEADER + llsd(low), 9)
    write("meshes/low-only.llmesh", HEADER + llsd({"low_lod": {"offset": 0, "size": len(compressed)}}) + compressed)
    EXPECTED["meshes/low-only.llmesh"] = {"invalid_reason": "missing high_lod; no fallback"}


def protocol():
    material("materials/mask128.pb", [(19, 2), (20, 128)])
    material("materials/omitted-scalars.pb", [])
    material("materials/blend.pb", [(19, 1)])
    write("materials/truncated.pb", (ROOT / "materials/mask128.pb").read_bytes()[:-1])
    EXPECTED["materials/truncated.pb"] = {"invalid_reason": "truncated length-delimited root dictionary entry"}
    for kind, flags in (("sphere", 1), ("torus", 2), ("plane", 3), ("cylinder", 4), ("mesh", 5), ("plane-invert", 0x43), ("plane-mirror", 0x83), ("plane-mirror-invert", 0xc3)):
        name = f"extra-params/{kind}.bin"
        write(name, b"\x01" + struct.pack("<HI", 0x30, 17) + SCULPT_ID.bytes + bytes([flags]))
        EXPECTED[name] = {"uuid": str(SCULPT_ID), "type_flags": flags, "records": 1, "record_type": 48, "payload_bytes": 17, "uuid_encoding": "canonical RFC4122 bytes, unlike material bcl.Guid"}
    valid = (ROOT / "extra-params/plane.bin").read_bytes()
    write("extra-params/truncated.bin", valid[:-1])
    write("extra-params/oversized-length.bin", b"\x01" + struct.pack("<HI", 0x30, 0xffffffff) + SCULPT_ID.bytes + b"\x03")
    write("extra-params/skipped-record-before-sculpt.bin", b"\x02" + struct.pack("<HI", 0x99, 3) + b"abc" + valid[1:])
    EXPECTED["extra-params/skipped-record-before-sculpt.bin"] = {"uuid": str(SCULPT_ID), "type_flags": 3, "records": 2, "purpose": "Length validation must apply while skipping unknown record type0x99"}


def main():
    assert features.check("jpg_2000"), "Pillow must have OpenJPEG support"
    textures()
    sculpts()
    meshes()
    protocol()
    json_write("expected.json", EXPECTED)
    hashes = {str(path.relative_to(ROOT)): {"sha256": hashlib.sha256(path.read_bytes()).hexdigest(), "bytes": path.stat().st_size} for path in sorted(ROOT.rglob("*")) if path.is_file() and path.name != "manifest.json" and "__pycache__" not in path.parts}
    json_write("manifest.json", {"license": "CC0-1.0", "generator": "generate.py", "pillow": Image.__version__, "openjpeg": features.version("jpg_2000"), "zlib": zlib.ZLIB_VERSION, "files": hashes})
    print(f"Generated and losslessly decoded 15 JP2 fixtures; {len(hashes)} files hashed.")


if __name__ == "__main__":
    main()
