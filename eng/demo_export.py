"""Static export of the map demo (ADR 0089): `python3 eng/demo.py --export DIR --maps MAPS ...` writes the three viewers and one map folder's
public output to an empty directory that any static host can serve, at its root or under a subpath.

What is written, and nothing else:

- the viewers' pages (map.html, classic.html, 3d.html; index.html is the 2D map again, unless --pages gives the site a front page), each with the launcher's Content-Security-Policy as a <meta http-equiv> tag and the static-site
  marker, and the scripts, styles and vendored libraries of the launcher's static list (less the live-activity modules), each library with its
  licence and notice beside it;
- api/demo.json (`static: true`), api/map.json and api/regions.json, built by the launcher's own catalog code (ocean-ring tiles are imagery, the
  hidden manifest is read and never copied, by_uuid is read and never copied) and projected to public fields: rendered regions' positions, file
  names, names and ratings; never user counts, online state, unrendered regions, identifiers, configuration or warnings;
- tiles/: the catalog's tile files and the ocean image;
- 3d/: tileset.json and exactly the files it (and the look file it names) references, so superseded content-addressed files stay behind; the
  index and the look file are published byte for byte, so each must hold only the fields and values the renderer writes;
- build.json: the render's date, the commit that rendered it, the commit that exported it;
- with `--credits FILE`: credits.json (the file as checked) and credits.html;
- with `--pages FOLDER` (demo_pages.py, ADR 0104): the publisher's front page as index.html and its update pages, pages.css and pages.js, pages.json (the text
  as checked) and pictures/, exactly the pictures the pages show.

eng/demo_publish.py puts the folder on the public host (ADR 0103). The export refuses to run from a checkout whose own source
(the launcher, the export, the viewers, the vendored notices) has uncommitted changes, because build.json names the export's commit;
`--allow-modified` is for local tests, and the site it writes is refused by eng/demo_publish.py.

The map folder is read through the launcher's no-follow opener and never written. The tree is built in a hidden sibling folder, checked, and
renamed into place, so a refused or failed export leaves the output directory as it was.
"""

import datetime
import errno
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile

import demo
from demo_credits import credits_html, credits_json
from demo_pages import PICTURE, check_pictures, pages_json, pages_plan

# The modules only a live feed loads (app.js imports them dynamically when /api/demo names one). A snapshot has no feed, so they are not published.
LIVE_ONLY = frozenset({"live-overlay.js", "live-subscriber.js", "live-wire.js", "demo-sprites.js", "server-sprites.js"})
PAGES = {"map.html": ("index.html", False), "classic.html": ("index.html", False), "3d.html": ("view3d.html", True)}
# Each library's notice beside its files (the licence is in the launcher's static list already).
NOTICES = {"vendor/three/NOTICE.md": "third-party/ThreeJS/NOTICE.md",
           "vendor/3d-tiles-renderer/NOTICE.md": "third-party/3DTilesRendererJS/NOTICE.md",
           "vendor/basis/NOTICE.md": "third-party/BasisUniversal/NOTICE.md",
           "vendor/leaflet/provenance.json": "eng/map-demo/vendor/leaflet/provenance.json"}
STATIC_MARKER = b'  <meta name="anaximander-static-site" content="1">\n'
CHARSET = b'<meta charset="utf-8">\n'
FOOTER = b'<p id="site-footer" class="site-footer" hidden></p>'
# With a credits list the footer links it in the page itself, so the attribution CC BY asks for is there without JavaScript; site.js fills in the rest.
CREDITED_FOOTER = b'<p id="site-footer" class="site-footer"><a href="credits.html">Credits</a></p>'
UUID = re.compile(rb"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")
COMMIT = re.compile(r"[0-9a-f]{7,40}\Z")
DATE = re.compile(r"[0-9]{4}-[0-9]{2}-[0-9]{2}\Z")
DEFAULT_REPOSITORY = "https://github.com/kf6kjg/Anaximander2"
MAX_INDEX_BYTES = 64 * 1024 * 1024
# What a published file may contain from the credits list: the publisher's own text, so it is exempt from the identifier scan.
CREDITS_FILES = frozenset({"credits.json", "credits.html"})
# A bare 128-bit identifier (a UUID without hyphens, either case), bounded so longer hex (hashes, the plant colour tables) is not one.
HEX32 = re.compile(rb"(?<![0-9a-fA-F])[0-9a-fA-F]{32}(?![0-9a-fA-F])")
# The pages' description, as published: the local one says "local".
DESCRIPTION = re.compile(rb'<meta name="description" content="[^"<>]*">')
PUBLIC_DESCRIPTION = {False: b'<meta name="description" content="A read-only snapshot of a grid map rendered by Anaximander.">',
                      True: b'<meta name="description" content="A read-only 3D snapshot of a grid rendered by Anaximander: terrain, water, structures and plants.">'}

