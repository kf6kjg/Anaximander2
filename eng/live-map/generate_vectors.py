#!/usr/bin/env python3
"""Generate the live map conformance vectors in docs/live-map/vectors/.

Usage:
    python3 eng/live-map/generate_vectors.py           # write the vector files
    python3 eng/live-map/generate_vectors.py --check   # fail if any file would change

Standard library only. The output is deterministic: no clocks, no randomness,
sorted JSON keys and a fixed layout, so a regeneration is byte-identical.

The protobuf encoder below writes the canonical form that protocol.md asks
senders to use: fields in ascending number, proto3 default values omitted,
minimal varints. The reference functions (quantization, visibility, particles,
opt-outs, rate limits, the producer-leg and subscriber-leg session models, the
relay's derivations) are the executable form of protocol.md, producer.md and
visibility.md. Where they and the prose disagree, that is a specification bug.
Expected rejections are written by hand in the vector definitions; the models
must agree with them or generation fails.
"""

import copy
import hashlib
import json
import math
import re
import struct
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
OUT = ROOT / "docs" / "live-map" / "vectors"
SPEC_VERSION = "1.1"

# ---------------------------------------------------------------------------
# Minimal proto3 encoder driven by a copy of live-map.proto's field table.
# ---------------------------------------------------------------------------

U, B, BYTES, STR = "uint", "bool", "bytes", "string"

SCHEMA = {
    "Params": [(1, "frame_interval_ms", U), (2, "frames_per_message", U), (3, "layout", U),
               (4, "kinds", U), (5, "aggregate_cell_m", U), (6, "paused", B)],
    "Frame": [(1, "frame_seq", U), (2, "t_ms", U), (3, "kind", U), (4, "epoch", U),
              (5, "states", "rep:EntityState"), (6, "motion", "motion"), (7, "aggregate", "aggregate"),
              (8, "orientation", "orientation")],
    "EntityState": [(1, "index", U), (2, "op", U), (3, "kind", U), (4, "size_class", U), (5, "color", U),
                    (6, "particles", "msg:ParticleSummary"), (7, "avatar_role", U), (8, "sprite_reference", STR),
                    (10, "linkset", STR), (11, "revision", STR), (12, "footprint_width_cm", U),
                    (13, "footprint_height_cm", U)],
    "ParticleSummary": [(1, "count", U), (2, "color", U), (3, "alpha", U), (4, "size_cm", U)],
    "ProducerMessage": [(1, "hello", "msg:ProducerHello"), (2, "data", "msg:RegionData")],
    "ProducerHello": [(1, "minor_version", U), (2, "features", U), (3, "grid_x", U), (4, "grid_y", U),
                      (5, "region_size_m", U), (6, "session_nonce", U), (7, "start_unix_ms", U),
                      (8, "software", STR)],
    "RegionData": [(1, "message_seq", U), (2, "control_seq", U), (3, "effective", "msg:Params"),
                   (4, "frames", "rep:Frame")],
    "RelayMessage": [(1, "hello", "msg:RelayHello"), (2, "control", "msg:Control")],
    "RelayHello": [(1, "minor_version", U), (2, "features", U), (3, "control", "msg:Control")],
    "Control": [(1, "control_seq", U), (2, "params", "msg:Params"), (3, "snapshot_interval_frames", U),
                (4, "state_min_interval_ms", U), (5, "max_entities", U), (6, "rotation_interval_s", U)],
    "SubscriberMessage": [(1, "subscribe", "msg:Subscribe"), (2, "resync", "msg:Resync")],
    "Subscribe": [(1, "minor_version", U), (2, "zoom", U), (3, "tile_x_min", U), (4, "tile_y_min", U),
                  (5, "tile_x_max", U), (6, "tile_y_max", U), (7, "kinds", U), (8, "features", U)],
    "Resync": [(1, "grid_x", U), (2, "grid_y", U)],
    "RelayToSubscriber": [(1, "welcome", "msg:SubscriberWelcome"), (2, "gone", "rep:RegionGone"),
                          (3, "regions", "rep:RegionUpdate")],
    "SubscriberWelcome": [(1, "minor_version", U), (2, "features", U), (3, "max_tiles", U), (4, "max_regions", U)],
    "RegionUpdate": [(1, "grid_x", U), (2, "grid_y", U), (3, "stream", U), (4, "status", U), (5, "level", U),
                     (6, "params", "msg:Params"), (7, "frames", "rep:Frame")],
    "RegionGone": [(1, "grid_x", U), (2, "grid_y", U), (3, "reason", U)],
}

LAYOUTS = {1: ("<HHHHbbb", 11), 2: ("<HBBBbb", 7)}
KINDS = ["avatar", "physical", "vehicle", "emitter"]


def varint(n):
    if n < 0:
        raise ValueError("negative varint")
    out = bytearray()
    while True:
        b = n & 0x7F
        n >>= 7
        if n:
            out.append(b | 0x80)
        else:
            out.append(b)
            return bytes(out)


def tag(field, wire):
    return varint(field << 3 | wire)


def ld(field, payload):
    return tag(field, 2) + varint(len(payload)) + payload


def pack_motion(records, layout):
    fmt, _ = LAYOUTS[layout]
    return b"".join(struct.pack(fmt, *r) for r in records)


def pack_orientation(records):
    """Each record: index u16 and the 24-bit code, little-endian (protocol.md, Orientation records)."""
    return b"".join(struct.pack("<H", i) + code.to_bytes(3, "little") for i, code in records)


def pack_aggregate(agg, cell_m):
    n = 256 // cell_m
    out = bytearray()
    for kind in KINDS:
        counts = agg[kind]
        if len(counts) != n * n:
            raise ValueError("aggregate size")
        out += bytes(counts)
    return bytes(out)


def encode(type_name, value, ctx=None):
    ctx = dict(ctx or {})
    holder = {"RegionData": "effective", "RegionUpdate": "params"}.get(type_name)
    if holder:
        ctx["layout"] = value.get(holder, {}).get("layout", 0)
        ctx["cell"] = value.get(holder, {}).get("aggregate_cell_m", 0)
    out = bytearray()
    for field, name, kind in SCHEMA[type_name]:
        if name not in value and not (name in ("motion", "aggregate", "orientation") and name + "_hex" in value):
            continue
        v = value.get(name)
        if kind == U:
            v = int(v) if v is not None else 0
            if v:
                out += tag(field, 0) + varint(v)
        elif kind == B:
            if v:
                out += tag(field, 0) + b"\x01"
        elif kind == STR:
            if v:
                out += ld(field, v.encode("utf-8"))
        elif kind == "motion":
            raw = bytes.fromhex(value["motion_hex"]) if "motion_hex" in value else pack_motion(v, ctx["layout"])
            if raw:
                out += ld(field, raw)
        elif kind == "orientation":
            raw = bytes.fromhex(value["orientation_hex"]) if "orientation_hex" in value else pack_orientation(v)
            if raw:
                out += ld(field, raw)
        elif kind == "aggregate":
            raw = bytes.fromhex(value["aggregate_hex"]) if "aggregate_hex" in value else pack_aggregate(v, ctx["cell"])
            if raw:
                out += ld(field, raw)
        elif kind.startswith("msg:"):
            out += ld(field, encode(kind[4:], v, ctx))
        elif kind.startswith("rep:"):
            for item in v:
                out += ld(field, encode(kind[4:], item, ctx))
        else:
            raise ValueError(kind)
    return bytes(out)


# ---------------------------------------------------------------------------
# Reference semantics: parameters, quantization, relay derivations
# ---------------------------------------------------------------------------

LIVE_ALPHA = 64          # provisional live-map threshold on combined alpha (visibility.md)
LIVE_PRODUCT = LIVE_ALPHA * 255
AVATAR_Z_BAND_M = 4


def level_of(p):
    if p.get("paused"):
        return 6
    if p.get("aggregate_cell_m", 0):
        return 5
    if p.get("kinds", 0) != 15:
        return 4
    if p.get("frame_interval_ms", 0) > 200:
        return 3
    if p.get("layout", 0) == 2:
        return 2
    if p.get("frames_per_message", 0) > 1:
        return 1
    return 0


def params_valid(p):
    if not 100 <= p.get("frame_interval_ms", 0) <= 10000 or not 1 <= p.get("frames_per_message", 0) <= 10:
        return False
    if p.get("layout", 0) not in (1, 2) or p.get("aggregate_cell_m", 0) not in (0, 16, 32, 64):
        return False
    kinds = p.get("kinds", 0)
    return 1 <= kinds <= 15 or (kinds == 0 and p.get("paused"))


def not_richer(eff, ctl):
    """True when the effective parameters ask for no more than the control allows (protocol.md)."""
    if ctl.get("paused") and not eff.get("paused"):
        return False
    if eff.get("paused"):
        return True
    if eff["frame_interval_ms"] < ctl["frame_interval_ms"] or eff["frames_per_message"] < ctl["frames_per_message"]:
        return False
    if eff["layout"] < ctl["layout"] or eff["kinds"] & ~ctl["kinds"]:
        return False
    c, e = ctl.get("aggregate_cell_m", 0), eff.get("aggregate_cell_m", 0)
    if c and e < c:
        return False
    if not c and e not in (0, 32, 64):
        return False
    return True


def combine(producer, floor):
    """Parameters a subscriber receives: per field the less rich of the producer's and the floor's."""
    if producer.get("paused") or floor.get("paused"):
        return dict(producer, paused=True)
    out = {"frame_interval_ms": max(producer["frame_interval_ms"], floor["frame_interval_ms"]),
           "frames_per_message": max(producer["frames_per_message"], floor["frames_per_message"]),
           "layout": max(producer["layout"], floor["layout"]),
           "kinds": producer["kinds"] & floor["kinds"]}
    cell = max(producer.get("aggregate_cell_m", 0), floor.get("aggregate_cell_m", 0))
    if cell:
        out["aggregate_cell_m"] = cell
    return out


LEVEL_PARAMS = {
    0: {"frame_interval_ms": 200, "frames_per_message": 1, "layout": 1, "kinds": 15},
    1: {"frame_interval_ms": 200, "frames_per_message": 5, "layout": 1, "kinds": 15},
    2: {"frame_interval_ms": 200, "frames_per_message": 5, "layout": 2, "kinds": 15},
    3: {"frame_interval_ms": 1000, "frames_per_message": 1, "layout": 2, "kinds": 15},
    5: {"frame_interval_ms": 2000, "frames_per_message": 1, "layout": 2, "kinds": 15, "aggregate_cell_m": 32},
}


# ---------------------------------------------------------------------------
# Orientation: 24-bit smallest-three codes (protocol.md, "Orientation records")
# ---------------------------------------------------------------------------

ORIENT_STEPS = 63
ORIENT_SCALE = ORIENT_STEPS * math.sqrt(2)
ORIENT_IDENTITY = 3 | (63 << 2) | (63 << 9) | (63 << 16)


def orientation_valid(code):
    return 0 <= code <= 0x7FFFFF and all(((code >> sh) & 127) <= 2 * ORIENT_STEPS for sh in (2, 9, 16))


def orientation_encode(x, y, z, w):
    """The code of a rotation given as four floats (already float32 values, widened to double)."""
    c = [x, y, z, w]
    if not all(math.isfinite(v) for v in c):
        return ORIENT_IDENTITY
    sq = 0.0
    for v in c:
        sq += v * v
    if not sq >= 1e-12 or not math.isfinite(sq):
        return ORIENT_IDENTITY
    inv = 1 / math.sqrt(sq)
    largest = 0
    for i in range(4):
        c[i] *= inv
        if abs(c[i]) > abs(c[largest]):
            largest = i
    sign = -1.0 if c[largest] < 0 else 1.0
    code, shift = largest, 2
    for i in range(4):
        if i == largest:
            continue
        q = min(ORIENT_STEPS, max(-ORIENT_STEPS, math.floor(sign * c[i] * ORIENT_SCALE + 0.5)))
        code |= (q + ORIENT_STEPS) << shift
        shift += 7
    return code


def orientation_decode(code):
    largest = code & 3
    c, total, shift = [0.0] * 4, 0.0, 2
    for i in range(4):
        if i == largest:
            continue
        c[i] = (((code >> shift) & 127) - ORIENT_STEPS) / ORIENT_SCALE
        total += c[i] * c[i]
        shift += 7
    c[largest] = math.sqrt(max(0.0, 1 - total))
    length = math.sqrt(total + c[largest] * c[largest])
    return [v / length for v in c]


def orientation_heading_turns(q):
    """Clockwise from north, in turns [0, 1): the horizontal direction of the rotated +X axis (+Y when +X is within about 6 degrees of vertical)."""
    x, y, z, w = q
    ax, ay = 1 - 2 * (y * y + z * z), 2 * (x * y + w * z)
    if math.hypot(ax, ay) >= 0.1:
        ccw = math.atan2(ay, ax)
    else:
        ccw = math.atan2(1 - 2 * (x * x + z * z), 2 * (x * y - w * z)) - math.pi / 2
    turns = -ccw / (2 * math.pi)
    return turns - math.floor(turns)


def orientation_angle_deg(a, b):
    dot = min(1.0, abs(sum(p * q for p, q in zip(a, b))))
    return math.degrees(2 * math.acos(dot))


def f32(text):
    """The float32 nearest to a decimal string, as the producer holds it, widened exactly to a double."""
    return struct.unpack("<f", struct.pack("<f", float(text)))[0]


def quantize(pos, vel, layout, kind="object"):
    """pos and vel are decimal strings; each is first rounded to the nearest float32."""
    x, y, z = (f32(c) for c in pos)
    if not all(math.isfinite(c) for c in (x, y, z)) or not (0 <= x < 256) or not (0 <= y < 256):
        return None
    if kind == "avatar":
        z = math.floor(z / AVATAR_Z_BAND_M) * AVATAR_Z_BAND_M + AVATAR_Z_BAND_M / 2
    vx, vy, vz = (f32(c) if math.isfinite(f32(c)) else 0.0 for c in vel)
    if layout == 1:
        qx, qy = math.floor(x * 256), math.floor(y * 256)
        qz = min(65535, max(0, math.floor(z * 16)))
        qv = [min(127, max(-128, math.floor(c * 4 + 0.5))) for c in (vx, vy, vz)]
        return [qx, qy, qz] + qv
    qx, qy = math.floor(x), math.floor(y)
    qz = min(255, max(0, math.floor(z / 16)))
    qv = [min(127, max(-128, math.floor(c + 0.5))) for c in (vx, vy)]
    return [qx, qy, qz] + qv


def dequantize(q, layout):
    if layout == 1:
        return [(q[0] + 0.5) / 256, (q[1] + 0.5) / 256, (q[2] + 0.5) / 16, q[3] / 4, q[4] / 4, q[5] / 4]
    return [q[0] + 0.5, q[1] + 0.5, q[2] * 16 + 8, float(q[3]), float(q[4]), 0.0]


