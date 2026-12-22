#!/usr/bin/env python3
"""The public demo's data snapshot (ADR 0089): pack it, and assemble a site from it and this checkout's viewers.

Tile data is never committed. The owner exports a snapshot's data part locally, packs it, attaches the archive to a GitHub prerelease in the
`demo-data-*` tag namespace, and pins its URL, size and SHA-256 in eng/pages/demo-data.json. The Pages workflow (.github/workflows/pages.yml)
then runs `build`, which downloads the pinned archive and assembles the site; nothing here publishes anything.

    python3 eng/demo.py --export DATA --data-only --maps MAPS --render-commit SHA [--config TOML] [--credits FILE]
    python3 eng/pages_snapshot.py pack DATA demo-data.tar.gz            # checks DATA, writes the archive, prints its pin
    python3 eng/pages_snapshot.py assemble --archive demo-data.tar.gz --sha256 HEX --out SITE   # a local preview of what build publishes
    python3 eng/pages_snapshot.py gate --event EVENT --tag TAG --prerelease BOOL --pin eng/pages/demo-data.json --output "$GITHUB_OUTPUT"
    python3 eng/pages_snapshot.py build --pin eng/pages/demo-data.json --out _site              # the workflow's steps (gate first)

The archive is checked before anything is assembled, and refused whole on the first fault: its SHA-256 must be the pinned one; it may hold only
regular files and the three data folders (no link, hard link or device), under names a snapshot's data part has (api/demo.json, api/map.json,
api/regions.json, build.json, credits.json, tiles/ images, 3d/ files the viewer serves); and its contents must agree with each other the way
the export writes them (the catalog names exactly the tiles, the tileset names exactly the 3D files, the build record names committed code). The
viewer files are then this checkout's, checked as the export checks them.
"""

import argparse
from collections import Counter
import gzip
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import sys
import tarfile
import subprocess
import tempfile
import urllib.request
import zlib

import demo
import demo_export
from demo_credits import CreditsError, credits_json, invisible, parse_credits
from demo_export import ExportError

# A GitHub release asset in the data snapshots' own tag namespace, so it is never mistaken for an application release. The owner and repository
# segments are names, never `.` or `..`; read_pin also requires them to be this repository's when GITHUB_REPOSITORY is set.
PIN_URL = re.compile(r"https://github\.com/(?P<owner>(?!\.{1,2}/)[A-Za-z0-9_.\-]{1,100})/(?P<repository>(?!\.{1,2}/)[A-Za-z0-9_.\-]{1,100})"
                     r"/releases/download/demo-data-[0-9A-Za-z.\-]{1,64}/[0-9A-Za-z][0-9A-Za-z.\-]{0,99}\.tar\.gz\Z")
# The only releases that deploy the site: vMAJOR.MINOR.PATCH, upper case V and any suffix refused (ADR 0089, Release trigger).
STABLE_TAG = re.compile(r"v([0-9]+)\.([0-9]+)\.([0-9]+)\Z", re.ASCII)
SHA256 = re.compile(r"[0-9a-f]{64}\Z")
PIN_KEYS = frozenset({"format", "url", "bytes", "sha256"})
# GitHub Pages publishes at most 1 GB, so neither the archive nor what it holds may be larger.
MAX_ARCHIVE_BYTES = 1 << 30
MAX_DATA_BYTES = 1 << 30
MAX_MEMBERS = 200_000
MAX_JSON_BYTES = 64 * 1024 * 1024
CHUNK = 1024 * 1024
MAP_KEYS = frozenset({"sample", "static", "title", "tiles", "regions", "ocean", "ringTiles", "metadataWarning", "ringWarning"})
REGION_KEYS = frozenset({"z", "x", "y", "file", "name", "rating"})
BUILD_KEYS = frozenset({"format", "rendered", "renderCommit", "exportCommit", "exportModified", "repository"})


