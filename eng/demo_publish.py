#!/usr/bin/env python3
"""Publish an exported demo site (ADR 0103) to a Cloudflare R2 bucket that a custom domain serves, and check the live site.

    python3 eng/demo.py --export SITE --maps MAPS --render-commit SHA [--config TOML] [--credits FILE]
    python3 -m http.server 8790 --bind 127.0.0.1 --directory SITE       # look at it first
    python3 eng/demo_publish.py SITE --dry-run                          # what would change; writes nothing
    python3 eng/demo_publish.py SITE [--prune]

Publishing is the owner's action. The bucket's credentials come from the environment and are never printed: R2_ACCOUNT_ID, R2_ACCESS_KEY_ID and
R2_SECRET_ACCESS_KEY (an R2 API token with Object Read & Write on this one bucket).

Before anything is sent, SITE must be exactly what the export writes: only regular files under a site's names; a catalog, a tileset, a build
record and credits that agree with each other; no identifier; an export from committed code; and this checkout's own viewer files, byte for byte.

Only files whose MD5 differs from the bucket's are uploaded, in an order that never lets a page name a file that is not there yet: the
content-addressed 3D files, then the other files, then the indexes and pages. A failure stops before the next group. Then every file is asked for
at the public address. `--prune` afterwards deletes superseded tiles and 3D files; anything else unknown in the bucket is reported and left.
"""

import argparse
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
import datetime
import hashlib
import hmac
import http.client
import json
import os
from pathlib import Path
import re
import stat
import sys
import threading
import time
import urllib.error
from urllib.parse import quote, urlsplit
import urllib.request
import xml.etree.ElementTree as ElementTree

import demo
import demo_export
from demo_credits import CreditsError, credits_json, invisible, parse_credits
from demo_export import ExportError
from demo_pages import PagesError, check_pictures, pages_json, parse_pages, picture_files

DEFAULT_BUCKET = "anaxdemo"
DEFAULT_URL = "https://anaxdemo.halcyongrid.xyz/"
BUCKET = re.compile(r"[a-z0-9][a-z0-9\-]{1,61}[a-z0-9]\Z")
ACCOUNT = re.compile(r"[0-9a-f]{32}\Z")
MAX_JSON_BYTES = 64 * 1024 * 1024
CHUNK = 1024 * 1024
WORKERS = 8
ATTEMPTS = 4
AGENT = "anaximander-demo-publish"
TYPES = {".html": "text/html; charset=utf-8", ".js": "text/javascript; charset=utf-8", ".css": "text/css; charset=utf-8",
         ".json": "application/json", ".map": "application/json", ".png": "image/png", ".jpg": "image/jpeg", ".jpeg": "image/jpeg",
         ".glb": "model/gltf-binary", ".wasm": "application/wasm", ".md": "text/plain; charset=utf-8", ".txt": "text/plain; charset=utf-8", "": "text/plain; charset=utf-8"}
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


def read_file(folder, relative):
    with demo.open_public(folder, relative) as stream:
        return stream.read()


def is_int(value):
    return isinstance(value, int) and not isinstance(value, bool)


def data_files(folder, viewers):
    """The folder's data files, refusing a link, a special file, a hidden name or any name that is neither a data name nor one of `viewers`."""
    files = set()
    folders = demo_export.DATA_FOLDERS | {parent.as_posix() for name in viewers for parent in Path(name).parents}
    for directory, subfolders, names in os.walk(folder):
        for name in subfolders + names:
            path = Path(directory, name)
            relative = path.relative_to(folder).as_posix()
            mode = os.lstat(path).st_mode
            if stat.S_ISLNK(mode):
                refuse(f"{relative} is a link; a site holds regular files only.")
            if stat.S_ISDIR(mode):
                if relative not in folders:
                    refuse(f"{relative}/ is an unexpected name in a site.")
            elif not stat.S_ISREG(mode):
                refuse(f"{relative} is not a regular file.")
            elif relative in viewers:
                continue
            elif not demo_export.data_name(relative):
                refuse(f"{relative} is an unexpected name in a site.")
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


def check_data(folder, viewers):
    """Check the data of an exported site (`viewers`: the names of its other files) against what the export writes. Checked: only regular files
    under data names; the settings (static, no feed or grid address) and the catalog's exact fields; every tile a valid tile name
    whose z, x and y are the numbers in its file name and a base tile's, on the pyramid's grid; every region's file the name of the listed
    non-ring tile at its own z, x and y; the title, region names and ratings free of control, format and separator characters; api/regions.json equal
    to the catalog's regions; the tiles held are exactly the catalog's and its ocean image; the 3D files held are exactly what the tileset (under
    the export's field rules) names; the build record's shape and that it was not exported from modified code; and the credits list, which must be
    the checked list as the export writes it, present exactly when the settings say so. Returns its files and the credits entries (None without
    credits). Raises ExportError."""
    folder = Path(folder)
    files = data_files(folder, viewers)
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
    if (build["exportModified"] or build["exportCommit"] is None):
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