def to_coarse(r):
    """Relay derivation of a coarse record from a full one (fields after the index)."""
    x, y, z, vx, vy, _ = r
    v = [min(127, max(-128, (c + 2) // 4)) for c in (vx, vy)]
    return [x >> 8, y >> 8, z >> 8] + v


# ---------------------------------------------------------------------------
# Reference semantics: visibility (visibility.md)
# ---------------------------------------------------------------------------

ZERO = "00000000-0000-0000-0000-000000000000"
BLANK = "5748decc-f629-461c-9a36-a35a221fe21f"
INVISIBLE = ["e97cf410-8e61-7005-ec06-629eba4cd1fb", "38b86f85-2575-52a9-a531-23108d8da837",
             "3a367d1c-bef1-6d43-7595-e88c1e3aadb3", "8dcd4a48-2d37-4909-9f78-f7a9eb4ef903"]
PARTICLE_BLEND_VALID = {0, 1, 2, 3, 4, 5, 7, 9}


def texture_stats(texels):
    alphas = [t[3] for t in texels]
    wa = sum(alphas)
    weighted = [sum(t[c] * t[3] for t in texels) // wa if wa else 0 for c in range(3)]
    plain = [sum(t[c] for t in texels) // len(texels) for c in range(3)]
    return min(alphas), max(alphas), weighted, plain


def face_verdict(face):
    """Returns (counts, reason, renderer_may_draw, rgb or None)."""
    face = dict(face)
    if "rgba_float" in face:
        fl = face["rgba_float"]
        if any(not (isinstance(c, (int, float)) and 0 <= c <= 1) for c in fl):
            return False, "colour-out-of-range", False, None
        face["color"] = [math.floor(f32(str(c)) * 255) for c in fl[:3]]
        face["alpha"] = math.floor(f32(str(fl[3])) * 255)
    tex = face["texture"]
    a_f = face["alpha"]
    if tex == ZERO:
        return False, "no-texture", False, None
    if tex in INVISIBLE:
        return False, "invisible-texture", False, None
    if a_f <= 1:
        return False, "transparent-face", False, None
    if not face.get("finite", True):
        return False, "non-finite-mapping", False, None
    if face.get("mapping", 0) not in (0, 2):
        return False, "unsupported-mapping", False, None
    mat = face.get("material", {"kind": "none"})
    mask_threshold = None
    if mat["kind"] in ("pbr", "malformed", "missing"):
        return False, "material-" + mat["kind"], False, None
    if mat["kind"] == "legacy":
        mode = mat["mode"]
        if mode == 4:
            return False, "material-default-mode", False, None
        if mode > 4:
            return False, "material-unknown-mode", False, None
        if mode == 2 and a_f == 255:
            mask_threshold = max(1, mat["cutoff"])
    if tex == BLANK:
        texels = [[255, 255, 255, 255]]
    else:
        texels = face.get("texels")
        if texels in (None, "unavailable", "undecodable"):
            return False, "texture-uncertain", False, None
    lo, hi, weighted, plain = texture_stats(texels)
    if mask_threshold is not None:
        # Passing texels are opaque on a mask face, so the live threshold is the mask itself.
        if lo >= mask_threshold:
            tex_rgb = plain
        elif hi >= mask_threshold:
            return False, "below-live-threshold", True, None
        else:
            return False, "transparent-texture", False, None
    else:
        if a_f * lo >= LIVE_PRODUCT:
            tex_rgb = weighted
        elif a_f * hi >= 510:
            return False, "below-live-threshold", True, None
        else:
            return False, "transparent-texture", False, None
    rgb = [(face["color"][c] * tex_rgb[c] + 127) // 255 for c in range(3)]
    return True, "visible", True, rgb


def particle_verdict(ps):
    """Returns (visible, reason, summary or None)."""
    flags = ps.get("flags", 0)
    interp_color, interp_scale = flags & 1, flags & 2
    if ps.get("src_max_age_q", 0) > 0 and ps.get("observed_age_ms", 0) * 256 >= ps["src_max_age_q"] * 1000:
        return False, "expired", None
    n, rate_q, age_q = ps["burst_part_count"], ps["burst_rate_q"], ps["part_max_age_q"]
    if n == 0 or age_q == 0:
        return False, "no-particles", None
    sa, ea = ps["start_rgba"][3], ps["end_rgba"][3]
    alpha = max(sa, ea) if interp_color else sa
    if alpha < LIVE_ALPHA:
        return False, "transparent-particles", None
    scale = max(ps["start_scale"]) if not interp_scale else max(max(ps["start_scale"]), max(ps["end_scale"]))
    if scale == 0:
        return False, "zero-size", None
    src, dst = ps.get("blend_src", 7), ps.get("blend_dst", 9)
    if src not in PARTICLE_BLEND_VALID or dst not in PARTICLE_BLEND_VALID:
        return False, "unknown-blend", None
    if src == 1 and dst == 0:
        return False, "no-contribution-blend", None
    tex = ps.get("texture", ZERO)
    if tex in INVISIBLE:
        return False, "invisible-texture", None
    if tex != ZERO:
        texels = [[255, 255, 255, 255]] if tex == BLANK else ps.get("texels")
        if texels in (None, "unavailable", "undecodable"):
            return False, "texture-uncertain", None
        if alpha * max(t[3] for t in texels) < LIVE_PRODUCT:
            return False, "transparent-texture", None
    count = (n * age_q * 100) // 256 if rate_q < 3 else (n * age_q) // rate_q
    if count == 0:
        return False, "no-particles", None
    count = min(65535, count)
    rgb = ps["start_rgba"][:3]
    summary = {"count": count, "color": 0x01000000 | rgb[0] << 16 | rgb[1] << 8 | rgb[2], "alpha": alpha,
               "size_cm": min(400, (scale * 100 + 16) // 32)}
    return True, "visible", summary


def combine_particles(summaries):
    total = sum(s["count"] for s in summaries)
    chans = []
    for shift in (16, 8, 0):
        acc = sum(((s["color"] >> shift) & 0xFF) * s["count"] for s in summaries)
        chans.append((acc + total // 2) // total)
    return {"count": min(65535, total), "color": 0x01000000 | chans[0] << 16 | chans[1] << 8 | chans[2],
            "alpha": max(s["alpha"] for s in summaries), "size_cm": max(s["size_cm"] for s in summaries)}


def size_class(extent):
    for k, limit in enumerate((0.5, 1, 2, 4, 8, 16, 32)):
        if extent < limit:
            return k
    return 7


def entity_verdict(ent):
    """Linkset (or avatar) to its wire state, or None when it is not a live entity."""
    if ent["type"] == "avatar":
        return {"kind": 1, "size_class": 0, "color": 0}
    if ent.get("attachment"):
        return None
    faces, particles, emit_links = [], [], []
    for prim in ent["prims"]:
        if prim.get("te_valid", True) and prim.get("geometry_known", True):
            for face in prim["faces"]:
                ok, _, _, rgb = face_verdict(face)
                if ok:
                    faces.append(rgb)
        if "particles" in prim:
            vis, _, summary = particle_verdict(prim["particles"])
            if vis:
                particles.append(summary)
                emit_links.append(prim["link"])
    physical = ent.get("physical", False)
    if physical:
        kind = 3 if ent.get("vehicle", False) else 2
    elif particles:
        kind = 4
    else:
        return None
    if not faces and not particles:
        return None
    state = {"kind": kind, "size_class": size_class(ent["extent_m"]), "color": 0}
    if faces:
        n = len(faces)
        rgb = [(sum(f[c] for f in faces) + n // 2) // n for c in range(3)]
        state["color"] = 0x01000000 | rgb[0] << 16 | rgb[1] << 8 | rgb[2]
    if particles:
        state["particles"] = combine_particles(particles)
    state["position_link"] = 1 if physical else min(emit_links)
    return state


def parcel_at(parcels, x, y):
    cx, cy = int(x // 4), int(y // 4)
    for p in parcels:
        x0, y0, x1, y1 = p["cells"]
        if x0 <= cx <= x1 and y0 <= cy <= y1:
            return p
    raise ValueError("cell without parcel")


def suppression(world, ent, x, y):
    """Returns the opt-out reason that suppresses the entity at (x, y), or None. Unknown fails closed."""
    region = world.get("region_optout", "none")
    if region == "all":
        return "region-all"
    if region == "unknown":
        return "region-unknown"
    parcel = parcel_at(world["parcels"], x, y)
    if parcel["optout"] == "all":
        return "parcel-all"
    if parcel["optout"] == "unknown":
        return "parcel-unknown"
    avatars = [ent] if ent["type"] == "avatar" else ent.get("seated", [])
    prefix = "" if ent["type"] == "avatar" else "seated-"
    for av in avatars:
        if av.get("user_optout") is True:
            return prefix + "user"
        if av.get("user_optout") == "unknown":
            return prefix + "user-unknown"
        if region == "avatars":
            return prefix + "region-avatars"
        if parcel["optout"] == "avatars":
            return prefix + "parcel-avatars"
    return None


def emission(timeline, min_interval_ms):
    """One source entity. timeline: list of (t, shown, appearance). Returns ops per frame."""
    out, live, last_emit, last_hide, emitted = [], False, None, None, None
    for t, shown, appearance in timeline:
        op = None
        if live and not shown:
            op, live, last_hide = "hidden", False, t
        elif not live and shown:
            if last_hide is None or t - last_hide >= min_interval_ms:
                op, live, last_emit, emitted = "added", True, t, appearance
        elif live and appearance != emitted and t - last_emit >= min_interval_ms:
            op, last_emit, emitted = "updated", t, appearance
        out.append({"t_ms": t, "op": op, "state": emitted if op in ("added", "updated") else None})
    return out


# ---------------------------------------------------------------------------
# Session models (protocol.md "Processing a frame"), shared by both legs
# ---------------------------------------------------------------------------

class SessionError(Exception):
    pass


def state_fields(s):
    return {k: v for k, v in s.items() if k not in ("index", "op")}


def check_state_fields(s, leg):
    op = s.get("op", 0)
    if op not in (1, 2, 3, 4) or not 1 <= s.get("index", 0) <= 65535:
        raise SessionError("state op or index")
    if op in (3, 4):
        if set(s) - {"index", "op"}:
            raise SessionError("hidden or removed with other fields")
        if op == 3 and leg == "subscriber":
            raise SessionError("hidden on the subscriber leg")
        return
    if s.get("kind") not in (1, 2, 3, 4) or s.get("size_class", 0) > 7:
        raise SessionError("state fields")
    if s.get("color", 0) and s["color"] >> 24 != 1:
        raise SessionError("state fields")
    if s["kind"] == 1 and (s.get("size_class", 0) or s.get("color", 0) or "particles" in s):
        raise SessionError("avatar appearance")
    if s["kind"] == 4 and "particles" not in s:
        raise SessionError("emitter without particles")
    sprite = ("sprite_reference", "linkset", "revision", "footprint_width_cm", "footprint_height_cm")
    if any(k in s for k in sprite):
        if s["kind"] not in (2, 3):
            raise SessionError("sprite fields on a kind that carries none")
        link, ref, rev = s.get("linkset"), s.get("sprite_reference"), s.get("revision")
        if (link is None) != (rev is None) or "" in (link, ref, rev) or (link is not None and ref is not None):
            raise SessionError("sprite fields")
        if len(link or "") > 128 or len(rev or "") > 128 or len(ref or "") > 64:
            raise SessionError("sprite fields")
        wide, high = s.get("footprint_width_cm", 0), s.get("footprint_height_cm", 0)
        if has_appearance(s) != (wide > 0 and high > 0) or (wide == 0) != (high == 0):
            raise SessionError("sprite footprint")


def has_appearance(s):
    """A state that names a linkset (producer leg) or a sprite reference (public leg) carries an orientation."""
    return "linkset" in s or "sprite_reference" in s


class Stream:
    """One frame stream: a producer session, or one region of one subscriber connection."""

    def __init__(self, leg):
        self.leg = leg
        self.frame_seq = 0
        self.t = None
        self.epoch = 0
        self.mode = "none"            # none, dots, aggregate, paused
        self.layout = None            # layout of the current epoch
        self.live = {}
        self.updated_at = {}
        self.last_snapshot_t = None
        self.forced = True            # the next snapshot must start a new epoch (start, layout, mode)

    def summary(self):
        # Copy: the live entries are mutated by later frames, and a summary must keep the state after its own step (gap B-01).
        return {"epoch": self.epoch, "mode": self.mode, "last_frame_seq": self.frame_seq,
                "live": {str(i): copy.deepcopy(self.live[i]) for i in sorted(self.live)}}

    def enter_params(self, params):
        if params.get("paused"):
            self.mode, self.live, self.forced = "paused", {}, True
        elif self.mode == "dots" and params["layout"] != self.layout:
            self.forced = True

    def apply(self, params, frames, control=None, kinds_filter=15):
        cell = params.get("aggregate_cell_m", 0)
        allowed = params.get("kinds", 0) & kinds_filter
        for fr in frames:
            if fr.get("frame_seq") != self.frame_seq + 1:
                raise SessionError("frame_seq")
            t = fr.get("t_ms", 0)
            if self.t is not None:
                if t <= self.t:
                    raise SessionError("t_ms")
                if self.leg == "producer" and (t - self.t) * 10 < params["frame_interval_ms"] * 9:
                    raise SessionError("frames closer than frame_interval_ms")
            elif self.leg == "subscriber" and t != 0:
                raise SessionError("stream starts at t_ms 0")
            kind, ep = fr.get("kind", 0), fr.get("epoch", 0)
            states, motion = fr.get("states", []), fr.get("motion", [])
            orient = fr.get("orientation", [])
            idx = [s.get("index", 0) for s in states]
            midx = [r[0] for r in motion]
            oidx = [r[0] for r in orient]
            if idx != sorted(set(idx)):
                raise SessionError("states order")
            if midx != sorted(set(midx)):
                raise SessionError("motion order")
            if oidx != sorted(set(oidx)):
                raise SessionError("orientation order")
            if any(i == 0 for i in midx + oidx):
                raise SessionError("index 0")
            if not all(orientation_valid(r[1]) for r in orient):
                raise SessionError("orientation code")
            for s in states:
                check_state_fields(s, self.leg)
            if kind == 2:
                if not cell or states or motion or orient:
                    raise SessionError("aggregate frame")
                if ep != max(1, self.epoch):
                    raise SessionError("aggregate epoch")
                self.mode, self.live, self.epoch, self.forced = "aggregate", {}, ep, True
            elif kind == 1:
                if cell:
                    raise SessionError("snapshot in aggregate mode")
                if self.forced or self.mode != "dots":
                    if ep != self.epoch + 1:
                        raise SessionError("epoch")
                elif ep not in (self.epoch, self.epoch + 1):
                    raise SessionError("epoch")
                if any(s["op"] != 1 for s in states) or set(idx) != set(midx):
                    raise SessionError("snapshot content")
                if oidx != [s["index"] for s in states if has_appearance(s)]:
                    raise SessionError("a snapshot carries an orientation record for exactly the entities with an appearance")
                exempt = self.forced or self.last_snapshot_t is None
                if self.leg == "producer" and not exempt and t - self.last_snapshot_t < control["state_min_interval_ms"]:
                    raise SessionError("snapshots closer than state_min_interval_ms")
                if ep == self.epoch:
                    self.updated_at = {i: self.updated_at.get(i, t) if i in self.live else t for i in idx}
                else:
                    self.updated_at = {i: t for i in idx}
                self.live = {s["index"]: state_fields(s) for s in states}
                self.epoch, self.mode, self.layout, self.forced = ep, "dots", params["layout"], False
                self.last_snapshot_t = t
            elif kind == 0:
                if cell or self.mode != "dots" or self.forced or ep != self.epoch:
                    raise SessionError("delta without a valid base")
                needs = []
                for s in states:
                    i, op = s["index"], s["op"]
                    if op == 1:
                        if i in self.live:
                            raise SessionError("added for a live index")
                        self.live[i] = state_fields(s)
                        self.updated_at[i] = t
                        if has_appearance(s):
                            needs.append(i)
                    else:
                        if i not in self.live:
                            raise SessionError("op for an index that is not live")
                        if op == 2:
                            last = self.updated_at.get(i)
                            if self.leg == "producer" and last is not None and t - last < control["state_min_interval_ms"]:
                                raise SessionError("state rate")
                            if (self.live[i]["kind"] == 1) != (s["kind"] == 1):
                                raise SessionError("avatar kind change")
                            motion_keep = self.live[i].get("motion")
                            orientation_keep = self.live[i].get("orientation")
                            self.live[i] = state_fields(s)
                            if motion_keep is not None:
                                self.live[i]["motion"] = motion_keep
                            if has_appearance(s):
                                if orientation_keep is None:
                                    needs.append(i)
                                else:
                                    self.live[i]["orientation"] = orientation_keep
                            self.updated_at[i] = t
                        else:
                            del self.live[i]
                for s in states:
                    if s["op"] == 1 and s["index"] not in midx:
                        raise SessionError("added without motion")
            else:
                raise SessionError("frame kind")
            for r in motion:
                if r[0] not in self.live:
                    raise SessionError("motion for an index that is not live")
            for r in orient:
                if r[0] not in self.live:
                    raise SessionError("orientation for an index that is not live")
                if not has_appearance(self.live[r[0]]):
                    raise SessionError("orientation for an entity without an appearance")
            if kind == 0 and any(i not in oidx for i in needs):
                raise SessionError("an entity that gains an appearance needs an orientation record")
            if kind != 2:
                for e in self.live.values():
                    if not (allowed >> (e["kind"] - 1)) & 1:
                        raise SessionError("kind not allowed")
                if self.leg == "producer" and len(self.live) > control["max_entities"]:
                    raise SessionError("max_entities")
                for r in motion:
                    self.live[r[0]]["motion"] = list(r[1:])
                for r in orient:
                    self.live[r[0]]["orientation"] = r[1]
            self.frame_seq, self.t = fr["frame_seq"], t


class ProducerSession:
    def __init__(self):
        self.stream = Stream("producer")
        self.hello = False
        self.relay_hello = False
        self.controls = {}
        self.named = 0
        self.message_seq = 0
        self.last_key = None

    def producer_message(self, msg):
        if ("hello" in msg) == ("data" in msg):
            raise SessionError("exactly one body")
        if "hello" in msg:
            if self.hello:
                raise SessionError("second hello")
            self.hello = True
            return
        if not self.relay_hello:
            raise SessionError("data before the relay's hello")
        d = msg["data"]
        trial = copy.deepcopy(self)
        if d.get("message_seq") != trial.message_seq + 1:
            raise SessionError("message_seq")
        eff = d.get("effective")
        if eff is None or not params_valid(eff):
            raise SessionError("effective parameters")
        cs = d.get("control_seq", 0)
        if cs not in trial.controls or cs < trial.named:
            raise SessionError("control_seq names no control the relay sent, or goes back")
        control = trial.controls[cs]
        if not not_richer(eff, control["params"]):
            raise SessionError("richer than the named control")
        frames = d.get("frames", [])
        if len(frames) > eff["frames_per_message"] or (eff.get("paused") and frames):
            raise SessionError("frame count")
        key = ["paused" if eff.get("paused") else ("aggregate" if eff.get("aggregate_cell_m") else "dots"),
               eff["kinds"], eff["layout"]]
        if trial.last_key not in (None, key) and key[0] != "paused" and not frames:
            raise SessionError("mode, kinds or layout change without a frame")
        if trial.stream.frame_seq == 0 and frames:
            first = frames[0].get("kind", 0)
            if not (first == 1 or (first == 2 and eff.get("aggregate_cell_m"))):
                raise SessionError("first frame must be a snapshot or an aggregate frame")
        trial.stream.enter_params(eff)
        trial.stream.apply(eff, frames, control)
        trial.message_seq, trial.named, trial.last_key = d["message_seq"], cs, key
        self.__dict__.update(trial.__dict__)

    def relay_message(self, msg):
        if "hello" in msg:
            if self.relay_hello:
                raise SessionError("second relay hello")
            self.relay_hello = True
            c = msg["hello"]["control"]
        else:
            if not self.relay_hello:
                raise SessionError("control before the relay's hello")
            c = msg["control"]
        if self.controls and c["control_seq"] <= max(self.controls):
            raise SessionError("control_seq must increase")
        self.controls[c["control_seq"]] = c


class SubscriberSession:
    """The subscriber's view: one Stream per region, plus stream numbers and discards."""

    def __init__(self):
        self.welcomed = False
        self.kinds = 15
        self.regions = {}

    def summary(self):
        out = {}
        for key in sorted(self.regions):
            r = self.regions[key]
            out[f"{key[0]},{key[1]}"] = {"stream": r["stream"], "status": r["status"], "level": r["level"],
                                         "discarded": r["discarded"], **r["s"].summary()}
        return out

    def subscriber_message(self, msg):
        if "subscribe" in msg:
            self.kinds = msg["subscribe"].get("kinds", 0) or 15

    def relay_message(self, msg):
        """Returns the list of regions the subscriber discards and resyncs. Raises for message-level faults."""
        if not self.welcomed:
            if "welcome" not in msg or msg.get("regions") or msg.get("gone"):
                raise SessionError("the first message is the welcome alone")
            self.welcomed = True
            return []
        if "welcome" in msg:
            raise SessionError("a second welcome")
        gone = [(g["grid_x"], g["grid_y"]) for g in msg.get("gone", [])]
        ups = [(u["grid_x"], u["grid_y"]) for u in msg.get("regions", [])]
        if len(set(gone)) != len(gone) or len(set(ups)) != len(ups):
            raise SessionError("a region twice in one list")
        for key in gone:
            self.regions.pop(key, None)
        resync = []
        for u in msg.get("regions", []):
            key = (u["grid_x"], u["grid_y"])
            r = self.regions.get(key)
            stream = u.get("stream", 0)
            if r is None or stream > r["stream"]:
                r = {"stream": stream, "status": 0, "level": 0, "discarded": False, "s": Stream("subscriber")}
                self.regions[key] = r
            elif r["discarded"]:
                continue                      # waiting for a new stream
            try:
                if stream < 1 or stream < r["stream"]:
                    raise SessionError("stream number")
                p = u.get("params")
                if p is None or not params_valid(p) or u.get("level", 0) != level_of(p):
                    raise SessionError("params or level")
                if u.get("status", 0) not in (0, 1) or (u.get("status", 0) == 1 and u.get("frames")):
                    raise SessionError("status")
                if len(u.get("frames", [])) > p["frames_per_message"] or (p.get("paused") and u.get("frames")):
                    raise SessionError("frame count")
                frames = u.get("frames", [])
                if r["s"].frame_seq == 0 and frames:
                    if frames[0].get("kind", 0) not in (1, 2) or frames[0].get("epoch") != 1:
                        raise SessionError("a stream starts with a snapshot or aggregate at epoch 1")
                r["s"].enter_params(p)
                r["s"].apply(p, frames, kinds_filter=self.kinds)
                r["status"], r["level"] = u.get("status", 0), u["level"]
            except SessionError:
                r["discarded"], r["s"] = True, Stream("subscriber")
                resync.append(list(key))
        return resync


# ---------------------------------------------------------------------------
# Vector content
# ---------------------------------------------------------------------------

FULL = {"frame_interval_ms": 200, "frames_per_message": 1, "layout": 1, "kinds": 15}
CONTROL = {"control_seq": 1, "params": FULL, "snapshot_interval_frames": 25, "state_min_interval_ms": 1000,
           "max_entities": 1000, "rotation_interval_s": 900}
NONCE = "9962459161288902424"
HELLO = {"hello": {"minor_version": 0, "grid_x": 1000, "grid_y": 1001, "region_size_m": 256,
                   "session_nonce": NONCE, "start_unix_ms": 1795000000000, "software": "stand-in/1"}}
RELAY_HELLO = {"hello": {"minor_version": 0, "control": CONTROL}}

AV = {"op": 1, "kind": 1}
BALL = {"op": 1, "kind": 2, "size_class": 2, "color": 0x01C04020}
CAR = {"op": 1, "kind": 3, "size_class": 4, "color": 0x01202020}
FOUNTAIN = {"op": 1, "kind": 4, "size_class": 3,
            "particles": {"count": 300, "color": 0x0180C0FF, "alpha": 200, "size_cm": 50}}


LINKSET = "6f2c1a9d03b84e57a1d2c3e4f5061728"
SPRITE_REF = "0123456789abcdef0123456789abcdef"
# A vehicle that names its appearance: the producer leg names the linkset and its private appearance revision, the public leg a sprite
# reference; both carry the footprint (the root-frame box, in centimetres). Either way the entity carries an orientation.
TRUCK = {"op": 1, "kind": 3, "size_class": 4, "color": 0x01202020, "linkset": LINKSET, "revision": "1",
         "footprint_width_cm": 800, "footprint_height_cm": 1200}
PUBLIC_TRUCK = {"op": 1, "kind": 3, "size_class": 4, "color": 0x01202020, "sprite_reference": SPRITE_REF,
                "footprint_width_cm": 800, "footprint_height_cm": 1200}
SQ = f32("0.70710678")


def oc(x, y, z, w):
    """The orientation code of a rotation given as decimal strings or floats (each rounded to float32 first)."""
    return orientation_encode(f32(str(x)), f32(str(y)), f32(str(z)), f32(str(w)))


Q_IDENTITY = oc(0, 0, 0, 1)
Q_CLOCKWISE_90 = oc(0, 0, -SQ, SQ)      # turned a quarter turn clockwise from above: heading 0.25
Q_COUNTER_90 = oc(0, 0, SQ, SQ)         # a quarter turn counterclockwise: heading 0.75
Q_TILTED = oc("0.0616284", "-0.0616284", "-0.7044160", "0.7044160")  # yaw -90 (clockwise), pitch 10: R = Rz Ry Rx


def st(index, base, **kw):
    s = dict(base)
    s["index"] = index
    s.update(kw)
    return s


def end(index, op):
    return {"index": index, "op": op}


def data(seq, frames, params=FULL, control_seq=1):
    return {"data": {"message_seq": seq, "control_seq": control_seq, "effective": params, "frames": frames}}


def rej(err, code, why, **kw):
    out = {"result": "reject", "error": err, "close_code": code, "reason": why}
    out.update(kw)
    return out


def wire_vectors():
    v = []

    def add(vid, desc, direction, msg_type, message=None, hexstr=None, expect=None, context=None):
        raw = bytes.fromhex(hexstr) if hexstr is not None else encode(msg_type, message)
        entry = {"id": vid, "description": desc, "direction": direction, "type": msg_type, "hex": raw.hex(),
                 "length": len(raw), "expect": expect or {"result": "accept"}}
        if message is not None:
            entry["message"] = message
        if context:
            entry["context"] = context
        v.append(entry)

    add("producer-hello", "The producer's first message.", "producer-to-relay", "ProducerMessage", HELLO)
    snap = data(1, [{"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1,
                     "states": [st(0x1A2B, AV), st(0x7F00, BALL)],
                     "motion": [[0x1A2B, 32768, 16384, 400, 4, -2, 0], [0x7F00, 1, 65535, 65535, 127, -128, 0]]}])
    add("region-data-snapshot", "A first snapshot with an avatar and a physical object, full layout. Motion record "
        "values cover the field extremes.", "producer-to-relay", "ProducerMessage", snap,
        context="after producer-hello and the relay's hello in a new session")
    coarse = dict(FULL, layout=2, frames_per_message=5)
    add("region-data-coarse-multi-frame", "Two frames in one message (frames_per_message 5; a message may end a batch "
        "early), coarse layout. Frame 32 moves one entity.", "producer-to-relay", "ProducerMessage",
        data(7, [{"frame_seq": 31, "t_ms": 6000, "epoch": 2, "motion": [[3, 10, 20, 2, 1, -1]]},
                 {"frame_seq": 32, "t_ms": 6200, "epoch": 2, "motion": [[3, 11, 20, 2, 1, -1]]}], coarse),
        context="mid-session, coarse epoch 2; frame 31 follows frame 30")
    add("region-data-sprite-snapshot", "A first snapshot with an avatar and a vehicle that names its appearance (a linkset "
        "and its private revision, with the footprint; the sprite feature, bit 1, negotiated). The vehicle's orientation "
        "record follows the motion blob in field 8: index u16 and the 24-bit code, here the identity (3 + 63 << 2 + 63 << 9 + "
        "63 << 16). The avatar has none.", "producer-to-relay", "ProducerMessage",
        data(1, [{"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1,
                  "states": [st(5, AV), st(300, TRUCK)],
                  "motion": [[5, 25600, 25600, 400, 4, 0, 0], [300, 32768, 16384, 400, 8, -2, 0]],
                  "orientation": [[300, Q_IDENTITY]]}]),
        context="after producer-hello (features 1) and the relay's hello in a new session")
    add("region-data-orientation-delta", "A delta that turns an entity without moving it: an orientation record and no motion "
        "record. Pitch and roll are in the code: a quarter turn clockwise with the nose pitched 10 degrees.", "producer-to-relay",
        "ProducerMessage", data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "orientation": [[3, Q_TILTED]]}]),
        context="mid-session; index 3 is a live vehicle with an appearance (as the sprite snapshot's)")
    add("region-data-heartbeat", "A heartbeat: no frames.", "producer-to-relay", "ProducerMessage", data(9, []),
        context="mid-session")
    agg_params = dict(FULL, frame_interval_ms=1000, aggregate_cell_m=64)
    counts = {"avatar": [0] * 16, "physical": [0] * 16, "vehicle": [0] * 16, "emitter": [0] * 16}
    counts["avatar"][0], counts["avatar"][5], counts["avatar"][15] = 3, 255, 1
    counts["emitter"][2] = 7
    add("region-data-aggregate", "An aggregate frame with 64 m cells (n = 4, 64 count bytes). Cell 0 is the south-west "
        "corner; cell 15 is the north-east corner. A count of 255 means 255 or more.", "producer-to-relay",
        "ProducerMessage", data(12, [{"frame_seq": 60, "t_ms": 20000, "kind": 2, "epoch": 2, "aggregate": counts}],
                                agg_params), context="mid-session")
    add("region-data-paused", "A paused heartbeat (level 6).", "producer-to-relay", "ProducerMessage",
        data(13, [], dict(FULL, paused=True)), context="mid-session")
    add("relay-hello", "The relay's answer to a hello, with the default initial control.", "relay-to-producer",
        "RelayMessage", RELAY_HELLO)
    add("control-level-4", "A control that drops particle emitters (kinds 7) at a lower rate.", "relay-to-producer",
        "RelayMessage", {"control": dict(CONTROL, control_seq=2,
                                         params=dict(FULL, frame_interval_ms=500, frames_per_message=2, kinds=7))})
    add("subscriber-update-sprite", "A region starting stream 1 with a vehicle that carries a sprite reference (the relay's "
        "replacement for linkset and revision) and its footprint, and its orientation record: a quarter turn counterclockwise.",
        "relay-to-subscriber", "RelayToSubscriber",
        {"regions": [{"grid_x": 1000, "grid_y": 1001, "stream": 1, "level": 0, "params": FULL,
                      "frames": [{"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1,
                                  "states": [st(0x1A2B, PUBLIC_TRUCK)],
                                  "motion": [[0x1A2B, 32768, 16384, 400, 4, -2, 0]],
                                  "orientation": [[0x1A2B, Q_COUNTER_90]]}]}]}, context="after the welcome")
    add("subscribe", "A subscriber viewport: zoom 2 (tiles of 2 x 2 regions), 2 x 2 tiles, all kinds.",
        "subscriber-to-relay", "SubscriberMessage",
        {"subscribe": {"minor_version": 0, "zoom": 2, "tile_x_min": 1000, "tile_y_min": 1000, "tile_x_max": 1002,
                       "tile_y_max": 1002}})
    add("subscribe-features-kinds", "A subscription for vehicles only (kinds 4) that offers feature bit 0 (unknown in "
        "1.0, so ignored).", "subscriber-to-relay", "SubscriberMessage",
        {"subscribe": {"minor_version": 0, "zoom": 1, "tile_x_min": 1000, "tile_y_min": 1001, "tile_x_max": 1000,
                       "tile_y_max": 1001, "kinds": 4, "features": 1}})
    add("resync", "A subscriber asks for a fresh stream for one region.", "subscriber-to-relay", "SubscriberMessage",
        {"resync": {"grid_x": 1000, "grid_y": 1001}})
    add("welcome", "The relay's first message to a subscriber.", "relay-to-subscriber", "RelayToSubscriber",
        {"welcome": {"minor_version": 0, "max_tiles": 64, "max_regions": 4096}})
    up = {"gone": [{"grid_x": 990, "grid_y": 990, "reason": 1}],
          "regions": [{"grid_x": 1000, "grid_y": 1001, "stream": 1, "level": 0, "params": FULL,
                       "frames": [{"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1,
                                   "states": [st(0x1A2B, AV)], "motion": [[0x1A2B, 32768, 16384, 400, 4, -2, 0]]}]},
                      {"grid_x": 1001, "grid_y": 1001, "stream": 3, "status": 1, "level": 3,
                       "params": dict(FULL, frame_interval_ms=1000), "frames": []}]}
    add("subscriber-update", "One region gone (producer gone), one region starting stream 1 with a snapshot, one "
        "stale region.", "relay-to-subscriber", "RelayToSubscriber", up, context="after the welcome")

    hello_bytes = encode("ProducerMessage", HELLO)
    inner = encode("ProducerHello", HELLO["hello"]) + tag(15, 0) + varint(300) + tag(16, 1) + bytes(8) + \
        ld(17, b"future") + tag(18, 5) + bytes(4) + tag(19, 3) + tag(1, 0) + b"\x01" + tag(19, 4)
    add("unknown-fields-skipped", "ProducerHello with unknown fields 15 (varint), 16 (fixed64), 17 (bytes), 18 "
        "(fixed32) and 19 (a group, wire types 3 and 4). All are skipped; decodes to the producer-hello message.",
        "producer-to-relay", "ProducerMessage", HELLO, hexstr=ld(1, inner).hex())
    dup = encode("ProducerHello", dict(HELLO["hello"], grid_x=5)) + tag(3, 0) + varint(1000)
    add("duplicate-scalar-last-wins", "grid_x appears twice (5, then 1000). Proto3 keeps the last value: 1000. "
        "Senders must not do this; receivers accept it.", "producer-to-relay", "ProducerMessage", HELLO,
        hexstr=ld(1, dup).hex())
    overlong = ld(1, tag(1, 0) + b"\x80\x00" + encode("ProducerHello", HELLO["hello"]))
    add("overlong-varint-accepted", "minor_version encoded as the two-byte varint 80 00 (value 0), then the normal "
        "hello. Valid protobuf; decodes to the producer-hello message.", "producer-to-relay", "ProducerMessage", HELLO,
        hexstr=overlong.hex())
    fixed_grid = encode("ProducerHello", {k: val for k, val in HELLO["hello"].items() if k != "grid_x"})
    numeric = ld(1, tag(3, 5) + struct.pack("<I", 1000) + fixed_grid)
    add("numeric-wire-type-accepted", "grid_x (a varint field) sent with wire type 5 (fixed32), value 1000. A numeric "
        "field received with another numeric wire type (0, 1 or 5) keeps its value, as protobuf-net does; decodes to "
        "the producer-hello message. Senders must not do this.", "producer-to-relay", "ProducerMessage", HELLO,
        hexstr=numeric.hex())
    add("invalid-utf8-software", "software holds the bytes ff fe (invalid UTF-8). Accepted; software is untrusted "
        "text for logs only.", "producer-to-relay", "ProducerMessage", None,
        hexstr=ld(1, encode("ProducerHello", {k: val for k, val in HELLO["hello"].items() if k != "software"})
                  + ld(8, b"\xff\xfe")).hex())

    add("truncated", "The snapshot message cut off in the middle of a length-delimited field.", "producer-to-relay",
        "ProducerMessage", hexstr=encode("ProducerMessage", snap)[:40].hex(),
        expect=rej("decode", 1007, "length-delimited field runs past the end"))
    add("varint-too-long", "A tag followed by an 11-byte varint.", "producer-to-relay", "ProducerMessage",
        hexstr=(ld(1, tag(7, 0) + b"\xff" * 10 + b"\x01")).hex(),
        expect=rej("decode", 1007, "varint longer than 10 bytes"))
    add("varint-over-64-bits", "A 10-byte varint whose value exceeds 2^64 - 1.", "producer-to-relay",
        "ProducerMessage", hexstr=(ld(1, tag(7, 0) + b"\xff" * 9 + b"\x7f")).hex(),
        expect=rej("decode", 1007, "varint value above 64 bits"))
    add("uint32-overflow", "grid_x (uint32) given the value 2^32 + 5.", "producer-to-relay", "ProducerMessage",
        hexstr=ld(1, tag(3, 0) + varint((1 << 32) + 5)).hex(),
        expect=rej("decode", 1007, "value too large for a uint32 field"))
    add("length-overflow", "Field 2 claims 1,000,000 bytes in a 6-byte message.", "producer-to-relay",
        "ProducerMessage", hexstr=(tag(2, 2) + varint(1000000) + b"\x00\x00").hex(),
        expect=rej("decode", 1007, "length exceeds the message"))
    add("wrong-wire-type", "Known field 2 (data, a message) sent as a varint.", "producer-to-relay", "ProducerMessage",
        hexstr=(tag(2, 0) + varint(5)).hex(), expect=rej("decode", 1007, "a message field with a numeric wire type"))
    frame_bad = tag(1, 0) + b"\x02" + tag(2, 0) + b"\x05" + tag(4, 0) + b"\x01" + tag(6, 0) + b"\x07"
    eff = encode("Params", FULL)
    add("motion-as-varint", "Frame.motion (bytes) sent as a varint inside a frame.", "producer-to-relay",
        "ProducerMessage",
        hexstr=ld(2, tag(1, 0) + b"\x02" + tag(2, 0) + b"\x01" + ld(3, eff) + ld(4, frame_bad)).hex(),
        expect=rej("decode", 1007, "a bytes field with a numeric wire type"))
    add("string-as-varint", "ProducerHello.software sent as a varint.", "producer-to-relay", "ProducerMessage",
        hexstr=ld(1, tag(8, 0) + b"\x05").hex(), expect=rej("decode", 1007, "a string field with a numeric wire type"))
    add("scalar-as-bytes", "grid_x sent as a length-delimited field.", "producer-to-relay", "ProducerMessage",
        hexstr=ld(1, ld(3, b"\x07")).hex(), expect=rej("decode", 1007, "a numeric field with wire type 2"))
    add("wire-type-6", "An unknown field with wire type 6.", "producer-to-relay", "ProducerMessage",
        hexstr=ld(1, hello_bytes[2:] + tag(21, 6) + b"\x00").hex(), expect=rej("decode", 1007, "wire type 6 or 7"))
    add("field-number-zero", "A tag with field number 0.", "producer-to-relay", "ProducerMessage",
        hexstr=ld(1, hello_bytes[2:] + b"\x00\x00").hex(), expect=rej("decode", 1007, "field number 0"))
    add("empty-message", "A ProducerMessage with neither hello nor data.", "producer-to-relay", "ProducerMessage",
        hexstr="", expect=rej("semantic", 4000, "exactly one body"))
    add("both-bodies", "A ProducerMessage with both hello and data (protobuf libraries may keep both).",
        "producer-to-relay", "ProducerMessage", hexstr=(hello_bytes + encode("ProducerMessage", data(1, []))).hex(),
        expect=rej("semantic", 4000, "exactly one body"))
    add("hello-region-size", "region_size_m 512: variable-size regions are not version 1.", "producer-to-relay",
        "ProducerMessage", {"hello": dict(HELLO["hello"], region_size_m=512)},
        expect=rej("semantic", 4000, "region_size_m must be 256"))
    add("hello-zero-nonce", "session_nonce 0.", "producer-to-relay", "ProducerMessage",
        {"hello": {k: val for k, val in HELLO["hello"].items() if k != "session_nonce"}},
        expect=rej("semantic", 4000, "session_nonce must be nonzero"))
    add("hello-long-software", "software is 65 bytes.", "producer-to-relay", "ProducerMessage",
        {"hello": dict(HELLO["hello"], software="x" * 65)}, expect=rej("semantic", 4000, "software over 64 bytes"))
    add("params-out-of-range", "effective.frame_interval_ms 50 (below 100).", "producer-to-relay", "ProducerMessage",
        data(2, [], dict(FULL, frame_interval_ms=50)), expect=rej("semantic", 4000, "frame_interval_ms out of range"),
        context="mid-session")
    add("params-unknown-layout", "effective.layout 3.", "producer-to-relay", "ProducerMessage",
        data(2, [], dict(FULL, layout=3)), expect=rej("semantic", 4000, "unknown layout"), context="mid-session")
    add("params-bad-cell", "effective.aggregate_cell_m 20.", "producer-to-relay", "ProducerMessage",
        data(2, [], dict(FULL, aggregate_cell_m=20)), expect=rej("semantic", 4000, "aggregate_cell_m not 0/16/32/64"),
        context="mid-session")
    add("params-missing", "RegionData without effective.", "producer-to-relay", "ProducerMessage",
        {"data": {"message_seq": 2, "control_seq": 1}}, expect=rej("semantic", 4000, "effective is required"),
        context="mid-session")
    too_many = data(2, [{"frame_seq": 2 + i, "t_ms": 200 * (i + 1), "epoch": 1} for i in range(3)],
                    dict(FULL, frames_per_message=2))
    add("too-many-frames", "Three frames with frames_per_message 2.", "producer-to-relay", "ProducerMessage", too_many,
        expect=rej("semantic", 4000, "more frames than frames_per_message"), context="mid-session")
    add("motion-stride", "A full-layout motion blob of 12 bytes (not a multiple of 11).", "producer-to-relay",
        "ProducerMessage", data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "motion_hex": "00" * 12}]),
        expect=rej("semantic", 4000, "motion length not a multiple of the record size"), context="mid-session")
    def veh_snapshot(**kw):
        return data(1, [dict({"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1, "states": [st(300, TRUCK)],
                              "motion": [[300, 32768, 16384, 400, 0, 0, 0]]}, **kw)])

    ctx_new = "after producer-hello (features 1) and the relay's hello in a new session"
    add("orientation-stride", "An orientation blob of 6 bytes (records are 5 bytes).", "producer-to-relay", "ProducerMessage",
        veh_snapshot(orientation_hex="2c0100000000"),
        expect=rej("semantic", 4000, "orientation length not a multiple of the record size"), context=ctx_new)
    add("orientation-reserved-bit", "An orientation code with bit 23, which is reserved, set.", "producer-to-relay",
        "ProducerMessage", veh_snapshot(orientation=[[300, Q_IDENTITY | 0x800000]]),
        expect=rej("semantic", 4000, "orientation code outside the encoding"), context=ctx_new)
    add("orientation-component-127", "An orientation code whose second kept component stores 127 (components run 0 to 126, "
        "q + 63 for q from -63 to 63).", "producer-to-relay", "ProducerMessage",
        veh_snapshot(orientation=[[300, (Q_IDENTITY & ~(127 << 9)) | (127 << 9)]]),
        expect=rej("semantic", 4000, "orientation code outside the encoding"), context=ctx_new)
    add("orientation-index-zero", "An orientation record with index 0.", "producer-to-relay", "ProducerMessage",
        veh_snapshot(orientation=[[0, Q_IDENTITY]]), expect=rej("semantic", 4000, "index 0 is reserved"), context=ctx_new)
    add("orientation-for-avatar", "A snapshot with an orientation record for an avatar, which carries no appearance.",
        "producer-to-relay", "ProducerMessage",
        data(1, [{"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1, "states": [st(5, AV)],
                  "motion": [[5, 25600, 25600, 400, 4, 0, 0]], "orientation": [[5, Q_IDENTITY]]}]),
        expect=rej("semantic", 4000, "an orientation record only for an entity that names an appearance"), context=ctx_new)
    add("snapshot-appearance-without-orientation", "A snapshot with a vehicle that names its appearance and no orientation "
        "record.", "producer-to-relay", "ProducerMessage", veh_snapshot(),
        expect=rej("semantic", 4000, "a snapshot carries an orientation record for exactly the entities that name an appearance"),
        context=ctx_new)
    add("motion-index-zero", "A motion record with index 0.", "producer-to-relay", "ProducerMessage",
        data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "motion": [[0, 1, 1, 1, 0, 0, 0]]}]),
        expect=rej("semantic", 4000, "index 0 is reserved"), context="mid-session")
    add("aggregate-length", "An aggregate frame with 63 count bytes for 64 m cells (needs 64).", "producer-to-relay",
        "ProducerMessage", data(2, [{"frame_seq": 2, "t_ms": 1000, "kind": 2, "epoch": 1, "aggregate_hex": "00" * 63}],
                                agg_params),
        expect=rej("semantic", 4000, "aggregate length must be 4 * n * n"), context="mid-session")
    add("paused-with-frames", "A paused message that carries a frame.", "producer-to-relay", "ProducerMessage",
        data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1}], dict(FULL, paused=True)),
        expect=rej("semantic", 4000, "a paused message has no frames"), context="mid-session")
    add("oversize-producer-message", "Any producer message of 262,145 bytes (256 KiB + 1). Only the length matters: "
        "the limit is enforced before decoding. The hex field holds just the first bytes.", "producer-to-relay",
        "ProducerMessage", hexstr=hello_bytes[:4].hex(),
        expect=rej("limit", 1009, "message over 262,144 bytes", synthetic_length=262145))
    big_snapshot = data(1, [{"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1,
                             "states": [st(i, AV) for i in range(1, 4098)],
                             "motion": [[i, 100, 100, 100, 0, 0, 0] for i in range(1, 4098)]}], FULL)
    big = encode("ProducerMessage", big_snapshot)
    add("too-many-entities", "A snapshot with 4,097 avatars (protocol maximum 4,096 per frame). Too large to list: "
        "build it from the recipe (message_seq 1, control_seq 1, full parameters, one snapshot frame, frame_seq 1, "
        "t_ms 0, epoch 1, avatars at indices 1 to 4097 in order, every motion record [i, 100, 100, 100, 0, 0, 0]); "
        "the canonical encoding has the given length and SHA-256. hex holds its first 64 bytes.",
        "producer-to-relay", "ProducerMessage", hexstr=big[:64].hex(),
        expect=rej("limit", 1008, "more than 4,096 states or motion records in a frame",
                   synthetic_length=len(big), synthetic_sha256=hashlib.sha256(big).hexdigest()),
        context="after the relay's hello in a new session")
    add("control-out-of-range", "A control with max_entities 5000.", "relay-to-producer", "RelayMessage",
        {"control": dict(CONTROL, control_seq=2, max_entities=5000)},
        expect=rej("semantic", 4000, "max_entities above 4096; the producer closes the connection"))
    add("subscribe-bad-zoom", "zoom 9 (ADR 0005 highest zoom is 8).", "subscriber-to-relay", "SubscriberMessage",
        {"subscribe": {"zoom": 9, "tile_x_min": 0, "tile_y_min": 0, "tile_x_max": 0, "tile_y_max": 0}},
        expect=rej("semantic", 4000, "zoom out of range"))
    add("subscribe-unaligned", "zoom 3 tile origin 1001 is not a multiple of 4.", "subscriber-to-relay",
        "SubscriberMessage", {"subscribe": {"zoom": 3, "tile_x_min": 1001, "tile_y_min": 1000, "tile_x_max": 1001,
                                            "tile_y_max": 1000}},
        expect=rej("semantic", 4000, "tile coordinates must be aligned to 2^(zoom-1)"))
    add("subscribe-inverted", "tile_x_min above tile_x_max.", "subscriber-to-relay", "SubscriberMessage",
        {"subscribe": {"zoom": 1, "tile_x_min": 1002, "tile_y_min": 1000, "tile_x_max": 1000, "tile_y_max": 1000}},
        expect=rej("semantic", 4000, "minimum above maximum"))
    add("subscribe-too-many-tiles", "zoom 1, 9 x 9 = 81 tiles, above max_tiles 64.", "subscriber-to-relay",
        "SubscriberMessage", {"subscribe": {"zoom": 1, "tile_x_min": 1000, "tile_y_min": 1000, "tile_x_max": 1008,
                                            "tile_y_max": 1008}},
        expect=rej("limit", 1008, "((x_max - x_min) / 2^(zoom-1) + 1) x ((y_max - y_min) / 2^(zoom-1) + 1) tiles "
                   "above max_tiles"))
    add("subscriber-level-mismatch", "A region update whose level (0) does not match its params (level 3).",
        "relay-to-subscriber", "RelayToSubscriber", {"regions": [dict(up["regions"][1], level=0)]},
        expect={"result": "reject", "error": "region", "close_code": None,
                "reason": "level must equal the level derived from params; the subscriber discards the region and "
                          "sends Resync"}, context="after the welcome")
    return v


def run_producer_session(sid, desc, steps):
    sess = ProducerSession()
    out_steps, failed = [], False
    for step in steps:
        assert not failed, sid
        msg, expect = step["message"], step.get("expect", "accept")
        direction = step.get("direction", "producer-to-relay")
        mtype = {"producer-to-relay": "ProducerMessage", "relay-to-producer": "RelayMessage"}[direction]
        entry = {"direction": direction, "message": msg, "hex": encode(mtype, msg).hex()}
        try:
            if direction == "producer-to-relay":
                sess.producer_message(msg)
            else:
                sess.relay_message(msg)
            if expect != "accept":
                raise AssertionError(f"{sid}: expected rejection did not happen")
            entry["expect"] = {"result": "accept"}
            if direction == "producer-to-relay" and "data" in msg:
                entry["expect"]["state"] = sess.stream.summary()
        except SessionError as e:
            if expect == "accept":
                raise AssertionError(f"{sid}: unexpected {e}")
            entry["expect"] = rej("semantic", 4000, expect)
            failed = True
        out_steps.append(entry)
    return {"id": sid, "description": desc, "steps": out_steps}


def producer_sessions():
    sessions = []

    def session(sid, desc, steps):
        sessions.append(run_producer_session(sid, desc, steps))

    hello = {"message": HELLO}
    rhello = {"message": RELAY_HELLO, "direction": "relay-to-producer"}

    def ctl(seq, **kw):
        return {"message": {"control": dict(CONTROL, control_seq=seq, **kw)}, "direction": "relay-to-producer"}

    def rh(**kw):
        return {"message": {"hello": {"minor_version": 0, "control": dict(CONTROL, **kw)}},
                "direction": "relay-to-producer"}

    snap1 = {"message": data(1, [{"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1,
                                  "states": [st(5, AV), st(900, BALL)],
                                  "motion": [[5, 25600, 25600, 400, 4, 0, 0], [900, 12800, 51200, 320, 0, 0, 0]]}])}

    session("normal-deltas", "Snapshot, then deltas that move, add and update. Entities at rest are not repeated; "
            "an update keeps the entity's last motion record.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "motion": [[5, 25856, 25600, 400, 4, 0, 0]]}])},
        {"message": data(3, [{"frame_seq": 3, "t_ms": 400, "epoch": 1, "states": [st(77, CAR)],
                              "motion": [[5, 26112, 25600, 400, 4, 0, 0], [77, 1000, 1000, 330, 40, 0, 0]]}])},
        {"message": data(4, [{"frame_seq": 4, "t_ms": 1400, "epoch": 1,
                              "states": [st(900, BALL, op=2, color=0x01FF0000)]}])},
    ])
    session("multi-frame-messages", "Five frames per message (level 1): one message a second at 5 fps.", [
        hello, rh(params=dict(FULL, frames_per_message=5)),
        {"message": data(1, [{"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1, "states": [st(5, AV)],
                              "motion": [[5, 100, 100, 0, 0, 0, 0]]}]
                         + [{"frame_seq": f, "t_ms": 200 * (f - 1), "epoch": 1,
                             "motion": [[5, 100 + 50 * f, 100, 0, 1, 0, 0]]} for f in range(2, 6)],
                         dict(FULL, frames_per_message=5))},
    ])
    session("hide-then-readd", "An entity is hidden (for example it entered an opted-out parcel) and later comes back "
            "under a new random index. The old index may be reused afterwards for anything.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [end(5, 3)]}])},
        {"message": data(3, [{"frame_seq": 3, "t_ms": 1400, "epoch": 1, "states": [st(4242, AV)],
                              "motion": [[4242, 25000, 25600, 400, -4, 0, 0]]}])},
        {"message": data(4, [{"frame_seq": 4, "t_ms": 1600, "epoch": 1, "states": [st(5, CAR)],
                              "motion": [[5, 1, 1, 1, 0, 0, 0]]}])},
    ])
    veh = {"message": data(1, [{"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1,
                                "states": [st(5, AV), st(300, TRUCK)],
                                "motion": [[5, 25600, 25600, 400, 4, 0, 0], [300, 32768, 16384, 400, 8, -2, 0]],
                                "orientation": [[300, Q_IDENTITY]]}])}
    shello = {"message": {"hello": dict(HELLO["hello"], minor_version=1, features=1)}}
    plain_car = {"op": 2, "kind": 3, "size_class": 4, "color": 0x01202020}
    session("orientation-lifecycle", "Orientation is pose: it rides with motion, every frame it changes and not limited by "
            "state_min_interval_ms. A snapshot carries a record for every entity that names an appearance; afterwards a record "
            "only when the code changed (alone, or with motion), one for an entity added with an appearance, and one for an "
            "entity that gains an appearance through an update. An update that drops the appearance ends the entity's "
            "orientation, and a later update that names one again needs a record.", [
        shello, rhello, veh,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "orientation": [[300, Q_CLOCKWISE_90]]}])},
        {"message": data(3, [{"frame_seq": 3, "t_ms": 400, "epoch": 1, "motion": [[300, 33000, 16384, 400, 8, -2, 0]],
                              "orientation": [[300, Q_TILTED]]}])},
        {"message": data(4, [{"frame_seq": 4, "t_ms": 600, "epoch": 1, "states": [st(77, TRUCK, linkset="b" * 32)],
                              "motion": [[77, 1000, 1000, 330, 40, 0, 0]], "orientation": [[77, Q_COUNTER_90]]}])},
        {"message": data(5, [{"frame_seq": 5, "t_ms": 1400, "epoch": 1, "states": [st(300, plain_car)]}])},
        {"message": data(6, [{"frame_seq": 6, "t_ms": 2600, "epoch": 1, "states": [st(300, TRUCK, op=2, revision="2")],
                              "orientation": [[300, Q_IDENTITY]]}])},
        {"message": data(7, [{"frame_seq": 7, "t_ms": 2800, "epoch": 1, "states": [end(77, 3)]}])},
    ])
    session("orientation-missing-on-add", "A vehicle added with an appearance and no orientation record.", [
        shello, rhello, veh,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [st(77, TRUCK, linkset="b" * 32)],
                              "motion": [[77, 1000, 1000, 330, 40, 0, 0]]}]),
         "expect": "an entity added with an appearance needs an orientation record in the same frame"},
    ])
    session("orientation-without-appearance", "An orientation record for an avatar in a delta.", [
        shello, rhello, veh,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "orientation": [[5, Q_CLOCKWISE_90]]}]),
         "expect": "orientation for an entity that names no appearance"},
    ])
    session("orientation-for-ended", "An orientation record in the frame that removes the entity.", [
        shello, rhello, veh,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [end(300, 4)],
                              "orientation": [[300, Q_CLOCKWISE_90]]}]),
         "expect": "orientation for an index removed in the same frame"},
    ])
    session("orientation-after-dropping-appearance", "An update drops the linkset; a later orientation record for the entity.", [
        shello, rhello, veh,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 1400, "epoch": 1, "states": [st(300, plain_car)]}])},
        {"message": data(3, [{"frame_seq": 3, "t_ms": 1600, "epoch": 1, "orientation": [[300, Q_CLOCKWISE_90]]}]),
         "expect": "orientation for an entity that names no appearance"},
    ])
    session("update-gains-appearance-without-orientation", "An entity gains an appearance through an update without a record.", [
        shello, rhello,
        {"message": data(1, [{"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1, "states": [st(300, CAR)],
                              "motion": [[300, 32768, 16384, 400, 8, -2, 0]]}])},
        {"message": data(2, [{"frame_seq": 2, "t_ms": 1400, "epoch": 1, "states": [st(300, TRUCK, op=2)]}]),
         "expect": "an entity that gains an appearance needs an orientation record in the same frame"},
    ])
    session("snapshot-orientation-set", "A snapshot that omits the orientation of an entity that names an appearance.", [
        shello, rhello,
        {"message": data(1, [{"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1, "states": [st(300, TRUCK)],
                              "motion": [[300, 32768, 16384, 400, 8, -2, 0]]}]),
         "expect": "a snapshot carries an orientation record for exactly the entities that name an appearance"},
    ])
    session("hidden-with-fields", "A hidden state that also carries a kind.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [{"index": 5, "op": 3, "kind": 1}]}]),
         "expect": "hidden and removed carry index and op only"},
    ])
    session("hide-with-motion-same-frame", "Motion for an entity in the frame that hides it.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [end(5, 3)],
                              "motion": [[5, 25856, 25600, 400, 4, 0, 0]]}]),
         "expect": "motion for an index hidden in the same frame"},
    ])
    session("motion-after-remove", "Motion for an entity in a frame after its removal.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [end(900, 4)]}])},
        {"message": data(3, [{"frame_seq": 3, "t_ms": 400, "epoch": 1, "motion": [[900, 12800, 51200, 320, 0, 0, 0]]}]),
         "expect": "motion for an index that is not live"},
    ])
    session("second-hello", "A second ProducerHello.", [hello, rhello, {"message": HELLO, "expect": "second hello"}])
    session("data-before-relay-hello", "Data before the relay's hello.", [
        hello, {"message": snap1["message"], "expect": "data before the relay's hello"}])
    session("delta-first", "A session whose first frame is a delta.", [
        hello, rhello,
        {"message": data(1, [{"frame_seq": 1, "t_ms": 0, "epoch": 1, "motion": []}]),
         "expect": "the first frame of a session must be a snapshot or an aggregate frame"},
    ])
    session("aggregate-first", "A crowded region: candidates exceed max_entities 2, so the producer chooses aggregate "
            "mode itself (32 m cells, 1000 ms) and opens with an aggregate frame.", [
        hello, rh(max_entities=2),
        {"message": data(1, [{"frame_seq": 1, "t_ms": 0, "kind": 2, "epoch": 1,
                              "aggregate": {k: ([3] + [0] * 63 if k == "avatar" else [0] * 64) for k in KINDS}}],
                         dict(FULL, frame_interval_ms=1000, aggregate_cell_m=32))},
    ])
    session("frame-gap", "frame_seq jumps from 1 to 3.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 3, "t_ms": 400, "epoch": 1}]), "expect": "frame_seq not consecutive"},
    ])
    session("frame-duplicate", "frame_seq 1 sent again.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 1, "t_ms": 200, "epoch": 1}]), "expect": "frame_seq not consecutive"},
    ])
    session("time-not-increasing", "Frame 2 has the same t_ms as frame 1.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 0, "epoch": 1}]), "expect": "t_ms must strictly increase"},
    ])
    session("frames-too-close", "Frames 150 ms apart under a 200 ms frame interval (the tolerance is 10%).", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 150, "epoch": 1}]),
         "expect": "frames closer than 0.9 x frame_interval_ms"},
    ])
    session("frames-within-tolerance", "Frames 185 ms apart under a 200 ms frame interval: accepted.", [
        hello, rhello, snap1, {"message": data(2, [{"frame_seq": 2, "t_ms": 185, "epoch": 1}])},
    ])
    session("message-seq-gap", "message_seq jumps from 1 to 3.", [
        hello, rhello, snap1,
        {"message": data(3, [{"frame_seq": 2, "t_ms": 200, "epoch": 1}]), "expect": "message_seq not consecutive"},
    ])
    session("discard-and-heal", "The producer discarded messages it had not handed to the socket (they held an "
            "added and a hide). Numbering continues from the last message sent, and the next frame is a same-epoch "
            "snapshot, which is authoritative: index 5 is gone, 901 is new, 900 keeps its index.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 1400, "kind": 1, "epoch": 1,
                              "states": [st(900, BALL), st(901, CAR)],
                              "motion": [[900, 12800, 51200, 320, 0, 0, 0], [901, 500, 500, 300, 8, 0, 0]]}])},
    ])
    session("snapshot-too-soon", "A same-epoch snapshot 400 ms after the previous one (state_min_interval_ms 1000).", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 400, "kind": 1, "epoch": 1, "states": [st(900, BALL)],
                              "motion": [[900, 12800, 51200, 320, 0, 0, 0]]}]),
         "expect": "snapshots closer than state_min_interval_ms"},
    ])
    session("rotation", "A rotation: a snapshot with epoch 2 in which every entity has a freshly drawn random index "
            "(a drawn index may coincide with an old one).", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 1200, "kind": 1, "epoch": 2,
                              "states": [st(5, AV), st(311, BALL)],
                              "motion": [[5, 25856, 25600, 400, 4, 0, 0], [311, 12800, 51200, 320, 0, 0, 0]]}])},
        {"message": data(3, [{"frame_seq": 3, "t_ms": 1400, "epoch": 2, "motion": [[5, 26112, 25600, 400, 4, 0, 0]]}])},
    ])
    session("update-after-rotation", "An update 200 ms after a rotation: the new epoch's added counts for the state "
            "rate limit.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 1200, "kind": 1, "epoch": 2, "states": [st(311, BALL)],
                              "motion": [[311, 12800, 51200, 320, 0, 0, 0]]}])},
        {"message": data(3, [{"frame_seq": 3, "t_ms": 1400, "epoch": 2, "states": [st(311, BALL, op=2, color=0x01000000)]}]),
         "expect": "updated sooner than state_min_interval_ms after the previous added/updated"},
    ])
    session("epoch-skip", "A snapshot that jumps from epoch 1 to epoch 3.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 1200, "kind": 1, "epoch": 3, "states": [st(5, AV)],
                              "motion": [[5, 1, 1, 1, 0, 0, 0]]}]), "expect": "epoch must stay or increase by one"},
    ])
    session("stale-epoch-delta", "After a rotation to epoch 2, a delta still labelled epoch 1.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 1200, "kind": 1, "epoch": 2, "states": [st(311, BALL)],
                              "motion": [[311, 12800, 51200, 320, 0, 0, 0]]}])},
        {"message": data(3, [{"frame_seq": 3, "t_ms": 1400, "epoch": 1}]), "expect": "delta epoch must equal the current epoch"},
    ])
    coarse1 = dict(FULL, layout=2)
    session("layout-change", "The producer switches to the coarse layout: that message starts with a snapshot at the "
            "next epoch, even sooner than state_min_interval_ms after the last snapshot.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "kind": 1, "epoch": 2, "states": [st(17, AV)],
                              "motion": [[17, 100, 100, 1, 0, 0]]}], coarse1)},
    ])
    session("layout-change-without-snapshot", "A coarse-layout delta straight after full-layout frames.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "motion": [[5, 100, 100, 1, 0, 0]]}], coarse1),
         "expect": "a layout change needs a snapshot with the next epoch"},
    ])
    agg = dict(FULL, frame_interval_ms=1000, aggregate_cell_m=32)
    zero = {k: [0] * 64 for k in KINDS}
    one = dict(zero, avatar=[1] + [0] * 63)
    session("aggregate-and-back", "Level 5 and back: the aggregate frame drops every entity; returning to dots needs a "
            "snapshot with the next epoch.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 1000, "kind": 2, "epoch": 1, "aggregate": one}], agg)},
        {"message": data(3, [{"frame_seq": 3, "t_ms": 2000, "kind": 1, "epoch": 2, "states": [st(17, AV)],
                              "motion": [[17, 100, 100, 100, 0, 0, 0]]}])},
    ])
    session("delta-after-aggregate", "A delta straight after aggregate frames.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 1000, "kind": 2, "epoch": 1, "aggregate": zero}], agg)},
        {"message": data(3, [{"frame_seq": 3, "t_ms": 1200, "epoch": 1}]),
         "expect": "leaving aggregate mode needs a snapshot"},
    ])
    session("finer-aggregate-than-control", "The control asks for 32 m cells; the producer sends 16 m cells.", [
        hello, rh(params=dict(FULL, frame_interval_ms=1000, aggregate_cell_m=32)),
        {"message": data(1, [{"frame_seq": 1, "t_ms": 0, "kind": 2, "epoch": 1,
                              "aggregate": {k: [0] * 256 for k in KINDS}}],
                         dict(FULL, frame_interval_ms=1000, aggregate_cell_m=16)),
         "expect": "richer than the named control (finer cells)"},
    ])
    session("pause-and-resume", "Level 6: paused heartbeats, then a snapshot with the next epoch.", [
        hello, rhello, snap1,
        {"message": data(2, [], dict(FULL, paused=True))},
        {"message": data(3, [{"frame_seq": 2, "t_ms": 9000, "kind": 1, "epoch": 2, "states": [st(17, AV)],
                              "motion": [[17, 100, 100, 100, 0, 0, 0]]}])},
    ])
    session("kinds-drop-without-remove", "The effective kinds drop physical objects (kinds 13) but a physical object "
            "stays live.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1}], dict(FULL, kinds=13)),
         "expect": "a live entity's kind is not in effective.kinds"},
    ])
    session("kinds-drop-with-remove", "The same drop, with the physical object removed in the message's first frame.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [end(900, 4)]}],
                         dict(FULL, kinds=13))},
    ])
    session("control-in-flight", "The relay sends control 2 (frame interval 1000 ms). The producer's next message "
            "still names control 1 and runs at 200 ms: accepted (it is checked against control 1). Then it applies "
            "control 2.", [
        hello, rhello, snap1, ctl(2, params=dict(FULL, frame_interval_ms=1000)),
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1}])},
        {"message": data(3, [{"frame_seq": 3, "t_ms": 1200, "epoch": 1}], dict(FULL, frame_interval_ms=1000), 2)},
    ])
    session("control-richer", "Control 2 allows 1000 ms, and the producer names it while sending at 200 ms.", [
        hello, rhello, snap1, ctl(2, params=dict(FULL, frame_interval_ms=1000)),
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1}], FULL, 2),
         "expect": "richer than the named control"},
    ])
    session("control-unknown", "A message naming control_seq 7, which the relay never sent.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1}], FULL, 7),
         "expect": "control_seq names no control the relay sent"},
    ])
    session("control-goes-back", "After naming control 2, a message names control 1 again.", [
        hello, rhello, snap1, ctl(2),
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1}], FULL, 2)},
        {"message": data(3, [{"frame_seq": 3, "t_ms": 400, "epoch": 1}], FULL, 1),
         "expect": "control_seq must not decrease"},
    ])
    session("fewer-frames-per-message-than-control", "The control asks for 5 frames per message; the producer sends "
            "fpm 1.", [
        hello, rh(params=dict(FULL, frames_per_message=5)),
        {"message": data(1, [{"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1, "states": [st(5, AV)],
                              "motion": [[5, 1, 1, 1, 0, 0, 0]]}], FULL),
         "expect": "frames_per_message below the control's (more messages than allowed)"},
    ])
    session("update-rate-limit", "Two updates of one entity 400 ms apart with state_min_interval_ms 1000.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 1000, "epoch": 1, "states": [st(900, BALL, op=2, color=0x01000000)]}])},
        {"message": data(3, [{"frame_seq": 3, "t_ms": 1400, "epoch": 1, "states": [st(900, BALL, op=2, color=0x01FFFFFF)]}]),
         "expect": "updated sooner than state_min_interval_ms after the previous added/updated"},
    ])
    session("added-without-motion", "An added entity with no motion record in its frame.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [st(66, CAR)]}]),
         "expect": "an added entity needs a motion record in the same frame"},
    ])
    session("added-twice", "Added for an index that is already live.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [st(5, AV)],
                              "motion": [[5, 1, 1, 1, 0, 0, 0]]}]), "expect": "added for a live index"},
    ])
    session("states-unordered", "Two states in descending index order.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [end(900, 4), end(5, 4)]}]),
         "expect": "states must be in strictly ascending index order"},
    ])
    session("motion-duplicate-index", "The same index twice in one motion blob.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1,
                              "motion": [[5, 1, 1, 1, 0, 0, 0], [5, 2, 2, 2, 0, 0, 0]]}]),
         "expect": "motion records must be in strictly ascending index order"},
    ])
    session("avatar-appearance", "An avatar with a colour (avatars carry no appearance).", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [st(8, AV, color=0x01FFFFFF)],
                              "motion": [[8, 1, 1, 1, 0, 0, 0]]}]), "expect": "avatars have size_class 0, no colour, no particles"},
    ])
    session("emitter-without-particles", "An emitter with no particle summary.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [st(8, {"op": 1, "kind": 4})],
                              "motion": [[8, 1, 1, 1, 0, 0, 0]]}]), "expect": "an emitter needs particles"},
    ])
    session("over-dot-cap", "Three live entities with max_entities 2.", [
        hello, rh(max_entities=2),
        {"message": data(1, [{"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1,
                              "states": [st(1, AV), st(2, AV), st(3, AV)],
                              "motion": [[1, 1, 1, 1, 0, 0, 0], [2, 2, 2, 2, 0, 0, 0], [3, 3, 3, 3, 0, 0, 0]]}]),
         "expect": "more live entities than max_entities; the producer must aggregate instead"},
    ])
    return sessions