class Folder:
    """An extracted data folder as the export's 3D planner reads a map folder: by the viewer's names, without following links."""

    def __init__(self, root):
        self.root = root

    def tiles3d(self, name):
        if not demo.TILES3D.fullmatch(name):
            raise FileNotFoundError()
        return demo.open_public(self.root, "3d/" + name)


def refuse(message):
    raise ExportError(message)


def read_json(folder, relative):
    with demo.open_public(folder, relative) as stream:
        raw = stream.read(MAX_JSON_BYTES + 1)
    if len(raw) > MAX_JSON_BYTES:
        refuse(f"{relative} is too large.")
    try:
        return raw, json.loads(raw)
    except ValueError:
        refuse(f"{relative} is not JSON.")


def is_int(value):
    return isinstance(value, int) and not isinstance(value, bool)


def data_files(folder):
    """The data folder's files, refusing a link, a special file, a hidden name or any name a snapshot's data part does not have."""
    files = set()
    for directory, folders, names in os.walk(folder):
        for name in folders + names:
            path = Path(directory, name)
            relative = path.relative_to(folder).as_posix()
            mode = os.lstat(path).st_mode
            if stat.S_ISLNK(mode):
                refuse(f"{relative} is a link; a snapshot holds regular files only.")
            if stat.S_ISDIR(mode):
                if relative not in demo_export.DATA_FOLDERS:
                    refuse(f"{relative}/ is an unexpected name in a data snapshot.")
            elif not stat.S_ISREG(mode):
                refuse(f"{relative} is not a regular file.")
            elif not demo_export.data_name(relative):
                refuse(f"{relative} is an unexpected name in a data snapshot.")
            else:
                files.add(relative)
    return files


def tile_numbers(name):
    """The decimal numbers in a tile's file name, before its extension: where --tile-name put its {Z}, {X} and {Y}, in the order it chose."""
    return [int(run) for run in re.findall(r"[0-9]+", name.rsplit(".", 1)[0], flags=re.ASCII)]


def plain_text(value):
    """True for a published text (title, region name, rating) with no control, format, surrogate, private-use or unassigned character and no
    line or paragraph separator: the credits' rule, so nothing can reorder or hide what a label says."""
    return isinstance(value, str) and not any(invisible(c) for c in value)