# The fields the renderer writes in the tileset index (Source/Anaximander/Tiles3D/Tileset.cs) and the look file
# (Source/Anaximander/Environment/AerialLookFile.cs). Both are published byte for byte, so a field the renderer does not write (an operator's
# note, a path, an identifier added by hand or by another tool) refuses the export rather than being published. Strings are the riskiest values,
# so each string field has the shape the renderer gives it; the file-name fields (NAME_KEYS) are checked as names the viewer serves (TILES3D).
TILESET_KEYS = frozenset({"anaximander", "asset", "boundingVolume", "box", "children", "content", "contents", "environment", "extras", "generator",
                          "geometricError", "height", "kind", "ocean", "refine", "root", "source", "staleStructure", "structureError",
                          "structureFailures", "tilesetVersion", "transform", "uri", "version", "waterNormal"})
NAME_KEYS = frozenset({"uri", "environment", "waterNormal"})
TILESET_STRINGS = {"version": re.compile(r"1\.[01]\Z"), "tilesetVersion": re.compile(r"[a-z0-9.\-]{1,64}\Z"), "generator": re.compile(r"Anaximander2\Z"),
                   "refine": re.compile(r"(?:ADD|REPLACE)\Z"), "kind": re.compile(r"[a-z]{1,16}\Z"), "source": re.compile(r"[0-9a-z.\-]{1,200}\Z")}
LOOK_KEYS = frozenset({"format", "version", "void", "sky", "looks", "ext", "scatter", "reach", "light", "tone", "hdr", "water", "fog", "thick",
                       "reflect", "lean", "sun", "glint", "regions", "x", "y", "floor", "cells"})
LOOK_STRINGS = {"format": re.compile(r"anaximander-aerial\Z")}
# The data part of a snapshot: these names and nothing else.
DATA_FILES = frozenset({"api/demo.json", "api/map.json", "api/regions.json", "build.json", "credits.json", "pages.json"})
DATA_FOLDERS = frozenset({"api", "tiles", "3d", "pictures"})
PAGE_FILES = ("pages.css", "pages.js")  # published only with a publisher's own pages (ADR 0104)
TILE_FILE = re.compile(r"[A-Za-z0-9][A-Za-z0-9_.\-]{0,200}\.(?:png|jpe?g)\Z", re.IGNORECASE | re.ASCII)
# The export's own source: build.json names its commit, so it must be the committed state (untracked files included; ignored ones, the vendored
# libraries, are checked against their recorded hashes instead).
WATCHED = ("eng/demo.py", "eng/demo_export.py", "eng/demo_credits.py", "eng/demo_pages.py", "eng/demo_regions.py", "eng/demo_publish.py", "eng/map-demo", "third-party")


class ExportError(ValueError):
    """The export was refused; nothing was written to the output directory."""


def static_page(page, is_3d, credited):
    """A viewer page as published: the launcher's policy as a <meta> tag (no `frame-ancestors`, which a browser ignores there), and the marker
    that tells the scripts they are files of a static snapshot. Both go straight after the charset, before any stylesheet or script. `credited`:
    the footer links credits.html."""
    policy = demo.page_policy(is_3d, meta=True, page=page)
    if any(c in policy for c in '"<>&') or page.count(CHARSET) != 1 or page.count(FOOTER) != 1 or len(DESCRIPTION.findall(page)) != 1:
        raise ExportError("A viewer page does not have the shape the export expects.")
    tags = f'  <meta http-equiv="Content-Security-Policy" content="{policy}">\n'.encode() + STATIC_MARKER
    page = page.replace(CHARSET, CHARSET + tags, 1)
    page = DESCRIPTION.sub(PUBLIC_DESCRIPTION[is_3d], page, count=1)
    return page.replace(FOOTER, CREDITED_FOOTER, 1) if credited else page