def run_subscriber_session(sid, desc, steps):
    sess = SubscriberSession()
    out_steps, closed = [], False
    for step in steps:
        assert not closed, sid
        msg, expect = step["message"], step.get("expect", "accept")
        direction = step.get("direction", "relay-to-subscriber")
        mtype = {"relay-to-subscriber": "RelayToSubscriber", "subscriber-to-relay": "SubscriberMessage"}[direction]
        entry = {"direction": direction, "message": msg, "hex": encode(mtype, msg).hex()}
        if direction == "subscriber-to-relay":
            sess.subscriber_message(msg)
            entry["expect"] = {"result": "accept"}
        else:
            try:
                resync = sess.relay_message(msg)
                if expect == "close":
                    raise AssertionError(f"{sid}: expected close did not happen")
                if sorted(map(tuple, resync)) != sorted(map(tuple, step.get("resync", []))):
                    raise AssertionError(f"{sid}: resync {resync} != {step.get('resync', [])}")
                entry["expect"] = {"result": "accept", "resync": resync, "regions": sess.summary()}
            except SessionError as e:
                if expect != "close":
                    raise AssertionError(f"{sid}: unexpected close {e}")
                entry["expect"] = rej("semantic", 4000, step["reason"])
                closed = True
        out_steps.append(entry)
    return {"id": sid, "description": desc, "steps": out_steps}


