#!/usr/bin/env python3
"""Read-only 2D and 3D map demos, on loopback unless --host (or ANAX_DEMO_HOST) names another address."""

import argparse
import base64
import email.utils
import errno
import collections
import functools
import gzip
import hashlib
import ipaddress
import json
import math
import os
from pathlib import Path
import re
import signal
import stat
import struct
import sys
import subprocess
import threading
import uuid
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, unquote, urlsplit
import zlib
from contextlib import nullcontext

import demo_regions
from demo_credits import CreditsError, credits_html, credits_json, load_credits
from demo_live import grid_authority, grid_name, plain_title, relay_endpoint, sprite_endpoint, synthetic_feed
from demo_sample import MAX_SAMPLE_REGIONS, SampleMap

ROOT = Path(__file__).resolve().parent.parent
WEB = Path(__file__).resolve().parent / "map-demo"
DEFAULT_PATTERN = "map-{Z}-{X}-{Y}-objects"
# The renderer's hidden record of ocean-ring tiles (ADR 0051). Read for the catalog, never served.
RING_MANIFEST = ".anaximander.ocean-ring"
LOOKUP_FOLDER = "by_uuid"
RING_LINE = re.compile(r"([0-9]{1,10}),([0-9]{1,10}) [0-9]+ [0-9]+ [0-9]+\Z")
STATIC = {"index.html", "app.js", "coordinates.js", "labels.js", "style.css"}
STATIC.update({"leaflet-view.js", "classic-view.js", "classic.css", "destination.js",
               "live-overlay.js", "live-subscriber.js", "live-wire.js", "region-list.js", "demo-sprites.js", "server-sprites.js"})
STATIC.update({"view3d.html", "view3d-app.js", "view3d-logic.js", "view3d.css"})
STATIC.update({"view3d-presets.js", "view3d-presets-page.js"})  # camera presets
STATIC.add("view3d-controls.js")  # the 3D page's gesture arithmetic (ADR 0059, Controls)
STATIC.add("view3d-aerial.js")  # look file decoding and the haze arithmetic (ADR 0064)
STATIC.update({"view3d-aerial-glsl.js", "view3d-haze.js"})  # the haze and sky pass in GLSL and its three.js plumbing (ADR 0073)
STATIC.update({"view3d-skirt.js", "view3d-skirt-glsl.js"})  # the skirt material: arithmetic and GLSL (ADR 0075)
STATIC.add("view3d-wall.js")  # the skirt walls the page builds under each terrain tile's border: geometry and the fade depth (ADR 0077)
STATIC.update({"view3d-water-ray.js", "view3d-ocean-looks.js"})  # the path of a view ray in and out of water, and the ocean's water look near land (ADR 0101)
STATIC.add("view3d-ocean-sides.js")  # the ocean's own sides over a region that lies below it (ADR 0101 amended)
STATIC.add("view3d-water.js")  # water arithmetic (ADR 0068)
STATIC.update({"view3d-water-glsl.js", "view3d-water-pass.js"})  # the water pass in GLSL and its three.js plumbing (ADR 0076)
STATIC.add("view3d-caustics.js")  # the bed caustics: per-layer photon patterns traced on the page from the normal map, and their tiers (ADR 0087)
STATIC.update({"view3d-caustics-trace.js", "view3d-caustics-worker.js"})  # where those patterns are traced: a worker of this origin, or the page (ADR 0095)
STATIC.update({"view3d-programs.js", "view3d-pictures.js"})  # shader programs made in the background, pictures decoded and uploaded away from the frames (ADR 0095)
STATIC.update({"view3d-ktx2.js", "view3d-basis-worker.js"})  # KTX2 pictures, and the worker that makes the card's own blocks of them (ADR 0096)
STATIC.update({"vendor/basis/basisu_transcoder_module_st.wasm", "vendor/basis/LICENSE", "vendor/basis/NOTICE", "vendor/basis/Zstandard-LICENSE"})  # its transcoder (eng/vendor-basis.py)
STATIC.add("view3d-structure-caustics.js")  # the caustic gain on structures and plants: the materials' patch and its controller (ADR 0087)
STATIC.add("view3d-ocean.js")  # the page-drawn ocean: the coast fade, occupancy and the skipped server nodes (ADR 0076)
STATIC.add("view3d-planes.js")  # the per-plane passes: the refraction source under each water plane (ADR 0076)
STATIC.add("view3d-reflect.js")  # reflections: the quality ladder, the mirror planes and their geometry (ADR 0076)
STATIC.add("view3d-budget.js")  # how much tile memory a view may take, and the detail that fits it (ADR 0073, amended 2026-12-21)
STATIC.add("view3d-field.js")  # the structure fields: submerged structures as height fields the bent ray is traced through (ADR 0076)
STATIC.add("view3d-plants.js")  # the Linden plants' baked light grids: the loader plugin and the shader patch (ADR 0082)
STATIC.update({"region-directory.js", "layer-settings.js"})  # the region directory and layer switches the Leaflet, Classic and 3D pages share
STATIC.update({"view3d-bounds.js", "view3d-labels.js", "view3d-occlusion.js"})  # the 3D page's region bounds and labels (ADR 0073 amended; the tags' terrain line of sight)
STATIC.add("view3d-stats.js")  # the frame-time readout behind /3d?stats, fetched only then
STATIC.add("site.js")  # where the pages find the launcher's answers or the static snapshot's files, static mode and the footer (ADR 0089)
STATIC.update({"view3d-page.js", "view3d-engine.js", "view3d-input.js", "view3d-tiles.js", "view3d-multicontent.js"})  # the three.js page's modules (ADR 0073)
STATIC.update("vendor/leaflet/" + name for name in (
    "leaflet.js", "leaflet.js.map", "leaflet.css", "LICENSE",
    "images/layers.png", "images/layers-2x.png", "images/marker-icon.png",
    "images/marker-icon-2x.png", "images/marker-shadow.png"))
