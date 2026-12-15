#!/usr/bin/env python3
"""Fetch the pinned CesiumJS build for the 3D demo page into eng/map-demo/vendor/cesium (ADR 0059).

The folder is git-ignored: it is fetched, not committed. The pinned version and the npm integrity value are
below, and the SHA-256 of every file that is kept is in the tracked third-party/CesiumJS/vendored-files.json.
Idempotent: if the folder already matches that list, nothing happens and the network is not used. Otherwise
the tarball comes from `npm pack` (or the registry URL, or --tarball), is checked against the pinned
integrity value and then against the tracked file list, and only then replaces the folder.
Only the built files the page needs are kept; see KEEP_* for what is left out.
"""
import argparse
import base64
import hashlib
import io
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tempfile
import urllib.request

VERSION = "1.148.1"
URL = f"https://registry.npmjs.org/cesium/-/cesium-{VERSION}.tgz"
INTEGRITY = "sha512-Lvx3l9KRI6QiPf8E/lkL869a/JzfjOVNeTEtmaqPsOo2Z2jXKets8LrsASCP5D9NgiFa0MCKKOQYGSgbRzWN3g=="
ROOT = Path(__file__).resolve().parent.parent
TARGET = ROOT / "eng/map-demo/vendor/cesium"
NOTICES = ROOT / "third-party/CesiumJS"
LIST = NOTICES / "vendored-files.json"
BUILD = "package/Build/Cesium/"
# Kept: the minified single-file build, the widget stylesheet (images inlined), every worker and
# the decoders later payloads may need (draco and basis/KTX2 and splat wasm).
# Assets kept: the three the widget requests at start-up (the engine's credit logo, the approximate
# terrain heights and the Earth-orientation tables the sun and moon positions use).
# Dropped: the ES module builds (index.js, index.cjs), the other Assets (globe, sky, lens-flare and
# NaturalEarthII textures, other credit logos), Widgets images and the other widget stylesheets, the zip
# worker and wasm and the Google Earth parser in ThirdParty, the unminified build, TypeScript types,
# Source, documentation, tests and tooling.
KEEP_FILES = {BUILD + "Cesium.js": "Cesium.js", BUILD + "Widgets/widgets.css": "Widgets/widgets.css"}
KEEP_FILES.update({BUILD + "ThirdParty/" + name: "ThirdParty/" + name
                   for name in ("basis_transcoder.wasm", "draco_decoder.wasm", "wasm_splats_bg.wasm")})
KEEP_FILES.update({BUILD + "Assets/" + name: "Assets/" + name
                   for name in ("Images/ion-credit.png", "approximateTerrainHeights.json")})
KEEP_FOLDERS = {BUILD + "Workers/": "Workers/", BUILD + "Assets/IAU2006_XYS/": "Assets/IAU2006_XYS/"}
NOTICE_FILES = {"package/LICENSE.md": "LICENSE.md", "package/ThirdParty.json": "ThirdParty.json"}
RUN_HINT = f"Run `python3 eng/vendor-cesium.py` (needs npm and network access once; `--tarball PATH` uses a downloaded cesium-{VERSION}.tgz)."


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def recorded():
    """The tracked list of kept files: {relative name: sha256}, or None if there is none."""
    try:
        record = json.loads(LIST.read_text())
    except (OSError, ValueError):
        return None
    if record.get("version") != VERSION or record.get("npmIntegrity") != INTEGRITY:
        return None
    return {entry["file"]: entry["sha256"] for entry in record["files"]}


def folder_matches(expected):
    """True if the folder holds exactly the recorded files, byte for byte, and the licence copy."""
    if expected is None or not TARGET.is_dir():
        return False
    present = {str(path.relative_to(TARGET)) for path in TARGET.rglob("*") if path.is_file()}
    if present != set(expected) | {"LICENSE.md"}:
        return False
    licence = NOTICES / "LICENSE.md"
    if not licence.is_file() or (TARGET / "LICENSE.md").read_bytes() != licence.read_bytes():
        return False
    return all(sha256((TARGET / name).read_bytes()) == digest for name, digest in expected.items())