def check_data(folder, allow_modified=False):
    """Check a data snapshot's folder (an extracted archive, or an export's --data-only output) against what the export writes. Checked: only
    regular files under data names; the settings (static, no feed or grid address) and the catalog's exact fields; every tile a valid tile name
    whose z, x and y are the numbers in its file name and a base tile's, on the pyramid's grid; every region's file the name of the listed
    non-ring tile at its own z, x and y; the title, region names and ratings free of control, format and separator characters; api/regions.json equal
    to the catalog's regions; the tiles held are exactly the catalog's and its ocean image; the 3D files held are exactly what the tileset (under
    the export's field rules) names; the build record's shape and that it was not exported from modified code; and the credits list, which must be
    the checked list as the export writes it, present exactly when the settings say so. Returns its files and the credits entries (None without
    credits). Raises ExportError."""
    folder = Path(folder)
    files = data_files(folder)
    missing = sorted({"api/demo.json", "api/map.json", "api/regions.json", "build.json"} - files)
    if missing:
        refuse(f"The data snapshot has no {missing[0]}.")
    settings = read_json(folder, "api/demo.json")[1]
    if not (isinstance(settings, dict) and set(settings) == {"gridAuthority", "live", "static", "credits"} and settings["gridAuthority"] is None
            and settings["live"] is None and settings["static"] is True and isinstance(settings["credits"], bool)):
        refuse("api/demo.json is not a snapshot's settings (static, no live feed, no grid address).")
    catalog = read_json(folder, "api/map.json")[1]
    if not (isinstance(catalog, dict) and set(catalog) == MAP_KEYS and catalog["sample"] is False and catalog["static"] is True
            and catalog["metadataWarning"] is None and catalog["ringWarning"] is None and isinstance(catalog["title"], str)
            and len(catalog["title"]) <= 200 and is_int(catalog["ringTiles"]) and isinstance(catalog["tiles"], list)
            and isinstance(catalog["regions"], list) and (catalog["ocean"] is None or isinstance(catalog["ocean"], str))):
        refuse("api/map.json is not a snapshot's catalog.")
    if not plain_text(catalog["title"]):
        refuse("api/map.json's title holds a control, format or separator character.")
    tiles = {}
    for tile in catalog["tiles"]:
        if not (isinstance(tile, dict) and set(tile) - {"ring"} == {"z", "x", "y", "file"} and tile.get("ring", True) is True
                and all(is_int(tile[k]) for k in "zxy") and isinstance(tile["file"], str)):
            refuse("api/map.json lists a tile that is not a snapshot's tile.")
        file = tile["file"]
        span = 1 << (tile["z"] - 1) if 1 <= tile["z"] <= 8 else 0
        if not demo_export.TILE_FILE.fullmatch(file):
            refuse(f"api/map.json lists a tile whose name is not a tile name: {file[:80]!r}.")
        if not (span and 0 <= tile["x"] <= 0xFFFFFFFF and 0 <= tile["y"] <= 0xFFFFFFFF and tile["x"] % span == 0 and tile["y"] % span == 0):
            refuse(f"api/map.json lists tile {file!r} at a position outside the tile pyramid.")
        if Counter((tile["z"], tile["x"], tile["y"])) - Counter(tile_numbers(file)):
            refuse(f"api/map.json lists tile {file!r} at z, x and y that its file name does not carry.")
        if file in tiles:
            refuse(f"api/map.json lists tile {file!r} twice.")
        tiles[file] = tile
    for region in catalog["regions"]:
        if not (isinstance(region, dict) and set(region) == REGION_KEYS and region["z"] == 1 and is_int(region["x"]) and is_int(region["y"])
                and isinstance(region["file"], str) and all(region[k] is None or isinstance(region[k], str) for k in ("name", "rating"))):
            refuse("api/map.json lists a region with fields a snapshot does not publish, or one that was not rendered.")
        tile = tiles.get(region["file"])
        if not (tile and not tile.get("ring") and (tile["z"], tile["x"], tile["y"]) == (region["z"], region["x"], region["y"])):
            refuse(f"api/map.json lists a region whose file is not the listed base tile at its position: {region['file'][:80]!r}.")
        if not all(region[k] is None or plain_text(region[k]) for k in ("name", "rating")):
            refuse(f"api/map.json lists a region whose name or rating holds a control, format or separator character: {region['file'][:80]!r}.")
    if catalog["ocean"] is not None and not demo_export.TILE_FILE.fullmatch(catalog["ocean"]):
        refuse(f"api/map.json names an ocean image that is not a tile name: {catalog['ocean'][:80]!r}.")
    if read_json(folder, "api/regions.json")[1] != {"regions": catalog["regions"], "metadataWarning": None}:
        refuse("api/regions.json does not list api/map.json's regions.")
    listed = {f"tiles/{tile['file']}" for tile in catalog["tiles"]} | ({f"tiles/{catalog['ocean']}"} if catalog["ocean"] else set())
    held = {name for name in files if name.startswith("tiles/")}
    if listed != held:
        refuse(f"The snapshot's tiles are not the catalog's: {sorted(listed ^ held)[:3]}")
    named = set(demo_export.plan_3d(Folder(folder)))  # the tileset and exactly what it (and its look file) names, each checked by the export's rules
    held = {name for name in files if name.startswith("3d/")}
    if named != held:
        refuse(f"The snapshot's 3D files are not the tileset's: {sorted(named ^ held)[:3]}")
    build = read_json(folder, "build.json")[1]
    if not (isinstance(build, dict) and set(build) == BUILD_KEYS and build["format"] == 1 and isinstance(build["rendered"], str)
            and demo_export.DATE.fullmatch(build["rendered"]) and isinstance(build["renderCommit"], str)
            and demo_export.COMMIT.fullmatch(build["renderCommit"]) and isinstance(build["exportModified"], bool)
            and (build["exportCommit"] is None or isinstance(build["exportCommit"], str) and demo_export.COMMIT.fullmatch(build["exportCommit"]))
            and isinstance(build["repository"], str) and build["repository"].startswith("https://")
            and not any(c.isspace() or c in '"<>' for c in build["repository"])):
        refuse("build.json is not a snapshot's build record.")
    if (build["exportModified"] or build["exportCommit"] is None) and not allow_modified:
        refuse("build.json says the snapshot was exported from uncommitted code (--allow-modified); it cannot be published. Export it again "
               "from a commit.")
    credits = None
    if settings["credits"] != ("credits.json" in files):
        refuse("api/demo.json and the snapshot disagree about a credits list.")
    if settings["credits"]:
        with demo.open_public(folder, "credits.json") as stream:
            raw = stream.read(MAX_JSON_BYTES + 1)
        try:
            credits = parse_credits(raw)
        except CreditsError as error:
            refuse(f"credits.json: {error}")
        if credits_json(credits) != raw:
            refuse("credits.json is not the list as the export writes it.")
    return files, credits


