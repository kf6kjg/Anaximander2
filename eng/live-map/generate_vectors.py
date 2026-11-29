#!/usr/bin/env python3
"""Generate the live map conformance vectors in docs/live-map/vectors/.

Usage:
    python3 eng/live-map/generate_vectors.py           # write the vector files
    python3 eng/live-map/generate_vectors.py --check   # fail if any file would change

Standard library only. The output is deterministic: no clocks, no randomness,
sorted JSON keys and a fixed layout, so a regeneration is byte-identical.

The protobuf encoder below writes the canonical form that protocol.md asks
producers to send: fields in ascending number, proto3 default values omitted,
minimal varints. The reference functions (quantization, visibility, particles,
opt-outs, rate limits) are the executable form of producer.md and visibility.md.
Where they and the prose disagree, that is a specification bug to report.
"""

import hashlib
import json
import math
import re
import struct
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
OUT = ROOT / "docs" / "live-map" / "vectors"
SPEC_VERSION = "1.0"

# ---------------------------------------------------------------------------
# Minimal proto3 encoder driven by a copy of live-map.proto's field table.
# ---------------------------------------------------------------------------

U, B, F64, BYTES, STR = "uint", "bool", "fixed64", "bytes", "string"

SCHEMA = {
    "Params": [(1, "frame_interval_ms", U), (2, "frames_per_message", U), (3, "layout", U),
               (4, "kinds", U), (5, "aggregate_cell_m", U), (6, "paused", B)],
    "Frame": [(1, "frame_seq", U), (2, "t_ms", U), (3, "kind", U), (4, "epoch", U),
              (5, "states", "rep:EntityState"), (6, "motion", "motion"), (7, "aggregate", "aggregate")],
    "EntityState": [(1, "index", U), (2, "op", U), (3, "kind", U), (4, "size_class", U), (5, "color", U),
                    (6, "particles", "msg:ParticleSummary")],
    "ParticleSummary": [(1, "count", U), (2, "color", U), (3, "alpha", U), (4, "size_cm", U)],
    "ProducerMessage": [(1, "hello", "msg:ProducerHello"), (2, "data", "msg:RegionData")],
    "ProducerHello": [(1, "minor_version", U), (2, "features", U), (3, "grid_x", U), (4, "grid_y", U),
                      (5, "region_size_m", U), (6, "session_nonce", F64), (7, "start_unix_ms", U),
                      (8, "software", STR)],
    "RegionData": [(1, "message_seq", U), (2, "control_seq", U), (3, "effective", "msg:Params"),
                   (4, "frames", "rep:Frame")],
    "RelayMessage": [(1, "hello", "msg:RelayHello"), (2, "control", "msg:Control")],
    "RelayHello": [(1, "minor_version", U), (2, "features", U), (3, "control", "msg:Control")],
    "Control": [(1, "control_seq", U), (2, "params", "msg:Params"), (3, "snapshot_interval_frames", U),
                (4, "state_min_interval_ms", U), (5, "max_entities", U), (6, "rotation_interval_s", U)],
    "SubscriberMessage": [(1, "subscribe", "msg:Subscribe"), (2, "resync", "msg:Resync")],
    "Subscribe": [(1, "minor_version", U), (2, "zoom", U), (3, "tile_x_min", U), (4, "tile_y_min", U),
                  (5, "tile_x_max", U), (6, "tile_y_max", U), (7, "kinds", U)],
    "Resync": [(1, "grid_x", U), (2, "grid_y", U)],
    "RelayToSubscriber": [(1, "welcome", "msg:SubscriberWelcome"), (2, "gone", "rep:RegionGone"),
                          (3, "regions", "rep:RegionUpdate")],
    "SubscriberWelcome": [(1, "minor_version", U), (2, "features", U), (3, "max_tiles", U)],
    "RegionUpdate": [(1, "grid_x", U), (2, "grid_y", U), (3, "session", U), (4, "status", U), (5, "level", U),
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
    if type_name in ("RegionData",):
        ctx["layout"] = value.get("effective", {}).get("layout", 0)
        ctx["cell"] = value.get("effective", {}).get("aggregate_cell_m", 0)
    if type_name == "RegionUpdate":
        ctx["layout"] = value.get("params", {}).get("layout", 0)
        ctx["cell"] = value.get("params", {}).get("aggregate_cell_m", 0)
    out = bytearray()
    for field, name, kind in SCHEMA[type_name]:
        if name not in value and not (name in ("motion", "aggregate") and name + "_hex" in value):
            continue
        v = value.get(name)
        if kind == U:
            if v:
                out += tag(field, 0) + varint(v)
        elif kind == B:
            if v:
                out += tag(field, 0) + b"\x01"
        elif kind == F64:
            if v:
                out += tag(field, 1) + struct.pack("<Q", v)
        elif kind == STR:
            if v:
                out += ld(field, v.encode("utf-8"))
        elif kind == "motion":
            raw = bytes.fromhex(value["motion_hex"]) if "motion_hex" in value else pack_motion(v, ctx["layout"])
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
# Reference semantics (producer.md, protocol.md)
# ---------------------------------------------------------------------------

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


def _floor_div(a, b):
    return a // b


def f32(text):
    """The float32 nearest to a decimal string, as the producer holds it, widened exactly to a double."""
    return struct.unpack("<f", struct.pack("<f", float(text)))[0]


def quantize(pos, vel, layout):
    """pos and vel are decimal strings; each is first rounded to the nearest float32."""
    x, y, z = (f32(c) for c in pos)
    if any(c != c for c in (x, y, z)) or not (0 <= x < 256) or not (0 <= y < 256):
        return None
    vx, vy, vz = (0.0 if f32(c) != f32(c) else f32(c) for c in vel)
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
        if lo >= mask_threshold:
            tex_rgb = plain
            ok, reason = True, "visible"
        elif hi >= mask_threshold:
            return False, "partially-visible", True, None
        else:
            return False, "transparent-texture", False, None
    else:
        if a_f * lo >= 510:
            tex_rgb = weighted
            ok, reason = True, "visible"
        elif a_f * hi >= 510:
            return False, "partially-visible", True, None
        else:
            return False, "transparent-texture", False, None
    rgb = [(face["color"][c] * tex_rgb[c] + 127) // 255 for c in range(3)]
    return ok, reason, True, rgb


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
    if alpha <= 1:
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
        if alpha * max(t[3] for t in texels) < 510:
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
    """Returns the opt-out reason that suppresses the entity at (x, y), or None."""
    region = world.get("region_optout", "none")
    if region == "all":
        return "region-all"
    parcel = parcel_at(world["parcels"], x, y)
    avatars = [ent] if ent["type"] == "avatar" else ent.get("seated", [])
    if parcel["optout"] == "all":
        return "parcel-all"
    for av in avatars:
        if av.get("user_optout"):
            return "user" if ent["type"] == "avatar" else "seated-user"
        if region == "avatars":
            return "region-avatars" if ent["type"] == "avatar" else "seated-region-avatars"
        if parcel["optout"] == "avatars":
            return "parcel-avatars" if ent["type"] == "avatar" else "seated-parcel-avatars"
    return None


def emission(timeline, interval_ms, min_interval_ms):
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
# Session model, used to compute the expected state after each valid step.
# Errors are asserted by hand in the vector definitions and checked here.
# ---------------------------------------------------------------------------

class SessionError(Exception):
    pass


def apply_frames(state, params, frames, producer_leg, control=None):
    cell = params.get("aggregate_cell_m", 0)
    for fr in frames:
        if fr["frame_seq"] != state["frame_seq"] + 1:
            raise SessionError("frame_seq")
        if fr["t_ms"] <= state["t_ms"] and state["frame_seq"]:
            raise SessionError("t_ms")
        kind = fr.get("kind", 0)
        ep = fr.get("epoch", 0)
        states = fr.get("states", [])
        motion = fr.get("motion", [])
        idx = [s["index"] for s in states]
        if idx != sorted(set(idx)):
            raise SessionError("states order")
        midx = [r[0] for r in motion]
        if midx != sorted(set(midx)):
            raise SessionError("motion order")
        if kind == 2:
            if not cell or states or motion:
                raise SessionError("aggregate frame")
            if ep != max(1, state["epoch"]):
                raise SessionError("epoch")
            state.update(mode="aggregate", live={}, epoch=ep)
        elif kind == 1:
            if cell:
                raise SessionError("snapshot in aggregate mode")
            if not (ep == state["epoch"] + 1 or (ep == state["epoch"] and state["mode"] == "dots")):
                raise SessionError("epoch")
            if any(s["op"] != 1 for s in states) or set(idx) != set(midx):
                raise SessionError("snapshot content")
            # A healing snapshot neither counts for nor resets the state rate limit; a new epoch has new indices.
            keep = state["updated_at"] if ep == state["epoch"] else {}
            state["updated_at"] = {i: keep.get(i) for i in idx}
            state["live"], state["epoch"], state["mode"] = {}, ep, "dots"
            for s in states:
                state["live"][s["index"]] = {k: v for k, v in s.items() if k not in ("index", "op")}
        elif kind == 0:
            if cell or state["mode"] != "dots" or ep != state["epoch"]:
                raise SessionError("delta without snapshot")
            for s in states:
                i, op = s["index"], s["op"]
                if op == 1:
                    if i in state["live"]:
                        raise SessionError("added live index")
                    state["live"][i] = {k: v for k, v in s.items() if k not in ("index", "op")}
                    state["updated_at"][i] = fr["t_ms"]
                elif op in (2, 3, 4):
                    if i not in state["live"]:
                        raise SessionError("op on unknown index")
                    if op == 2:
                        last = state["updated_at"].get(i)
                        if producer_leg and last is not None and fr["t_ms"] - last < control["state_min_interval_ms"]:
                            raise SessionError("state rate")
                        if (state["live"][i]["kind"] == 1) != (s["kind"] == 1):
                            raise SessionError("avatar kind change")
                        state["live"][i] = {k: v for k, v in s.items() if k not in ("index", "op")}
                        state["updated_at"][i] = fr["t_ms"]
                    else:
                        del state["live"][i]
                else:
                    raise SessionError("unknown op")
            for s in states:
                if s["op"] == 1 and s["index"] not in midx:
                    raise SessionError("added without motion")
        else:
            raise SessionError("frame kind")
        for s in states:
            if s["op"] in (1, 2):
                if not 1 <= s["index"] <= 65535 or s.get("kind") not in (1, 2, 3, 4):
                    raise SessionError("state fields")
                if s.get("size_class", 0) > 7 or (s.get("color", 0) and s["color"] >> 24 != 1):
                    raise SessionError("state fields")
                if s["kind"] == 1 and (s.get("size_class", 0) or s.get("color", 0) or "particles" in s):
                    raise SessionError("avatar appearance")
                if s["kind"] == 4 and "particles" not in s:
                    raise SessionError("emitter without particles")
        for r in motion:
            if r[0] not in state["live"]:
                raise SessionError("motion for index not live")
        if kind != 2:
            for i, e in state["live"].items():
                if not (params["kinds"] >> (e["kind"] - 1)) & 1:
                    raise SessionError("kind not allowed")
            if producer_leg and len(state["live"]) > control["max_entities"]:
                raise SessionError("max_entities")
            for r in motion:
                state["live"][r[0]]["motion"] = list(r[1:])
        state["frame_seq"], state["t_ms"] = fr["frame_seq"], fr["t_ms"]


def new_state():
    return {"frame_seq": 0, "t_ms": 0, "epoch": 0, "mode": "none", "live": {}, "updated_at": {}, "message_seq": 0,
            "last_key": None}


def params_key(p):
    mode = "paused" if p.get("paused") else ("aggregate" if p.get("aggregate_cell_m", 0) else "dots")
    return [mode, p.get("kinds", 0)]


def summarize(state):
    return {"epoch": state["epoch"], "mode": state["mode"], "last_frame_seq": state["frame_seq"],
            "live": {str(i): state["live"][i] for i in sorted(state["live"])}}


# ---------------------------------------------------------------------------
# Vector content
# ---------------------------------------------------------------------------

FULL = {"frame_interval_ms": 200, "frames_per_message": 1, "layout": 1, "kinds": 15}
CONTROL = {"control_seq": 1, "params": FULL, "snapshot_interval_frames": 25, "state_min_interval_ms": 1000,
           "max_entities": 1000, "rotation_interval_s": 900}
HELLO = {"hello": {"minor_version": 0, "grid_x": 1000, "grid_y": 1001, "region_size_m": 256,
                   "session_nonce": 0x8A41C3D2E5F60718, "start_unix_ms": 1795000000000, "software": "stand-in/1"}}
RELAY_HELLO = {"hello": {"minor_version": 0, "control": CONTROL}}

AV = {"op": 1, "kind": 1}
BALL = {"op": 1, "kind": 2, "size_class": 2, "color": 0x01C04020}
CAR = {"op": 1, "kind": 3, "size_class": 4, "color": 0x01202020}
FOUNTAIN = {"op": 1, "kind": 4, "size_class": 3,
            "particles": {"count": 300, "color": 0x0180C0FF, "alpha": 200, "size_cm": 50}}


def st(index, base, **kw):
    s = dict(base)
    s["index"] = index
    s.update(kw)
    return s


def data(seq, frames, params=FULL, control_seq=1):
    return {"data": {"message_seq": seq, "control_seq": control_seq, "effective": params, "frames": frames}}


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
        context="after producer-hello in a new session")
    coarse = dict(FULL, layout=2, frames_per_message=5)
    add("region-data-coarse-multi-frame", "Two frames in one message (frames_per_message 5 allows up to five), coarse "
        "layout. Frame 2 is a delta that moves one entity and adds none.", "producer-to-relay", "ProducerMessage",
        data(7, [{"frame_seq": 31, "t_ms": 6000, "epoch": 1, "motion": [[3, 10, 20, 2, 1, -1]]},
                 {"frame_seq": 32, "t_ms": 6200, "epoch": 1, "motion": [[3, 11, 20, 2, 1, -1]]}], coarse),
        context="mid-session; frame 31 follows frame 30")
    add("region-data-heartbeat", "A heartbeat: no frames.", "producer-to-relay", "ProducerMessage", data(9, []))
    agg_params = dict(FULL, frame_interval_ms=1000, aggregate_cell_m=64)
    counts = {"avatar": [0] * 16, "physical": [0] * 16, "vehicle": [0] * 16, "emitter": [0] * 16}
    counts["avatar"][0], counts["avatar"][5], counts["avatar"][15] = 3, 255, 1
    counts["emitter"][2] = 7
    add("region-data-aggregate", "An aggregate frame with 64 m cells (n = 4, 64 count bytes). Cell 0 is the south-west "
        "corner; cell 15 is the north-east corner. A count of 255 means 255 or more.", "producer-to-relay",
        "ProducerMessage", data(12, [{"frame_seq": 60, "t_ms": 20000, "kind": 2, "epoch": 2, "aggregate": counts}],
                                agg_params))
    add("region-data-paused", "A paused heartbeat (level 6).", "producer-to-relay", "ProducerMessage",
        data(13, [], dict(FULL, paused=True)))
    add("relay-hello", "The relay's answer to a hello, with the default initial control.", "relay-to-producer",
        "RelayMessage", RELAY_HELLO)
    add("control-level-4", "A control that drops particle emitters (kinds 7) at a lower rate.", "relay-to-producer",
        "RelayMessage", {"control": dict(CONTROL, control_seq=2,
                                         params=dict(FULL, frame_interval_ms=500, frames_per_message=2, kinds=7))})
    add("subscribe", "A subscriber viewport: zoom 2 (tiles of 2 x 2 regions), 2 x 2 tiles.", "subscriber-to-relay",
        "SubscriberMessage", {"subscribe": {"minor_version": 0, "zoom": 2, "tile_x_min": 1000, "tile_y_min": 1000,
                                            "tile_x_max": 1002, "tile_y_max": 1002}})
    add("resync", "A subscriber asks for a fresh snapshot of one region.", "subscriber-to-relay", "SubscriberMessage",
        {"resync": {"grid_x": 1000, "grid_y": 1001}})
    add("welcome", "The relay's first message to a subscriber.", "relay-to-subscriber", "RelayToSubscriber",
        {"welcome": {"minor_version": 0, "max_tiles": 64}})
    up = {"gone": [{"grid_x": 990, "grid_y": 990, "reason": 1}],
          "regions": [{"grid_x": 1000, "grid_y": 1001, "session": 1, "level": 0, "params": FULL,
                       "frames": [{"frame_seq": 1, "t_ms": 400, "kind": 1, "epoch": 1,
                                   "states": [st(0x1A2B, AV)], "motion": [[0x1A2B, 32768, 16384, 400, 4, -2, 0]]}]},
                      {"grid_x": 1001, "grid_y": 1001, "session": 3, "status": 1, "level": 3,
                       "params": dict(FULL, frame_interval_ms=1000), "frames": []}]}
    add("subscriber-update", "One region gone (producer gone), one live region with a snapshot, one stale region.",
        "relay-to-subscriber", "RelayToSubscriber", up)

    hello_bytes = encode("ProducerMessage", HELLO)
    # Unknown fields of every skippable wire type inside ProducerHello: field 15 varint, 16 fixed64,
    # 17 length-delimited, 18 fixed32. They must be skipped.
    inner = encode("ProducerHello", HELLO["hello"]) + tag(15, 0) + varint(300) + tag(16, 1) + bytes(8) + \
        ld(17, b"future") + tag(18, 5) + bytes(4)
    add("unknown-fields-skipped", "ProducerHello with unknown fields 15 (varint), 16 (fixed64), 17 (bytes) and 18 "
        "(fixed32). Decodes to the same hello.", "producer-to-relay", "ProducerMessage", HELLO,
        hexstr=ld(1, inner).hex())
    dup = encode("ProducerHello", dict(HELLO["hello"], grid_x=5)) + tag(3, 0) + varint(1000)
    add("duplicate-scalar-last-wins", "grid_x appears twice (5, then 1000). Proto3 keeps the last value: 1000. "
        "Producers must not send this, receivers accept it.", "producer-to-relay", "ProducerMessage", HELLO,
        hexstr=ld(1, dup).hex())
    overlong = ld(1, tag(1, 0) + b"\x80\x00" + encode("ProducerHello", HELLO["hello"]))
    add("overlong-varint-accepted", "minor_version encoded as the two-byte varint 80 00 (value 0), then the normal "
        "hello. Valid protobuf; decodes to the same hello.", "producer-to-relay", "ProducerMessage", HELLO,
        hexstr=overlong.hex())

    rej = lambda err, code, why: {"result": "reject", "error": err, "close_code": code, "reason": why}
    add("truncated", "The snapshot message cut off in the middle of a length-delimited field.", "producer-to-relay",
        "ProducerMessage", hexstr=encode("ProducerMessage", snap)[:40].hex(),
        expect=rej("decode", 1007, "length-delimited field runs past the end"))
    add("varint-too-long", "A tag followed by an 11-byte varint.", "producer-to-relay", "ProducerMessage",
        hexstr=(ld(1, tag(1, 0) + b"\xff" * 10 + b"\x01")).hex(),
        expect=rej("decode", 1007, "varint longer than 10 bytes"))
    add("length-overflow", "Field 2 claims 1,000,000 bytes in a 6-byte message.", "producer-to-relay",
        "ProducerMessage", hexstr=(tag(2, 2) + varint(1000000) + b"\x00\x00").hex(),
        expect=rej("decode", 1007, "length exceeds the message"))
    add("wrong-wire-type", "Known field 2 (data, a message) sent as a varint.", "producer-to-relay", "ProducerMessage",
        hexstr=(tag(2, 0) + varint(5)).hex(), expect=rej("decode", 1007, "wire type does not match the schema"))
    add("empty-message", "A ProducerMessage with neither hello nor data.", "producer-to-relay", "ProducerMessage",
        hexstr="", expect=rej("semantic", 4000, "no body"))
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
        expect=dict(rej("limit", 1009, "message over 262,144 bytes"), synthetic_length=262145))
    big_snapshot = data(1, [{"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1,
                             "states": [st(i, AV) for i in range(1, 4098)],
                             "motion": [[i, 100, 100, 100, 0, 0, 0] for i in range(1, 4098)]}],
                        FULL)
    big = encode("ProducerMessage", big_snapshot)
    add("too-many-entities", "A snapshot with 4,097 avatars (protocol maximum 4,096 per frame). Too large to list: "
        "build it from the recipe (message_seq 1, control_seq 1, full parameters, one snapshot frame, frame_seq 1, "
        "t_ms 0, epoch 1, avatars at indices 1 to 4097 in order, every motion record [i, 100, 100, 100, 0, 0, 0]); "
        "the canonical encoding has the given length and SHA-256. hex holds its first 64 bytes.",
        "producer-to-relay", "ProducerMessage", hexstr=big[:64].hex(),
        expect=dict(rej("limit", 1008, "more than 4,096 states or motion records in a frame"),
                    synthetic_length=len(big), synthetic_sha256=hashlib.sha256(big).hexdigest()),
        context="after producer-hello in a new session")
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
    add("subscribe-too-many-tiles", "zoom 1, 9 x 9 = 81 tiles, above max_tiles 64.", "subscriber-to-relay",
        "SubscriberMessage", {"subscribe": {"zoom": 1, "tile_x_min": 1000, "tile_y_min": 1000, "tile_x_max": 1008,
                                            "tile_y_max": 1008}},
        expect=rej("limit", 1008, "subscription larger than max_tiles"))
    bad_level = {"regions": [dict(up["regions"][1], level=0)]}
    add("subscriber-level-mismatch", "A region update whose level (0) does not match its params (level 3).",
        "relay-to-subscriber", "RelayToSubscriber", bad_level,
        expect=rej("semantic", 4000, "level must equal the level derived from params; the subscriber disconnects"))
    return v


def session_vectors():
    sessions = []

    def session(sid, desc, steps, control=CONTROL):
        state = new_state()
        out_steps = []
        failed = False
        for step in steps:
            msg, expect = step["message"], step.get("expect", "accept")
            assert not failed, sid
            direction = step.get("direction", "producer-to-relay")
            mtype = {"producer-to-relay": "ProducerMessage", "relay-to-producer": "RelayMessage"}[direction]
            entry = {"direction": direction, "message": msg, "hex": encode(mtype, msg).hex()}
            if direction == "producer-to-relay" and "data" in msg:
                d = msg["data"]
                try:
                    if d["message_seq"] != state["message_seq"] + 1:
                        raise SessionError("message_seq")
                    if len(d.get("frames", [])) > d["effective"]["frames_per_message"]:
                        raise SessionError("frames")
                    if d["effective"].get("paused") and d.get("frames"):
                        raise SessionError("paused")
                    trial = json.loads(json.dumps(state, default=str))
                    trial["live"] = {int(k): v for k, v in trial["live"].items()}
                    trial["updated_at"] = {int(k): v for k, v in trial["updated_at"].items()}
                    key = params_key(d["effective"])
                    if state["last_key"] not in (None, key) and key[0] != "paused" and not d.get("frames"):
                        raise SessionError("mode or kinds change without a frame")
                    if d["effective"].get("paused"):
                        trial["mode"] = "paused"
                        trial["live"] = {}
                    apply_frames(trial, d["effective"], d.get("frames", []), True, control)
                    trial["message_seq"] = d["message_seq"]
                    trial["last_key"] = key
                    if expect != "accept":
                        raise AssertionError(f"{sid}: expected rejection did not happen")
                    state = trial
                    entry["expect"] = {"result": "accept", "state": summarize(state)}
                except SessionError as e:
                    if expect == "accept":
                        raise AssertionError(f"{sid}: unexpected {e}")
                    entry["expect"] = {"result": "reject", "error": "semantic", "close_code": 4000, "reason": expect}
                    failed = True
            else:
                entry["expect"] = {"result": "accept"}
            out_steps.append(entry)
        sessions.append({"id": sid, "description": desc, "steps": out_steps})

    hello = {"message": HELLO}
    rhello = {"message": RELAY_HELLO, "direction": "relay-to-producer"}
    snap1 = {"message": data(1, [{"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1,
                                  "states": [st(5, AV), st(900, BALL)],
                                  "motion": [[5, 25600, 25600, 400, 4, 0, 0], [900, 12800, 51200, 320, 0, 0, 0]]}])}

    session("normal-deltas", "Snapshot, then deltas that move, add and update. Entities at rest are not repeated.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "motion": [[5, 25856, 25600, 400, 4, 0, 0]]}])},
        {"message": data(3, [{"frame_seq": 3, "t_ms": 400, "epoch": 1, "states": [st(77, CAR)],
                              "motion": [[5, 26112, 25600, 400, 4, 0, 0], [77, 1000, 1000, 330, 40, 0, 0]]}])},
        {"message": data(4, [{"frame_seq": 4, "t_ms": 1400, "epoch": 1,
                              "states": [st(900, BALL, op=2, color=0x01FF0000)]}])},
    ])
    session("multi-frame-messages", "Five frames per message (level 1): one message a second at 5 fps.", [
        hello, {"message": {"hello": {"minor_version": 0, "control": dict(CONTROL, params=dict(FULL, frames_per_message=5))}},
                "direction": "relay-to-producer"},
        {"message": data(1, [{"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1, "states": [st(5, AV)],
                              "motion": [[5, 100, 100, 0, 0, 0, 0]]}]
                         + [{"frame_seq": f, "t_ms": 200 * (f - 1), "epoch": 1,
                             "motion": [[5, 100 + 50 * f, 100, 0, 1, 0, 0]]} for f in range(2, 6)],
                         dict(FULL, frames_per_message=5))},
    ], control=dict(CONTROL, params=dict(FULL, frames_per_message=5)))
    session("hide-then-readd", "An entity is hidden (for example it entered an opted-out parcel) and later comes back "
            "under a new random index. The old index may be reused afterwards for anything.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [st(5, AV, op=3)]}])},
        {"message": data(3, [{"frame_seq": 3, "t_ms": 1400, "epoch": 1, "states": [st(4242, AV)],
                              "motion": [[4242, 25000, 25600, 400, -4, 0, 0]]}])},
        {"message": data(4, [{"frame_seq": 4, "t_ms": 1600, "epoch": 1, "states": [st(5, CAR)],
                              "motion": [[5, 1, 1, 1, 0, 0, 0]]}])},
    ])
    session("hide-with-motion-same-frame", "Motion for an entity in the frame that hides it.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [st(5, AV, op=3)],
                              "motion": [[5, 25856, 25600, 400, 4, 0, 0]]}]),
         "expect": "motion for an index hidden in the same frame"},
    ])
    session("motion-after-remove", "Motion for an entity in a frame after its removal.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [st(900, BALL, op=4)]}])},
        {"message": data(3, [{"frame_seq": 3, "t_ms": 400, "epoch": 1, "motion": [[900, 12800, 51200, 320, 0, 0, 0]]}]),
         "expect": "motion for an index that is not live"},
    ])
    session("delta-first", "A session whose first frame is a delta.", [
        hello, rhello,
        {"message": data(1, [{"frame_seq": 1, "t_ms": 0, "epoch": 1, "motion": []}]),
         "expect": "the first frame of a session must be a snapshot"},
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
    session("message-seq-gap", "message_seq jumps from 1 to 3.", [
        hello, rhello, snap1,
        {"message": data(3, [{"frame_seq": 2, "t_ms": 200, "epoch": 1}]), "expect": "message_seq not consecutive"},
    ])
    session("rotation", "A rotation: a snapshot with epoch 2 in which every entity has a new random index.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "kind": 1, "epoch": 2,
                              "states": [st(311, BALL), st(60001, AV)],
                              "motion": [[311, 12800, 51200, 320, 0, 0, 0], [60001, 25856, 25600, 400, 4, 0, 0]]}])},
        {"message": data(3, [{"frame_seq": 3, "t_ms": 400, "epoch": 2, "motion": [[60001, 26112, 25600, 400, 4, 0, 0]]}])},
    ])
    session("epoch-skip", "A snapshot that jumps from epoch 1 to epoch 3.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "kind": 1, "epoch": 3, "states": [st(5, AV)],
                              "motion": [[5, 1, 1, 1, 0, 0, 0]]}]), "expect": "epoch must stay or increase by one"},
    ])
    session("stale-epoch-delta", "After a rotation to epoch 2, a delta still labelled epoch 1.", [
        hello, rhello, snap1,
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "kind": 1, "epoch": 2, "states": [st(311, BALL)],
                              "motion": [[311, 12800, 51200, 320, 0, 0, 0]]}])},
        {"message": data(3, [{"frame_seq": 3, "t_ms": 400, "epoch": 1}]), "expect": "delta epoch must equal the current epoch"},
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
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [st(900, BALL, op=4)]}],
                         dict(FULL, kinds=13))},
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
        {"message": data(2, [{"frame_seq": 2, "t_ms": 200, "epoch": 1, "states": [st(900, BALL, op=4), st(5, AV, op=4)]}]),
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
        hello, {"message": {"hello": {"minor_version": 0, "control": dict(CONTROL, max_entities=2)}},
                "direction": "relay-to-producer"},
        {"message": data(1, [{"frame_seq": 1, "t_ms": 0, "kind": 1, "epoch": 1,
                              "states": [st(1, AV), st(2, AV), st(3, AV)],
                              "motion": [[1, 1, 1, 1, 0, 0, 0], [2, 2, 2, 2, 0, 0, 0], [3, 3, 3, 3, 0, 0, 0]]}]),
         "expect": "more live entities than max_entities; the producer must aggregate instead"},
    ], control=dict(CONTROL, max_entities=2))
    return sessions