def subscriber_sessions():
    sessions = []

    def session(sid, desc, steps):
        sessions.append(run_subscriber_session(sid, desc, steps))

    welcome = {"message": {"welcome": {"minor_version": 0, "max_tiles": 64, "max_regions": 4096}}}

    def sub(zoom=1, kinds=0):
        # Tiles are named by their lowest grid coordinates, multiples of 2^(zoom-1): the tile holding region 1000,1000 (gap B-02).
        lo = 1000 // (1 << (zoom - 1)) * (1 << (zoom - 1))
        s = {"minor_version": 0, "zoom": zoom, "tile_x_min": lo, "tile_y_min": lo, "tile_x_max": lo,
             "tile_y_max": lo}
        if kinds:
            s["kinds"] = kinds
        return {"message": {"subscribe": s}, "direction": "subscriber-to-relay"}

    def upd(frames, stream=1, params=FULL, status=0, gx=1000, gy=1000, **kw):
        u = {"grid_x": gx, "grid_y": gy, "stream": stream, "level": level_of(params), "params": params,
             "frames": frames}
        if status:
            u["status"] = status
        u.update(kw)
        return {"regions": [u]}

    snap = {"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1, "states": [st(5, AV), st(900, BALL)],
            "motion": [[5, 25600, 25600, 400, 4, 0, 0], [900, 12800, 51200, 320, 0, 0, 0]]}
    aggp = dict(LEVEL_PARAMS[5])
    agg_one = {k: ([2] + [0] * 63 if k == "avatar" else [0] * 64) for k in KINDS}

    session("join-and-deltas", "A region joins the subscription while its producer is at some later epoch: the "
            "relay's stream starts at frame_seq 1, epoch 1 and t_ms 0 regardless. Then a delta.", [
        welcome, sub(),
        {"message": upd([snap])},
        {"message": upd([{"frame_seq": 2, "t_ms": 200, "epoch": 1, "motion": [[5, 25856, 25600, 400, 4, 0, 0]]}])},
    ])
    session("zoom-floor-then-dots", "Zoomed out (zoom 5), the relay sends relay-derived aggregates (level 5). The "
            "subscriber zooms in; the relay returns to dots with a snapshot at the next epoch of its own stream.", [
        welcome, sub(zoom=5),
        {"message": upd([{"frame_seq": 1, "t_ms": 0, "kind": 2, "epoch": 1, "aggregate": agg_one}], params=aggp)},
        sub(zoom=1),
        {"message": upd([dict(snap, frame_seq=2, t_ms=2000, epoch=2)])},
    ])
    session("producer-rotation", "The producer rotates; the relay reflects it as a snapshot at its own next epoch.", [
        welcome, sub(), {"message": upd([snap])},
        {"message": upd([{"frame_seq": 2, "t_ms": 200, "kind": 1, "epoch": 2, "states": [st(77, AV), st(311, BALL)],
                          "motion": [[77, 25856, 25600, 400, 4, 0, 0], [311, 12800, 51200, 320, 0, 0, 0]]}])},
    ])
    session("producer-reconnect", "The producer reconnects (a new session); the relay starts stream 2 for the region, "
            "which replaces everything.", [
        welcome, sub(), {"message": upd([snap])},
        {"message": upd([dict(snap, states=[st(42, AV)], motion=[[42, 1, 1, 1, 0, 0, 0]])], stream=2)},
    ])
    session("gap-then-resync", "A frame_seq gap: the subscriber discards the region and sends Resync; updates for the "
            "old stream are ignored; the relay answers with stream 2.", [
        welcome, sub(), {"message": upd([snap])},
        {"message": upd([{"frame_seq": 3, "t_ms": 400, "epoch": 1}]), "resync": [[1000, 1000]]},
        {"message": {"resync": {"grid_x": 1000, "grid_y": 1000}}, "direction": "subscriber-to-relay"},
        {"message": upd([{"frame_seq": 4, "t_ms": 600, "epoch": 1}])},
        {"message": upd([snap], stream=2)},
    ])
    session("hidden-on-subscriber-leg", "Op 3 (hidden) on the subscriber leg: the relay must send removed (op 4) "
            "for both. Region-level violation: discard and Resync.", [
        welcome, sub(), {"message": upd([snap])},
        {"message": upd([{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [end(5, 3)]}]), "resync": [[1000, 1000]]},
    ])
    session("removed-on-subscriber-leg", "Removed (op 4), as the relay sends it for hidden and removed alike.", [
        welcome, sub(), {"message": upd([snap])},
        {"message": upd([{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [end(5, 4)]}])},
    ])
    session("stream-start-wrong-epoch", "A new stream whose first snapshot has epoch 3 (a relay passing the producer's "
            "epoch through).", [
        welcome, sub(), {"message": upd([dict(snap, epoch=3)]), "resync": [[1000, 1000]]},
    ])
    session("kinds-filter", "A vehicles-only subscriber (kinds 4). The relay sends only vehicles; a physical object "
            "that becomes a vehicle arrives as added, one that stops being a vehicle as removed. params.kinds stays "
            "15 and the level 0.", [
        welcome, sub(kinds=4),
        {"message": upd([{"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1, "states": [st(77, CAR)],
                          "motion": [[77, 1000, 1000, 330, 40, 0, 0]]}])},
        {"message": upd([{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [st(900, CAR)],
                          "motion": [[900, 12800, 51200, 320, 0, 0, 0]]}])},
        {"message": upd([{"frame_seq": 3, "t_ms": 400, "epoch": 1, "states": [end(77, 4)]}])},
        {"message": upd([{"frame_seq": 4, "t_ms": 600, "epoch": 1, "states": [st(5, AV)],
                          "motion": [[5, 1, 1, 1, 0, 0, 0]]}]), "resync": [[1000, 1000]]},
    ])
    truck_snap = {"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1, "states": [st(5, AV), st(900, PUBLIC_TRUCK)],
                  "motion": [[5, 25600, 25600, 400, 4, 0, 0], [900, 12800, 51200, 320, 0, 0, 0]],
                  "orientation": [[900, Q_IDENTITY]]}
    session("sprite-orientation", "A sprite-bearing vehicle on the public leg: its state names a sprite reference and the "
            "footprint, and its orientation record rides in the frame. A later frame turns it without moving it.", [
        welcome, sub(),
        {"message": upd([truck_snap])},
        {"message": upd([{"frame_seq": 2, "t_ms": 200, "epoch": 1, "orientation": [[900, Q_CLOCKWISE_90]]}])},
        {"message": upd([{"frame_seq": 3, "t_ms": 400, "epoch": 1, "motion": [[900, 12900, 51200, 320, 4, 0, 0]],
                          "orientation": [[900, Q_TILTED]]}])},
    ])
    session("sprite-without-orientation", "A snapshot whose vehicle names a sprite reference but has no orientation record: "
            "a region-level violation (discard and Resync).", [
        welcome, sub(),
        {"message": upd([dict(truck_snap, orientation=[])]), "resync": [[1000, 1000]]},
    ])
    session("relay-layout-change", "The relay coarsens a region for this subscriber (a floor at level 2): a snapshot "
            "at the next epoch in the coarse layout. A coarse delta without it is a violation.", [
        welcome, sub(), {"message": upd([snap])},
        {"message": upd([{"frame_seq": 2, "t_ms": 200, "kind": 1, "epoch": 2, "states": [st(5, AV)],
                          "motion": [[5, 100, 100, 1, 1, 0]]}], params=LEVEL_PARAMS[2])},
        {"message": upd([{"frame_seq": 3, "t_ms": 400, "epoch": 2, "motion": [[5, 101, 100, 1, 1, 0]]}],
                        params=LEVEL_PARAMS[2])},
        {"message": upd([{"frame_seq": 4, "t_ms": 600, "epoch": 2, "motion": [[5, 25856, 25600, 400, 4, 0, 0]]}]),
         "resync": [[1000, 1000]]},
    ])
    session("stale-paused-gone", "A region goes stale (no frames), comes back paused (level 6: no dots), then is "
            "gone.", [
        welcome, sub(), {"message": upd([snap])},
        {"message": upd([], status=1)},
        {"message": upd([], params=dict(FULL, paused=True))},
        {"message": {"gone": [{"grid_x": 1000, "grid_y": 1000, "reason": 1}]}},
    ])
    session("region-twice", "The same region twice in one message: a message-level violation; the subscriber "
            "closes.", [
        welcome, sub(),
        {"message": {"regions": [upd([snap])["regions"][0], upd([])["regions"][0]]}, "expect": "close",
         "reason": "a region appears at most once in each list"},
    ])
    session("no-welcome", "A region update before the welcome.", [
        {"message": upd([snap]), "expect": "close", "reason": "the first message is the welcome alone"},
    ])
    return sessions