# three.js and 3DTilesRendererJS (ADR 0073): exactly the files of the tracked lists, plus each licence kept beside them. The folders are
# fetched by eng/vendor-three.py and git-ignored; when they are missing these requests are plain 404s and every 2D page is unaffected.
VENDORED_3D = {"three": ROOT / "third-party/ThreeJS/vendored-files.json",
               "3d-tiles-renderer": ROOT / "third-party/3DTilesRendererJS/vendored-files.json"}
for _folder, _list in VENDORED_3D.items():
    try:
        STATIC.update(f"vendor/{_folder}/{entry['file']}" for entry in json.loads(_list.read_text())["files"])
        STATIC.add(f"vendor/{_folder}/LICENSE")
    except (OSError, ValueError, KeyError, TypeError):
        pass
# The 3D Tiles tileset the renderer writes under the map folder (ADR 0058): its index and content-addressed terrain and structure
# (ADR 0060) and plant (ADR 0080) tiles, the look file (ADR 0064), the water normal map (ADR 0068) and the one plain ocean tile (ADR 0078; the ring and far tiles of
# ADR 0070 are still served by name while a retained one lingers), nothing else.
TILES3D = re.compile(r"(?P<index>tileset\.json)|(?P<looks>environment-[0-9a-f]{16}\.json)"
                     r"|(?P<normal>water-normal-[0-9a-f]{16}\.png)"
                     r"|[0-9]{1,2}-[0-9]{1,10}-[0-9]{1,10}-(?:structure-|plants-)?[0-9a-f]{16}\.glb"
                     r"|ocean-ring-(?:0|[1-9][0-9]{0,9})-(?:0|[1-9][0-9]{0,9})-[0-9a-f]{16}\.glb|ocean-far-[0-9a-f]{16}\.glb|ocean-[0-9a-f]{16}\.glb")
# A tileset.json is replaced in place, so it is always revalidated. A tile's name changes with its bytes, so it never is.
CACHE_REVALIDATE = "no-cache"
CACHE_IMMUTABLE = "public, max-age=31536000, immutable"
# Compression (ADR 0059): the engine, the pages, the tileset index and the glb tiles are sent gzipped to a client that accepts it;
# images are already compressed. The compressed body is kept in memory (bounded) because the file it comes from is replaced,
# never edited, so its identity (device, inode, mtime, size) is its version. Files outside the size window are sent as they are.
GZIP_TYPES = frozenset({"text/html; charset=utf-8", "text/javascript; charset=utf-8", "text/css; charset=utf-8",
                        "application/json", "model/gltf-binary", "application/wasm"})
GZIP_MIN_BYTES = 1024
GZIP_MAX_FILE_BYTES = 32 * 1024 * 1024
GZIP_CACHE_BYTES = 128 * 1024 * 1024
GZIP_LEVEL = 6


class GzipCache:
    """A bounded, least-recently-used store of compressed bodies, safe to share between request threads."""

    def __init__(self, limit):
        self.limit = limit
        self.size = 0
        self.items = collections.OrderedDict()
        self.lock = threading.Lock()

    def get(self, key, read):
        with self.lock:
            body = self.items.get(key)
            if body is not None:
                self.items.move_to_end(key)
                return body
        body = gzip.compress(read(), compresslevel=GZIP_LEVEL, mtime=0)  # outside the lock; a rare duplicate is harmless
        with self.lock:
            if key not in self.items:
                self.items[key] = body
                self.size += len(body)
            while self.size > self.limit and len(self.items) > 1:
                self.size -= len(self.items.popitem(last=False)[1])
        return body


GZIP_CACHE = GzipCache(GZIP_CACHE_BYTES)
MIME = {".html": "text/html; charset=utf-8", ".js": "text/javascript; charset=utf-8", ".css": "text/css; charset=utf-8",
        ".png": "image/png", ".map": "application/json", ".json": "application/json", ".wasm": "application/wasm"}
# The one script that may compile WebAssembly: a worker takes its policy from its own file's answer, so no page's policy says so (ADR 0096). On a static host
# without such a header a worker has no policy of its own, and its page's <meta> tag does not reach it.
BASIS_WORKER = "view3d-basis-worker.js"
WORKER_POLICY = "default-src 'none'; script-src 'self' 'wasm-unsafe-eval'; connect-src 'self'"
IMPORT_MAP = re.compile(rb'<script type="importmap">(.*?)</script>', re.S)


def import_map_hash(page=None):
    """The CSP hash (`sha256-BASE64`, to be quoted in the policy) of the 3D page's inline import map, read from the page itself.

    The import map is the page's only inline script (ADR 0073). Its hash is computed from the served file (or the given page bytes), so editing
    the map cannot leave the policy stale; None when the page has no import map (then no inline script is allowed at all)."""
    try:
        match = IMPORT_MAP.search((WEB / "view3d.html").read_bytes() if page is None else page)
    except OSError:
        return None
    return match and "sha256-" + base64.b64encode(hashlib.sha256(match[1]).digest()).decode()


def page_policy(is_3d_page, connect_sources="'self'", meta=False, page=None):
    """The pages' Content-Security-Policy. Every page gets `script-src 'self'`: no eval, no WebAssembly, and no worker but one from a file of this
    origin (the 3D page's caustics, ADR 0095, and its pictures, ADR 0096: without a `worker-src`, `script-src` decides). The 3D page (ADR 0073)
    adds the hash of its one inline script, the import map, and blob: images, because the glTF loader's img-element path reads embedded tile
    textures through blob: URLs. `meta`: the same policy for a <meta http-equiv> tag of the static export (ADR 0089), which leaves out
    `frame-ancestors` because a browser ignores it there (and reports it); `page` is then the page whose import map is hashed."""
    scripts = "script-src 'self'" + (f" '{hash_}'" if is_3d_page and (hash_ := import_map_hash(page)) else "")
    images = "img-src 'self' data: blob:" if is_3d_page else "img-src 'self' data:"
    frames = "" if meta else "frame-ancestors 'none'; "
    return f"default-src 'self'; {scripts}; style-src 'self' 'unsafe-inline'; {images}; connect-src {connect_sources}; {frames}base-uri 'none'"