def assemble_from(stream, sha256, out, allow_modified=False, log=print):
    """Verify the archive in `stream` against `sha256`, extract it to a scratch folder, check it, and write the site (its data and this
    checkout's viewers) to `out` (absent or empty). Nothing is written to `out` unless every check passes."""
    if not SHA256.fullmatch(sha256 or ""):
        refuse("The pinned SHA-256 must be 64 lower-case hex digits.")
    out = demo_export.check_out(out)
    digest = hashlib.sha256()
    size = 0
    stream.seek(0)
    while chunk := stream.read(CHUNK):
        size += len(chunk)
        if size > MAX_ARCHIVE_BYTES:
            refuse("The data snapshot is larger than a Pages site may be.")
        digest.update(chunk)
    if digest.hexdigest() != sha256:
        refuse(f"The data snapshot's SHA-256 is {digest.hexdigest()}, not the pinned {sha256}; nothing was assembled.")
    stream.seek(0)
    with tempfile.TemporaryDirectory(prefix=".anax-snapshot-", dir=out.parent) as scratch:
        data = Path(scratch) / "data"
        data.mkdir()
        extract(stream, data)
        files, credits = check_data(data, allow_modified)
        plan = {name: ("data", name) for name in files}
        plan.update(demo_export.viewer_plan(credits))
        return demo_export.write_tree(out, plan, {"data": lambda name: demo.open_public(data, name), "web": lambda name: demo.open_public(demo.WEB, name)},
                                      log)


def extract(stream, folder):
    """Extract a data snapshot archive member by member into the empty `folder`: regular files and the three data folders only, each name one a
    snapshot's data part has, none twice, within the size and count limits. Nothing is extracted through tarfile's own path handling."""
    count = total = 0
    seen = set()
    try:
        with tarfile.open(fileobj=stream, mode="r:gz") as archive:
            for member in archive:
                count += 1
                if count > MAX_MEMBERS:
                    refuse("The data snapshot has too many files.")
                name = member.name
                parts = name.split("/")
                if (name.startswith("/") or "\\" in name or "\x00" in name or any(p in ("", ".", "..") or p.startswith(".") for p in parts)):
                    refuse(f"The data snapshot holds an unexpected name: {name[:80]!r}.")
                if member.issym() or member.islnk():
                    refuse(f"The data snapshot holds a link: {name[:80]!r}.")
                if member.isdir():
                    if name not in demo_export.DATA_FOLDERS:
                        refuse(f"The data snapshot holds an unexpected name: {name[:80]!r}.")
                    (folder / name).mkdir(exist_ok=True)
                    continue
                if not member.isreg() or member.sparse is not None:
                    refuse(f"The data snapshot holds a special file: {name[:80]!r}.")
                if not demo_export.data_name(name):
                    refuse(f"The data snapshot holds an unexpected name: {name[:80]!r}.")
                if name in seen:
                    refuse(f"The data snapshot holds {name!r} twice.")
                seen.add(name)
                total += member.size
                if total > MAX_DATA_BYTES:
                    refuse("The data snapshot is larger than a Pages site may be.")
                target = folder / name
                target.parent.mkdir(exist_ok=True)  # one of the three data folders, made here, never a link
                source = archive.extractfile(member)
                with source, open(target, "xb") as output:
                    copied = 0
                    while chunk := source.read(CHUNK):
                        copied += len(chunk)
                        output.write(chunk)
                if copied != member.size:
                    refuse(f"The data snapshot's {name!r} is truncated.")
    except (tarfile.TarError, EOFError, zlib.error, gzip.BadGzipFile) as error:
        refuse(f"The data snapshot is not a readable .tar.gz archive ({error.__class__.__name__}).")