def check_site(folder):
    """The names of an exported site's files, after every check in the module's description. Raises ExportError."""
    folder = Path(folder)
    if folder.is_symlink() or not folder.is_dir():
        refuse(f"{folder} is not a folder.")
    pages = sizes = None
    if os.path.lexists(folder / "pages.json"):
        raw = read_json(folder, "pages.json")[0]
        try:
            pages = parse_pages(raw)
            if pages_json(pages) != raw:
                refuse("pages.json is not the pages as the export writes them.")
            sizes = check_pictures(pages, lambda name: read_file(folder, "pictures/" + name))
        except (PagesError, OSError) as error:
            refuse(f"pages.json: {error}")
    files, credits = check_data(folder, set(demo_export.viewer_plan(None, pages, sizes)) | {"credits.html"})
    if {name for name in files if name.startswith("pictures/")} != {"pictures/" + name for name in (picture_files(pages) if pages else ())}:
        refuse("The site's pictures are not the ones its pages show.")
    plan = demo_export.viewer_plan(credits, pages, sizes, read_json(folder, "build.json")[1]["repository"])
    demo_export.verify_tree(folder, files | set(plan))
    for name, item in plan.items():
        if not isinstance(item, bytes):
            with demo.open_public(demo.WEB, item[1]) as stream:
                item = stream.read()
        if (folder / name).read_bytes() != item:
            refuse(f"{name} is not this checkout's. Export again from this commit, or publish from the commit that exported it.")
    return files | set(plan)


def content_addressed(name):
    """True for a 3D file whose name changes with its bytes, so it can be cached for good and uploaded before anything names it."""
    match = name.startswith("3d/") and demo.TILES3D.fullmatch(name[3:])
    return bool(match) and not match["index"]


def group(name):
    """When a file is uploaded: 0 the content-addressed 3D files, 2 what names other files or is a page, 1 the rest."""
    if content_addressed(name):
        return 0
    return 2 if name.endswith(".html") or name in demo_export.DATA_FILES or name == "3d/tileset.json" else 1


def headers_of(name):
    """The headers a file is stored with, and so served with. Everything but a content-addressed file is asked for again at each visit."""
    kind = TYPES.get(Path(name).suffix.lower())
    if kind is None:
        refuse(f"{name}: no content type is known for this file.")
    return {"content-type": kind, "cache-control": demo.CACHE_IMMUTABLE if content_addressed(name) else demo.CACHE_REVALIDATE}


def digests(path):
    """(bytes, MD5, SHA-256) of a file: R2's ETag of a file sent in one piece is its MD5, and the request is signed over the SHA-256."""
    md5, sha256, size = hashlib.md5(usedforsecurity=False), hashlib.sha256(), 0
    with open(path, "rb") as stream:
        while chunk := stream.read(CHUNK):
            md5.update(chunk)
            sha256.update(chunk)
            size += len(chunk)
    return size, md5.hexdigest(), sha256.hexdigest()


def authorization(method, path, query, headers, payload, key, secret, region):
    """The Authorization header of AWS Signature Version 4, which R2's S3 interface takes. `path` is already percent-encoded, `query` is a dict,
    `headers` (lower-case names; host and x-amz-date among them) are all signed, and `payload` is the body's SHA-256 in hex."""
    moment = headers["x-amz-date"]
    scope = f"{moment[:8]}/{region}/s3/aws4_request"
    names = ";".join(sorted(headers))
    request = "\n".join([method, path, query_string(query), *(f"{name}:{headers[name].strip()}" for name in sorted(headers)), "", names, payload])
    text = "\n".join(["AWS4-HMAC-SHA256", moment, scope, hashlib.sha256(request.encode()).hexdigest()])
    signing = ("AWS4" + secret).encode()
    for part in scope.split("/"):
        signing = hmac.new(signing, part.encode(), hashlib.sha256).digest()
    signature = hmac.new(signing, text.encode(), hashlib.sha256).hexdigest()
    return f"AWS4-HMAC-SHA256 Credential={key}/{scope},SignedHeaders={names},Signature={signature}"


def query_string(query):
    return "&".join(f"{quote(name, safe='-_.~')}={quote(str(value), safe='-_.~')}" for name, value in sorted(query.items()))