def relay_vectors():
    conv = []
    for name, pos, vel in [("centre", ["128", "64", "25.5"], ["1.5", "-0.25", "0"]),
                           ("velocity-0.375", ["10", "10", "10"], ["0.375", "-0.375", "0"]),
                           ("last-cell", ["255.99609375", "255.999", "4095.9375"], ["31.75", "-32", "0"]),
                           ("half-metre-velocity", ["1", "2", "3"], ["0.5", "-0.5", "0"])]:
        full = quantize(pos, vel, 1)
        conv.append({"id": name, "position_m": pos, "velocity_mps": vel, "full": full,
                     "derived_coarse": to_coarse(full), "producer_coarse": quantize(pos, vel, 2)})
    combos = []
    for name, prod, floor_level in [("level1-under-floor3", LEVEL_PARAMS[1], 3),
                                    ("self-300ms-under-floor0", dict(FULL, frame_interval_ms=300), 0),
                                    ("kinds7-under-floor5", dict(FULL, kinds=7), 5),
                                    ("aggregate64-under-floor5", dict(LEVEL_PARAMS[5], aggregate_cell_m=64), 5),
                                    ("paused-under-floor0", dict(FULL, paused=True), 0)]:
        out = combine(prod, LEVEL_PARAMS[floor_level])
        combos.append({"id": name, "producer": prod, "floor_level": floor_level,
                       "floor_params": LEVEL_PARAMS[floor_level], "delivered": out, "level": level_of(out)})
    return {
        "layout_conversion": {"description": "Relay derivation of coarse records from full ones (protocol.md, Relay "
                              "derivations): x, y, z = q >> 8; v = clamp(floor((q + 2) / 4)); vz dropped. "
                              "derived_coarse may differ from producer_coarse by one unit; the two are never compared. "
                              "Records here omit the index.", "cases": conv},
        "floor_params": {"description": "Parameters a subscriber receives: per field the less rich of the producer's "
                         "effective parameters and the zoom floor's (protocol.md, Zoom ceiling). The floor rows are "
                         "the default ladder parameters.", "levels": {str(k): v for k, v in LEVEL_PARAMS.items()},
                         "cases": combos},
    }