def pack(folder, archive, allow_modified=False, log=print):
    """Check an exported data folder and write it as a deterministic .tar.gz (sorted names, no owners, no times, fixed modes) to `archive`, which
    must not exist. Returns (sha256, bytes)."""
    folder = Path(folder)
    files, _ = check_data(folder, allow_modified)
    folders = sorted({name.split("/")[0] for name in files if "/" in name})
    archive = Path(archive)
    try:
        with open(archive, "xb") as raw:
            with gzip.GzipFile(filename="", mode="wb", fileobj=raw, compresslevel=9, mtime=0) as zipped:
                with tarfile.open(fileobj=zipped, mode="w", format=tarfile.PAX_FORMAT) as tar:
                    for name in folders:
                        tar.addfile(entry(name, tarfile.DIRTYPE, 0o755, 0))
                    for name in sorted(files):
                        with demo.open_public(folder, name) as stream:
                            size = os.fstat(stream.fileno()).st_size
                            tar.addfile(entry(name, tarfile.REGTYPE, 0o644, size), stream)
    except BaseException:
        archive.unlink(missing_ok=True)
        raise
    hasher = hashlib.sha256()
    with open(archive, "rb") as stream:
        while chunk := stream.read(CHUNK):
            hasher.update(chunk)
    digest, size = hasher.hexdigest(), archive.stat().st_size
    log(f"Packed {len(files)} files into {archive}: {size:,} bytes, SHA-256 {digest}")
    return digest, size


def entry(name, kind, mode, size):
    info = tarfile.TarInfo(name)
    info.type, info.mode, info.size, info.mtime = kind, mode, size, 0
    info.uid = info.gid = 0
    info.uname = info.gname = ""
    return info


def load_pin(path):
    """The pin file's fields, checked only for shape: exactly format (1), url, bytes and sha256."""
    try:
        pin = json.loads(Path(path).read_text())
    except (OSError, ValueError) as error:
        refuse(f"{path}: not a readable pin file ({error.__class__.__name__}).")
    if not isinstance(pin, dict) or set(pin) != PIN_KEYS or pin["format"] != 1:
        refuse(f"{path}: a pin has exactly format (1), url, bytes and sha256.")
    return pin


def pin_is_empty(path):
    """True when the pin names no snapshot yet (url, bytes and sha256 all null). A pin with only some of them filled is not empty: read_pin
    refuses it."""
    pin = load_pin(path)
    return pin["url"] is None and pin["sha256"] is None and pin["bytes"] is None


