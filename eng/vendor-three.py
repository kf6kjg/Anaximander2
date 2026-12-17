#!/usr/bin/env python3
"""Fetch the pinned three.js and 3DTilesRendererJS builds for the 3D demo page into eng/map-demo/vendor (ADR 0073).

The folders are git-ignored: they are fetched, not committed (together the kept files are 2.8 MB, and the npm
packages ship no minified build, so the 2 MB limit for committing them was exceeded). The pinned versions and npm
integrity values are below, and the SHA-256 of every kept file is in the tracked
third-party/ThreeJS/vendored-files.json and third-party/3DTilesRendererJS/vendored-files.json. Idempotent: when
both folders already match their lists nothing happens and the network is not used. Otherwise each tarball comes
from `npm pack` (or the registry URL, or --tarball NAME=PATH), is checked against its pinned integrity value and
then against the tracked list, and only then replaces its folder. Only the modules the page imports are kept; see
PACKAGES for the lists.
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

ROOT = Path(__file__).resolve().parent.parent
PACKAGES = [
    dict(name="three", title="three.js", version="0.187.0", license="MIT",
         integrity="sha512-Qiu7R+Cmh8CstZsY1uJOSWnVlfo7ZtNLV7mF8Jltk3LB3AtDu9cRZlcnRKkAk8Y4z6KKw35z7Y7Urd7jWY8etA==",
         target="eng/map-demo/vendor/three", notices="third-party/ThreeJS",
         # The WebGL build (core and renderer) and the add-ons the loader's imports reach.
         keep=["build/three.core.js", "build/three.module.js", "examples/jsm/loaders/GLTFLoader.js",
               "examples/jsm/utils/BufferGeometryUtils.js", "examples/jsm/utils/SkeletonUtils.js", "examples/jsm/postprocessing/Pass.js"]),
    dict(name="3d-tiles-renderer", title="3DTilesRendererJS", version="0.5.5", license="Apache-2.0",
         integrity="sha512-d6UNwdoZbPAcDatyvuX93RrNEPegLoKl6DbzmrFzREqV4riohpUXj5QSN7Pmfv72jc3Z3x75m/jHLsldR/qpdw==",
         target="eng/map-demo/vendor/3d-tiles-renderer", notices="third-party/3DTilesRendererJS",
         # The two entry points the page imports and their shared chunks (the chunks bundle their own dependencies).
         keep=["build/index.three.js", "build/index.three-plugins.js", "build/renderer-DeFihliu.js", "build/renderer-DoMgZse-.js",
               "build/plugins-Ch6kIg5v.js", "build/plugins-DA5b54_J.js"]),
]
RUN_HINT = "Run `python3 eng/vendor-three.py` (needs npm and network access once; `--tarball NAME=PATH` uses a downloaded `npm pack` tarball)."


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def list_path(package):
    return ROOT / package["notices"] / "vendored-files.json"


def recorded(package):
    """The tracked list of kept files: {relative name: sha256}, or None if there is none or it is for another pin."""
    try:
        record = json.loads(list_path(package).read_text())
    except (OSError, ValueError):
        return None
    if record.get("version") != package["version"] or record.get("npmIntegrity") != package["integrity"]:
        return None
    return {entry["file"]: entry["sha256"] for entry in record["files"]}


def folder_matches(package, expected):
    """True if the folder holds exactly the recorded files, byte for byte, and the licence copy."""
    target = ROOT / package["target"]
    if expected is None or not target.is_dir():
        return False
    present = {str(path.relative_to(target)) for path in target.rglob("*") if path.is_file()}
    if present != set(expected) | {"LICENSE"}:
        return False
    licence = ROOT / package["notices"] / "LICENSE"
    if not licence.is_file() or (target / "LICENSE").read_bytes() != licence.read_bytes():
        return False
    return all(sha256((target / name).read_bytes()) == digest for name, digest in expected.items())


def fetch(package, tarball):
    name, version = package["name"], package["version"]
    if tarball:
        try:
            return tarball.read_bytes()
        except OSError as error:
            raise SystemExit(f"Cannot read {tarball}: {error.strerror}.")
    reasons = []
    with tempfile.TemporaryDirectory(prefix="anax-three-") as temp:
        try:
            subprocess.run(["npm", "pack", f"{name}@{version}", "--pack-destination", temp, "--silent"],
                           check=True, capture_output=True, timeout=600, cwd=temp)
            return (Path(temp) / f"{name}-{version}.tgz").read_bytes()
        except (OSError, subprocess.SubprocessError) as error:
            reasons.append(f"npm pack: {error.__class__.__name__}")
    try:
        return urllib.request.urlopen(f"https://registry.npmjs.org/{name}/-/{name}-{version}.tgz", timeout=120).read()
    except OSError as error:
        reasons.append(f"registry download: {error.__class__.__name__}")
    raise SystemExit(f"{package['title']} {version} could not be fetched ({'; '.join(reasons)}). {RUN_HINT}")


def extract(package, data):
    if "sha512-" + base64.b64encode(hashlib.sha512(data).digest()).decode() != package["integrity"]:
        raise SystemExit(f"The {package['title']} tarball does not match the pinned npm integrity value; nothing was changed.")
    wanted = {"package/" + name: name for name in package["keep"]}
    files, licence = {}, None
    with tarfile.open(fileobj=io.BytesIO(data)) as archive:
        for member in archive:
            if not member.isfile():
                continue
            if member.name in wanted:
                files[wanted[member.name]] = archive.extractfile(member).read()
            elif member.name == "package/LICENSE":
                licence = archive.extractfile(member).read()
    if set(files) != set(package["keep"]) or licence is None:
        raise SystemExit(f"The {package['title']} package does not have the expected layout; nothing was changed.")
    return files, licence


def install(package, tarball, update_list):
    expected = recorded(package)
    target = ROOT / package["target"]
    if folder_matches(package, expected) and not update_list:
        print(f"{package['title']} {package['version']} is in place ({len(expected)} files).")
        return
    files, licence = extract(package, fetch(package, tarball))
    digests = {name: sha256(content) for name, content in files.items()}
    notices = ROOT / package["notices"]
    if update_list or expected is None:
        notices.mkdir(parents=True, exist_ok=True)
        list_path(package).write_text(json.dumps(dict(
            name=package["title"], version=package["version"], license=package["license"],
            source=f"https://registry.npmjs.org/{package['name']}/-/{package['name']}-{package['version']}.tgz", npmIntegrity=package["integrity"],
            obtainedWith="python3 eng/vendor-three.py", files=[dict(file=name, sha256=digests[name]) for name in sorted(digests)]),
            indent=2) + "\n")
        print(f"Wrote {list_path(package).relative_to(ROOT)}.")
    elif digests != expected:
        raise SystemExit(f"The fetched files do not match {list_path(package).relative_to(ROOT)}; nothing was changed.")
    notices.mkdir(parents=True, exist_ok=True)
    (notices / "LICENSE").write_bytes(licence)
    staging = Path(tempfile.mkdtemp(prefix="anax-three-staging-"))
    try:
        for name, content in {**files, "LICENSE": licence}.items():
            path = staging / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(content)
        target.parent.mkdir(parents=True, exist_ok=True)
        if target.exists():
            shutil.rmtree(target)
        shutil.move(str(staging), str(target))
    finally:
        shutil.rmtree(staging, ignore_errors=True)
    print(f"{package['title']} {package['version']}: {len(files)} files, {sum(len(c) for c in files.values()):,} bytes in {target.relative_to(ROOT)}.")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--tarball", action="append", default=[], metavar="NAME=PATH",
                        help="Use an already downloaded npm tarball for the package NAME (three or 3d-tiles-renderer); still verified")
    parser.add_argument("--update-list", action="store_true", help="Rewrite the tracked file lists (only when changing a pin)")
    args = parser.parse_args()
    tarballs = {}
    for item in args.tarball:
        name, _, path = item.partition("=")
        if name not in {package["name"] for package in PACKAGES} or not path:
            parser.error(f"--tarball wants NAME=PATH with NAME one of {', '.join(package['name'] for package in PACKAGES)}")
        tarballs[name] = Path(path)
    for package in PACKAGES:
        install(package, tarballs.get(package["name"]), args.update_list)


if __name__ == "__main__":
    try:
        main()
    except KeyboardInterrupt:
        sys.exit(130)