def static_catalog(catalog, title):
    """The catalog as published: explicit public fields only. The launcher's tiles share their dicts with its regions (which carry user counts and
    online state), so the tiles are rebuilt too. Only rendered regions are listed: the launcher also lists a region the database knows but the
    render does not have, and on a snapshot that would publish who was online when it was exported."""
    tiles = [dict(z=t["z"], x=t["x"], y=t["y"], file=t["file"], **({"ring": True} if t.get("ring") else {})) for t in catalog["tiles"]]
    regions = []
    for region in catalog["regions"]:
        if not region.get("file"):
            continue
        name, rating = region.get("name"), region.get("rating")
        regions.append(dict(z=1, x=region["x"], y=region["y"], file=region["file"],
                            name=name if isinstance(name, str) and name else None,
                            rating=rating if isinstance(rating, str) and rating else None))
    return dict(sample=False, static=True, title=title, tiles=tiles, regions=regions, ocean=catalog["ocean"],
                ringTiles=catalog["ringTiles"], metadataWarning=None, ringWarning=None)


def json_bytes(value):
    return (json.dumps(value, separators=(",", ":"), ensure_ascii=True) + "\n").encode()


FILE_LIKE = re.compile(r"\.(?:glb|gltf|json|png|jpe?g|webp|ktx2|bin|b3dm|pnts|i3dm|cmpt|subtree)\Z", re.IGNORECASE)


def references(document):
    """The files a tileset or look file names: every `uri` (whatever it ends in), and every other string that is or looks like a file name (the
    look file and water normal map of `root.extras.anaximander` among them). Each must then be one of the names the launcher serves (TILES3D)
    to be exported; anything else refuses the export rather than publish an index that names a file it does not carry."""
    found = []
    def walk(node, key=None):
        if isinstance(node, dict):
            for name, value in node.items():
                walk(value, name)
        elif isinstance(node, list):
            for value in node:
                walk(value, key)
        elif key in ("uri", "url"):
            found.append(node if isinstance(node, str) else repr(node))
        elif isinstance(node, str) and (demo.TILES3D.fullmatch(node) or FILE_LIKE.search(node)):
            found.append(node)
    walk(document)
    return found


def check_json(document, name, keys, strings, names=frozenset()):
    """Refuse a published-as-is JSON file holding a field the renderer does not write, or a string value outside the shape the renderer gives that
    field. `names`: the fields whose strings are file names, checked by the caller."""
    def walk(node, key):
        if isinstance(node, dict):
            for field, value in node.items():
                if field not in keys:
                    raise ExportError(f"3d/{name} has a field the renderer does not write ({field[:40]!r}); not exported.")
                walk(value, field)
        elif isinstance(node, list):
            for value in node:
                walk(value, key)
        elif isinstance(node, str) and key not in names and not (key in strings and strings[key].fullmatch(node)):
            raise ExportError(f"3d/{name} has a value the renderer does not write in {key!r}; not exported.")
    walk(document, None)


def opened(open_, label):
    """open_() with a clear refusal for a link: the map folder is read without following links, and the operating system's own message for that
    ("Not a directory", "Too many levels of symbolic links") does not say so. A missing file stays FileNotFoundError for the caller."""
    try:
        return open_()
    except FileNotFoundError:
        raise
    except OSError as error:
        if error.errno in (errno.ELOOP, errno.ENOTDIR, errno.EMLINK):
            raise ExportError(f"{label} is a link, or inside a linked folder, in the map folder; the export never follows links.") from None
        raise ExportError(f"{label} could not be read: {error.strerror or error}.") from None


def read_index(source, name):
    with opened(lambda: source.tiles3d(name), f"3d/{name}") as stream:
        raw = stream.read(MAX_INDEX_BYTES + 1)
    if len(raw) > MAX_INDEX_BYTES:
        raise ExportError(f"3d/{name} is too large.")
    try:
        return raw, json.loads(raw)
    except ValueError:
        raise ExportError(f"3d/{name} is not JSON.") from None