def read_pin(path):
    """The committed pin: {format: 1, url, bytes, sha256}. Refuses a pin that names no snapshot yet, or one that is not a demo-data release asset
    of this repository (GITHUB_REPOSITORY, when set, names it; the owner and repository segments are never `.` or `..`)."""
    pin = load_pin(path)
    if pin_is_empty(path):
        refuse(f"{path}: no data snapshot is pinned yet. Export, pack and attach one, then pin it (docs/map-demo.md, Public snapshot).")
    match = PIN_URL.fullmatch(pin["url"]) if isinstance(pin["url"], str) else None
    if not match:
        refuse(f"{path}: url must be a GitHub release asset under a demo-data-* tag, ending .tar.gz.")
    repository = os.environ.get("GITHUB_REPOSITORY")
    if repository and f"{match['owner']}/{match['repository']}".lower() != repository.lower():
        refuse(f"{path}: url must be an asset of this repository ({repository}).")
    if not isinstance(pin["sha256"], str) or not SHA256.fullmatch(pin["sha256"]):
        refuse(f"{path}: sha256 must be 64 lower-case hex digits.")
    if not is_int(pin["bytes"]) or not 0 < pin["bytes"] <= MAX_ARCHIVE_BYTES:
        refuse(f"{path}: bytes must be the archive's size, at most {MAX_ARCHIVE_BYTES:,}.")
    return pin


class HttpsOnlyRedirects(urllib.request.HTTPRedirectHandler):
    """Follow a redirect (a release asset is served from GitHub's storage host; the hash, not the host, is what is trusted) only to an https address."""

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        if not newurl.lower().startswith("https://"):
            refuse("The data snapshot's download was redirected off https.")
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def open_url(url):
    request = urllib.request.Request(url, headers={"User-Agent": "anaximander-pages-snapshot"})
    return urllib.request.build_opener(HttpsOnlyRedirects).open(request, timeout=120)


def download(url, size, output):
    """Download `url` (https, and every redirect hop https: the hash is what is trusted) into `output`, refusing more or fewer bytes than pinned."""
    with open_url(url) as response:
        if not response.geturl().startswith("https://"):
            refuse("The data snapshot's download left https.")
        received = 0
        while chunk := response.read(CHUNK):
            received += len(chunk)
            if received > size:
                refuse("The data snapshot is larger than its pin says.")
            output.write(chunk)
    if received != size:
        refuse(f"The data snapshot is {received:,} bytes, not the pinned {size:,}.")


def stable_versions(tags):
    """The stable release tags among `tags` as (major, minor, patch): only `vMAJOR.MINOR.PATCH`, case-sensitive, ASCII digits."""
    return {tuple(int(part) for part in match.groups()) for tag in tags if (match := STABLE_TAG.fullmatch(tag))}


def printable(text):
    """Text from outside (a tag name) as a short quoted ASCII string, safe inside a workflow command's message."""
    return json.dumps(text[:60], ensure_ascii=True).replace("%", "%25")


def decide(event, tag, prerelease, tags, pin_path):
    """Whether the workflow deploys: (deploy, notice). `event` is the trigger; `tag` and `prerelease` ("true" or "false") are the release's, for
    a release event; `tags` are the repository's tags. A manual run deploys whenever the pin is complete. A release run deploys only for a stable
    vMAJOR.MINOR.PATCH release that is not a prerelease and is the highest such tag, with a snapshot pinned; any other release ends with a notice
    and no deploy. A malformed or partly filled pin, an unknown event, a missing prerelease flag and a release tag missing from `tags` raise
    ExportError, and so does a manual run with no snapshot pinned."""
    if event == "workflow_dispatch":
        read_pin(pin_path)
        return True, None
    if event != "release":
        refuse(f"The Pages workflow does not run for a {printable(event)} event.")
    if prerelease == "true":
        return False, f"Release {printable(tag)} is a prerelease; the demo is not deployed."
    if prerelease != "false":
        refuse("The release's prerelease flag is missing; refusing to deploy.")
    match = STABLE_TAG.fullmatch(tag)
    if not match:
        return False, f"Release {printable(tag)} is not a vMAJOR.MINOR.PATCH release; the demo is not deployed."
    if tag not in tags:
        refuse(f"The release's tag {printable(tag)} is not among the fetched tags; refusing to compare versions.")
    highest = max(stable_versions(tags))
    if tuple(int(part) for part in match.groups()) < highest:
        return False, (f"Release {printable(tag)} is not the highest release (v{'.'.join(map(str, highest))}); the newer viewers stay deployed "
                       "and the demo is not deployed.")
    if pin_is_empty(pin_path):
        return False, f"Release {printable(tag)}: no data snapshot is pinned yet; the demo is not deployed."
    read_pin(pin_path)
    return True, None