def tile_pattern(pattern):
    """Mirror the configured public filename tokens; never interpret directories."""
    if not pattern or any(c in pattern for c in "/\\\x00"):
        raise ValueError("Tile name must be a filename without directories.")
    for token in ("{Z}", "{X}", "{Y}"):
        if pattern.count(token) != 1:
            raise ValueError("Tile name needs exactly one each of {Z}, {X}, {Y}.")
    rest = re.sub(r"\{[ZXY]\}", "", pattern)
    if "{" in rest or "}" in rest or pattern.startswith("."):
        raise ValueError("Invalid tile name.")
    regex = re.escape(pattern)
    for axis in "ZXY":
        regex = regex.replace(re.escape("{" + axis + "}"), rf"(?P<{axis}>[0-9]+)")
    return re.compile(regex + r"\.(?P<ext>jpg|jpeg|png)\Z", re.IGNORECASE)


def tile_coordinates(match):
    z, x, y = (int(match[k]) for k in "ZXY")
    if not 1 <= z <= 8 or max(x, y) > 0xFFFFFFFF:
        return None
    span = 1 << (z - 1)
    return (z, x, y) if x % span == 0 and y % span == 0 else None


def open_public(root, relative, allow=()):
    """Open below root without following symlinks, including during replacement.

    Hidden names are refused unless the caller names one in `allow`; request
    handlers never do.
    """
    parts = relative.split("/")
    if any(p in ("", ".", "..") or (p.startswith(".") and p not in allow) or "\\" in p or "\x00" in p for p in parts):
        raise FileNotFoundError()
    fd = os.open(root, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        for i, part in enumerate(parts):
            flags = os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK
            if i < len(parts) - 1:
                flags |= os.O_DIRECTORY
            child = os.open(part, flags, dir_fd=fd)
            os.close(fd)
            fd = child
        if not stat.S_ISREG(os.fstat(fd).st_mode):
            raise FileNotFoundError()
        result = os.fdopen(fd, "rb")
        fd = -1
        return result
    finally:
        if fd >= 0:
            os.close(fd)


def read_ring(root):
    """Ring tile positions from the hidden manifest: (positions, warning).

    A missing manifest is normal (environments disabled). One this demo does not
    understand yields no positions and a warning, never a guess.
    """
    try:
        with open_public(root, RING_MANIFEST, allow=(RING_MANIFEST,)) as stream:
            raw = stream.read(8 * 1024 * 1024 + 1)
    except FileNotFoundError:
        return set(), None
    except OSError:
        return set(), "Ocean ring record unreadable: ring tiles may be listed as regions."
    lines = raw.decode("utf-8", "replace").splitlines()
    if len(raw) > 8 * 1024 * 1024 or not lines or lines[0].strip() != "anaximander-ocean-ring 2":
        return set(), "Ocean ring record not recognised: ring tiles may be listed as regions."
    positions = set()
    for line in lines[1:]:
        match = RING_LINE.fullmatch(line.strip())
        if match:
            positions.add((int(match[1]), int(match[2])))
    return positions, None


def read_lookup(root, region_id):
    """(x, y) from the renderer's by_uuid/<id> text file ("X,Y"), or None.

    The renderer remembers where an offline member was drawn (RDBMap): a member
    with no registration has no location in the database. Same safety as the
    manifest: no symlinks, regular files only, tiny size cap, strict parsing.
    """
    try:
        name = str(uuid.UUID(str(region_id)))
        with open_public(root, f"{LOOKUP_FOLDER}/{name}") as stream:
            raw = stream.read(65)
        match = re.fullmatch(r"([0-9]{1,8}),([0-9]{1,8})", raw.decode("ascii").strip())
    except (OSError, ValueError, UnicodeError):
        return None
    if match is None or len(raw) > 64:
        return None
    x, y = int(match[1]), int(match[2])
    return (x, y) if x <= 16777215 and y <= 16777215 else None


class MetadataReader:
    """The HTTP server shares only a short-lived, public projection of MySQL data.

    Two failures are told apart, in the page's warning and the console, because they are fixed differently: the helper could not run (dotnet is
    not on the PATH, or the helper did not build) and the database could not be read. Neither says a path, a host or a driver message."""
    HELPER_REASON = "dotnet was not found, or the .NET metadata helper could not be built"
    DATABASE_REASON = "the database could not be read"
    HELPER_WARNING = f"Region details unavailable: {HELPER_REASON}."
    WARNING = f"Region details unavailable: {DATABASE_REASON}. Check database configuration and refresh."
    HELPER_HINT = " Run the demo where dotnet is on the PATH (for example through `mise exec --`)."
    DATABASE_HINT = " Check the database configuration and that the grid is running."

    def __init__(self, config):
        self.config = config
        self.dll = None
        self.lock = threading.Lock()
        self.expires = 0
        self.failure = None  # None, "helper" or "database": why the last read gave no details
        self.snapshot = self.unavailable("database")
        output = ROOT / "artifacts/demo-metadata"
        try:
            print("Preparing read-only MySQL region details…", flush=True)
            subprocess.run(["dotnet", "build", str(WEB / "backend/DemoMetadata.csproj"), "-c", "Release",
                            "--nologo", "-v", "quiet", "--disable-build-servers", "-p:RestoreLockedMode=true",
                            f"-p:ArtifactsPath={output}"],
                           check=True, capture_output=True, timeout=120)
            self.dll = output / "bin/DemoMetadata/release/DemoMetadata.dll"
        except (OSError, subprocess.SubprocessError):
            self.snapshot = self.failed("helper")

    @classmethod
    def unavailable(cls, kind):
        """The snapshot of a read that gave no details; `kind` is "helper" or "database"."""
        return {"regions": [], "warning": cls.HELPER_WARNING if kind == "helper" else cls.WARNING, "failure": kind}

    def failed(self, kind):
        """`unavailable(kind)`, remembered; the console is told once each time the kind changes (never a path, host or driver message)."""
        if kind != self.failure:
            self.failure = kind
            print(self.HELPER_WARNING + self.HELPER_HINT if kind == "helper" else
                  f"Region details unavailable: {self.DATABASE_REASON}." + self.DATABASE_HINT, flush=True)
        return self.unavailable(kind)

    def read(self):
        with self.lock:
            if self.dll is not None and time.monotonic() >= self.expires:
                try:
                    result = subprocess.run(["dotnet", str(self.dll), str(self.config)],
                                            capture_output=True, text=True, timeout=15, check=True)
                    self.snapshot = json.loads(result.stdout)
                    self.failure = None
                except FileNotFoundError:
                    self.snapshot = self.failed("helper")  # dotnet itself is gone
                except subprocess.CalledProcessError as error:
                    # The helper exits 1 itself when the database (or its configuration) could not be read; any other status is dotnet failing to run it.
                    self.snapshot = self.failed("database" if error.returncode == 1 else "helper")
                except (OSError, ValueError, subprocess.SubprocessError):
                    self.snapshot = self.failed("database")
                self.expires = time.monotonic() + 5
            return self.snapshot


class SavedDetails:
    """Region details for a map folder: the live database read when it works, otherwise the details saved with the render (demo_regions.py).

    `live` is a MetadataReader or None (no --config, or --no-database); `saved` the regions of regions.json or None. The saved details carry
    names and ratings only: online state and user counts are null, and the catalog says (as its notice) that these are saved details."""
    SAVED_NOTICE = "Region names and ratings are the ones saved with this render"
    REASONS = {"helper": MetadataReader.HELPER_REASON, "database": MetadataReader.DATABASE_REASON}

    def __init__(self, live, saved, grid=None):
        self.live = live
        self.saved = saved
        self.grid = grid  # the grid's name as saved with the render, or None

    def read(self):
        reason = None
        if self.live is not None:
            snapshot = self.live.read()
            if not snapshot.get("warning") or self.saved is None:
                return snapshot
            reason = self.REASONS.get(snapshot.get("failure"), self.REASONS["database"])
        notice = f"{self.SAVED_NOTICE}; {reason}." if reason else f"{self.SAVED_NOTICE}."
        return {"regions": [dict(r, online=None, users=None) for r in self.saved], "warning": None, "notice": notice}


def saved_details(maps, live, report=print):
    """The details source of a map folder: live (a MetadataReader or None) with the folder's saved regions behind it, or None when there is
    neither. An invalid saved file is ignored with a warning (`report`); an export, which must refuse instead, reads it with demo_regions.read."""
    saved = grid = None
    if maps is not None:
        try:
            grid, saved = demo_regions.read_document(maps)
        except demo_regions.SavedRegionsError as error:
            report(f"Saved region details ({demo_regions.FILE_NAME}) ignored: {error}.")
    return SavedDetails(live, saved, grid) if live is not None or saved is not None else None


class MapSource:
    def __init__(self, root=None, pattern=DEFAULT_PATTERN, ocean="ocean", metadata=None, sample_regions=16, title=None):
        self.root = root
        self.title = title or "Local grid"
        self.sample = SampleMap(sample_regions) if root is None else None
        self.metadata = metadata
        self.pattern = tile_pattern(pattern)
        if not ocean or ocean.startswith(".") or any(c in ocean for c in "/\\\x00{}"):
            raise ValueError("Ocean name must be a plain filename without extension.")
        self.ocean_names = {ocean + ext for ext in (".jpg", ".jpeg", ".png")}

    def catalog(self):
        if self.sample:
            return self.sample.catalog()
        tiles = []
        ocean = None
        with os.scandir(self.root) as entries:
            for entry in entries:
                if entry.name in self.ocean_names and entry.is_file(follow_symlinks=False):
                    ocean = min(ocean, entry.name) if ocean else entry.name
                match = self.pattern.fullmatch(entry.name)
                coords = tile_coordinates(match) if match else None
                if coords and entry.is_file(follow_symlinks=False):
                    z, x, y = coords
                    tiles.append(dict(z=z, x=x, y=y, file=entry.name))
        tiles.sort(key=lambda t: (t["z"], t["x"], t["y"], t["file"]))
        base = [t for t in tiles if t["z"] == 1]
        warning = None
        notice = None
        ring_warning = None
        details = {}
        if self.metadata is not None:
            snapshot = self.metadata.read()
            warning = snapshot.get("warning")
            notice = snapshot.get("notice")
            details = {(r["x"], r["y"]): r for r in snapshot["regions"]}
            # Estate members with no location in the database are the grid's offline regions;
            # membership makes them regions, the renderer's lookup file places them.
            for member in snapshot.get("unlocated", []):
                position = read_lookup(self.root, member.get("id"))
                if position is not None and position not in details:
                    details[position] = dict(x=position[0], y=position[1], name=member.get("name"),
                                             online=False, users=0, rating=member.get("rating"))
        ring, ring_warning = read_ring(self.root)
        # A registration wins over a stale ring manifest entry.
        ring -= details.keys()
        regions = []
        for tile in base:
            if (tile["x"], tile["y"]) in ring:
                tile["ring"] = True  # Ocean imagery: served as a tile, never a region.
            else:
                regions.append(tile)
        if self.metadata is not None:
            for region in regions:
                detail = details.get((region["x"], region["y"]), {})
                # Explicit projection: never serialize connection settings or agent records.
                for key in ("name", "online", "users", "rating"):
                    region[key] = detail.get(key)
            # Registered regions with no rendered tile yet are still on the map (as ocean).
            drawn = {(r["x"], r["y"]) for r in regions}
            for (x, y), detail in sorted(details.items()):
                if (x, y) not in drawn:
                    regions.append(dict(z=1, x=x, y=y, file=None, **{k: detail.get(k) for k in ("name", "online", "users", "rating")}))
        catalog = dict(sample=False, title=self.title,
                       tiles=tiles, regions=regions, ocean=ocean, ringTiles=sum(1 for t in base if t.get("ring")),
                       metadataWarning=warning, ringWarning=ring_warning)
        if notice:
            catalog["metadataNotice"] = notice  # saved details (not a failure): the launcher's pages show it as their notice; an export ignores it
        return catalog

    def tiles3d(self, name):
        """Open a 3D Tiles file of the renderer's `3d/` folder read-only: its index, a content-addressed tile or the content-addressed look
        file of ADR 0064 (derived aerial-perspective values the index names)."""
        if self.root is None or not TILES3D.fullmatch(name):
            raise FileNotFoundError()
        return open_public(self.root, "3d/" + name)

    def image(self, filename):
        if self.root is not None and filename in self.ocean_names:
            return open_public(self.root, filename)
        pattern = tile_pattern(DEFAULT_PATTERN) if self.root is None else self.pattern
        match = pattern.fullmatch(filename)
        coords = tile_coordinates(match) if match else None
        if not coords:
            raise FileNotFoundError()
        if self.root is not None:
            return open_public(self.root, filename)
        z, x, y = coords
        if coords not in self.sample.positions or match["ext"] != "png":
            raise FileNotFoundError()
        return sample_tile(z, 1000 + (x - 1000) % 4, 1000 + (y - 1000) % 4)


@functools.lru_cache(maxsize=32)
def sample_tile(z, x, y):
    """Deterministic synthetic map, generated in memory; never writes map output."""
    span = 1 << (z - 1)
    pixels = bytearray()
    for row in range(256):
        pixels.append(0)  # PNG filter: none
        for col in range(256):
            wx = ((x - 1000) * 256 + (col + .5) * span) % 1024
            wy = ((y - 1000) * 256 + (255.5 - row) * span) % 1024
            u, v = (wx - 512) / 440, (wy - 512) / 440
            height = 1 - u*u - v*v + .19*math.sin(wx/63)*math.cos(wy/77)
            height -= .8*math.exp(-((wx - 530 - 65*math.sin(wy/90))/38)**2)
            if height < 0:
                color = (37, 73, 80) if height < -.13 else (51, 99, 103)
            elif height < .08:
                color = (193, 185, 142)
            else:
                shade = int(12*math.sin(wx/17)*math.cos(wy/23) + 23*height)
                color = (83+shade, 111+shade, 80+shade)
                # Small settlements, roads and roof footprints, all synthetic.
                if abs((wx+30*math.sin(wy/100)) % 160 - 80) < 4 or abs(wy % 180 - 90) < 4:
                    color = (179, 170, 143)
                elif 12 < wx % 40 < 28 and 12 < wy % 42 < 29 and height < .7:
                    color = (204, 190, 163) if int(wx/40 + wy/42) % 3 else (132, 148, 149)
            pixels.extend(color)
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", 256, 256, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(pixels)) + chunk(b"IEND", b""))


def page_catalog(catalog):
    """The launcher's catalog as its pages take it: saved details (a notice, not a failure) are shown in the pages' warning line, which a real
    warning takes the place of."""
    notice = catalog.pop("metadataNotice", None)
    if notice and not catalog.get("metadataWarning"):
        catalog["metadataWarning"] = notice
    return catalog


class DemoServer(ThreadingHTTPServer):
    daemon_threads = True

    def __init__(self, address, source, options=None, credits=None):
        self.source = source
        self.options = options or {"gridAuthority": None, "live": None}
        # A checked credits list (`--credits`, ADR 0089): served as /credits.html and /credits.json, and `credits` in /api/demo tells the pages to
        # link it. Without one nothing changes: no route, no key.
        self.credits = None
        if credits is not None:
            self.credits = {"/credits.html": (credits_html(credits, static_site=False), "text/html; charset=utf-8"),
                            "/credits.json": (credits_json(credits), "application/json")}
            self.options = {**self.options, "credits": True}
        live = self.options["live"]
        endpoint = urlsplit(live["url"]) if live else None
        self.connect_sources = "'self'" + (f" {endpoint.scheme}://{endpoint.netloc}" if endpoint else "")
        if live and live.get("sprites"):
            sprites = urlsplit(live["sprites"])
            self.connect_sources += f" {sprites.scheme}://{sprites.netloc}"
        super().__init__(address, DemoHandler)


class DemoHandler(BaseHTTPRequestHandler):
    server_version = "AnaxDemo/1"
    protocol_version = "HTTP/1.1"  # keep-alive: a view fetches dozens of tiles

    def handle(self):
        try:
            super().handle()
        except (BrokenPipeError, ConnectionResetError):
            self.close_connection = True

    def do_HEAD(self):
        self.do_GET()

    def do_GET(self):
        try:
            url = urlsplit(self.path)
            path = unquote(url.path, errors="strict")
            if path == "/api/map":
                self.respond(json.dumps(page_catalog(self.server.source.catalog())).encode(), "application/json")
            elif path == "/api/demo":
                self.respond(json.dumps(self.server.options).encode(), "application/json")
            elif path == "/api/regions":
                source = self.server.source
                since = parse_qs(url.query).get("since", [""])[0]
                if source.sample and re.fullmatch(r"[0-9]{1,12}", since):
                    result = source.sample.changes(int(since))
                else:
                    catalog = page_catalog(source.catalog())
                    result = {"regions": catalog["regions"], "metadataWarning": catalog["metadataWarning"]}
                self.respond(json.dumps(result, separators=(",", ":")).encode(), "application/json")
            elif self.server.credits and path in self.server.credits:
                self.respond(*self.server.credits[path])
            elif path.startswith("/3d/"):
                name = path[len("/3d/"):]
                with self.server.source.tiles3d(name) as stream:
                    match = TILES3D.fullmatch(name)
                    self.respond_file(stream, "application/json" if match["index"] or match["looks"]
                                      else "image/png" if match["normal"] else "model/gltf-binary",
                                      CACHE_REVALIDATE if match["index"] else CACHE_IMMUTABLE)
            elif path.startswith("/tiles/"):
                filename = path[len("/tiles/"):]
                result = self.server.source.image(filename)
                mime = "image/png" if filename.lower().endswith(".png") else "image/jpeg"
                if isinstance(result, bytes):
                    self.respond(result, mime, validators=(f'"{zlib.crc32(result):08x}"', None))
                else:
                    with result:
                        self.respond_file(result, mime)
            else:
                relative = {"/": "index.html", "/classic": "index.html", "/3d": "view3d.html"}.get(path, path.lstrip("/"))
                if relative not in STATIC:
                    raise FileNotFoundError()
                mime = MIME.get(Path(relative).suffix, "text/plain; charset=utf-8")
                with open_public(WEB, relative) as stream:
                    self.respond_file(stream, mime)
        except (BrokenPipeError, ConnectionResetError):
            raise
        except (OSError, ValueError, UnicodeError):
            self.respond(b"Not found\n", "text/plain", 404)

    def send_headers(self, length, mime, status=200, validators=None, cache=CACHE_REVALIDATE, vary=False, encoding=None):
        self.send_response(status)
        self.send_header("Content-Type", mime)
        if status != 304:
            self.send_header("Content-Length", str(length))
        if encoding:
            self.send_header("Content-Encoding", encoding)
        if vary:
            self.send_header("Vary", "Accept-Encoding")
        # Tiles are replaced atomically while the renderer runs: always revalidate (a
        # cheap 304 on loopback) rather than guess a lifetime. PNG is already compressed.
        self.send_header("Cache-Control", cache)
        if validators:
            etag, modified = validators
            self.send_header("ETag", etag)
            if modified:
                self.send_header("Last-Modified", modified)
        self.send_header("X-Content-Type-Options", "nosniff")
        # The policy of page_policy. The match is the exact page path: `/3d/...` (the tiles) and the scripts get the strict policy.
        path = urlsplit(self.path).path
        self.send_header("Content-Security-Policy", WORKER_POLICY if path == "/" + BASIS_WORKER else page_policy(path in ("/3d", "/view3d.html"), self.server.connect_sources))
        self.end_headers()

    def not_modified(self, etag, modified_seconds):
        """Conditional GET: If-None-Match wins over If-Modified-Since (RFC 9110)."""
        match = self.headers.get("If-None-Match")
        if match is not None:
            return match.strip() == "*" or etag in [c.strip().removeprefix("W/") for c in match.split(",")]
        since = self.headers.get("If-Modified-Since")
        if since and modified_seconds is not None:
            try:
                return modified_seconds <= email.utils.parsedate_to_datetime(since).timestamp()
            except (TypeError, ValueError):
                return False
        return False

    def respond(self, data, mime, status=200, validators=None):
        if validators and status == 200 and self.not_modified(validators[0], None):
            return self.send_headers(0, mime, 304, validators)
        self.send_headers(len(data), mime, status, validators)
        if self.command != "HEAD":
            self.wfile.write(data)

    def accepts_gzip(self):
        """True when Accept-Encoding names gzip (or *) with a non-zero quality."""
        for item in self.headers.get("Accept-Encoding", "").split(","):
            coding, _, params = item.partition(";")
            if coding.strip().lower() in ("gzip", "x-gzip", "*"):
                match = re.fullmatch(r"\s*q\s*=\s*([0-9.]+)\s*", params) if params.strip() else None
                try:
                    return match is None or float(match[1]) > 0
                except ValueError:
                    return False
        return False

    def respond_file(self, stream, mime, cache=CACHE_REVALIDATE):
        info = os.fstat(stream.fileno())
        etag = f'"{info.st_mtime_ns:x}-{info.st_size:x}-{info.st_ino:x}"'
        modified = email.utils.formatdate(info.st_mtime, usegmt=True)
        # A compressible file in the size window has two representations; the compressed one has its own validator.
        variant = mime in GZIP_TYPES and GZIP_MIN_BYTES <= info.st_size <= GZIP_MAX_FILE_BYTES
        compressed = variant and self.accepts_gzip()
        if compressed:
            etag = etag[:-1] + '-gz"'
        if self.not_modified(etag, int(info.st_mtime)):
            return self.send_headers(0, mime, 304, (etag, modified), cache, vary=variant)
        if compressed:
            body = GZIP_CACHE.get((info.st_dev, info.st_ino, info.st_mtime_ns, info.st_size), stream.read)
            self.send_headers(len(body), mime, 200, (etag, modified), cache, vary=True, encoding="gzip")
            if self.command != "HEAD":
                self.wfile.write(body)
            return
        self.send_headers(info.st_size, mime, 200, (etag, modified), cache, vary=variant)
        if self.command != "HEAD":
            while data := stream.read(64 * 1024):
                self.wfile.write(data)

    def log_message(self, fmt, *args):
        # Only errors; avoid a line of terminal noise for every tile.
        if args[1] not in ("200", "304"):
            super().log_message(fmt, *args)


DEFAULT_HOST = "127.0.0.1"


def listen(source, port, options=None, credits=None, host=DEFAULT_HOST):
    """Bind `host` (loopback unless the operator names an address). Without an explicit port, try 8765 upward so a second demo can run."""
    if port is not None:
        return DemoServer((host, port), source, options, credits)
    for candidate in range(8765, 8785):
        try:
            return DemoServer((host, candidate), source, options, credits)
        except OSError as error:
            if error.errno != errno.EADDRINUSE:
                raise
    return DemoServer((host, 0), source, options, credits)


def bind_address(text):
    """The IPv4 address to bind, checked; a hostname is refused, nothing is resolved."""
    try:
        return str(ipaddress.IPv4Address(text))
    except ValueError:
        raise ValueError(f"--host must be an IPv4 address, not {text!r}.") from None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--maps", type=Path, default=os.environ.get("ANAX_DEMO_MAP_ROOT"), help="Public MapTilePath (read only)")
    parser.add_argument("--sample", action="store_true", help="Use the built-in synthetic map")
    parser.add_argument("--sample-regions", type=int, help=f"Use a synthetic map with 1 to {MAX_SAMPLE_REGIONS} regions")
    parser.add_argument("--config", type=Path, help="Private Anaximander TOML/INI for read-only MySQL labels")
    parser.add_argument("--no-database", action="store_true", help="Serve image tiles without MySQL details")
    parser.add_argument("--tile-name", default=DEFAULT_PATTERN, help="TileNameFormat without extension")
    parser.add_argument("--ocean-name", default="ocean", help="OceanTileName without extension")
    parser.add_argument("--grid-url", help="Public HTTP(S) grid login origin for Open in viewer; asked once for the grid's name when the render "
                                            "has none saved, and with --save-regions to save it")
    live = parser.add_mutually_exclusive_group()
    live.add_argument("--live", action="store_true", help="Start a local relay and synthetic activity")
    live.add_argument("--relay-url", help="WebSocket endpoint of an existing relay, ending in /live/v1/subscriber")
    parser.add_argument("--sprites", action="store_true", help="Start the private Anax sprite renderer with --sample --live")
    parser.add_argument("--host", default=os.environ.get("ANAX_DEMO_HOST") or DEFAULT_HOST,
                        help="IP address to serve on (default 127.0.0.1, or $ANAX_DEMO_HOST). Any other address is reachable by whoever can route to it; "
                             "the demo has no authentication")
    parser.add_argument("--port", type=int, help="Port (default 8765, or the next free one); 0 chooses a free port")
    parser.add_argument("--credits", type=Path, help="Credits list (JSON) for the content shown; published as credits.html (ADR 0089)")
    parser.add_argument("--save-regions", action="store_true",
                        help="Read region names and ratings from the database (--config) and save them as regions.json in --maps, for the "
                             "launcher and the export to use when the database is not available (ADR 0089); writes nothing else")
    export = parser.add_argument_group("static export (ADR 0089)")
    export.add_argument("--export", type=Path, metavar="DIR", help="Write a static snapshot of --maps to DIR (absent or empty) instead of serving")
    export.add_argument("--render-commit", help="With --export: the Anaximander commit that rendered the map folder")
    export.add_argument("--rendered", help="With --export: the render's date, YYYY-MM-DD (default: the newest tile's local date)")
    parser.add_argument("--title", help="The map title the viewers show (default: the grid's name saved with the render, else the name the grid at "
                                         "--grid-url gives itself, else 'Local grid', or 'Grid snapshot' with --export); with --save-regions, the name to save")
    parser.add_argument("--pages", type=Path, metavar="FOLDER", help="With --export: the publisher's own front page and update pages, with their pictures (ADR 0104)")
    export.add_argument("--allow-modified", action="store_true",
                        help="With --export: allow uncommitted changes to the export's own source (local tests only; eng/demo_publish.py refuses the result)")
    args = parser.parse_args()
    credits = None
    if args.credits is not None:
        try:
            credits = load_credits(args.credits)
        except (CreditsError, OSError) as error:
            parser.error(f"--credits: {error}")
    if args.pages is not None and args.export is None:
        parser.error("--pages goes with --export.")
    if args.save_regions:
        save_regions_main(parser, args)
        return
    if args.export is not None:
        export_main(parser, args, credits)
        return
    if args.render_commit or args.rendered or args.allow_modified:
        parser.error("--render-commit, --rendered and --allow-modified go with --export.")
    if args.port is not None and not 0 <= args.port <= 65535:
        parser.error("Port must be 0..65535.")
    try:
        host = bind_address(args.host)
    except ValueError as error:
        parser.error(str(error))
    if args.sample_regions is not None:
        if not 1 <= args.sample_regions <= MAX_SAMPLE_REGIONS:
            parser.error(f"Sample region count must be 1..{MAX_SAMPLE_REGIONS}.")
        args.sample = True
    if args.sprites and not (args.sample and args.live):
        parser.error("--sprites requires --sample (or --sample-regions) and --live.")
    try:
        grid = grid_authority(args.grid_url)
        remote_relay = relay_endpoint(args.relay_url)
        if args.title is not None and plain_title(args.title) is None:
            raise ValueError("--title must be 1 to 100 visible characters.")
    except ValueError as error:
        parser.error(str(error))
    maps = args.maps
    dev_root = Path(os.environ.get("ANAX_DEV_ROOT", ROOT / "artifacts/dev"))
    if not args.sample and maps is None:
        # `mise run dev` runs the app in <mode>/data with MapTilePath "maps" (eng/dev.py), so its live output is
        # <mode>/data/maps; host/maps and host/maptiles are older layouts, kept as fallbacks.
        maps = next((p for p in (ROOT / "maptiles", dev_root / "host/data/maps", dev_root / "container/data/maps",
                                 dev_root / "host/maps", dev_root / "host/maptiles")
                     if p.is_dir()), None)
    if args.sample:
        maps = None
    if maps is not None:
        maps = maps.expanduser().absolute()
        if not maps.is_dir() or maps.is_symlink():
            parser.error("Map directory must exist and must not be a symlink.")
    # SIGTERM gets the same cleanup as Ctrl+C, including while a feed is starting.
    signal.signal(signal.SIGTERM, signal.default_int_handler)
    try:
        config = args.config or os.environ.get("ANAX_CONFIG")
        if config is None and args.maps is None and (dev_root / "config/Anaximander.toml").is_file():
            config = dev_root / "config/Anaximander.toml"
        live = MetadataReader(Path(config).expanduser().absolute()) if maps is not None and config and not args.no_database else None
        metadata = saved_details(maps, live, lambda message: print(message, flush=True)) if maps is not None else None
        if isinstance(metadata, SavedDetails) and metadata.saved is not None:
            print("Region details: " + ("the database, then the details saved with the render if it cannot be read."
                                        if live else "the details saved with the render (no database read)."), flush=True)
        # The name saved with the render needs no grid; one that is running is asked only when none was saved.
        title = (plain_title(args.title) or getattr(metadata, "grid", None) or grid_name(args.grid_url)) if maps is not None else None
        source = MapSource(maps, args.tile_name, args.ocean_name, metadata, args.sample_regions or 16, title)
        regions = []
        if args.live:
            eligible = [region for region in source.catalog()["regions"]
                        if region.get("file") and (source.sample or region.get("online") is not False)]
            # Prefer initially registered sample regions, but exercise even a
            # one-region sample as its status cycles.
            regions = sorted(eligible[:8], key=lambda region: region.get("online") is False)[:4]
            if not regions:
                raise ValueError("Synthetic live activity needs a rendered region. Try --sample --live.")
        feed = synthetic_feed(ROOT, regions, sprite_pixels=256 if args.sprites else None) if args.live else nullcontext(remote_relay)
        with feed as endpoint:
            live_options = None
            if endpoint:
                live_options = {"url": endpoint, "synthetic": args.live,
                                "focus": [{"x": region["x"], "y": region["y"]} for region in regions]}
                if args.sprites:
                    live_options["sprites"] = sprite_endpoint(endpoint)
            with listen(source, args.port, {"gridAuthority": grid, "live": live_options}, credits, host) as server:
                print(f"Map demo: http://{host}:{server.server_port}", flush=True)
                print(f"Read-only tiles: {maps}" if maps else "Built-in synthetic sample; no map output selected.", flush=True)
                print("Press Ctrl+C to stop.", flush=True)
                server.serve_forever()
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        sys.exit(f"Demo could not start: {error}")
    except KeyboardInterrupt:
        pass


def save_regions_main(parser, args):
    """`--save-regions`: read the names and ratings of the regions the render drew from the database, once, and save them as regions.json in the
    map folder (demo_regions.py), atomically. Refuses (non-zero, an existing file untouched) when the database cannot be read."""
    if args.maps is None or args.config is None or args.no_database:
        parser.error("--save-regions needs --maps (the render's folder) and --config, and not --no-database.")
    if (args.export is not None or args.sample or args.sample_regions is not None or args.live or args.relay_url or args.sprites
            or args.port is not None or args.credits is not None or args.render_commit or args.rendered or args.allow_modified):
        parser.error("--save-regions only reads the database and writes regions.json: drop the other modes and options.")
    maps = args.maps.expanduser().absolute()
    if not maps.is_dir() or maps.is_symlink():
        parser.error("Map directory must exist and must not be a symlink.")
    try:
        grid_authority(args.grid_url)
        grid = plain_title(args.title)
        if args.title is not None and grid is None:
            raise ValueError("--title must be 1 to 100 visible characters.")
    except ValueError as error:
        parser.error(str(error))
    try:
        reader = MetadataReader(args.config.expanduser().absolute())
        catalog = MapSource(maps, args.tile_name, args.ocean_name, reader).catalog()
        if catalog.get("metadataWarning") or reader.failure:
            sys.exit("Region details not saved: " + (MetadataReader.HELPER_REASON + "." + MetadataReader.HELPER_HINT if reader.failure == "helper"
                                                      else MetadataReader.DATABASE_REASON + "." + MetadataReader.DATABASE_HINT))
        if catalog.get("ringWarning"):
            sys.exit("Region details not saved: " + catalog["ringWarning"])
        drawn = [region for region in catalog["regions"] if region.get("file")]
        regions = [dict(x=region["x"], y=region["y"], name=region.get("name") or None, rating=region.get("rating") or None)
                   for region in drawn if region.get("name") or region.get("rating")]
        if not regions:
            sys.exit(f"Region details not saved: none of the {len(drawn)} drawn regions has a name or rating in the database (is --config the grid that was rendered?).")
        grid = grid or grid_name(args.grid_url)
        if grid is None and args.grid_url is not None:
            print("The grid did not give its name, so none is saved; the maps then show 'Local grid' unless --title is given.", flush=True)
        demo_regions.write(maps, regions, grid)
    except (OSError, ValueError) as error:
        sys.exit(f"Region details not saved: {error}")
    print(f"Saved the names and ratings of {len(regions)} of {len(drawn)} drawn regions"
          + (f", and the grid's name, {grid}," if grid else "") + f" to {maps / demo_regions.FILE_NAME}", flush=True)


def export_main(parser, args, credits):
    """`--export DIR`: a static snapshot of one map folder (eng/demo_export.py). Only what a published page may carry is accepted: no sample,
    no live feed, no grid login URL. Region names come from the database when --config is given (and a failed read refuses the export), otherwise
    from the details saved with the render (regions.json; an invalid file refuses the export), otherwise the snapshot has positions only."""
    if args.maps is None or args.sample or args.sample_regions is not None:
        parser.error("--export needs --maps (a rendered map folder), not the sample.")
    if args.live or args.relay_url or args.sprites or args.grid_url or args.port is not None:
        parser.error("--export publishes no live feed, grid URL or server: drop --live, --relay-url, --sprites, --grid-url and --port.")
    if not args.render_commit:
        parser.error("--export needs --render-commit (the commit that rendered the map folder).")
    maps = args.maps.expanduser().absolute()
    if not maps.is_dir() or maps.is_symlink():
        parser.error("Map directory must exist and must not be a symlink.")
    import demo_export, demo_pages  # only an export needs them
    try:
        if args.title is not None and plain_title(args.title) is None:
            raise ValueError("--title must be 1 to 100 visible characters.")
        pages, pictures = demo_pages.load_pages(args.pages.expanduser()) if args.pages is not None else (None, None)
        grid = None
        if args.config and not args.no_database:
            metadata = MetadataReader(args.config.expanduser().absolute())
            print("Region names and ratings: read from the database (--config); presence is not exported.", flush=True)
        else:
            try:
                grid, saved = demo_regions.read_document(maps)
            except demo_regions.SavedRegionsError as error:
                sys.exit(f"Export refused: the saved region details ({demo_regions.FILE_NAME} in the map folder) are not valid: {error}. "
                         "Fix or remove the file, or pass --config to read the database.")
            metadata = SavedDetails(None, saved) if saved is not None else None
            print("Region names and ratings: the details saved with the render (regions.json); presence is not exported." if saved is not None
                  else "No --config and no saved region details: the snapshot has no region names (positions and tiles only).", flush=True)
        source = MapSource(maps, args.tile_name, args.ocean_name, metadata)
        demo_export.export_site(args.export, source, render_commit=args.render_commit, rendered=args.rendered, title=plain_title(args.title) or grid or "Grid snapshot", credits=credits,
                                pages=pages, pictures=pictures, allow_modified=args.allow_modified)
    except (OSError, ValueError) as error:
        sys.exit(f"Export refused: {error}")


if __name__ == "__main__":
    main()