class NoRedirects(urllib.request.HTTPRedirectHandler):
    """Neither a signed request nor the check of the live site follows a redirect."""

    def redirect_request(self, *_):
        return None


OPENER = urllib.request.build_opener(NoRedirects)


def attempt(ask, label):
    """ask() with up to ATTEMPTS tries: a lost connection, 429 and a server's 5xx are tried again after a pause; anything else is refused at once."""
    for tries in range(1, ATTEMPTS + 1):
        try:
            return ask()
        except urllib.error.HTTPError as error:
            with error:
                code = re.search(rb"<Code>([A-Za-z]{1,60})</Code>", error.read(4096))
            reason = f"answered {error.code}" + (f" ({code[1].decode()})" if code else "")
            if error.code != 429 and error.code < 500:
                refuse(f"{label}: the server {reason}.")
        except (OSError, http.client.HTTPException) as error:  # URLError and a connection lost half-way among them
            reason = f"could not be reached ({getattr(error, 'reason', None) or error.__class__.__name__})"
        if tries < ATTEMPTS:
            time.sleep(2 ** (tries - 1))
    refuse(f"{label}: the server {reason}, {ATTEMPTS} times.")


class Bucket:
    """One R2 bucket through its S3 interface: list, put and delete."""

    def __init__(self, endpoint, name, key, secret, region="auto"):
        self.endpoint, self.name, self.key, self.secret, self.region = endpoint.rstrip("/"), name, key, secret, region

    def request(self, method, name="", query=None, headers=None, body=None, length=0, payload=hashlib.sha256(b"").hexdigest()):
        path = quote(f"/{self.name}" + (f"/{name}" if name else ""), safe="/-_.~")
        signed = {**(headers or {}), "host": urlsplit(self.endpoint).netloc, "x-amz-content-sha256": payload,
                  "x-amz-date": datetime.datetime.now(datetime.timezone.utc).strftime("%Y%m%dT%H%M%SZ")}
        sent = {**signed, "authorization": authorization(method, path, query or {}, signed, payload, self.key, self.secret, self.region), "user-agent": AGENT}
        if body is not None:
            sent["content-length"] = str(length)
        url = self.endpoint + path + (f"?{query_string(query)}" if query else "")
        return OPENER.open(urllib.request.Request(url, data=body, headers=sent, method=method), timeout=300)

    def files(self):
        """{name: (bytes, ETag)} of everything in the bucket."""
        found, token = {}, None
        while True:
            query = {"list-type": 2, **({"continuation-token": token} if token else {})}
            def ask():
                with self.request("GET", query=query) as response:
                    return response.read()
            page = ElementTree.fromstring(attempt(ask, "Listing the bucket"))
            space = page.tag[:page.tag.index("}") + 1] if page.tag.startswith("{") else ""
            for item in page.iter(space + "Contents"):
                found[item.findtext(space + "Key")] = (int(item.findtext(space + "Size")), item.findtext(space + "ETag", "").strip('"'))
            token = page.findtext(space + "NextContinuationToken") if page.findtext(space + "IsTruncated") == "true" else None
            if not token:
                return found

    def put(self, name, path, size, md5, sha256):
        def ask():
            with open(path, "rb") as stream, self.request("PUT", name, headers=headers_of(name), body=stream, length=size, payload=sha256) as response:
                return (response.headers.get("ETag") or "").strip('"')
        if attempt(ask, name) != md5:
            refuse(f"{name}: the bucket stored other bytes than were sent.")

    def delete(self, name):
        def ask():
            with self.request("DELETE", name):
                pass
        attempt(ask, name)


def every(work, items):
    """work(item) for all items, WORKERS at a time. The first failure is raised, and items not yet begun are then not begun."""
    failed = threading.Event()
    def one(item):
        if failed.is_set():
            return
        try:
            work(item)
        except BaseException:
            failed.set()
            raise
    with ThreadPoolExecutor(WORKERS) as pool:
        for future in [pool.submit(one, item) for item in items]:
            future.result()


def check_live(url, folder, local):
    """Ask for the front page and every file at the public address: text must be the site's bytes, anything else has the right type and length."""
    def one(item):
        address, name = item
        text = not name.endswith((".glb", ".png", ".jpg", ".jpeg", ".wasm"))
        def ask():
            request = urllib.request.Request(url + quote(address), headers={"User-Agent": AGENT}, method="GET" if text else "HEAD")
            with OPENER.open(request, timeout=60) as response:
                return response.headers, response.read()
        headers, body = attempt(ask, f"{url}{address}")
        if text and body != (folder / name).read_bytes() or not text and headers.get("Content-Length") != str(local[name][0]):
            refuse(f"{url}{address} is not the file that was published (a cache or a Cloudflare feature that rewrites pages may be in between).")
        if headers.get("Content-Type", "").split(";")[0] != headers_of(name)["content-type"].split(";")[0]:
            refuse(f"{url}{address} is served as {headers.get('Content-Type')!r}.")
    every(one, [("", "index.html"), *((name, name) for name in sorted(local))])