def producer_vectors():
    vec = {}
    q = []
    cases = [
        ("centre", ["128", "64", "25.5"], ["1.5", "-0.25", "0"], "object"),
        ("origin", ["0", "0", "0"], ["0", "0", "0"], "object"),
        ("last-cell", ["255.99609375", "255.999", "4095.9375"], ["31.75", "-32", "0"], "object"),
        ("clamp-high-z-and-velocity", ["10", "10", "5000"], ["40", "-40", "100"], "object"),
        ("negative-z", ["10", "10", "-3"], ["0", "0", "0"], "object"),
        ("velocity-rounding-half-up", ["10", "10", "10"], ["0.125", "-0.125", "-0.375"], "object"),
        ("parcel-boundary-below", ["63.99609375", "64", "20"], ["0", "0", "0"], "object"),
        ("x-is-256", ["256", "10", "10"], ["0", "0", "0"], "object"),
        ("x-negative", ["-0.001", "10", "10"], ["0", "0", "0"], "object"),
        ("x-not-a-number", ["NaN", "10", "10"], ["0", "0", "0"], "object"),
        ("z-infinite", ["10", "10", "inf"], ["0", "0", "0"], "object"),
        ("velocity-infinite", ["10", "10", "10"], ["inf", "-inf", "nan"], "object"),
        ("avatar-standing-short", ["50", "50", "21.1"], ["1", "0", "0"], "avatar"),
        ("avatar-standing-tall", ["50", "50", "21.9"], ["1", "0", "0"], "avatar"),
        ("avatar-next-band", ["50", "50", "24.0"], ["0", "0", "0"], "avatar"),
        ("avatar-skybox", ["50", "50", "3000.7"], ["0", "0", "0"], "avatar"),
    ]
    for name, pos, vel, kind in cases:
        for layout in (1, 2):
            r = quantize(pos, vel, layout, kind)
            q.append({"id": f"{name}-layout{layout}", "kind": kind, "layout": layout, "position_m": pos,
                      "velocity_mps": vel,
                      "expect": None if r is None else {"record_fields": r, "decoded": dequantize(r, layout)}})
    vec["quantization"] = {"description": "Region-local float32 position and velocity to motion record fields "
                           "(index omitted). Inputs are decimal strings rounded to the nearest float32 (NaN and inf "
                           "are the float values). Avatars first replace z by the centre of its 4 m band. expect null "
                           "means the entity is not reported in this region.", "cases": q}

    lv = []
    for p in [dict(FULL), dict(FULL, frames_per_message=5), dict(FULL, frames_per_message=5, layout=2),
              dict(FULL, frame_interval_ms=1000, layout=2), dict(FULL, kinds=7),
              dict(FULL, kinds=1, frame_interval_ms=1000), dict(FULL, aggregate_cell_m=32, frame_interval_ms=1000),
              dict(FULL, paused=True), dict(FULL, layout=2)]:
        lv.append({"params": p, "level": level_of(p)})
    vec["levels"] = {"description": "Quality level derived from parameters (protocol.md, Quality ladder).", "cases": lv}

    opaque = [[200, 100, 50, 255]]
    cutout = [[255, 255, 255, 255], [0, 0, 0, 0]]
    T = "11111111-0000-4000-8000-0000000000"
    W = [255, 255, 255]
    faces = [
        ("blank-white", {"texture": BLANK, "alpha": 255, "color": W}),
        ("blank-tinted-half", {"texture": BLANK, "alpha": 128, "color": [255, 0, 0]}),
        ("zero-texture", {"texture": ZERO, "alpha": 255, "color": W}),
        ("invisiprim-1", {"texture": INVISIBLE[0], "alpha": 255, "color": W}),
        ("invisiprim-2", {"texture": INVISIBLE[1], "alpha": 255, "color": W}),
        ("viewer-invisible", {"texture": INVISIBLE[2], "alpha": 255, "color": W}),
        ("halcyon-transparent", {"texture": INVISIBLE[3], "alpha": 255, "color": W}),
        ("face-alpha-0", {"texture": BLANK, "alpha": 0, "color": W}),
        ("face-alpha-1", {"texture": BLANK, "alpha": 1, "color": W}),
        ("face-alpha-2-renderer-only", {"texture": BLANK, "alpha": 2, "color": W}),
        ("face-alpha-63", {"texture": BLANK, "alpha": 63, "color": W}),
        ("face-alpha-64", {"texture": BLANK, "alpha": 64, "color": W}),
        ("texel-alpha-63", {"texture": T + "10", "alpha": 255, "color": W, "texels": [[10, 10, 10, 63]]}),
        ("texel-alpha-64", {"texture": T + "11", "alpha": 255, "color": W, "texels": [[10, 10, 10, 64]]}),
        ("product-128-127-fails", {"texture": T + "12", "alpha": 128, "color": W, "texels": [[90, 90, 90, 127]]}),
        ("product-128-128-passes", {"texture": T + "13", "alpha": 128, "color": W, "texels": [[90, 90, 90, 128]]}),
        ("float-alpha-0.999", {"texture": BLANK, "rgba_float": [1, 1, 1, 0.999]}),
        ("float-colour-out-of-range", {"texture": BLANK, "rgba_float": [1.5, 1, 1, 1]}),
        ("float-colour-negative", {"texture": BLANK, "rgba_float": [1, -0.25, 1, 1]}),
        ("opaque-texture", {"texture": "b15ca21d-a787-4106-a0dc-f32d7ac6509a", "alpha": 255, "color": W,
                            "texels": opaque}),
        ("cutout-texture", {"texture": T + "04", "alpha": 255, "color": W, "texels": cutout}),
        ("transparent-texture", {"texture": T + "05", "alpha": 255, "color": W,
                                 "texels": [[255, 0, 0, 0], [0, 255, 0, 1]]}),
        ("alpha-weighted-colour", {"texture": T + "06", "alpha": 255, "color": W,
                                   "texels": [[255, 0, 0, 64], [0, 0, 255, 250]]}),
        ("texture-unavailable", {"texture": T + "07", "alpha": 255, "color": W, "texels": "unavailable"}),
        ("texture-undecodable", {"texture": T + "08", "alpha": 255, "color": W, "texels": "undecodable"}),
        ("planar-mapping", {"texture": BLANK, "alpha": 255, "color": [0, 255, 0], "mapping": 2}),
        ("spherical-mapping", {"texture": BLANK, "alpha": 255, "color": W, "mapping": 4}),
        ("cylindrical-mapping", {"texture": BLANK, "alpha": 255, "color": W, "mapping": 6}),
        ("non-finite-repeat", {"texture": BLANK, "alpha": 255, "color": W, "finite": False}),
        ("pbr-material", {"texture": BLANK, "alpha": 255, "color": W, "material": {"kind": "pbr"}}),
        ("material-missing", {"texture": BLANK, "alpha": 255, "color": W, "material": {"kind": "missing"}}),
        ("material-malformed", {"texture": BLANK, "alpha": 255, "color": W, "material": {"kind": "malformed"}}),
        ("material-default-mode", {"texture": BLANK, "alpha": 255, "color": W,
                                   "material": {"kind": "legacy", "mode": 4, "cutoff": 0}}),
        ("material-unknown-mode", {"texture": BLANK, "alpha": 255, "color": W,
                                   "material": {"kind": "legacy", "mode": 5, "cutoff": 0}}),
        ("material-none-mode-keeps-alpha", {"texture": T + "09", "alpha": 255, "color": W, "texels": cutout,
                                            "material": {"kind": "legacy", "mode": 0, "cutoff": 0}}),
        ("mask-all-pass", {"texture": T + "0a", "alpha": 255, "color": W,
                           "texels": [[100, 0, 0, 128], [0, 100, 0, 200]],
                           "material": {"kind": "legacy", "mode": 2, "cutoff": 128}}),
        ("mask-some-pass", {"texture": T + "0b", "alpha": 255, "color": W,
                            "texels": [[100, 0, 0, 127], [0, 100, 0, 200]],
                            "material": {"kind": "legacy", "mode": 2, "cutoff": 128}}),
        ("mask-cutoff-0-alpha-0", {"texture": T + "0c", "alpha": 255, "color": W, "texels": [[1, 1, 1, 0]],
                                   "material": {"kind": "legacy", "mode": 2, "cutoff": 0}}),
        ("mask-low-cutoff", {"texture": T + "0e", "alpha": 255, "color": W, "texels": [[100, 0, 0, 10]],
                             "material": {"kind": "legacy", "mode": 2, "cutoff": 10}}),
        ("mask-below-opaque-face-is-blend", {"texture": T + "0d", "alpha": 254, "color": W,
                                             "texels": [[100, 0, 0, 70]],
                                             "material": {"kind": "legacy", "mode": 2, "cutoff": 128}}),
    ]
    fv = []
    for name, face in faces:
        ok, reason, renderer, rgb = face_verdict(face)
        fv.append({"id": name, "face": face, "expect": {"counts": ok, "reason": reason,
                                                       "renderer_may_draw": renderer, "rgb": rgb}})
    vec["faces"] = {"description": "Per-face live visibility (visibility.md, Faces). counts: the face makes its "
                    "object visible and contributes its colour. renderer_may_draw: whether the tile renderer's "
                    "visibility rules let it draw any of this face (counts implies renderer_may_draw). rgba_float: "
                    "a simulator's float colour, converted as visibility.md says.", "cases": fv}

    base_ps = {"burst_part_count": 5, "burst_rate_q": 26, "part_max_age_q": 512, "flags": 0,
               "start_rgba": [128, 192, 255, 200], "end_rgba": [255, 255, 255, 0], "start_scale": [16, 16],
               "end_scale": [32, 32], "texture": ZERO}
    pcases = [
        ("default-texture", {}),
        ("interp-colour-uses-max-alpha", {"flags": 1, "start_rgba": [128, 192, 255, 1], "end_rgba": [0, 0, 0, 90]}),
        ("start-alpha-63", {"start_rgba": [128, 192, 255, 63]}),
        ("start-alpha-64", {"start_rgba": [128, 192, 255, 64]}),
        ("interp-scale", {"flags": 2, "start_scale": [0, 0], "end_scale": [128, 64]}),
        ("zero-scale", {"start_scale": [0, 0]}),
        ("no-burst", {"burst_part_count": 0}),
        ("zero-age", {"part_max_age_q": 0}),
        ("rate-floor", {"burst_rate_q": 0, "burst_part_count": 255, "part_max_age_q": 7680}),
        ("short-life", {"burst_part_count": 1, "part_max_age_q": 1, "burst_rate_q": 256}),
        ("expired", {"src_max_age_q": 1280, "observed_age_ms": 5000}),
        ("not-yet-expired", {"src_max_age_q": 1280, "observed_age_ms": 4999}),
        ("invisible-texture", {"texture": INVISIBLE[0]}),
        ("transparent-texture", {"texture": "22222222-0000-4000-8000-000000000001", "texels": [[255, 255, 255, 1]]}),
        ("soft-texture", {"texture": "22222222-0000-4000-8000-000000000002",
                          "texels": [[255, 255, 255, 0], [255, 255, 255, 90]]}),
        ("faint-texture", {"texture": "22222222-0000-4000-8000-000000000004",
                           "texels": [[255, 255, 255, 0], [255, 255, 255, 40]]}),
        ("texture-unavailable", {"texture": "22222222-0000-4000-8000-000000000003", "texels": "unavailable"}),
        ("additive-blend", {"blend_src": 7, "blend_dst": 0}),
        ("zero-one-blend", {"blend_src": 1, "blend_dst": 0}),
        ("unsupported-blend", {"blend_src": 6}),
    ]
    pv = []
    for name, over in pcases:
        ps = dict(base_ps)
        ps.update(over)
        vis, reason, summary = particle_verdict(ps)
        pv.append({"id": name, "particles": ps, "expect": {"visible": vis, "reason": reason, "summary": summary}})
    vec["particles"] = {"description": "Particle system visibility and summary (visibility.md, Particles). Fixed-point "
                        "inputs as stored: rates and ages in 1/256 s, scales in 1/32 m, colours as bytes. The summary "
                        "colour is the start RGB even when only the end alpha is visible (fidelity only).",
                        "cases": pv}

    white = {"texture": BLANK, "alpha": 255, "color": W}
    red = {"texture": BLANK, "alpha": 255, "color": [255, 0, 0]}
    clear = {"texture": BLANK, "alpha": 0, "color": W}
    faint = {"texture": BLANK, "alpha": 2, "color": W}
    glass = {"texture": INVISIBLE[0], "alpha": 255, "color": W}
    fountain_ps = dict(base_ps)
    ents = [
        ("avatar", {"type": "avatar"}),
        ("physical-ball", {"type": "object", "physical": True, "extent_m": 1.5,
                           "prims": [{"link": 1, "faces": [red, white]}]}),
        ("physical-all-invisible", {"type": "object", "physical": True, "extent_m": 1.5,
                                    "prims": [{"link": 1, "faces": [clear, glass]}]}),
        ("physical-near-invisible", {"type": "object", "physical": True, "extent_m": 1.5,
                                     "note": "alpha 2/255: the renderer may blend it, the live map does not show it",
                                     "prims": [{"link": 1, "faces": [faint] * 6}]}),
        ("vehicle-two-prims", {"type": "object", "physical": True, "vehicle": True, "extent_m": 6,
                               "prims": [{"link": 1, "faces": [clear]}, {"link": 2, "faces": [red, red, white]}]}),
        ("nonexistent-face-does-not-count", {"type": "object", "physical": True, "extent_m": 1,
                                             "note": "a mesh whose decoded high LOD has faces 0-6 only; face 7 has an "
                                                     "opaque texture entry but no geometry, so it is not listed",
                                             "prims": [{"link": 1, "faces": [clear] * 7}]}),
        ("malformed-texture-entry", {"type": "object", "physical": True, "extent_m": 1,
                                     "prims": [{"link": 1, "te_valid": False, "faces": [white]}]}),
        ("mesh-geometry-unknown", {"type": "object", "physical": True, "extent_m": 1,
                                   "prims": [{"link": 1, "geometry_known": False, "faces": [white]}]}),
        ("invisible-emitter", {"type": "object", "physical": False, "extent_m": 0.5,
                               "prims": [{"link": 1, "faces": [glass]}, {"link": 3, "faces": [glass],
                                                                        "particles": fountain_ps}]}),
        ("emitter-invisible-particles", {"type": "object", "physical": False, "extent_m": 0.5,
                                         "prims": [{"link": 1, "faces": [white],
                                                    "particles": dict(fountain_ps, start_rgba=[1, 1, 1, 0])}]}),
        ("stationary-object", {"type": "object", "physical": False, "extent_m": 4, "prims": [{"link": 1, "faces": [red]}]}),
        ("attachment", {"type": "object", "attachment": True, "physical": False, "extent_m": 0.2,
                        "prims": [{"link": 1, "faces": [white], "particles": fountain_ps}]}),
        ("physical-with-particles", {"type": "object", "physical": True, "extent_m": 33,
                                     "prims": [{"link": 1, "faces": [white]},
                                               {"link": 2, "faces": [], "particles": fountain_ps},
                                               {"link": 4, "faces": [],
                                                "particles": dict(fountain_ps, burst_part_count=15,
                                                                  start_rgba=[255, 0, 0, 255])}]}),
    ]
    vec["entities"] = {"description": "Linksets and avatars to their added state (producer.md, Entities). expect null: "
                       "not a live entity. position_link: the link number whose world position the motion records "
                       "carry (1 = root).",
                       "cases": [{"id": n, "entity": e, "expect": entity_verdict(e)} for n, e in ents]}

    world = {"region_optout": "none", "parcels": [
        {"id": "west", "cells": [0, 0, 15, 63], "optout": "none"},
        {"id": "private", "cells": [16, 0, 31, 63], "optout": "avatars"},
        {"id": "closed", "cells": [32, 0, 47, 63], "optout": "all"},
        {"id": "east", "cells": [48, 0, 59, 63], "optout": "none"},
        {"id": "loading", "cells": [60, 0, 63, 63], "optout": "unknown"}]}
    av = {"type": "avatar"}
    ov = []
    for name, w, ent, x, y in [
        ("avatar-open", world, av, 10, 10),
        ("avatar-last-cell-before-private", world, av, 63.99609375, 10),
        ("avatar-first-cell-of-private", world, av, 64, 10),
        ("ball-in-private", world, {"type": "object"}, 100, 10),
        ("ball-in-closed", world, {"type": "object"}, 130, 10),
        ("avatar-in-closed", world, av, 130, 10),
        ("vehicle-carrying-avatar-in-private", world, {"type": "object", "seated": [{}]}, 100, 10),
        ("opted-out-user-open-parcel", world, {"type": "avatar", "user_optout": True}, 10, 10),
        ("vehicle-carrying-opted-out-user", world, {"type": "object", "seated": [{"user_optout": True}]}, 10, 10),
        ("user-flag-not-yet-known", world, {"type": "avatar", "user_optout": "unknown"}, 10, 10),
        ("vehicle-carrying-unknown-user", world, {"type": "object", "seated": [{"user_optout": "unknown"}]}, 10, 10),
        ("parcel-flag-not-yet-known", world, {"type": "object"}, 245, 10),
        ("region-flag-not-yet-known", dict(world, region_optout="unknown"), {"type": "object"}, 10, 10),
        ("region-avatars-optout", dict(world, region_optout="avatars"), av, 200, 10),
        ("region-avatars-optout-ball", dict(world, region_optout="avatars"), {"type": "object"}, 200, 10),
        ("region-all-optout-ball", dict(world, region_optout="all"), {"type": "object"}, 200, 10),
    ]:
        reason = suppression(w, ent, x, y)
        ov.append({"id": name, "world": w, "entity": ent, "position_m": [x, y],
                   "expect": {"suppressed": reason is not None, "reason": reason}})
    vec["optouts"] = {"description": "Producer-side opt-outs (producer.md, Opt-outs). Parcels as inclusive 4 m cell "
                      "rectangles [x0, y0, x1, y1]; cell = (floor(x / 4), floor(y / 4)). \"unknown\" is a flag the "
                      "producer has not learned yet (or failed to read): it counts as opted out. A suppressed entity "
                      "is neither sent nor counted in aggregates.", "cases": ov}

    flicker = ["red", "blue"]
    timeline = [(i * 200, True, flicker[i % 2] if 1 <= i <= 10 else "red") for i in range(16)]
    hide = [(t, not (600 <= t < 800 or 1000 <= t < 1200), "red") for t in range(0, 3000, 200)]
    vec["emission"] = {"description": "Per-entity state rate limit with state_min_interval_ms 1000 and frames every "
                       "200 ms (producer.md, State changes). Each input row is the sampled truth at that frame "
                       "(t_ms, shown, appearance); each output row is the state op the producer sends in that frame. "
                       "Re-added entities get a new index (not modelled here).",
                       "cases": [
                           {"id": "appearance-flicker", "input": [list(r) for r in timeline],
                            "expect": emission(timeline, 1000)},
                           {"id": "visibility-flicker", "input": [list(r) for r in hide],
                            "expect": emission(hide, 1000)}]}
    return vec