def plan_3d(source):
    """{relative path: bytes or ('3d', name)} for the tileset and exactly what it references; empty when the map folder has no tileset."""
    try:
        raw, index = read_index(source, "tileset.json")
    except FileNotFoundError:
        return {}
    check_json(index, "tileset.json", TILESET_KEYS, TILESET_STRINGS, NAME_KEYS)
    plan = {"3d/tileset.json": raw}
    pending = [(name, "tileset.json") for name in references(index)]
    while pending:
        name, named_by = pending.pop()
        match = demo.TILES3D.fullmatch(name)
        if not match or match["index"]:  # the index naming itself (or another index) is refused too
            raise ExportError(f"3d/{named_by} names {name!r}, which is not a file the viewer serves.")
        if f"3d/{name}" in plan:
            continue
        try:
            if match["looks"]:
                look_raw, look = read_index(source, name)
                check_json(look, name, LOOK_KEYS, LOOK_STRINGS)
                plan[f"3d/{name}"] = look_raw
                pending.extend((found, name) for found in references(look))
            else:
                with opened(lambda: source.tiles3d(name), f"3d/{name}"):
                    pass  # it exists and is a regular file; copied later
                plan[f"3d/{name}"] = ("3d", name)
        except FileNotFoundError:
            raise ExportError(f"3d/{named_by} names {name}, which is missing from the map folder.") from None
    return plan


def check_engine():
    """The vendored libraries must be exactly the recorded builds: the snapshot publishes them."""
    import importlib.util
    spec = importlib.util.spec_from_file_location("vendor_three", demo.ROOT / "eng/vendor-three.py")
    vendor = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(vendor)
    for package in vendor.PACKAGES:
        if not vendor.folder_matches(package, vendor.recorded(package)):
            raise ExportError(f"{package['target']} is missing or not the recorded build. Run python3 eng/vendor-three.py first.")
    # The texture transcoder (ADR 0096): every file of it the snapshot publishes, against the tracked hash or the tracked licence.
    notices = demo.ROOT / "third-party/BasisUniversal"
    hashes = {entry["file"]: entry["sha256"] for entry in json.loads((notices / "vendored-files.json").read_text())["files"]}
    for name in sorted(demo.STATIC):
        if name.startswith("vendor/basis/"):
            path, file = demo.WEB / name, name.rsplit("/", 1)[1]
            if not path.is_file() or vendor.sha256(path.read_bytes()) != (hashes.get(file) or vendor.sha256((notices / file).read_bytes())):
                raise ExportError(f"{name} is missing or not the recorded build. Run python3 eng/vendor-basis.py first.")
    record = json.loads((demo.WEB / "vendor/leaflet/provenance.json").read_text())
    for entry in record["files"]:
        if vendor.sha256((demo.WEB / "vendor/leaflet" / entry["file"]).read_bytes()) != entry["sha256"]:
            raise ExportError(f"vendor/leaflet/{entry['file']} does not match its recorded hash.")


def git(*args):
    try:
        return subprocess.run(["git", "-C", str(demo.ROOT), *args], capture_output=True, text=True, check=True, timeout=30).stdout.strip()
    except (OSError, subprocess.SubprocessError):
        return None


def owns_checkout():
    """True when `demo.ROOT` is itself the top of a git work tree. A folder with no .git of its own (a `git archive` snapshot) that sits inside
    another repository would otherwise be given that repository's commit: `git -C folder rev-parse HEAD` looks upward."""
    try:
        top = subprocess.run(["git", "-C", str(demo.ROOT), "rev-parse", "--show-toplevel"], capture_output=True, text=True, check=True,
                             timeout=30).stdout.strip()
    except (OSError, subprocess.SubprocessError):
        return False
    return bool(top) and Path(top).resolve() == Path(demo.ROOT).resolve()


def build_record(render_commit, rendered, repository, allow_modified=False):
    """build.json. The export's commit is recorded only from a checkout whose export source is committed; otherwise the export is refused, unless
    `allow_modified` (a local test), and then the record says so and the publishing step refuses it."""
    head = git("rev-parse", "HEAD") if owns_checkout() else None  # a folder inside someone else's repository has no commit of its own
    changes = git("status", "--porcelain", "--", *WATCHED)
    committed = bool(head and COMMIT.fullmatch(head)) and changes == ""
    if not committed and not allow_modified:
        raise ExportError("The export's own source (" + ", ".join(WATCHED) + ") has uncommitted changes, or its commit cannot be read; build.json "
                          "would name a commit that did not write the snapshot. Commit first (--allow-modified is for local tests, never for publication).")
    return {"format": 1, "rendered": rendered, "renderCommit": render_commit,
            "exportCommit": head if head and COMMIT.fullmatch(head) else None, "exportModified": not committed,
            "repository": repository}