def fetch(tarball):
    if tarball:
        try:
            return tarball.read_bytes()
        except OSError as error:
            raise SystemExit(f"Cannot read {tarball}: {error.strerror}.")
    reasons = []
    with tempfile.TemporaryDirectory(prefix="anax-cesium-") as temp:
        try:
            subprocess.run(["npm", "pack", f"cesium@{VERSION}", "--pack-destination", temp, "--silent"],
                           check=True, capture_output=True, timeout=600, cwd=temp)
            return (Path(temp) / f"cesium-{VERSION}.tgz").read_bytes()
        except (OSError, subprocess.SubprocessError) as error:
            reasons.append(f"npm pack: {error.__class__.__name__}")
    try:
        return urllib.request.urlopen(URL, timeout=120).read()
    except OSError as error:
        reasons.append(f"registry download: {error.__class__.__name__}")
    raise SystemExit(f"CesiumJS {VERSION} could not be fetched ({'; '.join(reasons)}). {RUN_HINT}")


def extract(data):
    if "sha512-" + base64.b64encode(hashlib.sha512(data).digest()).decode() != INTEGRITY:
        raise SystemExit("The CesiumJS tarball does not match the pinned npm integrity value; nothing was changed.")
    files, notices = {}, {}
    with tarfile.open(fileobj=io.BytesIO(data)) as archive:
        for member in archive:
            if not member.isfile():
                continue
            relative = KEEP_FILES.get(member.name)
            if relative is None:
                relative = next((target + member.name[len(prefix):] for prefix, target in KEEP_FOLDERS.items()
                                 if member.name.startswith(prefix)), None)
            if relative is None and member.name not in NOTICE_FILES:
                continue
            content = archive.extractfile(member).read()
            if relative is not None:
                files[relative] = content
            if member.name in NOTICE_FILES:
                notices[NOTICE_FILES[member.name]] = content
    if set(notices) != set(NOTICE_FILES.values()) or "Cesium.js" not in files:
        raise SystemExit("The CesiumJS package does not have the expected layout; nothing was changed.")
    return files, notices


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--tarball", type=Path, help=f"Use an already downloaded cesium-{VERSION}.tgz (still verified)")
    parser.add_argument("--update-list", action="store_true", help="Rewrite the tracked file list (only when changing the pin)")
    args = parser.parse_args()
    expected = recorded()
    if folder_matches(expected) and not args.update_list:
        print(f"CesiumJS {VERSION} is in place ({len(expected)} files).")
        return
    files, notices = extract(fetch(args.tarball))
    digests = {name: sha256(content) for name, content in files.items()}
    if args.update_list or expected is None:
        NOTICES.mkdir(parents=True, exist_ok=True)
        LIST.write_text(json.dumps(dict(
            name="CesiumJS", version=VERSION, license="Apache-2.0", source=URL, npmIntegrity=INTEGRITY,
            obtainedWith="python3 eng/vendor-cesium.py", files=[dict(file=name, sha256=digests[name]) for name in sorted(digests)]),
            indent=2) + "\n")
        print(f"Wrote {LIST.relative_to(ROOT)}.")
    elif digests != expected:
        raise SystemExit("The fetched files do not match third-party/CesiumJS/vendored-files.json; nothing was changed.")
    NOTICES.mkdir(parents=True, exist_ok=True)
    for name, content in notices.items():
        (NOTICES / name).write_bytes(content)
    staging = Path(tempfile.mkdtemp(prefix="anax-cesium-staging-"))
    try:
        for name, content in {**files, "LICENSE.md": notices["LICENSE.md"]}.items():
            path = staging / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(content)
        TARGET.parent.mkdir(parents=True, exist_ok=True)
        if TARGET.exists():
            shutil.rmtree(TARGET)
        shutil.move(str(staging), str(TARGET))
    finally:
        shutil.rmtree(staging, ignore_errors=True)
    print(f"CesiumJS {VERSION}: {len(files)} files, {sum(len(c) for c in files.values()):,} bytes in {TARGET.relative_to(ROOT)}.")


if __name__ == "__main__":
    try:
        main()
    except KeyboardInterrupt:
        sys.exit(130)