def te_field(default, overrides=()):
    out = bytearray(default)
    for mask, value in overrides:
        groups = []
        m = mask
        while True:
            groups.append(m & 0x7F)
            m >>= 7
            if not m:
                break
        groups.reverse()
        out += bytes([g | 0x80 for g in groups[:-1]] + [groups[-1]]) + value
    return bytes(out)


def texture_entry(face_overrides=None):
    """A texture entry with the blank texture, opaque white, unit repeats."""
    tex = bytes.fromhex(BLANK.replace("-", ""))
    fields = [(tex, face_overrides or []), (bytes(4), []), (struct.pack("<f", 1.0), []), (struct.pack("<f", 1.0), []),
              (bytes(2), []), (bytes(2), []), (bytes(2), []), (b"\x00", []), (b"\x00", [])]
    out = b""
    for default, overrides in fields:
        out += te_field(default, overrides) + b"\x00"
    return out + b"\x00"  # glow default; the last field may end without its terminator


def orientation_vectors():
    """Reference results of the orientation codec (protocol.md, Orientation records)."""
    ident = ["0", "0", "0", "1"]
    half = "0.70710678"
    cases = [
        ("identity", "No rotation: the dropped component is w, the kept three are zero.", ident),
        ("yaw-90-clockwise", "A quarter turn clockwise seen from above (about -z): heading 0.25.", ["0", "0", "-" + half, half]),
        ("yaw-90-counterclockwise", "A quarter turn counterclockwise: heading 0.75.", ["0", "0", half, half]),
        ("yaw-180", "A half turn about up: w is zero and z is the dropped component.", ["0", "0", "1", "0"]),
        ("negated", "The negated quaternion is the same rotation and has the same code (the dropped component is made "
                    "nonnegative).", ["0", "0", half, "-" + half]),
        ("not-normalized", "A quaternion of length 2 is normalized first: the same code as (1, 0, 0, 0).", ["2", "0", "0", "0"]),
        ("roll-180", "A half turn about x: the dropped component is x.", ["1", "0", "0", "0"]),
        ("tie", "Equal magnitudes: the lowest component index (x) is dropped.", ["0.5", "0.5", "0.5", "0.5"]),
        ("yaw-pitch-roll", "Yaw -90 degrees (clockwise), pitch 30 degrees, roll 40 degrees (R = Rz(yaw) Ry(pitch) Rx(roll)): the heading is 0.25.",
         ["0.4055798", "-0.0616284", "-0.7044160", "0.5792280"]),
        ("pitch-vertical", "Nose straight up: the heading comes from the rotated +Y axis.",
         ["0", "-0.70710678", "0", "0.70710678"]),
        ("zero", "A zero-length quaternion is sent as the identity.", ["0", "0", "0", "0"]),
        ("nan", "A non-finite component is sent as the identity.", ["nan", "0", "0", "1"]),
        ("infinity", "A non-finite component is sent as the identity.", ["0", "inf", "0", "1"]),
    ]
    out = []
    for cid, desc, q in cases:
        code = orientation_encode(*[f32(c) for c in q])
        dec = orientation_decode(code)
        entry = {"id": cid, "description": desc, "input": q, "code": code, "code_hex": "%06x" % code,
                 "decoded": [round(v, 12) + 0.0 for v in dec], "heading_turns": round(orientation_heading_turns(dec), 9) + 0.0}
        ref = [f32(c) for c in q]
        if all(math.isfinite(v) for v in ref) and any(ref):
            n = math.sqrt(sum(v * v for v in ref))
            entry["error_deg"] = round(orientation_angle_deg([v / n for v in ref], dec), 4)
        out.append(entry)
    # A deterministic sample (xorshift64*, rejection from the cube) for the measured precision.
    state, errors = 0x9E3779B97F4A7C15, []
    while len(errors) < 100000:
        v = []
        for _ in range(4):
            state ^= state >> 12
            state ^= (state << 25) & 0xFFFFFFFFFFFFFFFF
            state ^= state >> 27
            v.append(((state * 0x2545F4914F6CDD1D) & 0xFFFFFFFFFFFFFFFF) / 2 ** 63 - 1)
        n = math.sqrt(sum(c * c for c in v))
        if not 0.1 < n <= 1:
            continue
        q = [c / n for c in v]
        errors.append(orientation_angle_deg(q, orientation_decode(orientation_encode(*q))))
    invalid = [
        {"code": 0x800000, "reason": "bit 23 is reserved"},
        {"code": 0x7FFFFF, "reason": "every kept component stores 127"},
        {"code": 127 << 2, "reason": "the first kept component stores 127"},
        {"code": 127 << 9, "reason": "the second kept component stores 127"},
        {"code": 127 << 16, "reason": "the third kept component stores 127"},
    ]
    return {"description": "Orientation codec: the code of a rotation (inputs are decimal strings rounded to float32 first; "
            "nan and inf are literal), its decoded unit quaternion (x, y, z, w), the map heading in turns clockwise from "
            "north, and the angle between input and decoded rotation. invalid lists codes a receiver rejects. measured is "
            "the error over 100,000 deterministic pseudo-random rotations (xorshift64*, seed 0x9E3779B97F4A7C15).",
            "scale": "63 * sqrt(2)", "cases": out, "invalid": invalid,
            "measured": {"samples": len(errors), "max_error_deg": round(max(errors), 3),
                         "mean_error_deg": round(sum(errors) / len(errors), 3)}}