def render_date(source, catalog):
    """The render's date (the exporting machine's local date) when none is given: the newest modification time of the tileset index and the tiles."""
    newest = 0
    names = [tile["file"] for tile in catalog["tiles"]] + ["3d/tileset.json"]
    for name in names:
        try:
            newest = max(newest, os.lstat(Path(source.root) / name).st_mtime)
        except OSError:
            pass
    if not newest:
        raise ExportError("The render's date could not be read; give --rendered YYYY-MM-DD.")
    return datetime.date.fromtimestamp(newest).isoformat()


def data_name(relative):
    """A name the data part of a snapshot may hold."""
    if relative in DATA_FILES:
        return True
    folder, _, name = relative.partition("/")
    return "/" not in name and bool(folder == "tiles" and TILE_FILE.fullmatch(name) or folder == "3d" and demo.TILES3D.fullmatch(name)
                                    or folder == "pictures" and PICTURE.fullmatch(name))


def verify_tree(folder, expected):
    """The written tree is exactly the expected one: no extra file, no link, no hidden name, no by_uuid, and no identifier (a UUID, or in the JSON and
    HTML files a bare 32-digit hex one) in anything that came from the map folder, the database or the build record. Raises ExportError."""
    found = set()
    for path in sorted(Path(folder).rglob("*")):
        relative = path.relative_to(folder).as_posix()
        if path.is_symlink():
            raise ExportError(f"Export check: {relative} is a link.")
        if any(part.startswith(".") or part == demo.LOOKUP_FOLDER for part in relative.split("/")):
            raise ExportError(f"Export check: {relative} must not be published.")
        if path.is_file():
            found.add(relative)
    if found != set(expected):
        raise ExportError(f"Export check: unexpected or missing files: {sorted(found ^ set(expected))[:5]}")
    for relative in sorted(found):
        if relative.startswith("vendor/") or relative in CREDITS_FILES or relative.endswith((".js", ".css")):
            continue
        data = (Path(folder) / relative).read_bytes()
        if UUID.search(data) or relative.endswith((".json", ".html")) and HEX32.search(data):
            raise ExportError(f"Export check: {relative} holds an identifier (UUID).")


def check_out(out, forbidden=None):
    """The output directory: absent or empty, in an existing folder, and (for an export) outside the map folder. Returns its absolute path."""
    out = Path(out).absolute()
    if out.is_symlink() or (out.exists() and (not out.is_dir() or any(out.iterdir()))):
        raise ExportError(f"{out} must not exist yet or be an empty directory.")
    if not out.parent.is_dir():
        raise ExportError(f"{out.parent} does not exist.")
    resolved = out.parent.resolve() / out.name
    if forbidden is not None and (resolved == forbidden or forbidden in resolved.parents or resolved in forbidden.parents):
        raise ExportError("The output directory must be outside the map folder (the export never writes to it).")
    return out


def viewer_plan(credits, pages=None, sizes=None, repository=DEFAULT_REPOSITORY):
    """The viewer part of a snapshot, from this checkout: the pages, scripts, styles, vendored libraries and notices, and the credits page. With a
    publisher's checked `pages` and their pictures' `sizes` (demo_pages.py), also those pages, the front one as index.html; without, index.html is the
    2D map, as map.html is."""
    check_engine()
    plan = {}
    for name in sorted(demo.STATIC - LIVE_ONLY - {"index.html", "view3d.html"}):
        plan[name] = ("web", name)
    for name, (page, is_3d) in PAGES.items():
        with demo.open_public(demo.WEB, page) as stream:
            plan[name] = static_page(stream.read(), is_3d, credits is not None)
    if pages is None:
        plan["index.html"] = plan["map.html"]
    else:
        plan.update({name: ("web", name) for name in PAGE_FILES})
        plan.update(pages_plan(pages, sizes, repository, credits is not None))
    for name, notice in NOTICES.items():
        plan[name] = (demo.ROOT / notice).read_bytes()
    if credits is not None:
        plan["credits.html"] = credits_html(credits, static_site=True)
    return plan