def publish(folder, bucket, url, dry_run=False, prune=False, force=False, log=print):
    """Check the site in `folder`, make `bucket` hold it, and check it at `url`. Returns the names uploaded and deleted (with `dry_run`, those that
    would be)."""
    folder = Path(folder)
    names = sorted(check_site(folder))
    for name in names:
        headers_of(name)  # a file of unknown type is refused before anything is sent
    with ThreadPoolExecutor(WORKERS) as pool:
        local = dict(zip(names, pool.map(lambda name: digests(folder / name), names)))
    held = bucket.files()
    changed = [name for name in names if force or held.get(name) != local[name][:2]]
    gone = sorted(set(held) - set(names))
    superseded = [name for name in gone if demo_export.data_name(name)]
    log(f"The site: {len(names)} files, {sum(item[0] for item in local.values()):,} bytes. To upload: {len(changed)} files, "
        f"{sum(local[name][0] for name in changed):,} bytes. Superseded in the bucket: {len(superseded)} files, {sum(held[name][0] for name in superseded):,} bytes.")
    if unknown := [name for name in gone if name not in superseded]:
        log(f"In the bucket, not a site's data, and left alone: {', '.join(unknown[:5])}" + (f" and {len(unknown) - 5} more" if len(unknown) > 5 else ""))
    if dry_run:
        log("Dry run: nothing was changed.")
        return changed, superseded if prune else []
    for step, label in enumerate(("3D files", "tiles, scripts and libraries", "indexes and pages")):
        batch = [name for name in changed if group(name) == step]
        if batch:
            log(f"Uploading {len(batch)} files: {label}...")
            every(lambda name: bucket.put(name, folder / name, *local[name]), batch)
    log(f"Checking {url}...")
    check_live(url, folder, local)
    if prune:
        every(bucket.delete, superseded)
        log(f"Deleted {len(superseded)} superseded files.")
    elif superseded:
        log("Superseded files stay for visitors who still have the old page open; --prune deletes them.")
    log(f"Published: {url}")
    return changed, superseded if prune else []


def public_url(value):
    """The site's address: https, a host, and its root (the front page's rewrite rule is for the root)."""
    parts = urlsplit(value)
    if parts.scheme != "https" or not parts.hostname or parts.username or parts.password or parts.path not in ("", "/") or parts.query or parts.fragment:
        refuse("--url must be https://HOST/ with no path.")
    return f"https://{parts.netloc}/"


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("site", type=Path, help="The folder demo.py --export wrote")
    parser.add_argument("--bucket", default=DEFAULT_BUCKET, help=f"The R2 bucket, used for nothing else (default {DEFAULT_BUCKET})")
    parser.add_argument("--url", default=DEFAULT_URL, help=f"The public address the bucket's custom domain serves (default {DEFAULT_URL})")
    parser.add_argument("--dry-run", action="store_true", help="Check the site and say what would change; write nothing")
    parser.add_argument("--prune", action="store_true", help="After the live check, delete tiles and 3D files the site no longer has")
    parser.add_argument("--force", action="store_true", help="Upload every file, also unchanged ones (after a change of the headers they are stored with)")
    args = parser.parse_args()
    try:
        url = public_url(args.url)
        account, key, secret = (os.environ.get(name, "") for name in ("R2_ACCOUNT_ID", "R2_ACCESS_KEY_ID", "R2_SECRET_ACCESS_KEY"))
        if not ACCOUNT.fullmatch(account) or not key or not secret:
            refuse("Set R2_ACCOUNT_ID (32 hex digits), R2_ACCESS_KEY_ID and R2_SECRET_ACCESS_KEY in the environment.")
        if not BUCKET.fullmatch(args.bucket):
            refuse("--bucket is not a bucket name.")
        publish(args.site, Bucket(f"https://{account}.r2.cloudflarestorage.com", args.bucket, key, secret), url, args.dry_run, args.prune, args.force,
                lambda message: print(message, flush=True))
    except (OSError, ValueError, ElementTree.ParseError) as error:
        sys.exit(f"Not published: {error}")


if __name__ == "__main__":
    main()
