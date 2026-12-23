#!/usr/bin/env python3
"""Fetch the pinned basis_universal WebAssembly modules (ADR 0096): the texture encoder and transcoder of the service, and the transcoder of the 3D page.

They are the project's own builds, two files of its repository at the commit of tag v2_50, and are fetched, not committed (9.5 MB). The SHA-256 of both and the
address are in the tracked third-party/BasisUniversal/vendored-files.json. Idempotent: when every file is in place and matches, nothing happens and the network is
not used. A file that does not match its hash is never written.

  third-party/BasisUniversal/modules/   both modules, which the build copies beside the service
  eng/map-demo/vendor/basis/            the transcoder and its licences, which the 3D page's worker loads

--if-possible (what `mise run build` uses) turns a failed download, one cut short among them, into a message: the build goes on, and that service writes JPEG and PNG pictures.
"""
import argparse
import hashlib
import http.client
import json
from pathlib import Path
import shutil
import sys
import urllib.request

ROOT = Path(__file__).resolve().parent.parent
NOTICES = ROOT / "third-party/BasisUniversal"
MODULES = NOTICES / "modules"
PAGE = ROOT / "eng/map-demo/vendor/basis"
PAGE_FILES = ("basisu_transcoder_module_st.wasm",)
LICENCES = ("LICENSE", "NOTICE", "Zstandard-LICENSE")


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def read(path):
    try:
        return path.read_bytes()
    except OSError:
        return None


def write(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    part = path.with_name(path.name + ".part")
    part.write_bytes(data)
    part.replace(path)


def fetch(record, entry, source):
    if source:
        data = read(source / entry["file"])
        if data is None:
            raise SystemExit(f"Cannot read {source / entry['file']}.")
    else:
        url = record["source"] + entry["file"]
        if not url.startswith("https://"):
            raise SystemExit("The recorded address is not an https one.")
        with urllib.request.urlopen(url, timeout=120) as response:
            data = response.read(entry["bytes"] + 1)
        if len(data) < entry["bytes"]:
            raise http.client.IncompleteRead(data, entry["bytes"] - len(data))
    if len(data) != entry["bytes"] or sha256(data) != entry["sha256"]:
        raise SystemExit(f"{entry['file']} does not match its recorded SHA-256; nothing was written.")
    return data


def install(source=None):
    record = json.loads((NOTICES / "vendored-files.json").read_text())
    fetched = 0
    for entry in record["files"]:
        path = MODULES / entry["file"]
        data = read(path)
        if data is None or sha256(data) != entry["sha256"]:
            data = fetch(record, entry, source)
            write(path, data)
            fetched += 1
        if entry["file"] in PAGE_FILES and read(PAGE / entry["file"]) != data:
            write(PAGE / entry["file"], data)
    for name in LICENCES:
        if read(PAGE / name) != (NOTICES / name).read_bytes():
            write(PAGE / name, (NOTICES / name).read_bytes())
    wanted = {*PAGE_FILES, *LICENCES}
    for path in PAGE.iterdir():
        if path.name not in wanted:
            shutil.rmtree(path) if path.is_dir() and not path.is_symlink() else path.unlink()
    print(f"{record['name']} {record['version']} is in place ({'nothing' if not fetched else fetched} fetched).")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--from", dest="source", type=Path, metavar="FOLDER", help="Take the modules from a folder instead of the network; still verified")
    parser.add_argument("--if-possible", action="store_true", help="A failed download is a message, not an error")
    args = parser.parse_args()
    try:
        install(args.source)
    except (OSError, http.client.HTTPException) as error:  # a connection that ends early is the second
        message = f"The basis_universal modules could not be fetched ({error.__class__.__name__}). Run `python3 eng/vendor-basis.py` with network access once."
        if not args.if_possible:
            raise SystemExit(message)
        print(message + " Without them the service writes the 3D tiles' pictures as JPEG and PNG.", file=sys.stderr)


if __name__ == "__main__":
    try:
        main()
    except KeyboardInterrupt:
        sys.exit(130)