def producer_vectors():
    vec = {}
    q = []
    cases = [
        ("centre", ["128", "64", "25.5"], ["1.5", "-0.25", "0"]),
        ("origin", ["0", "0", "0"], ["0", "0", "0"]),
        ("last-cell", ["255.99609375", "255.999", "4095.9375"], ["31.75", "-32", "0"]),
        ("clamp-high-z-and-velocity", ["10", "10", "5000"], ["40", "-40", "100"]),
        ("negative-z", ["10", "10", "-3"], ["0", "0", "0"]),
        ("velocity-rounding", ["10", "10", "10"], ["0.125", "-0.125", "-0.375"]),
        ("parcel-boundary-below", ["63.99609375", "64", "20"], ["0", "0", "0"]),
        ("x-is-256", ["256", "10", "10"], ["0", "0", "0"]),
        ("x-negative", ["-0.001", "10", "10"], ["0", "0", "0"]),
        ("x-not-a-number", ["NaN", "10", "10"], ["0", "0", "0"]),
    ]
    for name, pos, vel in cases:
        for layout in (1, 2):
            r = quantize(pos, vel, layout)
            q.append({"id": f"{name}-layout{layout}", "layout": layout, "position_m": pos, "velocity_mps": vel,
                      "expect": None if r is None else {"record_fields": r, "decoded": dequantize(r, layout)}})
    vec["quantization"] = {"description": "Region-local float32 position and velocity to motion record fields. "
                           "Inputs are decimal strings exactly representable as float32 (NaN is the float NaN). "
                           "expect null means the entity is not reported in this region.", "cases": q}

    lv = []
    for p in [dict(FULL), dict(FULL, frames_per_message=5), dict(FULL, frames_per_message=5, layout=2),
              dict(FULL, frame_interval_ms=1000, layout=2), dict(FULL, kinds=7), dict(FULL, kinds=1, frame_interval_ms=1000),
              dict(FULL, aggregate_cell_m=32, frame_interval_ms=1000), dict(FULL, paused=True),
              dict(FULL, layout=2, kinds=15, frame_interval_ms=200)]:
        lv.append({"params": p, "level": level_of(p)})
    vec["levels"] = {"description": "Quality level derived from parameters (protocol.md, Quality ladder).", "cases": lv}

    opaque = [[200, 100, 50, 255]]
    cutout = [[255, 255, 255, 255], [0, 0, 0, 0]]
    faces = [
        ("blank-white", {"texture": BLANK, "alpha": 255, "color": [255, 255, 255]}),
        ("blank-tinted-half", {"texture": BLANK, "alpha": 128, "color": [255, 0, 0]}),
        ("zero-texture", {"texture": ZERO, "alpha": 255, "color": [255, 255, 255]}),
        ("invisiprim-1", {"texture": INVISIBLE[0], "alpha": 255, "color": [255, 255, 255]}),
        ("invisiprim-2", {"texture": INVISIBLE[1], "alpha": 255, "color": [255, 255, 255]}),
        ("viewer-invisible", {"texture": INVISIBLE[2], "alpha": 255, "color": [255, 255, 255]}),
        ("halcyon-transparent", {"texture": INVISIBLE[3], "alpha": 255, "color": [255, 255, 255]}),
        ("face-alpha-0", {"texture": BLANK, "alpha": 0, "color": [255, 255, 255]}),
        ("face-alpha-1", {"texture": BLANK, "alpha": 1, "color": [255, 255, 255]}),
        ("face-alpha-2", {"texture": BLANK, "alpha": 2, "color": [255, 255, 255]}),
        ("opaque-texture", {"texture": "b15ca21d-a787-4106-a0dc-f32d7ac6509a", "alpha": 255, "color": [255, 255, 255],
                            "texels": opaque}),
        ("product-boundary-pass", {"texture": "11111111-0000-4000-8000-000000000001", "alpha": 255,
                                   "color": [255, 255, 255], "texels": [[10, 10, 10, 2]]}),
        ("product-boundary-fail", {"texture": "11111111-0000-4000-8000-000000000002", "alpha": 254,
                                   "color": [255, 255, 255], "texels": [[10, 10, 10, 2]]}),
        ("product-85-6", {"texture": "11111111-0000-4000-8000-000000000003", "alpha": 85, "color": [255, 255, 255],
                          "texels": [[90, 90, 90, 6]]}),
        ("cutout-texture", {"texture": "11111111-0000-4000-8000-000000000004", "alpha": 255, "color": [255, 255, 255],
                            "texels": cutout}),
        ("transparent-texture", {"texture": "11111111-0000-4000-8000-000000000005", "alpha": 255,
                                 "color": [255, 255, 255], "texels": [[255, 0, 0, 0], [0, 255, 0, 1]]}),
        ("alpha-weighted-colour", {"texture": "11111111-0000-4000-8000-000000000006", "alpha": 255,
                                   "color": [255, 255, 255], "texels": [[255, 0, 0, 10], [0, 0, 255, 250]]}),
        ("texture-unavailable", {"texture": "11111111-0000-4000-8000-000000000007", "alpha": 255,
                                 "color": [255, 255, 255], "texels": "unavailable"}),
        ("texture-undecodable", {"texture": "11111111-0000-4000-8000-000000000008", "alpha": 255,
                                 "color": [255, 255, 255], "texels": "undecodable"}),
        ("planar-mapping", {"texture": BLANK, "alpha": 255, "color": [0, 255, 0], "mapping": 2}),
        ("spherical-mapping", {"texture": BLANK, "alpha": 255, "color": [255, 255, 255], "mapping": 4}),
        ("cylindrical-mapping", {"texture": BLANK, "alpha": 255, "color": [255, 255, 255], "mapping": 6}),
        ("non-finite-repeat", {"texture": BLANK, "alpha": 255, "color": [255, 255, 255], "finite": False}),
        ("pbr-material", {"texture": BLANK, "alpha": 255, "color": [255, 255, 255], "material": {"kind": "pbr"}}),
        ("material-missing", {"texture": BLANK, "alpha": 255, "color": [255, 255, 255],
                              "material": {"kind": "missing"}}),
        ("material-malformed", {"texture": BLANK, "alpha": 255, "color": [255, 255, 255],
                                "material": {"kind": "malformed"}}),
        ("material-default-mode", {"texture": BLANK, "alpha": 255, "color": [255, 255, 255],
                                   "material": {"kind": "legacy", "mode": 4, "cutoff": 0}}),
        ("material-unknown-mode", {"texture": BLANK, "alpha": 255, "color": [255, 255, 255],
                                   "material": {"kind": "legacy", "mode": 5, "cutoff": 0}}),
        ("material-none-mode-keeps-alpha", {"texture": "11111111-0000-4000-8000-000000000009", "alpha": 255,
                                            "color": [255, 255, 255], "texels": cutout,
                                            "material": {"kind": "legacy", "mode": 0, "cutoff": 0}}),
        ("mask-all-pass", {"texture": "11111111-0000-4000-8000-00000000000a", "alpha": 255, "color": [255, 255, 255],
                           "texels": [[100, 0, 0, 128], [0, 100, 0, 200]],
                           "material": {"kind": "legacy", "mode": 2, "cutoff": 128}}),
        ("mask-some-pass", {"texture": "11111111-0000-4000-8000-00000000000b", "alpha": 255, "color": [255, 255, 255],
                            "texels": [[100, 0, 0, 127], [0, 100, 0, 200]],
                            "material": {"kind": "legacy", "mode": 2, "cutoff": 128}}),
        ("mask-cutoff-0-alpha-0", {"texture": "11111111-0000-4000-8000-00000000000c", "alpha": 255,
                                   "color": [255, 255, 255], "texels": [[1, 1, 1, 0]],
                                   "material": {"kind": "legacy", "mode": 2, "cutoff": 0}}),
        ("mask-below-opaque-face-is-blend", {"texture": "11111111-0000-4000-8000-00000000000d", "alpha": 254,
                                             "color": [255, 255, 255], "texels": [[100, 0, 0, 50]],
                                             "material": {"kind": "legacy", "mode": 2, "cutoff": 128}}),
    ]
    fv = []
    for name, face in faces:
        ok, reason, renderer, rgb = face_verdict(face)
        fv.append({"id": name, "face": face, "expect": {"counts": ok, "reason": reason,
                                                       "renderer_may_draw": renderer, "rgb": rgb}})
    vec["faces"] = {"description": "Per-face live visibility (visibility.md, Faces). counts: the face makes its "
                    "object visible and contributes its colour. renderer_may_draw: whether the tile renderer can draw "
                    "any of this face (the cross-check property: counts implies renderer_may_draw).", "cases": fv}

    base_ps = {"burst_part_count": 5, "burst_rate_q": 26, "part_max_age_q": 512, "flags": 0,
               "start_rgba": [128, 192, 255, 200], "end_rgba": [255, 255, 255, 0], "start_scale": [16, 16],
               "end_scale": [32, 32], "texture": ZERO}
    pcases = [
        ("default-texture", {}),
        ("interp-colour-uses-max-alpha", {"flags": 1, "start_rgba": [128, 192, 255, 1], "end_rgba": [0, 0, 0, 90]}),
        ("start-alpha-1", {"start_rgba": [128, 192, 255, 1]}),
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
        ("soft-texture", {"texture": "22222222-0000-4000-8000-000000000002", "texels": [[255, 255, 255, 0],
                                                                                         [255, 255, 255, 40]]}),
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
                        "inputs as stored: rates and ages in 1/256 s, scales in 1/32 m, colours as bytes.",
                        "cases": pv}

    white = {"texture": BLANK, "alpha": 255, "color": [255, 255, 255]}
    red = {"texture": BLANK, "alpha": 255, "color": [255, 0, 0]}
    clear = {"texture": BLANK, "alpha": 0, "color": [255, 255, 255]}
    glass = {"texture": INVISIBLE[0], "alpha": 255, "color": [255, 255, 255]}
    fountain_ps = dict(base_ps)
    ents = [
        ("avatar", {"type": "avatar"}),
        ("physical-ball", {"type": "object", "physical": True, "extent_m": 1.5,
                           "prims": [{"link": 1, "faces": [red, white]}]}),
        ("physical-all-invisible", {"type": "object", "physical": True, "extent_m": 1.5,
                                    "prims": [{"link": 1, "faces": [clear, glass]}]}),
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
    ev = []
    for name, ent in ents:
        ev.append({"id": name, "entity": ent, "expect": entity_verdict(ent)})
    vec["entities"] = {"description": "Linksets and avatars to their added state (producer.md, Entities). expect null: "
                       "not a live entity. position_link: the link number whose world position the motion records "
                       "carry (1 = root).", "cases": ev}

    world = {"region_optout": "none", "parcels": [
        {"id": "west", "cells": [0, 0, 15, 63], "optout": "none"},
        {"id": "private", "cells": [16, 0, 31, 63], "optout": "avatars"},
        {"id": "closed", "cells": [32, 0, 47, 63], "optout": "all"},
        {"id": "east", "cells": [48, 0, 63, 63], "optout": "none"}]}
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
        ("region-avatars-optout", dict(world, region_optout="avatars"), av, 200, 10),
        ("region-avatars-optout-ball", dict(world, region_optout="avatars"), {"type": "object"}, 200, 10),
        ("region-all-optout-ball", dict(world, region_optout="all"), {"type": "object"}, 200, 10),
    ]:
        ov.append({"id": name, "world": w, "entity": ent, "position_m": [x, y],
                   "expect": {"suppressed": suppression(w, ent, x, y) is not None,
                              "reason": suppression(w, ent, x, y)}})
    vec["optouts"] = {"description": "Producer-side opt-outs (producer.md, Opt-outs). Parcels as inclusive 4 m cell "
                      "rectangles [x0, y0, x1, y1]; cell = (floor(x / 4), floor(y / 4)). A suppressed entity is "
                      "neither sent nor counted in aggregates.", "cases": ov}

    timeline = []
    flicker = ["red", "blue"]
    for i in range(16):
        t = i * 200
        timeline.append((t, True, flicker[(i // 1) % 2] if 1 <= i <= 10 else "red"))
    hide = [(t, not (600 <= t < 800 or 1000 <= t < 1200), "red") for t in range(0, 3000, 200)]
    vec["emission"] = {"description": "Per-entity state rate limit with state_min_interval_ms 1000 and frames every "
                       "200 ms (producer.md, State changes). Each input row is the sampled truth at that frame "
                       "(shown, appearance); each output row is the state op the producer sends in that frame. "
                       "Re-added entities get a new index (not modelled here).",
                       "cases": [
                           {"id": "appearance-flicker", "input": [list(r) for r in timeline],
                            "expect": emission(timeline, 200, 1000)},
                           {"id": "visibility-flicker", "input": [list(r) for r in hide],
                            "expect": emission(hide, 200, 1000)}]}
    return vec


def te_field(width, default, overrides=()):
    out = bytearray(default)
    for mask, value in overrides:
        # Face mask as big-endian 7-bit groups with continuation bits.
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


def texture_entry(face_overrides=None, truncate=None, tail=b""):
    """A texture entry with the blank texture, opaque white, unit repeats."""
    tex = bytes.fromhex(BLANK.replace("-", ""))
    fields = [
        (tex, face_overrides or []),
        (bytes(4), []),                       # colour, stored inverted: 00 00 00 00 = opaque white
        (struct.pack("<f", 1.0), []), (struct.pack("<f", 1.0), []),
        (bytes(2), []), (bytes(2), []), (bytes(2), []),
        (b"\x00", []), (b"\x00", []),
    ]
    out = b""
    for default, overrides in fields:
        out += te_field(len(default), default, overrides) + b"\x00"
    out += b"\x00"                            # glow default; the last field may end without its terminator
    out += tail
    return out[:truncate] if truncate else out


def te_vectors():
    cases = []
    ok = texture_entry()
    cases.append(("minimal", ok, True, "Every field's default value, each followed by 0; glow ends the entry."))
    cases.append(("glow-terminated", ok + b"\x00", True, "The same, with glow's optional terminator."))
    mat = ok + b"\x00" + bytes(16)
    cases.append(("with-material-defaults", mat, True, "Glow terminated, then a legacy material id default (16 bytes)."))
    over = texture_entry([(0b100, bytes.fromhex(INVISIBLE[0].replace("-", "")))])
    cases.append(("face-override", over, True, "Face 2 overrides the texture (mask 0x04)."))
    big = texture_entry([(1 << 20, bytes(16))])
    cases.append(("multi-byte-mask", big, True, "Face 20 overrides the texture: mask 1<<20 in three 7-bit groups."))
    cases.append(("truncated-default", ok[:10], False, "Cut inside the texture default."))
    cases.append(("missing-terminator", ok[:16], False, "Texture default with no terminator and nothing after it."))
    lead = bytes.fromhex(BLANK.replace("-", "")) + b"\x80\x84" + bytes(16) + b"\x00" + ok[17:]
    cases.append(("noncanonical-mask", lead, False, "A face mask starting with the byte 0x80 (a leading zero group)."))
    overlap = texture_entry([(0b110, bytes(16)), (0b011, bytes(16))])
    cases.append(("overlapping-masks", overlap, False, "Masks 0x06 and 0x03 both name face 1."))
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
        "sessions.json": dump(dict(header, description="Producer-leg sessions on one connection, in order. state is "
                                   "what the relay's session model holds after the step.",
                                   control=CONTROL, sessions=session_vectors())),
        "producer.json": dump(dict(header, **producer_vectors())),
        "texture-entry.json": dump(dict(header, **te_vectors())),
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
