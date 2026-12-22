"""The region details saved beside a render (ADR 0089, amended 2026-12-21): `python3 eng/demo.py --save-regions --maps DIR --config FILE` reads the
database once, while the grid that was rendered is still running, and writes `regions.json` into the render's folder. Names and ratings read later may
not match the render, and a snapshot can then be made with the grid down: the launcher and the export read this file when the database is not asked
or cannot be read.

The document holds only what a published page may show, and nothing about presence or the grid's wiring:

    {"format": 1, "regions": [{"x": 1000, "y": 1000, "name": "Harbor", "rating": "PG"}, ...]}

`x` and `y` are the region's grid coordinates, `name` its name and `rating` its maturity rating (each may be null when the database has none). No
identifiers, users, online state, hosts or connection data are ever written. The file is checked strictly whenever it is read: a regular file in the
map folder (not a link), a size limit, exactly this shape, one entry per position and no control, format, separator, surrogate, private-use or
unassigned character in any text (the rule the publishing step uses). A file that is not that is refused, never repaired.
"""

import json
import os
from pathlib import Path
import stat
import tempfile

from demo_credits import invisible

FORMAT = 1
FILE_NAME = "regions.json"
MAX_FILE_BYTES = 16 * 1024 * 1024
MAX_REGIONS = 100000  # the metadata helper's own limit
MAX_COORDINATE = 16777215
MAX_NAME = 256
MAX_RATING = 32
DOCUMENT_KEYS = frozenset({"format", "regions"})
REGION_KEYS = frozenset({"x", "y", "name", "rating"})


class SavedRegionsError(ValueError):
    """The saved region details are not the documented document. The message never names a path."""


def _no_duplicates(pairs):
    keys = [key for key, _ in pairs]
    if len(keys) != len(set(keys)):
        raise SavedRegionsError("an object repeats a key")
    return dict(pairs)


def _coordinate(value):
    return type(value) is int and 0 <= value <= MAX_COORDINATE


def _text(value, limit):
    """None, or non-empty text within `limit` characters with no invisible character."""
    return value is None or (isinstance(value, str) and 0 < len(value) <= limit and not any(invisible(c) for c in value))


def parse(raw):
    """The regions of a saved document's bytes: a list of {x, y, name, rating} dicts in file order. Raises SavedRegionsError."""
    if len(raw) > MAX_FILE_BYTES:
        raise SavedRegionsError("the file is too large")
    try:
        document = json.loads(raw.decode("utf-8"), object_pairs_hook=_no_duplicates)
    except SavedRegionsError:
        raise
    except (UnicodeError, ValueError, RecursionError):
        raise SavedRegionsError("the file is not UTF-8 JSON") from None
    if not isinstance(document, dict) or set(document) != DOCUMENT_KEYS:
        raise SavedRegionsError("the file does not have exactly the keys format and regions")
    if type(document["format"]) is not int or document["format"] != FORMAT:
        raise SavedRegionsError(f"the file's format is not {FORMAT}")
    regions = document["regions"]
    if not isinstance(regions, list) or len(regions) > MAX_REGIONS:
        raise SavedRegionsError("regions is not a list of at most %d entries" % MAX_REGIONS)
    seen = set()
    for number, region in enumerate(regions, 1):
        where = f"region {number}"
        if not isinstance(region, dict) or set(region) != REGION_KEYS:
            raise SavedRegionsError(f"{where} does not have exactly the keys x, y, name and rating")
        if not (_coordinate(region["x"]) and _coordinate(region["y"])):
            raise SavedRegionsError(f"{where} has a position that is not a whole number from 0 to {MAX_COORDINATE}")
        if not _text(region["name"], MAX_NAME):
            raise SavedRegionsError(f"{where} has a name that is not text, is empty or too long, or holds control, format or invisible characters")
        if not _text(region["rating"], MAX_RATING):
            raise SavedRegionsError(f"{where} has a rating that is not text, is empty or too long, or holds control, format or invisible characters")
        position = (region["x"], region["y"])
        if position in seen:
            raise SavedRegionsError(f"{where} repeats the position of an earlier region")
        seen.add(position)
    return [dict(x=region["x"], y=region["y"], name=region["name"], rating=region["rating"]) for region in regions]


def encode(regions):
    """The saved document's bytes for `regions` (dicts with x, y, name, rating; nothing else is taken from them), checked as a reader checks it.
    Raises SavedRegionsError. The same regions give the same bytes."""
    entries = [dict(x=r["x"], y=r["y"], name=r.get("name"), rating=r.get("rating")) for r in sorted(regions, key=lambda r: (r["x"], r["y"]))]
    raw = (json.dumps({"format": FORMAT, "regions": entries}, separators=(",", ":"), ensure_ascii=True) + "\n").encode()
    parse(raw)
    return raw


def read(folder):
    """The regions saved in `folder` (the map folder, which the caller has checked is not a link), or None when there is no file. The file is
    opened without following a link and must be a regular file. Raises SavedRegionsError."""
    try:
        fd = os.open(Path(folder) / FILE_NAME, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
    except FileNotFoundError:
        return None
    except OSError:
        raise SavedRegionsError("the file is a link or cannot be opened") from None
    try:
        if not stat.S_ISREG(os.fstat(fd).st_mode):
            raise SavedRegionsError("the file is not a regular file")
        with os.fdopen(fd, "rb") as stream:
            fd = -1
            return parse(stream.read(MAX_FILE_BYTES + 1))
    finally:
        if fd >= 0:
            os.close(fd)


def write(folder, regions):
    """Save `regions` as `folder`/regions.json atomically: a temporary file beside it, flushed to disk, then renamed over it. A failure at any
    point leaves an existing file as it was and no temporary file behind. Raises SavedRegionsError (nothing written) or OSError. Returns the
    number of regions saved."""
    raw = encode(regions)
    target = Path(folder) / FILE_NAME
    descriptor, temporary = tempfile.mkstemp(prefix=".regions-", suffix=".tmp", dir=folder)
    try:
        with os.fdopen(descriptor, "wb") as stream:
            stream.write(raw)
            stream.flush()
            os.fsync(stream.fileno())
        os.chmod(temporary, 0o644)
        os.replace(temporary, target)
    except BaseException:
        try:
            os.unlink(temporary)
        except OSError:
            pass
        raise
    return len(regions)