def te_vectors():
    cases = []
    ok = texture_entry()
    cases.append(("minimal", ok, True, "Every field's default value, each followed by 0; glow ends the entry. Colour "
                  "00 00 00 00 is opaque white (stored inverted)."))
    cases.append(("glow-terminated", ok + b"\x00", True, "The same, with glow's optional terminator."))
    mat = ok + b"\x00" + bytes(16)
    cases.append(("with-material-defaults", mat, True, "Glow terminated, then a legacy material id default (16 bytes)."))
    cases.append(("face-override", texture_entry([(0b100, bytes.fromhex(INVISIBLE[0].replace("-", "")))]), True,
                  "Face 2 overrides the texture (mask 0x04)."))
    cases.append(("multi-byte-mask", texture_entry([(1 << 20, bytes(16))]), True,
                  "Face 20 overrides the texture: mask 1<<20 in three 7-bit groups."))
    cases.append(("truncated-default", ok[:10], False, "Cut inside the texture default."))
    cases.append(("missing-terminator", ok[:16], False, "Texture default with no terminator and nothing after it."))
    lead = bytes.fromhex(BLANK.replace("-", "")) + b"\x80\x84" + bytes(16) + b"\x00" + ok[17:]
    cases.append(("noncanonical-mask", lead, False, "A face mask starting with the byte 0x80 (a leading zero group)."))
    cases.append(("overlapping-masks", texture_entry([(0b110, bytes(16)), (0b011, bytes(16))]), False,
                  "Masks 0x06 and 0x03 both name face 1."))
    both = ok + b"\x00" + bytes(16) + b"\x00" + bytes(16)
    cases.append(("with-both-material-defaults", both, True, "Legacy material and render material defaults, the last "
                  "one unterminated."))
    cases.append(("trailing-bytes", both + b"\x00\x01", False, "A byte after the render material field's terminator."))
    return {"description": "Texture entry framing (visibility.md, Texture entry framing). A prim whose texture entry "
            "fails framing has no visible face.",
            "cases": [{"id": i, "hex": b.hex(), "valid": valid, "description": d} for i, b, valid, d in cases]}


_SCALAR_LIST = re.compile(r"\[\s+((?:-?[0-9.]+|true|false|null|\"[^\"\n]*\")(?:,\s+(?:-?[0-9.]+|true|false|null|\"[^\"\n]*\"))*)\s+\]")


def dump(obj):
    text = json.dumps(obj, indent=1, sort_keys=True, ensure_ascii=True)
    # Keep lists of scalars (motion records, texels, counts) on one line.
    text = _SCALAR_LIST.sub(lambda m: "[" + ", ".join(p.strip() for p in m.group(1).split(",")) + "]", text)
    return text + "\n"


def build():
    header = {"spec_version": SPEC_VERSION, "generator": "eng/live-map/generate_vectors.py"}
    return {
        "wire.json": dump(dict(header, description="Single-message codec vectors. hex is the complete WebSocket "
                               "message payload. Rejections name the error class and the close code.",
                               vectors=wire_vectors())),
        "sessions.json": dump(dict(header, description="Ordered steps on one connection. producer_sessions: the "
                                   "relay's session model on the producer leg, with its state after each accepted "
                                   "data step. subscriber_sessions: the subscriber's model on the subscriber leg, with "
                                   "the regions it holds after each relay message and the regions it discards and "
                                   "resyncs.", control=CONTROL, producer_sessions=producer_sessions(),
                                   subscriber_sessions=subscriber_sessions())),
        "producer.json": dump(dict(header, **producer_vectors())),
        "relay.json": dump(dict(header, **relay_vectors())),
        "texture-entry.json": dump(dict(header, **te_vectors())),
        "orientation.json": dump(dict(header, **orientation_vectors())),
    }


def main():
    check = "--check" in sys.argv[1:]
    files = build()
    stale = []
    for name, text in files.items():
        path = OUT / name
        if check:
            if not path.exists() or path.read_text(encoding="ascii") != text:
                stale.append(name)
        else:
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(text, encoding="ascii", newline="\n")
    if check:
        if stale:
            print("out of date: " + ", ".join(stale))
            return 1
        print("vectors up to date")
    return 0


if __name__ == "__main__":
    sys.exit(main())
