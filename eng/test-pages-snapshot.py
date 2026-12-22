#!/usr/bin/env python3
"""The public demo's publishing step (ADR 0089, eng/pages_snapshot.py): the pinned data snapshot is refused whole, before anything is assembled,
on a wrong hash, a link, an unexpected name or contents the export would not write; the release gate decides from the tag, the highest version
and the pin; and the Pages workflow keeps its owner-only, pinned, least-privilege shape. No network: the download is replaced by the archive's
bytes."""
import contextlib
import hashlib
import http.client
import io
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
import unittest
import urllib.request
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
import demo  # noqa: E402
import demo_export  # noqa: E402
import pages_snapshot  # noqa: E402

ROOT = Path(__file__).resolve().parent.parent
HEAD = "fdcb3f6bddc5e168b682ca4b85eaea87f5476e4c"
LOOK = {"format": "anaximander-aerial", "version": 1, "void": 0, "sky": [1, 2, 3], "looks": [], "regions": []}
CREDITS = [{"title": "Rock", "author": "A. Author", "sourceUrl": "https://example.org/rock", "licence": "CC BY 4.0",
            "licenceUrl": "https://creativecommons.org/licenses/by/4.0/"}]
URL = "https://github.com/kf6kjg/Anaximander2/releases/download/demo-data-2026-12-20/demo-data.tar.gz"


def committed(*args):
    return HEAD if args[0] == "rev-parse" else ""


class SnapshotTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        if not (demo.WEB / "vendor/three/build/three.module.js").is_file():
            raise unittest.SkipTest("three.js is not vendored; run python3 eng/vendor-three.py (mise run test:demo does it first).")

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="anax-pages-test-")
        self.base = Path(self.temp.name)
        patched = mock.patch.dict(os.environ)  # CI sets GITHUB_REPOSITORY; each test says whether it matters
        patched.start()
        self.addCleanup(patched.stop)
        os.environ.pop("GITHUB_REPOSITORY", None)
        maps = self.base / "maps"
        (maps / "3d").mkdir(parents=True)
        for name in ("map-1-1000-1000-objects.png", "map-1-1001-1000-objects.png", "ocean.png"):
            (maps / name).write_bytes(b"image " + name.encode())
        (maps / "3d/1-1000-1000-0123456789abcdef.glb").write_bytes(b"glb")
        (maps / "3d/environment-0123456789abcdef.json").write_text(json.dumps(LOOK))
        (maps / "3d/1-1000-1000-fedcba9876543210.glb").write_bytes(b"superseded")
        (maps / "3d/tileset.json").write_text(json.dumps({"asset": {"version": "1.1"}, "root": {
            "extras": {"anaximander": {"environment": "environment-0123456789abcdef.json"}}, "content": {"uri": "1-1000-1000-0123456789abcdef.glb"}}}))
        metadata = mock.Mock()
        metadata.read.return_value = {"regions": [dict(x=1000, y=1000, name="Harbor", online=True, users=3, rating="General")]}
        self.source = demo.MapSource(maps, metadata=metadata)
        self.data = self.base / "export" / "data"
        self.data.parent.mkdir()
        with mock.patch.object(demo_export, "git", committed):
            demo_export.export_site(self.data, self.source, render_commit="fdcb3f6", rendered="2026-12-20", credits=CREDITS, data_only=True,
                                    log=lambda *_: None)
        self.archive = self.base / "demo-data.tar.gz"
        self.sha256, self.size = pages_snapshot.pack(self.data, self.archive, log=lambda *_: None)
        self.out = self.base / "site" / "Anaximander2"
        self.out.parent.mkdir()

    def tearDown(self):
        self.temp.cleanup()

    def assemble(self, archive=None, sha256=None, **options):
        with open(archive or self.archive, "rb") as stream:
            return pages_snapshot.assemble_from(stream, sha256 or self.sha256, self.out, log=lambda *_: None, **options)

    def assert_nothing_written(self):
        self.assertFalse(self.out.exists(), "the site was written")
        self.assertEqual(list(self.out.parent.iterdir()), [], "a scratch folder was left behind")

    def crafted(self, extra=(), drop=(), replace=None):
        """An archive of the good data folder, less `drop`, with `replace` {name: bytes} and `extra` [(TarInfo, bytes or None)] appended."""
        path = self.base / "crafted.tar.gz"
        path.unlink(missing_ok=True)
        with tarfile.open(path, "w:gz") as tar:
            for file in sorted(p for p in self.data.rglob("*") if p.is_file()):
                name = file.relative_to(self.data).as_posix()
                if name in drop:
                    continue
                data = (replace or {}).get(name, file.read_bytes())
                info = tarfile.TarInfo(name)
                info.size = len(data)
                tar.addfile(info, io.BytesIO(data))
            for info, data in extra:
                tar.addfile(info, None if data is None else io.BytesIO(data))
        return path, hashlib.sha256(path.read_bytes()).hexdigest()

    def refused(self, message, archive, sha256, **options):
        with self.assertRaisesRegex(demo_export.ExportError, message):
            self.assemble(archive, sha256, **options)
        self.assert_nothing_written()

    def test_a_verified_snapshot_assembles_into_the_same_site_the_export_writes(self):
        self.assemble()
        whole = self.base / "whole" / "Anaximander2"
        whole.parent.mkdir()
        with mock.patch.object(demo_export, "git", committed):
            demo_export.export_site(whole, self.source, render_commit="fdcb3f6", rendered="2026-12-20", credits=CREDITS, log=lambda *_: None)
        def tree(folder):
            return {p.relative_to(folder).as_posix(): p.read_bytes() for p in folder.rglob("*") if p.is_file()}
        self.assertEqual(tree(self.out), tree(whole))
        self.assertNotIn("3d/1-1000-1000-fedcba9876543210.glb", tree(self.out))
        self.assertIn('href="credits.html"', (self.out / "index.html").read_text())
        self.assertEqual([p.name for p in self.out.parent.iterdir()], ["Anaximander2"])
        # Packing is deterministic: the same folder gives the same bytes, so a pin can be checked by packing again.
        self.assertEqual(pages_snapshot.pack(self.data, self.base / "again.tar.gz", log=lambda *_: None), (self.sha256, self.size))

    def test_a_wrong_hash_stops_it(self):
        self.refused("SHA-256", self.archive, "0" * 64)
        self.refused("SHA-256", self.archive, self.sha256.upper())  # not a well-formed pin either
        altered = self.base / "altered.tar.gz"
        raw = bytearray(self.archive.read_bytes())
        raw[len(raw) // 2] ^= 1
        altered.write_bytes(raw)
        self.refused("SHA-256", altered, self.sha256)

    def test_a_link_in_the_archive_stops_it(self):
        for kind, target in ((tarfile.SYMTYPE, "/etc/passwd"), (tarfile.SYMTYPE, "../../private.toml"), (tarfile.LNKTYPE, "build.json")):
            for name in ("tiles/map-1-1002-1000-objects.png", "3d/1-1000-1000-0123456789abcdef.glb", "credits.json"):
                with self.subTest(kind=kind, target=target, name=name):
                    info = tarfile.TarInfo(name)
                    info.type, info.linkname = kind, target
                    archive, sha256 = self.crafted(extra=[(info, None)], drop={name})
                    self.refused("link", archive, sha256)
        info = tarfile.TarInfo("tiles")
        info.type, info.linkname = tarfile.SYMTYPE, "/etc"
        archive, sha256 = self.crafted(extra=[(info, None)])
        self.refused("link", archive, sha256)

    def test_an_unexpected_name_stops_it(self):
        for name in ("notes.txt", "index.html", "config/Anaximander.toml", ".hidden", "tiles/.ring.png", "by_uuid/5d8a2c10-0000-4000-8000-0000000c0009",
                     "3d/notes.json", "3d/sub/1-1000-1000-0123456789abcdef.glb", "/etc/cron.d/x", "../escape.json", "tiles/../../escape.png",
                     "./build.json", "tiles//map.png", "tiles\\map.png", "api/extra.json"):
            with self.subTest(name=name):
                info = tarfile.TarInfo(name)
                info.size = 1
                archive, sha256 = self.crafted(extra=[(info, b"x")])
                self.refused("unexpected name", archive, sha256)
        info = tarfile.TarInfo("vendor")
        info.type = tarfile.DIRTYPE
        archive, sha256 = self.crafted(extra=[(info, None)])
        self.refused("unexpected name", archive, sha256)

    def test_special_files_and_repeated_names_stop_it(self):
        for kind in (tarfile.FIFOTYPE, tarfile.CHRTYPE, tarfile.BLKTYPE):
            with self.subTest(kind=kind):
                info = tarfile.TarInfo("tiles/map-1-1002-1000-objects.png")
                info.type = kind
                archive, sha256 = self.crafted(extra=[(info, None)])
                self.refused("special file", archive, sha256)
        info = tarfile.TarInfo("build.json")
        info.size = 2
        archive, sha256 = self.crafted(extra=[(info, b"{}")])
        self.refused("twice", archive, sha256)

    def test_contents_the_export_would_not_write_stop_it(self):
        glb = "3d/1-1000-1000-fedcba9876543210.glb"
        build = json.loads((self.data / "build.json").read_bytes())
        catalog = json.loads((self.data / "api/map.json").read_bytes())
        def info(name, data):
            entry = tarfile.TarInfo(name)
            entry.size = len(data)
            return entry, data
        cases = {
            "a superseded 3D file": ({"extra": [info(glb, b"superseded")]}, "3D files"),
            "a tile the catalog does not list": ({"extra": [info("tiles/map-1-1002-1000-objects.png", b"x")]}, "tiles"),
            "a tile the catalog lists, missing": ({"drop": {"tiles/map-1-1001-1000-objects.png"}}, "tiles"),
            "a 3D file the tileset names, missing": ({"drop": {"3d/1-1000-1000-0123456789abcdef.glb"}}, "missing"),
            "an operator's field in the look file": ({"replace": {"3d/environment-0123456789abcdef.json": json.dumps({**LOOK, "note": "x"}).encode()}},
                                                     "field"),
            "presence in the catalog": ({"replace": {"api/map.json": json.dumps({**catalog, "regions": [
                {**catalog["regions"][0], "online": True, "users": 3}]}).encode()}}, "fields"),
            "a live feed in the settings": ({"replace": {"api/demo.json": json.dumps({"gridAuthority": None, "live": {"url": "wss://x"}, "static": True,
                                                                                     "credits": True}).encode()}}, "settings"),
            "credits the settings do not announce": ({"replace": {"api/demo.json": json.dumps({"gridAuthority": None, "live": None, "static": True,
                                                                                              "credits": False}).encode()}}, "credits"),
            "a credits list that is not the checked one": ({"replace": {"credits.json": json.dumps(CREDITS).encode()}}, "credits.json"),
            "an export from uncommitted code": ({"replace": {"build.json": json.dumps({**build, "exportModified": True}).encode()}}, "uncommitted"),
            "an export without a commit": ({"replace": {"build.json": json.dumps({**build, "exportCommit": None}).encode()}}, "uncommitted"),
            "a build record with an extra field": ({"replace": {"build.json": json.dumps({**build, "host": "workstation"}).encode()}}, "build record"),
            "no catalog": ({"drop": {"api/map.json"}}, "no api/map.json"),
        }
        for label, (options, message) in cases.items():
            with self.subTest(label):
                archive, sha256 = self.crafted(**options)
                self.refused(message, archive, sha256)
        # A local test snapshot from uncommitted code assembles only when asked to (the workflow's build step cannot ask).
        archive, sha256 = self.crafted(replace={"build.json": json.dumps({**build, "exportModified": True}).encode()})
        self.assemble(archive, sha256, allow_modified=True)
        self.assertTrue((self.out / "index.html").is_file())

    def test_a_damaged_archive_stops_it(self):
        for label, raw in {"not gzip": b"not an archive", "truncated": self.archive.read_bytes()[: self.size // 2]}.items():
            with self.subTest(label):
                path = self.base / "damaged.tar.gz"
                path.write_bytes(raw)
                self.refused("not a readable", path, hashlib.sha256(raw).hexdigest())

    def test_pack_checks_the_folder_it_packs(self):
        (self.data / "notes.txt").write_text("x")
        with self.assertRaisesRegex(demo_export.ExportError, "unexpected name"):
            pages_snapshot.pack(self.data, self.base / "bad.tar.gz", log=lambda *_: None)
        (self.data / "notes.txt").unlink()
        glb = self.data / "3d/1-1000-1000-0123456789abcdef.glb"
        glb.unlink()
        glb.symlink_to(self.base / "maps/3d/1-1000-1000-0123456789abcdef.glb")
        with self.assertRaisesRegex(demo_export.ExportError, "link"):
            pages_snapshot.pack(self.data, self.base / "bad.tar.gz", log=lambda *_: None)
        self.assertFalse((self.base / "bad.tar.gz").exists())

    def pin(self, **values):
        path = self.base / "pin.json"
        path.write_text(json.dumps({"format": 1, "url": URL, "bytes": self.size, "sha256": self.sha256, **values}))
        return path

    def fake_download(self, raw, final_url=URL):
        response = mock.MagicMock()
        stream = io.BytesIO(raw)
        response.read.side_effect = stream.read
        response.geturl.return_value = final_url
        response.__enter__.return_value = response
        return mock.patch.object(pages_snapshot, "open_url", return_value=response)

    def test_build_downloads_only_the_pinned_archive_and_verifies_it(self):
        # The committed pin names no snapshot yet, so the workflow refuses until the owner pins one.
        with self.assertRaisesRegex(demo_export.ExportError, "no data snapshot is pinned yet"):
            pages_snapshot.build(ROOT / "eng/pages/demo-data.json", self.out, log=lambda *_: None)
        self.assert_nothing_written()
        for label, values in {"http": {"url": URL.replace("https:", "http:")}, "another host": {"url": URL.replace("github.com", "example.org")},
                              "an application release": {"url": URL.replace("demo-data-2026-12-20", "v1.0.0")},
                              "a query": {"url": URL + "?x=1"}, "not an archive": {"url": URL.replace(".tar.gz", ".zip")},
                              "a short hash": {"sha256": self.sha256[:40]}, "no size": {"bytes": None}, "too large": {"bytes": 2 << 30},
                              "an extra field": {"note": "x"}}.items():
            with self.subTest(label), self.fake_download(self.archive.read_bytes()) as open_url:
                with self.assertRaises(demo_export.ExportError):
                    pages_snapshot.build(self.pin(**values), self.out, log=lambda *_: None)
                open_url.assert_not_called()
                self.assert_nothing_written()
        raw = self.archive.read_bytes()
        for label, (body, message) in {"a different archive": (bytes(reversed(raw)), "SHA-256"), "a shorter download": (raw[:-1], "not the pinned"),
                                       "a longer download": (raw + b"x", "larger")}.items():
            with self.subTest(label), self.fake_download(body):
                with self.assertRaisesRegex(demo_export.ExportError, message):
                    pages_snapshot.build(self.pin(), self.out, log=lambda *_: None)
                self.assert_nothing_written()
        with self.fake_download(raw, final_url="http://example.org/x"):
            with self.assertRaisesRegex(demo_export.ExportError, "https"):
                pages_snapshot.build(self.pin(), self.out, log=lambda *_: None)
        with self.fake_download(raw) as open_url:
            pages_snapshot.build(self.pin(), self.out, log=lambda *_: None)
        open_url.assert_called_once_with(URL)
        self.assertTrue((self.out / "3d.html").is_file())

    def test_the_pinned_url_names_this_repository_and_no_dot_segment(self):
        for owner, repository in (("..", "Anaximander2"), (".", "Anaximander2"), ("kf6kjg", ".."), ("kf6kjg", ".")):
            with self.subTest(owner=owner, repository=repository), self.fake_download(b"") as open_url:
                url = URL.replace("kf6kjg/Anaximander2", f"{owner}/{repository}")
                with self.assertRaisesRegex(demo_export.ExportError, "release asset"):
                    pages_snapshot.read_pin(self.pin(url=url))
                open_url.assert_not_called()
        # A repository whose name begins with a dot (.github) is a legitimate name; only the two dot names are refused.
        dotted = URL.replace("Anaximander2", ".github")
        self.assertEqual(pages_snapshot.read_pin(self.pin(url=dotted))["url"], dotted)
        self.assertEqual(pages_snapshot.read_pin(self.pin())["url"], URL)  # GITHUB_REPOSITORY unset: any repository's asset
        for repository in ("kf6kjg/Anaximander2", "KF6KJG/anaximander2"):
            os.environ["GITHUB_REPOSITORY"] = repository
            self.assertEqual(pages_snapshot.read_pin(self.pin())["url"], URL)
        for other in ("someone-else/Anaximander2", "kf6kjg/Another", "kf6kjg/Anaximander2-fork"):
            with self.subTest(other=other), self.fake_download(b"") as open_url:
                os.environ["GITHUB_REPOSITORY"] = other
                with self.assertRaisesRegex(demo_export.ExportError, "this repository"):
                    pages_snapshot.read_pin(self.pin())
                with self.assertRaisesRegex(demo_export.ExportError, "this repository"):
                    pages_snapshot.build(self.pin(), self.out, log=lambda *_: None)
                open_url.assert_not_called()

    def test_a_redirect_to_anything_but_https_stops_the_download(self):
        handler = pages_snapshot.HttpsOnlyRedirects()
        request = urllib.request.Request(URL)
        for target in ("http://example.org/x", "HTTP://example.org/x", "ftp://example.org/x", "file:///etc/passwd", "//example.org/x", "/x"):
            with self.subTest(target=target), self.assertRaisesRegex(demo_export.ExportError, "off https"):
                handler.redirect_request(request, None, 302, "Found", {}, target)
        followed = handler.redirect_request(request, None, 302, "Found", {}, "https://objects.example.org/asset")
        self.assertEqual(followed.full_url, "https://objects.example.org/asset")

        class Hop(urllib.request.BaseHandler):
            """Answers the request with a redirect, as GitHub does for a release asset, instead of opening a socket."""
            handler_order = 100
            location = ""

            def https_open(self, req):
                headers = http.client.HTTPMessage()
                headers["Location"] = self.location
                return self.parent.error("http", req, io.BytesIO(), 302, "Found", headers)

        real = urllib.request.build_opener
        for location in ("http://example.org/asset", "http://objects.githubusercontent.com/asset"):
            Hop.location = location
            with self.subTest(location=location), mock.patch.object(urllib.request, "build_opener", lambda *handlers: real(*handlers, Hop)):
                with self.assertRaisesRegex(demo_export.ExportError, "off https"):
                    pages_snapshot.download(URL, 10, io.BytesIO())

    def test_check_data_cross_checks_the_catalog(self):
        catalog = json.loads((self.data / "api/map.json").read_bytes())

        def with_catalog(**changes):
            changed = {**catalog, **changes}
            return {"api/map.json": json.dumps(changed).encode(),
                    "api/regions.json": json.dumps({"regions": changed["regions"], "metadataWarning": None}).encode()}

        def tile(index, **changes):
            return [{**t, **changes} if i == index else t for i, t in enumerate(catalog["tiles"])]

        def region(index, **changes):
            return [{**r, **changes} if i == index else r for i, r in enumerate(catalog["regions"])]

        self.assertEqual([r["file"] for r in catalog["regions"]], ["map-1-1000-1000-objects.png", "map-1-1001-1000-objects.png"])
        cases = {
            "a region file no tile has": (with_catalog(regions=region(0, file="map-1-1002-1000-objects.png")), "region whose file"),
            "a region file that is not a name": (with_catalog(regions=region(0, file="../private.png")), "region whose file"),
            "a region file that is another tile's": (with_catalog(regions=region(0, file="map-1-1001-1000-objects.png")), "region whose file"),
            "a region at another position than its tile": (with_catalog(regions=region(0, x=1002)), "region whose file"),
            "a region whose file is the ocean image": (with_catalog(regions=region(0, file="ocean.png")), "region whose file"),
            "a tile name that is not a tile name": (with_catalog(tiles=tile(0, file="mé.png")), "not a tile name"),
            "a tile name with a path": (with_catalog(tiles=tile(0, file="../map-1-1000-1000-objects.png")), "not a tile name"),
            "a tile whose file name carries other coordinates": (with_catalog(tiles=tile(0, x=1004)), "does not carry"),
            "a tile whose file name lacks its zoom": (with_catalog(tiles=tile(0, z=3)), "does not carry|outside"),
            "a tile off the pyramid's grid": (with_catalog(tiles=tile(0, z=2, x=1000, y=1001)), "outside"),
            "a tile at zoom 9": (with_catalog(tiles=tile(0, z=9)), "outside"),
            "a tile at a negative position": (with_catalog(tiles=tile(0, x=-1)), "outside"),
            "a tile listed twice": (with_catalog(tiles=catalog["tiles"] + catalog["tiles"][:1]), "twice"),
            "an ocean image that is not a tile name": (with_catalog(ocean="../ocean.png"), "ocean image"),
            "a title with a right-to-left override": (with_catalog(title="Grid ‮snapshot"), "title"),
            "a title with a control character": (with_catalog(title="Grid\nsnapshot"), "title"),
            "a region name with a zero-width space": (with_catalog(regions=region(0, name="Har​bor")), "name or rating"),
            "a region name with a control character": (with_catalog(regions=region(0, name="Har\x00bor")), "name or rating"),
            "a region name with a line separator": (with_catalog(regions=region(1, name="Har bor")), "name or rating"),
            "a rating with a newline": (with_catalog(regions=region(0, rating="Gen\neral")), "name or rating"),
            "a region name that is not text": (with_catalog(regions=region(0, name=7)), "fields"),
        }
        for label, (replace, message) in cases.items():
            with self.subTest(label):
                archive, sha256 = self.crafted(replace=replace)
                self.refused(message, archive, sha256)
        # Ordinary names, spaces and non-ASCII letters are fine.
        archive, sha256 = self.crafted(replace=with_catalog(title="Grid snapshot · 2026", regions=region(0, name="Port Café 港", rating="Moderate")))
        self.assemble(archive, sha256)
        self.assertTrue((self.out / "index.html").is_file())

    def test_tile_names_are_ascii(self):
        for name in ("tiles/map-1-1000-1000-objects.png", "tiles/MAP-1.PNG", "tiles/ocean.jpeg", "tiles/a.jpg"):
            with self.subTest(name=name):
                self.assertTrue(demo_export.data_name(name))
        # Case-insensitive matching alone would let the Kelvin sign pass for K and the long s for s.
        for name in ("tiles/K.png", "tiles/ſ.png", "tiles/café.png", "tiles/map-١.png", "tiles/map.pɵg", "tiles/map.png\n",
                     "tiles/.png", "tiles/map.gif"):
            with self.subTest(name=name):
                self.assertFalse(demo_export.data_name(name))


class WorkflowTests(unittest.TestCase):
    """The Pages workflow, read as text (no YAML parser in the standard library): its shape is what keeps publication an owner action."""

    def setUp(self):
        self.text = (ROOT / ".github/workflows/pages.yml").read_text()
        self.lines = [line for line in self.text.splitlines() if line.strip() and not line.lstrip().startswith("#")]

    def block(self, header, indent):
        """The lines under `header` (at `indent` spaces) up to the next line at that indent or less."""
        start = self.lines.index(" " * indent + header)
        body = []
        for line in self.lines[start + 1:]:
            if len(line) - len(line.lstrip()) <= indent:
                break
            body.append(line.strip())
        return body

    def test_it_runs_only_by_hand_or_when_a_release_is_published(self):
        self.assertEqual(self.block("on:", 0), ["workflow_dispatch:", "release:", "types: [published]"])
        self.assertEqual(self.block("release:", 2), ["types: [published]"])
        self.assertNotRegex("\n".join(self.lines), r"(?m)^\s*(?:push|pull_request|pull_request_target|schedule|workflow_run|repository_dispatch|"
                                                   r"workflow_call|issue_comment|created|released|prereleased):")

    def test_the_tag_reaches_the_gate_only_through_the_environment(self):
        runs = [line for line in self.lines if line.strip().startswith("run:") or line.strip().startswith("- run:")]
        self.assertTrue(runs)
        for line in runs:
            self.assertNotIn("${{", line, "an expression inside a run: line is shell-injectable")
            self.assertNotRegex(line, r"run:\s*[|>]", "a block scalar run: could hide an expression from this check")
        self.assertEqual([line.strip() for line in self.lines if "tag_name" in line], ["TAG: ${{ github.event.release.tag_name }}"])
        self.assertEqual(self.block("env:", 8), ["EVENT: ${{ github.event_name }}", "TAG: ${{ github.event.release.tag_name }}",
                                                 "PRERELEASE: ${{ github.event.release.prerelease }}"])
        gate = [line for line in runs if "pages_snapshot.py gate" in line]
        self.assertEqual(len(gate), 1)
        self.assertIn('--event "$EVENT" --tag "$TAG" --prerelease "$PRERELEASE"', gate[0])
        self.assertIn('--output "$GITHUB_OUTPUT"', gate[0])
        # Every use of the release payload outside the gate's env is the job filter on the prerelease flag, and nothing else.
        others = [line.strip() for line in self.lines if "github.event.release" in line and "tag_name" not in line and "PRERELEASE:" not in line]
        self.assertEqual(others, ["if: github.event_name == 'workflow_dispatch' || !github.event.release.prerelease"])

    def test_the_gate_is_the_first_build_step_after_checkout_and_the_rest_wait_for_it(self):
        steps = "\n".join(self.block("steps:", 4)).split("\n- ")
        self.assertIn("actions/checkout@", steps[0])
        self.assertIn("fetch-depth: 0", steps[0])
        self.assertIn("fetch-tags: true", steps[0])
        self.assertIn("id: gate", steps[1])
        self.assertIn("pages_snapshot.py gate", steps[1])
        self.assertEqual(len(steps), 5)
        for step in steps[2:]:
            self.assertIn("if: steps.gate.outputs.deploy == 'true'", step)
        self.assertEqual(self.block("outputs:", 4), ["deploy: ${{ steps.gate.outputs.deploy }}"])

    def test_the_deploy_job_runs_only_when_the_build_says_so(self):
        deploy = self.block("deploy:", 2)
        self.assertIn("needs: build", deploy)
        self.assertIn("if: needs.build.outputs.deploy == 'true'", deploy)
        self.assertNotIn("github.event", " ".join(deploy))

    def test_only_a_job_that_will_deploy_enters_the_concurrency_group(self):
        self.assertEqual(self.text.count("concurrency:"), 1)
        self.assertEqual(self.block("concurrency:", 4), ["group: pages", "cancel-in-progress: false"])
        self.assertIn("concurrency:", self.block("deploy:", 2))
        self.assertNotIn("concurrency:", self.block("build:", 2))

    def test_its_actions_are_pinned_by_commit(self):
        uses = re.findall(r"uses:\s*(\S+)", self.text)
        self.assertEqual({use.split("@")[0] for use in uses}, {"actions/checkout", "actions/upload-pages-artifact", "actions/deploy-pages"})
        for use in uses:
            self.assertRegex(use, r"@[0-9a-f]{40}\Z", use)

    def test_only_the_deploy_job_may_write(self):
        self.assertEqual(self.block("permissions:", 0), ["contents: read"])
        self.assertEqual(self.block("permissions:", 4), ["pages: write", "id-token: write"])
        self.assertEqual(self.text.count("permissions:"), 2)
        deploy = self.block("deploy:", 2)
        self.assertIn("pages: write", deploy)
        self.assertIn("id-token: write", deploy)
        self.assertNotIn("write", " ".join(self.block("build:", 2)))
        self.assertNotIn("secrets.", self.text)

    def test_it_publishes_only_a_verified_snapshot_of_committed_code(self):
        self.assertIn("python3 eng/pages_snapshot.py build --pin eng/pages/demo-data.json --out _site", self.text)
        self.assertNotIn("--allow-modified", self.text)
        self.assertIn("persist-credentials: false", self.text)


SHA = "a" * 64


class GateTests(unittest.TestCase):
    """`pages_snapshot.py gate`: which runs deploy. Only an owner's stable, highest, non-prerelease release (or a manual run) with a complete pin."""

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="anax-gate-test-")
        self.addCleanup(self.temp.cleanup)
        self.base = Path(self.temp.name)
        patched = mock.patch.dict(os.environ)
        patched.start()
        self.addCleanup(patched.stop)
        os.environ.pop("GITHUB_REPOSITORY", None)

    def pin(self, **values):
        path = self.base / "pin.json"
        path.write_text(json.dumps({"format": 1, "url": URL, "bytes": 1234, "sha256": SHA, **values}))
        return path

    def empty(self):
        return self.pin(url=None, bytes=None, sha256=None)

    def decide(self, tag, tags, pin=None, event="release", prerelease="false"):
        return pages_snapshot.decide(event, tag, prerelease, tags, pin or self.pin())

    def test_the_highest_stable_release_with_a_pin_deploys(self):
        for tag, tags in (("v1.2.3", ["v1.2.3"]), ("v1.2.3", ["v1.0.0", "v1.2.3", "v1.2.2"]), ("v1.10.0", ["v1.9.9", "v1.10.0", "v1.2.0"]),
                          ("v2.0.0", ["v1.99.99", "v2.0.0"]), ("v1.2.3", ["v1.2.3", "v2.0.0-rc1", "V9.0.0", "demo-data-2026-12-20", "release-9.9.9"])):
            with self.subTest(tag=tag, tags=tags):
                self.assertEqual(self.decide(tag, tags), (True, None))

    def test_only_a_plain_stable_version_tag_is_a_release_to_deploy(self):
        for tag in ("V1.2.3", "v1.2.3-rc1", "v1.2.3-rc.1", "v1.2.3+build", "v1.2", "v1", "1.2.3", "v1.2.3.4", "vendor-x", "v", "", "demo-data-2026-12-20",
                    "v1.2.3$(touch pwned)", "v1.2.3`touch pwned`", "v1.2.3;id", "v1.2.3\n", "v1.2.3 ", " v1.2.3", "v１.2.3", "v1.2.3١",
                    "v1.2.3\n::error::injected"):
            with self.subTest(tag=tag):
                deploy, notice = self.decide(tag, [tag, "v1.2.3"])
                self.assertFalse(deploy)
                self.assertIn("not a vMAJOR.MINOR.PATCH release", notice)
                self.assertTrue(notice.isascii() and "\n" not in notice and "\r" not in notice, notice)

    def test_an_older_release_does_not_deploy_over_a_newer_one(self):
        for tag, tags in (("v1.2.3", ["v1.2.3", "v1.3.0"]), ("v1.2.9", ["v1.2.9", "v1.2.10"]), ("v1.9.9", ["v1.9.9", "v2.0.0"]),
                          ("v1.2.3", ["v1.2.3", "v1.2.4", "v1.0.0"])):
            with self.subTest(tag=tag):
                deploy, notice = self.decide(tag, tags)
                self.assertFalse(deploy)
                self.assertIn("not the highest", notice)
        # Prerelease candidates and other tags are not newer releases.
        self.assertEqual(self.decide("v1.2.3", ["v1.2.3", "v1.3.0-rc1", "v9.0.0-beta"]), (True, None))

    def test_a_prerelease_or_an_unknown_flag_does_not_deploy(self):
        deploy, notice = self.decide("v1.2.3", ["v1.2.3"], prerelease="true")
        self.assertFalse(deploy)
        self.assertIn("prerelease", notice)
        for flag in ("", "True", "1", "null"):
            with self.subTest(flag=flag), self.assertRaisesRegex(demo_export.ExportError, "prerelease flag"):
                self.decide("v1.2.3", ["v1.2.3"], prerelease=flag)

    def test_a_tag_missing_from_the_fetched_tags_fails(self):
        with self.assertRaisesRegex(demo_export.ExportError, "not among the fetched tags"):
            self.decide("v1.2.3", ["v1.0.0"])
        with self.assertRaisesRegex(demo_export.ExportError, "not among the fetched tags"):
            self.decide("v1.2.3", [])

    def test_the_trigger_must_be_a_release_or_a_manual_run(self):
        for event in ("push", "pull_request", "schedule", "workflow_run", "", "release_published"):
            with self.subTest(event=event), self.assertRaisesRegex(demo_export.ExportError, "does not run"):
                pages_snapshot.decide(event, "v1.2.3", "false", ["v1.2.3"], self.pin())

    def test_with_nothing_pinned_a_release_run_ends_with_a_notice_and_a_manual_run_fails(self):
        deploy, notice = self.decide("v1.2.3", ["v1.2.3"], pin=self.empty())
        self.assertFalse(deploy)
        self.assertIn("no data snapshot is pinned", notice)
        with self.assertRaisesRegex(demo_export.ExportError, "no data snapshot is pinned"):
            self.decide("", [], pin=self.empty(), event="workflow_dispatch", prerelease="")

    def test_a_partial_or_wrong_pin_fails_on_every_kind_of_run(self):
        pins = {"only a url": {"bytes": None, "sha256": None}, "only a hash": {"url": None, "bytes": None}, "only a size": {"url": None, "sha256": None},
                "no hash": {"sha256": None}, "no url": {"url": None}, "no size": {"bytes": None},
                "a short hash": {"sha256": SHA[:40]}, "an upper-case hash": {"sha256": SHA.upper()}, "another host": {"url": URL.replace("github.com", "example.org")},
                "an application release": {"url": URL.replace("demo-data-2026-12-20", "v1.0.0")}, "a zero size": {"bytes": 0},
                "a dot owner": {"url": URL.replace("kf6kjg", "..")}}
        for label, values in pins.items():
            for event, tag, prerelease in (("release", "v1.2.3", "false"), ("workflow_dispatch", "", "")):
                with self.subTest(label, event=event), self.assertRaises(demo_export.ExportError):
                    pages_snapshot.decide(event, tag, prerelease, ["v1.2.3"], self.pin(**values))
        garbage = self.base / "garbage.json"
        for text in ("not json", "[]", json.dumps({"format": 2, "url": None, "bytes": None, "sha256": None}),
                     json.dumps({"format": 1, "url": None, "bytes": None, "sha256": None, "extra": 1}), json.dumps({"format": 1})):
            garbage.write_text(text)
            for event, tag, prerelease in (("release", "v1.2.3", "false"), ("workflow_dispatch", "", "")):
                with self.subTest(text, event=event), self.assertRaises(demo_export.ExportError):
                    pages_snapshot.decide(event, tag, prerelease, ["v1.2.3"], garbage)
        with self.assertRaises(demo_export.ExportError):  # no pin file at all
            pages_snapshot.decide("release", "v1.2.3", "false", ["v1.2.3"], self.base / "missing.json")

    def test_a_pin_is_checked_only_after_the_tag_says_to_deploy(self):
        # A release that will not deploy anyway ends with a notice even when the pin is damaged: nothing is going to use it.
        partial = self.pin(sha256=None)
        for tag, tags in (("v1.2.3-rc1", ["v1.2.3-rc1"]), ("v1.2.3", ["v1.2.3", "v1.3.0"])):
            with self.subTest(tag=tag):
                self.assertFalse(self.decide(tag, tags, pin=partial)[0])

    def test_a_manual_run_ignores_the_release_fields_and_deploys_with_a_pin(self):
        self.assertEqual(pages_snapshot.decide("workflow_dispatch", "", "", [], self.pin()), (True, None))
        self.assertEqual(pages_snapshot.decide("workflow_dispatch", "v0.0.1", "true", ["v9.9.9"], self.pin()), (True, None))

    def test_the_gate_writes_the_output_and_a_notice_that_cannot_inject_a_command(self):
        output = self.base / "output"
        stdout = io.StringIO()
        with contextlib.redirect_stdout(stdout):
            self.assertTrue(pages_snapshot.gate("release", "v1.2.3", "false", self.pin(), output, tags=["v1.2.3"]))
            self.assertFalse(pages_snapshot.gate("release", "v1.2.3\n::set-output name=deploy::true", "false", self.pin(), output, tags=["v1.2.3"]))
            self.assertFalse(pages_snapshot.gate("release", "v1.2.3", "false", self.empty(), output, tags=["v1.2.3"]))
        self.assertEqual(output.read_text(), "deploy=true\ndeploy=false\ndeploy=false\n")
        lines = stdout.getvalue().splitlines()
        self.assertEqual(len(lines), 2)
        for line in lines:
            self.assertTrue(line.startswith("::notice title=Pages not deployed::"), line)
        with self.assertRaises(demo_export.ExportError):
            pages_snapshot.gate("release", "v1.2.3", "false", self.pin(sha256=None), output, tags=["v1.2.3"])
        self.assertEqual(output.read_text(), "deploy=true\ndeploy=false\ndeploy=false\n")  # a failure writes no output

    def git(self, *args):
        env = {**os.environ, "HOME": str(self.base), "GIT_CONFIG_GLOBAL": os.devnull, "GIT_CONFIG_SYSTEM": os.devnull}
        subprocess.run(["git", "-c", "commit.gpgsign=false", "-c", "user.name=t", "-c", "user.email=t@example.org", *args], cwd=self.base / "repo",
                       env=env, check=True, capture_output=True)

    def run_gate(self, event, tag, prerelease, pin, output):
        env = {**os.environ, "HOME": str(self.base), "GIT_CONFIG_GLOBAL": os.devnull, "GIT_CONFIG_SYSTEM": os.devnull}
        return subprocess.run([sys.executable, str(ROOT / "eng/pages_snapshot.py"), "gate", "--event", event, "--tag", tag, "--prerelease",
                               prerelease, "--pin", str(pin), "--output", str(output)], cwd=self.base / "repo", env=env, capture_output=True, text=True)

    def test_the_command_reads_the_checkouts_tags_and_never_runs_the_tag(self):
        (self.base / "repo").mkdir()
        self.git("init", "-q")
        self.git("commit", "-q", "--allow-empty", "-m", "x")
        for tag in ("v1.0.0", "v1.2.3", "v1.3.0-rc1", "demo-data-2026-12-20", "v1.2.3-x$(touch-pwned)"):
            self.git("tag", tag)
        output = self.base / "github-output"
        found = self.run_gate("release", "v1.2.3", "false", self.pin(), output)
        self.assertEqual((found.returncode, output.read_text(), found.stdout), (0, "deploy=true\n", ""), found.stderr)
        output.unlink()
        for tag in ("v1.2.3-x$(touch-pwned)", "v1.2.3$(touch pwned)", "v1.2.3`touch pwned`", "V1.2.3"):
            with self.subTest(tag=tag):
                found = self.run_gate("release", tag, "false", self.pin(), output)
                self.assertEqual(found.returncode, 0, found.stderr)
                self.assertTrue(found.stdout.startswith("::notice title=Pages not deployed::Release \""), found.stdout)
                self.assertEqual(output.read_text(), "deploy=false\n")
                self.assertFalse((self.base / "repo/pwned").exists())
                output.unlink()
        self.git("tag", "v1.4.0")
        found = self.run_gate("release", "v1.2.3", "false", self.pin(), output)
        self.assertEqual((found.returncode, output.read_text()), (0, "deploy=false\n"))
        self.assertIn("not the highest", found.stdout)
        output.unlink()
        found = self.run_gate("release", "v1.4.0", "false", self.empty(), output)
        self.assertEqual((found.returncode, output.read_text()), (0, "deploy=false\n"))
        self.assertIn("no data snapshot is pinned", found.stdout)
        output.unlink()
        found = self.run_gate("release", "v1.4.0", "false", self.pin(url=None), output)
        self.assertNotEqual(found.returncode, 0)
        self.assertIn("Refused", found.stderr)
        self.assertFalse(output.exists())
        found = self.run_gate("workflow_dispatch", "", "", self.empty(), output)
        self.assertNotEqual(found.returncode, 0)
        self.assertFalse(output.exists())


if __name__ == "__main__":
    unittest.main()