def checkout_tags():
    """The tags of this checkout (the workflow fetches them; nothing is written)."""
    listing = subprocess.run(["git", "for-each-ref", "--format=%(refname:strip=2)", "refs/tags"], check=True, capture_output=True, text=True)
    return listing.stdout.splitlines()


def gate(event, tag, prerelease, pin_path, output=None, tags=None):
    """The workflow's first build step: decide, print a notice when there is nothing to deploy, and append deploy=true|false to `output` (the
    GITHUB_OUTPUT file). The tag arrives only as an argument, from the step's environment, never inside a shell command."""
    if tags is None:
        tags = checkout_tags() if event == "release" else []
    deploy, notice = decide(event, tag, prerelease, tags, pin_path)
    if notice:
        print(f"::notice title=Pages not deployed::{notice}")
    if output:
        with open(output, "a") as stream:
            stream.write(f"deploy={'true' if deploy else 'false'}\n")
    return deploy


def build(pin_path, out, log=print):
    """The Pages workflow's step: the pinned archive, downloaded, verified and assembled with this checkout's viewers into `out`."""
    pin = read_pin(pin_path)
    demo_export.check_out(out)
    with tempfile.TemporaryFile() as stream:
        download(pin["url"], pin["bytes"], stream)
        return assemble_from(stream, pin["sha256"], out, log=log)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    packing = commands.add_parser("pack", help="Check an exported data folder and write its archive")
    packing.add_argument("folder", type=Path)
    packing.add_argument("archive", type=Path)
    packing.add_argument("--allow-modified", action="store_true", help="Accept a test export from uncommitted code (never for publication)")
    assembling = commands.add_parser("assemble", help="Verify an archive and assemble a site from it (a local preview of build)")
    assembling.add_argument("--archive", type=Path, required=True)
    assembling.add_argument("--sha256", required=True)
    assembling.add_argument("--out", type=Path, required=True)
    assembling.add_argument("--allow-modified", action="store_true", help="Accept a test export from uncommitted code (never for publication)")
    building = commands.add_parser("build", help="Download the pinned archive, verify it and assemble the site (the Pages workflow)")
    building.add_argument("--pin", type=Path, required=True)
    building.add_argument("--out", type=Path, required=True)
    gating = commands.add_parser("gate", help="Decide whether this run deploys (the workflow's first step); appends deploy=true|false to --output")
    gating.add_argument("--event", required=True)
    gating.add_argument("--tag", default="")
    gating.add_argument("--prerelease", default="")
    gating.add_argument("--pin", type=Path, required=True)
    gating.add_argument("--output", type=Path, help="The file to append deploy=true|false to (the workflow passes $GITHUB_OUTPUT)")
    args = parser.parse_args()
    try:
        if args.command == "gate":
            gate(args.event, args.tag, args.prerelease, args.pin, args.output)
        elif args.command == "pack":
            digest, size = pack(args.folder, args.archive, args.allow_modified)
            print(json.dumps({"format": 1, "url": "https://github.com/OWNER/REPOSITORY/releases/download/demo-data-DATE/" + args.archive.name,
                              "bytes": size, "sha256": digest}, indent=2))
        elif args.command == "assemble":
            with open(args.archive, "rb") as stream:
                assemble_from(stream, args.sha256, args.out, args.allow_modified)
        else:
            build(args.pin, args.out)
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        sys.exit(f"Refused: {error}")


if __name__ == "__main__":
    main()