def data_plan(source, *, render_commit, rendered, title, repository, credits, allow_modified):
    """The data part of a snapshot, from one map folder (and the database's names, when given)."""
    catalog = source.catalog()
    if catalog.get("ringWarning"):
        raise ExportError(catalog["ringWarning"] + " Not exported.")
    if catalog.get("metadataWarning"):
        raise ExportError(catalog["metadataWarning"] + " Not exported. Without --config the export uses the region details saved with the render "
                          "(regions.json), or none.")
    published = static_catalog(catalog, title)
    plan = {}
    for tile in published["tiles"]:
        plan[f"tiles/{tile['file']}"] = ("tiles", tile["file"])
    if published["ocean"]:
        plan[f"tiles/{published['ocean']}"] = ("tiles", published["ocean"])
    plan.update(plan_3d(source))
    plan["api/map.json"] = json_bytes(published)
    plan["api/regions.json"] = json_bytes({"regions": published["regions"], "metadataWarning": None})
    plan["api/demo.json"] = json_bytes({"gridAuthority": None, "live": None, "static": True, "credits": credits is not None})
    plan["build.json"] = json_bytes(build_record(render_commit, rendered or render_date(source, catalog), repository, allow_modified))
    if credits is not None:
        plan["credits.json"] = credits_json(credits)
    unexpected = sorted(name for name in plan if not data_name(name))
    if unexpected:
        raise ExportError(f"{unexpected[0]} is not a name a published snapshot may hold (tile names are letters, digits, '.', '_' and '-').")
    return plan


def write_tree(out, plan, openers, log=print):
    """Write `plan` ({relative path: bytes or (kind, name)}, each kind opened by `openers`) to the checked, absent-or-empty `out`: built in a
    hidden sibling folder, checked by verify_tree, then renamed over `out`, so a refusal or a failure (the rename's included) leaves `out` as it
    was. Returns {files, bytes}."""
    staging = Path(tempfile.mkdtemp(prefix=".anax-export-", dir=out.parent))
    try:
        total = 0
        for relative, item in sorted(plan.items()):
            target = staging / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            with open(target, "xb") as output:
                if isinstance(item, bytes):
                    output.write(item)
                else:
                    kind, name = item
                    with opened(lambda: openers[kind](name), relative) as stream:
                        shutil.copyfileobj(stream, output, 1024 * 1024)
            total += target.stat().st_size
        verify_tree(staging, plan)
        for path in [staging, *staging.rglob("*")]:
            path.chmod(0o755 if path.is_dir() else 0o644)
        # rename(2) replaces an empty directory in one step, so `out` is never missing: on a failure it is still there, as it was.
        os.rename(staging, out)
    except BaseException:
        shutil.rmtree(staging, ignore_errors=True)
        raise
    log(f"Wrote {len(plan)} files, {total:,} bytes, to {out}")
    return {"files": len(plan), "bytes": total}


def export_site(out, source, *, render_commit, rendered=None, title="Grid snapshot", repository=DEFAULT_REPOSITORY, credits=None,
                pages=None, pictures=None, allow_modified=False, log=print):
    """Write the static site to `out` (absent, or an empty directory), with the publisher's `pages` and `pictures` (load_pages) if given. Returns {files, bytes}. Raises
    ExportError (nothing written) or OSError."""
    if source.root is None:
        raise ExportError("The export needs a map folder (--maps), not the built-in sample.")
    if not COMMIT.fullmatch(render_commit or ""):
        raise ExportError("--render-commit must be the hex commit (7 to 40 lower-case digits) that rendered the map folder.")
    if rendered is not None and not DATE.fullmatch(rendered):
        raise ExportError("--rendered must be a date, YYYY-MM-DD.")
    if not repository.startswith("https://") or any(c.isspace() or c in '"<>' for c in repository):
        raise ExportError("--repository must be an https: URL.")
    out = check_out(out, Path(source.root).resolve())
    plan = data_plan(source, render_commit=render_commit, rendered=rendered, title=title, repository=repository, credits=credits,
                     allow_modified=allow_modified)
    if pages is not None:
        plan["pages.json"] = pages_json(pages)
        plan.update({f"pictures/{name}": data for name, data in pictures.items()})
    plan.update(viewer_plan(credits, pages, check_pictures(pages, pictures.__getitem__) if pages is not None else None, repository))
    return write_tree(out, plan, {"tiles": source.image, "3d": source.tiles3d, "web": lambda name: demo.open_public(demo.WEB, name)}, log)
