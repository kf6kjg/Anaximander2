#!/usr/bin/env python3
"""Disposable HTTP and filesystem-boundary checks for the independent map demo."""
import base64
import contextlib
import gzip
import hashlib
import http.client
import http.server
import importlib.util
import io
import json
import os
import re
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import threading
import unittest
from unittest import mock
from urllib.parse import urljoin
from unittest.mock import Mock

import demo
import demo_live
import demo_regions


class DemoTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="anax-demo-test-")
        self.root = Path(self.temp.name) / "public"
        self.root.mkdir()
        self.image = b"public image bytes"
        self.name = "map-1-1000-1001-objects.png"
        (self.root / self.name).write_bytes(self.image)
        self.private = Path(self.temp.name) / "private.toml"
        self.private.write_bytes(b"operator secrets")
        (self.root / "operator.toml").write_bytes(b"also private")
        (self.root / "raw").mkdir()
        (self.root / "raw/map-1-1000-1001-objects.png").write_bytes(b"cache")
        self.server = demo.DemoServer(("127.0.0.1", 0), demo.MapSource(self.root))
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join()
        self.temp.cleanup()

    def request(self, path, method="GET", headers=None):
        connection = http.client.HTTPConnection("127.0.0.1", self.server.server_port, timeout=5)
        try:
            connection.request(method, path, headers=headers or {})
            response = connection.getresponse()
            return response.status, dict(response.getheaders()), response.read()
        finally:
            connection.close()

    def test_public_map_and_head(self):
        status, headers, data = self.request("/tiles/" + self.name)
        self.assertEqual((status, data), (200, self.image))
        self.assertEqual(headers["Content-Type"], "image/png")
        self.assertEqual(headers["X-Content-Type-Options"], "nosniff")
        self.assertEqual(headers["Cache-Control"], "no-cache")
        status, headers, data = self.request("/tiles/" + self.name, "HEAD")
        self.assertEqual((status, data), (200, b""))
        self.assertEqual(int(headers["Content-Length"]), len(self.image))

    def test_large_sample_catalog_and_incremental_region_state(self):
        source = demo.MapSource(sample_regions=10_000)
        source.sample.clock = lambda: source.sample.started
        catalog = source.catalog()
        self.assertEqual(len(catalog["regions"]), 10_000)
        first = catalog["regions"][0]
        self.assertFalse(first["online"])
        self.assertEqual(source.sample.changes(0)["regionChanges"], [])

        source.sample.clock = lambda: source.sample.started + 2
        changes = source.sample.changes(catalog["sampleRevision"])
        self.assertEqual(changes["sampleRevision"], 1)
        self.assertLessEqual(len(changes["regionChanges"]), 1250)
        self.assertIn(dict(x=first["x"], y=first["y"], online=True, users=1), changes["regionChanges"])
        last = catalog["regions"][-1]
        self.assertTrue(source.image(last["file"]).startswith(b"\x89PNG"))
        with self.assertRaises(FileNotFoundError):
            source.image("map-1-1100-1100-objects.png")

    def test_both_viewer_routes_and_static_connection_policy(self):
        root = self.request("/")
        classic = self.request("/classic")
        self.assertEqual((root[0], classic[0]), (200, 200))
        self.assertEqual(root[2], classic[2])
        self.assertIn("connect-src 'self';", classic[1]["Content-Security-Policy"])
        self.assertEqual(json.loads(self.request("/api/demo")[2]), {"gridAuthority": None, "live": None})
        for path in ("/classic-view.js", "/leaflet-view.js", "/live-subscriber.js", "/destination.js"):
            self.assertEqual(self.request(path)[0], 200)
        self.assertEqual(self.request("/live-host/Program.cs")[0], 404)

    def test_starts_with_one_configured_subscriber_origin(self):
        endpoint = demo.relay_endpoint("wss://[::1]:6480/anax/live/v1/subscriber")
        self.server.options.update(gridAuthority=demo.grid_authority("http://Grid.example:8002/"),
                                   live={"url": endpoint, "synthetic": False, "focus": []})
        with demo.DemoServer(("127.0.0.1", 0), self.server.source, self.server.options) as server:
            self.assertEqual(server.connect_sources, "'self' wss://[::1]:6480")
        self.assertEqual(json.loads(self.request("/api/demo")[2]), {
            "gridAuthority": "grid.example:8002",
            "live": {"url": endpoint, "synthetic": False, "focus": []},
        })
        for unsafe in ("ws://user@example/live/v1/subscriber", "ws://example;bad/live/v1/subscriber",
                       "ws://example/live/v1/producer", "wss://example/live/v1/subscriber?key=value",
                       "ws://[fe80::1%25eth0]/live/v1/subscriber"):
            with self.assertRaises(ValueError, msg=unsafe):
                demo.relay_endpoint(unsafe)
        with self.assertRaises(ValueError):
            demo.grid_authority("https://grid.example/private")

    def test_the_map_title_is_the_name_the_grid_gives_itself(self):
        info = "<gridinfo><gridnick>x</gridnick><gridname> Anax Showcase </gridname></gridinfo>"
        self.assertEqual(demo_live.parse_grid_name(info.encode()), "Anax Showcase")
        self.assertEqual(demo_live.parse_grid_name("<gridinfo><gridname>Île &amp; mer</gridname></gridinfo>".encode()), "Île & mer")
        for bad in (b"", b"not xml", b"<gridinfo/>", b"<html><gridname>x</gridname></html>", b"<gridinfo><gridname>  </gridname></gridinfo>",
                    ("<gridinfo><gridname>" + "a" * 101 + "</gridname></gridinfo>").encode(), "<gridinfo><gridname>a\u202eb</gridname></gridinfo>".encode(),
                    b'<!DOCTYPE gridinfo [<!ENTITY a "b">]><gridinfo><gridname>&a;</gridname></gridinfo>', info.encode("utf-16"),
                    info.encode() + b" " * demo_live.GRID_INFO_BYTES):
            with self.subTest(bad=bad[:60]):
                self.assertIsNone(demo_live.parse_grid_name(bad))

        class Grid(http.server.BaseHTTPRequestHandler):
            def do_GET(self):
                self.server.asked.append(self.path)
                self.send_response(302 if self.server.moved else 200)
                self.send_header("Location", "/elsewhere")
                self.end_headers()
                self.wfile.write(info.encode())

            def log_message(self, *args):
                pass

        with http.server.HTTPServer(("127.0.0.1", 0), Grid) as grid:
            grid.asked, grid.moved = [], False
            threading.Thread(target=grid.serve_forever, daemon=True).start()
            origin = f"http://127.0.0.1:{grid.server_port}/"
            self.assertEqual(demo_live.grid_name(origin), "Anax Showcase")
            grid.moved = True
            self.assertIsNone(demo_live.grid_name(origin), "a redirect is not followed")
            self.assertEqual(grid.asked, ["/get_grid_info"] * 2)
            grid.shutdown()
        self.assertIsNone(demo_live.grid_name(origin, timeout=1), "a grid that is down")
        self.assertIsNone(demo_live.grid_name(None))
        self.assertEqual(demo.MapSource(self.root, title="Anax Showcase").catalog()["title"], "Anax Showcase")
        self.assertEqual(demo.MapSource(self.root).catalog()["title"], "Local grid")

    def test_validators_and_conditional_requests(self):
        status, headers, _ = self.request("/tiles/" + self.name)
        self.assertTrue(headers["ETag"].startswith('"'))
        self.assertIn("GMT", headers["Last-Modified"])
        for conditional in ({"If-None-Match": headers["ETag"]},
                            {"If-None-Match": "W/" + headers["ETag"]},
                            {"If-Modified-Since": headers["Last-Modified"]}):
            connection = http.client.HTTPConnection("127.0.0.1", self.server.server_port, timeout=5)
            connection.request("GET", "/tiles/" + self.name, headers=conditional)
            response = connection.getresponse()
            self.assertEqual((response.status, response.read()), (304, b""), conditional)
            connection.close()
        # A changed validator, or a replaced file, sends the new bytes.
        connection = http.client.HTTPConnection("127.0.0.1", self.server.server_port, timeout=5)
        connection.request("GET", "/tiles/" + self.name, headers={"If-None-Match": '"other"'})
        self.assertEqual(connection.getresponse().status, 200)
        connection.close()

    def write_ring(self, *positions, header="anaximander-ocean-ring 2"):
        lines = [header, "scheme 0 PNG map-{Z}-{X}-{Y}-objects", "key 0 ABCDEF"]
        lines += [f"{x},{y} 128 0 0" for x, y in positions] + ["not a ring line", "../../etc,5 1 0 0"]
        (self.root / demo.RING_MANIFEST).write_text("\n".join(lines) + "\n")

    def test_ring_tiles_are_ocean_imagery_not_regions(self):
        (self.root / "map-1-999-1001-objects.png").write_bytes(b"ring")
        (self.root / "map-2-998-1000-objects.png").write_bytes(b"zoom")
        (self.root / "ocean.png").write_bytes(b"ocean")
        self.write_ring((999, 1001))
        catalog = json.loads(self.request("/api/map")[2])
        self.assertEqual([(r["x"], r["y"]) for r in catalog["regions"]], [(1000, 1001)])
        self.assertEqual(catalog["ringTiles"], 1)
        self.assertEqual(sum(1 for t in catalog["tiles"] if t.get("ring")), 1)
        self.assertIn("map-1-999-1001-objects.png", [t["file"] for t in catalog["tiles"]])
        self.assertIsNone(catalog["ringWarning"])
        self.assertEqual(json.loads(self.request("/api/regions")[2])["regions"][0]["x"], 1000)
        # Ring and zoom tiles and the ocean are served as images; the record never is.
        for name in ("map-1-999-1001-objects.png", "map-2-998-1000-objects.png", "ocean.png"):
            self.assertEqual(self.request("/tiles/" + name)[0], 200, name)
        for path in ("/tiles/" + demo.RING_MANIFEST, "/" + demo.RING_MANIFEST, "/tiles/%2Eanaximander.ocean-ring",
                     "/api/" + demo.RING_MANIFEST):
            self.assertEqual(self.request(path)[0], 404, path)
        with self.assertRaises(FileNotFoundError):
            demo.open_public(self.root, demo.RING_MANIFEST)
        self.assertNotIn(demo.RING_MANIFEST, json.dumps(catalog))

    def test_ring_record_is_read_defensively(self):
        (self.root / "map-1-999-1001-objects.png").write_bytes(b"ring")
        self.write_ring((999, 1001), header="anaximander-ocean-ring 9")
        catalog = json.loads(self.request("/api/map")[2])
        self.assertEqual(len(catalog["regions"]), 2)  # not understood: nothing hidden on a guess
        self.assertIn("not recognised", catalog["ringWarning"])
        (self.root / demo.RING_MANIFEST).unlink()
        self.assertIsNone(json.loads(self.request("/api/map")[2])["ringWarning"])  # absent is normal
        (self.root / demo.RING_MANIFEST).symlink_to(self.private)
        self.assertEqual(demo.read_ring(self.root)[0], set())
        (self.root / demo.RING_MANIFEST).unlink()
        (self.root / demo.RING_MANIFEST).mkdir()
        self.assertEqual(demo.read_ring(self.root)[0], set())

    def test_registered_region_beats_a_stale_ring_line_and_unrendered_regions_are_listed(self):
        (self.root / "map-1-999-1001-objects.png").write_bytes(b"newly a region")
        self.write_ring((999, 1001))
        metadata = Mock()
        metadata.read.return_value = {"regions": [
            dict(x=999, y=1001, name="Newcomer", online=True, users=2, rating="PG"),
            dict(x=1005, y=1005, name="Not yet drawn", online=False, users=0, rating=None)]}
        self.server.source.metadata = metadata
        regions = json.loads(self.request("/api/map")[2])["regions"]
        by = {(r["x"], r["y"]): r for r in regions}
        self.assertEqual(by[(999, 1001)]["name"], "Newcomer")
        self.assertIsNone(by[(1005, 1005)]["file"])
        self.assertEqual(by[(1000, 1001)]["name"], None)  # a tile the database does not know
        self.assertEqual(len(regions), 3)

    def test_offline_member_without_location_is_placed_by_the_lookup_file(self):
        member = "5d8a2c10-0000-4000-8000-0000000c0009"
        (self.root / "by_uuid").mkdir()
        (self.root / "by_uuid" / member).write_text("1022,1000")
        (self.root / "map-1-1022-1000-objects.png").write_bytes(b"placeholder")
        metadata = Mock()
        metadata.read.return_value = {"regions": [], "unlocated": [
            dict(id=member, name=None, rating="Mature"),
            dict(id="00000000-0000-4000-8000-000000000002", name="Lost", rating=None),  # no lookup file
            dict(id="../../private.toml", name="Hostile", rating=None)]}
        self.server.source.metadata = metadata
        body = self.request("/api/map")[2]
        regions = {(r["x"], r["y"]): r for r in json.loads(body)["regions"]}
        offline = regions[(1022, 1000)]
        self.assertEqual((offline["online"], offline["users"], offline["rating"], offline["name"]),
                         (False, 0, "Mature", None))
        self.assertEqual(offline["file"], "map-1-1022-1000-objects.png")
        self.assertEqual(len(regions), 2)  # the tile of 1000,1001 is a region the database does not know
        self.assertNotIn(member.encode(), body)  # the id stays inside the launcher
        self.assertNotIn(member.encode(), self.request("/api/regions")[2])
        self.assertEqual(self.request("/tiles/by_uuid/" + member)[0], 404)

    def test_lookup_file_is_read_defensively(self):
        member = "5d8a2c10-0000-4000-8000-0000000c0009"
        folder = self.root / "by_uuid"
        folder.mkdir()
        path = folder / member
        for text, expected in (("10,20", (10, 20)), ("10,20\n", (10, 20)), ("16777216,1", None), ("-1,2", None),
                               ("1,2,3", None), ("x,y", None), ("1, 2", None), ("1" * 70 + ",2", None), ("", None)):
            path.write_text(text)
            self.assertEqual(demo.read_lookup(self.root, member), expected, text)
        path.unlink()
        path.symlink_to(self.private)
        self.assertIsNone(demo.read_lookup(self.root, member))
        path.unlink()
        os.mkfifo(path)
        self.assertIsNone(demo.read_lookup(self.root, member))
        path.unlink()
        folder.rmdir()
        folder.symlink_to(self.root, target_is_directory=True)
        (self.root / member).write_text("1,2")
        self.assertIsNone(demo.read_lookup(self.root, member))
        for hostile in ("../private.toml", "", None, "a/b", member + "/x"):
            self.assertIsNone(demo.read_lookup(self.root, hostile))

    def test_catalog_is_public_and_refreshes(self):
        catalog = json.loads(self.request("/api/map")[2])
        self.assertEqual(catalog["regions"], [dict(z=1, x=1000, y=1001, file=self.name)])
        self.assertNotIn(str(self.root), json.dumps(catalog))
        (self.root / "map-2-1001-1001-objects.jpg").write_bytes(b"unaligned")
        (self.root / "map-9-1000-1000-objects.jpg").write_bytes(b"invalid zoom")
        (self.root / "map-1-1002-1001-objects.jpg").write_bytes(b"new")
        catalog = json.loads(self.request("/api/map")[2])
        self.assertEqual(len(catalog["regions"]), 2)
        self.assertEqual(len(catalog["tiles"]), 2)

    def test_paths_private_files_and_methods(self):
        for path in ("/", "/app.js", "/vendor/leaflet/leaflet.js", "/vendor/leaflet/LICENSE"):
            self.assertEqual(self.request(path)[0], 200)
        for path in ("/tiles/../private.toml", "/tiles/%2e%2e/private.toml", "/tiles/%2Fetc%2Fpasswd",
                     "/tiles/raw/" + self.name, "/tiles/operator.toml", "/tiles/" + self.name + "%00",
                     "/tiles/%FF", "/tiles/..%5cprivate.toml", "/vendor/leaflet/../../demo.py",
                     "/api/../demo.py", "/.vscode/settings.json", "/tiles/", "/demo.py"):
            with self.subTest(path=path):
                self.assertEqual(self.request(path)[0], 404)
        self.assertEqual(self.request("/tiles/" + self.name, "POST")[0], 501)
        self.assertEqual((self.root / self.name).read_bytes(), self.image)

    def test_symlinks_and_nonregular_files_are_not_served(self):
        tile = self.root / self.name
        tile.unlink()
        tile.symlink_to(self.private)
        self.assertEqual(self.request("/tiles/" + self.name)[0], 404)
        self.assertEqual(json.loads(self.request("/api/map")[2])["tiles"], [])
        tile.unlink()
        os.mkfifo(tile)
        self.assertEqual(self.request("/tiles/" + self.name)[0], 404)
        link = self.root / "nested"
        link.symlink_to(self.root, target_is_directory=True)
        with self.assertRaises(OSError):
            demo.open_public(self.root, "nested/operator.toml")

    def test_read_survives_atomic_replacement(self):
        with demo.open_public(self.root, self.name) as old:
            pending = self.root / "replacement.tmp"
            pending.write_bytes(b"new tile")
            pending.replace(self.root / self.name)
            self.assertEqual(old.read(), self.image)
        self.assertEqual(self.request("/tiles/" + self.name)[2], b"new tile")

    def test_configured_filename_and_sample(self):
        (self.root / "region_1_22_33.PNG").write_bytes(self.image)
        source = demo.MapSource(self.root, "region_{Z}_{X}_{Y}")
        self.assertEqual(source.catalog()["regions"][0]["x"], 22)
        with source.image("region_1_22_33.PNG") as stream:
            self.assertEqual(stream.read(), self.image)
        (self.root / "sea.png").write_bytes(b"ocean image")
        source = demo.MapSource(self.root, ocean="sea")
        self.assertEqual(source.catalog()["ocean"], "sea.png")
        with source.image("sea.png") as stream:
            self.assertEqual(stream.read(), b"ocean image")
        for pattern in ("../{Z}-{X}-{Y}", "{Z}-{Z}-{X}-{Y}", "{Z}-{X}", "{Z}-{X}-{Y}-{oops}"):
            with self.assertRaises(ValueError):
                demo.MapSource(self.root, pattern)
        self.assertEqual(len(demo.MapSource().catalog()["regions"]), 16)
        image = demo.MapSource().image("map-3-1000-1000-objects.png")
        self.assertTrue(image.startswith(b"\x89PNG\r\n\x1a\n"))
        self.assertEqual(self.private.read_bytes(), b"operator secrets")

    def test_default_port_falls_back_when_busy(self):
        busy = demo.listen(demo.MapSource(), None)
        other = demo.listen(demo.MapSource(), None)
        try:
            self.assertNotEqual(busy.server_port, other.server_port)
        finally:
            busy.server_close()
            other.server_close()

    def test_host_binds_the_named_address_and_refuses_a_hostname(self):
        self.assertEqual(demo.bind_address("10.42.0.43"), "10.42.0.43")
        for bad in ("localhost", "example.com", "::1", "10.42.0", ""):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                demo.bind_address(bad)
        with demo.listen(demo.MapSource(), 0, None, None, "127.0.0.2") as server:
            self.assertEqual(server.server_address[0], "127.0.0.2")

    def test_vendored_leaflet_hashes(self):
        root = demo.WEB / "vendor/leaflet"
        for entry in json.loads((root / "provenance.json").read_text())["files"]:
            self.assertEqual(hashlib.sha256((root / entry["file"]).read_bytes()).hexdigest(), entry["sha256"])

    def write_tileset(self, *names):
        folder = self.root / "3d"
        folder.mkdir(exist_ok=True)
        (folder / "tileset.json").write_bytes(b'{"asset":{"version":"1.1"}}')
        for name in names:
            (folder / name).write_bytes(b"glTF" + name.encode())
        return folder

    def test_3d_tiles_are_served_read_only_with_the_viewer_contract_headers(self):
        tile = "1-1000-1001-0123456789abcdef.glb"
        folder = self.write_tileset(tile, "7-960-960-fedcba9876543210.glb", "1-1000-1001-structure-fedcba9876543210.glb")
        status, headers, data = self.request("/3d/tileset.json")
        self.assertEqual((status, data), (200, b'{"asset":{"version":"1.1"}}'))
        self.assertEqual(headers["Content-Type"], "application/json")
        self.assertEqual(headers["Cache-Control"], "no-cache")  # replaced in place: always revalidated
        status, headers, data = self.request("/3d/" + tile)
        self.assertEqual((status, data), (200, b"glTF" + tile.encode()))
        self.assertEqual(headers["Content-Type"], "model/gltf-binary")
        self.assertEqual(headers["Cache-Control"], "public, max-age=31536000, immutable")  # content-addressed name
        self.assertEqual(headers["X-Content-Type-Options"], "nosniff")
        self.assertEqual(self.request("/3d/7-960-960-fedcba9876543210.glb")[0], 200)
        # A structure content (ADR 0060) is served like a terrain one.
        status, headers, _ = self.request("/3d/1-1000-1001-structure-fedcba9876543210.glb")
        self.assertEqual((status, headers["Cache-Control"]), (200, "public, max-age=31536000, immutable"))
        # A plant content (ADR 0080) too.
        (folder / "1-1000-1001-plants-fedcba9876543210.glb").write_bytes(b"glTF plants")
        status, headers, _ = self.request("/3d/1-1000-1001-plants-fedcba9876543210.glb")
        self.assertEqual((status, headers["Cache-Control"]), (200, "public, max-age=31536000, immutable"))
        # The one plain ocean tile (ADR 0078): a glb named by its hash, served like a terrain content.
        (folder / "ocean-0123456789abcdef.glb").write_bytes(b"glTF ocean")
        status, headers, _ = self.request("/3d/ocean-0123456789abcdef.glb")
        self.assertEqual((status, headers["Cache-Control"]), (200, "public, max-age=31536000, immutable"))
        # The look file of ADR 0064: JSON, content-addressed.
        (folder / "environment-00112233445566aa.json").write_bytes(b'{"format":"anaximander-aerial"}')
        status, headers, data = self.request("/3d/environment-00112233445566aa.json")
        self.assertEqual((status, data), (200, b'{"format":"anaximander-aerial"}'))
        self.assertEqual((headers["Content-Type"], headers["Cache-Control"]), ("application/json", "public, max-age=31536000, immutable"))
        # The water normal map of ADR 0068: a PNG, content-addressed.
        (folder / "water-normal-00112233445566aa.png").write_bytes(b"\x89PNG normal")
        status, headers, data = self.request("/3d/water-normal-00112233445566aa.png")
        self.assertEqual((status, data), (200, b"\x89PNG normal"))
        self.assertEqual((headers["Content-Type"], headers["Cache-Control"]), ("image/png", "public, max-age=31536000, immutable"))
        status, headers, data = self.request("/3d/" + tile, "HEAD")
        self.assertEqual((status, data), (200, b""))
        self.assertEqual(int(headers["Content-Length"]), len(b"glTF" + tile.encode()))
        # Conditional requests keep the policy on a 304.
        for path, policy in (("/3d/tileset.json", "no-cache"), ("/3d/" + tile, "public, max-age=31536000, immutable")):
            etag = self.request(path)[1]["ETag"]
            connection = http.client.HTTPConnection("127.0.0.1", self.server.server_port, timeout=5)
            connection.request("GET", path, headers={"If-None-Match": etag})
            response = connection.getresponse()
            self.assertEqual((response.status, response.read(), response.getheader("Cache-Control")), (304, b"", policy))
            connection.close()
        # A replaced index is read afresh and an opened reader keeps its bytes.
        with demo.open_public(self.root, "3d/tileset.json") as old:
            pending = folder / "tileset.json.tmp"
            pending.write_bytes(b'{"asset":{"version":"1.1"},"n":2}')
            pending.replace(folder / "tileset.json")
            self.assertEqual(old.read(), b'{"asset":{"version":"1.1"}}')
        self.assertIn(b'"n":2', self.request("/3d/tileset.json")[2])

    def test_3d_index_and_tiles_are_gzipped_only_for_clients_that_accept_it(self):
        tile = "1-1000-1001-0123456789abcdef.glb"
        folder = self.write_tileset()
        body = b"glTF" + bytes(range(256)) * 40  # 10 KB, compressible
        (folder / tile).write_bytes(body)
        index = b'{"asset":{"version":"1.1"},"root":{"children":[' + b'{"geometricError":0},' * 200 + b'{}]}}'
        (folder / "tileset.json").write_bytes(index)
        for path, plain, mime, policy in (("/3d/" + tile, body, "model/gltf-binary", "public, max-age=31536000, immutable"),
                                          ("/3d/tileset.json", index, "application/json", "no-cache")):
            status, headers, data = self.request(path)  # no Accept-Encoding: the file as it is
            self.assertEqual((status, data, headers.get("Content-Encoding")), (200, plain, None))
            self.assertEqual(headers["Vary"], "Accept-Encoding")
            status, zipped, packed = self.request(path, headers={"Accept-Encoding": "br, gzip;q=0.8"})
            self.assertEqual((status, zipped.get("Content-Encoding"), zipped["Vary"]), (200, "gzip", "Accept-Encoding"))
            self.assertEqual(gzip.decompress(packed), plain)
            self.assertLess(len(packed), len(plain) // 2)
            self.assertEqual(int(zipped["Content-Length"]), len(packed))
            self.assertEqual((zipped["Content-Type"], zipped["Cache-Control"], zipped["X-Content-Type-Options"]), (mime, policy, "nosniff"))
            self.assertNotEqual(zipped["ETag"], headers["ETag"])  # a representation of its own
            # HEAD agrees with GET, and a client that refuses gzip gets the plain file.
            head = self.request(path, "HEAD", {"Accept-Encoding": "gzip"})
            self.assertEqual((head[0], head[2], int(head[1]["Content-Length"]), head[1]["ETag"]), (200, b"", len(packed), zipped["ETag"]))
            for refusal in ("identity", "gzip;q=0", "br"):
                self.assertEqual(self.request(path, headers={"Accept-Encoding": refusal})[2], plain, refusal)
            # Each representation revalidates against its own validator, with the same cache policy on the 304.
            for etag, accept in ((zipped["ETag"], "gzip"), (headers["ETag"], "identity")):
                status, again, empty = self.request(path, headers={"If-None-Match": etag, "Accept-Encoding": accept})
                self.assertEqual((status, empty, again["Cache-Control"], again["Vary"]), (304, b"", policy, "Accept-Encoding"))
            self.assertEqual(self.request(path, headers={"If-None-Match": zipped["ETag"], "Accept-Encoding": "identity"})[0], 200)
        # Replacing the index serves the new bytes, never the old compressed ones.
        pending = folder / "tileset.json.tmp"
        pending.write_bytes(index.replace(b"1.1", b"1.2"))
        pending.replace(folder / "tileset.json")
        self.assertEqual(gzip.decompress(self.request("/3d/tileset.json", headers={"Accept-Encoding": "gzip"})[2]), index.replace(b"1.1", b"1.2"))
        # Tiny files, images and files over the window are left alone.
        (folder / "tileset.json").write_bytes(b'{"asset":{"version":"1.1"}}')
        status, headers, data = self.request("/3d/tileset.json", headers={"Accept-Encoding": "gzip"})
        self.assertEqual((data, headers.get("Content-Encoding"), headers.get("Vary")), (b'{"asset":{"version":"1.1"}}', None, None))
        status, headers, data = self.request("/tiles/" + self.name, headers={"Accept-Encoding": "gzip"})
        self.assertEqual((data, headers.get("Content-Encoding"), headers.get("Vary")), (self.image, None, None))

    def test_the_gzip_cache_is_bounded_and_keeps_the_most_recent_bodies(self):
        cache = demo.GzipCache(limit=300)
        first = cache.get("a", lambda: b"a" * 1000)
        self.assertEqual(gzip.decompress(first), b"a" * 1000)
        self.assertIs(cache.get("a", lambda: self.fail("a hit must not read the file again")), first)
        noise = [os.urandom(120) for _ in range(5)]
        for index, data in enumerate(noise):
            cache.get(index, lambda data=data: data)
        self.assertLessEqual(cache.size, 300 + len(gzip.compress(noise[-1])))
        self.assertIn(4, cache.items)
        self.assertNotIn("a", cache.items)

    def test_3d_refuses_everything_but_owned_names_and_never_writes(self):
        tile = "1-1000-1001-0123456789abcdef.glb"
        folder = self.write_tileset(tile)
        (folder / "operator.glb").write_bytes(b"not a content name")
        (folder / "1-1-1-0123456789abcde.glb").write_bytes(b"short hash")
        (folder / "1-1-1-0123456789ABCDEF.glb").write_bytes(b"upper hash")
        (folder / "1-1-1-structures-0123456789abcdef.glb").write_bytes(b"not the structure name")
        (folder / "1-1-1-0123456789abcdef-structure.glb").write_bytes(b"not the structure name")
        (folder / "ocean-0123456789abcde.glb").write_bytes(b"short hash")
        (folder / "ocean-plain-0123456789abcdef.glb").write_bytes(b"not the ocean name")
        (folder / "tileset.json.bak").write_bytes(b"backup")
        (folder / "environment-0123456789abcde.json").write_bytes(b"short hash")
        (folder / "environment-0123456789abcdef.json.tmp").write_bytes(b"temporary")
        (folder / "environment-0123456789abcdef.glb").write_bytes(b"wrong kind")
        (folder / "environment-fedcba9876543210.json").symlink_to(self.private)
        (folder / "water-normal-0123456789abcde.png").write_bytes(b"short hash")
        (folder / "water-normal-0123456789abcdef.jpg").write_bytes(b"wrong kind")
        (folder / "water-normal-fedcba9876543210.png").symlink_to(self.private)
        (folder / ".hidden.glb").write_bytes(b"hidden")
        (folder / "9-1-1-0123456789abcdef.glb.tmp").write_bytes(b"temporary")
        (folder / "1-2-3-0123456789abcdef.glb").mkdir()
        os.mkfifo(folder / "1-4-5-0123456789abcdef.glb")
        (folder / "1-6-7-0123456789abcdef.glb").symlink_to(self.private)
        hostile = ["/3d/", "/3d/operator.glb", "/3d/1-1-1-0123456789abcde.glb", "/3d/1-1-1-0123456789ABCDEF.glb",
                   "/3d/1-1-1-structures-0123456789abcdef.glb", "/3d/1-1-1-0123456789abcdef-structure.glb",
                   "/3d/ocean-0123456789abcde.glb", "/3d/ocean-plain-0123456789abcdef.glb",
                   "/3d/tileset.json.bak", "/3d/environment-0123456789abcde.json", "/3d/environment-0123456789abcdef.json.tmp",
                   "/3d/environment-0123456789abcdef.glb", "/3d/environment-fedcba9876543210.json", "/3d/.hidden.glb", "/3d/9-1-1-0123456789abcdef.glb.tmp",
                   "/3d/water-normal-0123456789abcde.png", "/3d/water-normal-0123456789abcdef.jpg", "/3d/water-normal-fedcba9876543210.png",
                   "/3d/1-2-3-0123456789abcdef.glb", "/3d/1-4-5-0123456789abcdef.glb", "/3d/1-6-7-0123456789abcdef.glb",
                   "/3d/../private.toml", "/3d/%2e%2e/private.toml", "/3d/..%2fprivate.toml", "/3d/..%5cprivate.toml",
                   "/3d/%2Fetc%2Fpasswd", "/3d/tileset.json%00", "/3d/tileset.json/", "/3d//tileset.json",
                   "/3d/tileset.json?x=1/../../private.toml/", "/3d/%FF", "/3d/raw/map-1-1000-1001-objects.png",
                   "/3d/" + self.name, "/3d/../" + self.name, "/tiles/3d/tileset.json", "/tiles/3d/" + tile]
        for path in hostile:
            with self.subTest(path=path):
                status = self.request(path)[0]
                self.assertTrue(status == 404 or (path.startswith("/3d/tileset.json?") and status == 200), (path, status))
        for method in ("POST", "PUT", "DELETE"):
            self.assertEqual(self.request("/3d/tileset.json", method)[0], 501, method)
        # A linked or non-directory 3d folder is never followed.
        (folder / "tileset.json").unlink()
        self.assertEqual(self.request("/3d/tileset.json")[0], 404)
        shutil_target = Path(self.temp.name) / "elsewhere"
        shutil_target.mkdir()
        (shutil_target / "tileset.json").write_bytes(b"outside")
        for entry in list(folder.iterdir()):
            if entry.is_dir() and not entry.is_symlink():
                entry.rmdir()
            else:
                entry.unlink()
        folder.rmdir()
        folder.symlink_to(shutil_target, target_is_directory=True)
        self.assertEqual(self.request("/3d/tileset.json")[0], 404)
        folder.unlink()
        folder.write_bytes(b"a file called 3d")
        self.assertEqual(self.request("/3d/tileset.json")[0], 404)
        self.assertEqual((shutil_target / "tileset.json").read_bytes(), b"outside")
        self.assertEqual(self.private.read_bytes(), b"operator secrets")

    def test_3d_is_absent_from_the_sample_and_the_page_and_engine_are_served(self):
        with demo.DemoServer(("127.0.0.1", 0), demo.MapSource()) as sample:
            thread = threading.Thread(target=sample.serve_forever, daemon=True)
            thread.start()
            try:
                connection = http.client.HTTPConnection("127.0.0.1", sample.server_port, timeout=5)
                connection.request("GET", "/3d/tileset.json")
                self.assertEqual(connection.getresponse().status, 404)
                connection.close()
            finally:
                sample.shutdown()
                thread.join()
        page = self.request("/3d")
        self.assertEqual(page[0], 200)
        self.assertEqual(page[1]["Content-Type"], "text/html; charset=utf-8")
        self.assertEqual(page[2], self.request("/view3d.html")[2])
        # ADR 0073: the page's one inline script is its import map; the policy names it by hash and allows no eval or WebAssembly, and no worker that is not a
        # file of this origin (ADR 0095: `script-src` decides where no `worker-src` is given, and no blob: or data: script is allowed).
        match = re.search(rb'<script type="importmap">(.*?)</script>', page[2], re.S)
        self.assertIsNotNone(match)
        self.assertEqual(len(re.findall(rb"<script(?![^>]*\bsrc=)", page[2])), 1, "the import map is the only inline script")
        digest = "sha256-" + base64.b64encode(hashlib.sha256(match[1]).digest()).decode()
        policy = page[1]["Content-Security-Policy"]
        self.assertIn(f"script-src 'self' '{digest}';", policy)
        self.assertIn("img-src 'self' data: blob:", policy)
        for forbidden in ("unsafe-eval", "wasm-unsafe-eval", "worker-src", "script-src 'self' 'unsafe-inline'"):
            self.assertNotIn(forbidden, policy)
        self.assertNotRegex(policy, r"(script|default)-src[^;]*(blob:|data:)")
        imports = json.loads(match[1])["imports"]
        self.assertEqual(set(imports), {"three", "three/addons/", "3d-tiles-renderer/three", "3d-tiles-renderer/three/plugins"})
        for target in imports.values():  # relative to the page, so the page also works under a subpath (ADR 0089)
            self.assertTrue(target.startswith(("./vendor/three/", "./vendor/3d-tiles-renderer/")), target)
        # Nothing else gets the hash or blob: images: the 2D pages, the scripts and the tiles keep the strict policy.
        for path in ("/", "/classic", "/app.js", "/vendor/leaflet/leaflet.js", "/api/demo", "/view3d-page.js", "/view3d.css", "/3d/tileset.json"):
            strict = self.request(path)[1].get("Content-Security-Policy")
            if strict is None:
                continue
            self.assertIn("script-src 'self';", strict, path)
            self.assertNotIn("eval", strict, path)
            self.assertNotIn("blob:", strict, path)
        for path in ("/view3d-app.js", "/view3d-page.js", "/view3d-engine.js", "/view3d-input.js", "/view3d-tiles.js", "/view3d-multicontent.js", "/view3d-logic.js",
                     "/view3d-controls.js", "/view3d-aerial.js", "/view3d-aerial-glsl.js", "/view3d-haze.js", "/view3d-skirt.js", "/view3d-skirt-glsl.js", "/view3d-wall.js", "/view3d-water-ray.js", "/view3d-ocean-looks.js", "/view3d-ocean-sides.js", "/view3d-water.js", "/view3d.css", "/view3d-presets.js", "/view3d-presets-page.js", "/view3d-stats.js",
                     "/view3d-programs.js", "/view3d-pictures.js", "/view3d-caustics.js", "/view3d-caustics-trace.js", "/view3d-caustics-worker.js", "/view3d-ktx2.js"):
            self.assertEqual(self.request(path)[0], 200, path)
            self.assertNotIn("eval", self.request(path)[1]["Content-Security-Policy"], path)
        # ADR 0096: the one file whose answer allows WebAssembly is the texture worker's, for itself alone: nothing else to load, no eval, no page.
        worker = self.request("/view3d-basis-worker.js")
        self.assertEqual((worker[0], worker[1]["Content-Security-Policy"]), (200, "default-src 'none'; script-src 'self' 'wasm-unsafe-eval'; connect-src 'self'"))
        for path in ("/view3d-basis-worker.js?x=1", "/view3d-basis-worker.js"):
            self.assertIn("'wasm-unsafe-eval'", self.request(path, "HEAD")[1]["Content-Security-Policy"], path)
        for path in ("/view3d-basis-worker.js/", "/x/view3d-basis-worker.js", "/3d?view3d-basis-worker.js"):
            self.assertNotIn("wasm", self.request(path)[1].get("Content-Security-Policy", ""), path)
        for path in ("/vendor/cesium/Cesium.js", "/Workers/x.js"):
            self.assertEqual(self.request(path)[0], 404, path)

    def test_the_policy_hash_follows_the_import_map_it_is_computed_from(self):
        with tempfile.TemporaryDirectory(prefix="anax-demo-web-") as web:
            source = (demo.WEB / "view3d.html").read_text()
            (Path(web) / "view3d.html").write_text(source.replace('"three": "./vendor/three/', '"three": "./vendor/three2/'))
            with mock.patch.object(demo, "WEB", Path(web)):
                changed = self.request("/3d")[1]["Content-Security-Policy"]
            (Path(web) / "view3d.html").write_text("<!doctype html><title>no import map</title>")
            with mock.patch.object(demo, "WEB", Path(web)):
                none = self.request("/3d")[1]["Content-Security-Policy"]
        original = self.request("/3d")[1]["Content-Security-Policy"]
        self.assertNotEqual(changed, original)
        self.assertIn("script-src 'self' 'sha256-", changed)
        self.assertIn("script-src 'self';", none, "a page with no import map gets no inline script at all")

    def test_the_texture_transcoder_is_the_recorded_one_and_served_with_its_licences(self):
        """ADR 0096: fetched by eng/vendor-basis.py like the engine, checked against the tracked hashes, and refused when it is another file."""
        notices = demo.ROOT / "third-party/BasisUniversal"
        record = json.loads((notices / "vendored-files.json").read_text())
        self.assertEqual((record["version"], record["license"], record["commit"]), ("2.50", "Apache-2.0", "9bebe16726b3a61c8c213eeee3b7cffb462ef34e"))
        self.assertTrue(record["source"].startswith("https://raw.githubusercontent.com/BinomialLLC/basis_universal/" + record["commit"] + "/"))
        hashes = {entry["file"]: entry["sha256"] for entry in record["files"]}
        self.assertEqual(set(hashes), {"basisu_module_st.wasm", "basisu_transcoder_module_st.wasm"})
        served = {name for name in demo.STATIC if name.startswith("vendor/basis/")}
        self.assertEqual(served, {"vendor/basis/" + name for name in ("basisu_transcoder_module_st.wasm", "LICENSE", "NOTICE", "Zstandard-LICENSE")})
        module = demo.WEB / "vendor/basis/basisu_transcoder_module_st.wasm"
        if not module.is_file():
            self.fail("The texture transcoder is not in eng/map-demo/vendor/basis. Run python3 eng/vendor-basis.py (mise run test:demo does it first).")
        status, headers, body = self.request("/vendor/basis/basisu_transcoder_module_st.wasm")
        self.assertEqual((status, headers["Content-Type"], hashlib.sha256(body).hexdigest()), (200, "application/wasm", hashes[module.name]))
        for name in ("LICENSE", "NOTICE", "Zstandard-LICENSE"):
            self.assertEqual(self.request("/vendor/basis/" + name)[2], (notices / name).read_bytes(), name)
        self.assertEqual(self.request("/vendor/basis/basisu_module_st.wasm")[0], 404, "the encoder is the server's")
        # The service's own copy of the hashes is the record's.
        code = (demo.ROOT / "Source/Anaximander/Tiles3D/BasisTextures.cs").read_text()
        for digest in hashes.values():
            self.assertIn(digest, code)

        spec = importlib.util.spec_from_file_location("vendor_basis", demo.ROOT / "eng/vendor-basis.py")
        vendor = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(vendor)
        with tempfile.TemporaryDirectory(prefix="anax-basis-") as temp, mock.patch("builtins.print"):
            root = Path(temp)
            with mock.patch.multiple(vendor, MODULES=root / "modules", PAGE=root / "page"):
                def refuse(*args, **kwargs):
                    raise OSError("no network in this test")
                with mock.patch.object(vendor.urllib.request, "urlopen", refuse), mock.patch.object(sys, "argv", ["vendor-basis.py"]):
                    with self.assertRaises(SystemExit) as failed:
                        vendor.main()
                    self.assertIn("network access once", str(failed.exception))
                with mock.patch.object(vendor.urllib.request, "urlopen", refuse), mock.patch.object(sys, "argv", ["vendor-basis.py", "--if-possible"]):
                    vendor.main()  # a message, and the build goes on
                self.assertFalse((root / "modules").exists() and any((root / "modules").iterdir()))
                # A download that ends early is a failed one, whether the connection says so or only the length does (the review of ADR 0096).
                class Cut(io.BytesIO):
                    def read(self, *args):
                        raise http.client.IncompleteRead(b"the first part", 1000)
                for body in (lambda *a, **k: Cut(), lambda *a, **k: io.BytesIO(b"the first part")):
                    with mock.patch.object(vendor.urllib.request, "urlopen", body):
                        with mock.patch.object(sys, "argv", ["vendor-basis.py", "--if-possible"]):
                            vendor.main()
                        with mock.patch.object(sys, "argv", ["vendor-basis.py"]), self.assertRaises(SystemExit) as failed:
                            vendor.main()
                        self.assertIn("could not be fetched (IncompleteRead)", str(failed.exception))
                    self.assertFalse((root / "modules").exists() and any((root / "modules").iterdir()))
                another = lambda *a, **k: io.BytesIO(bytes(max(entry["bytes"] for entry in record["files"])))
                with mock.patch.object(vendor.urllib.request, "urlopen", another), self.assertRaises(SystemExit) as failed:
                    vendor.install()
                self.assertIn("does not match", str(failed.exception))
                self.assertFalse((root / "modules").exists() and any((root / "modules").iterdir()))
                vendor.install(vendor.NOTICES / "modules")
                (root / "page" / "basisu_module_st.wasm").write_bytes(b"left over")
                with mock.patch.object(vendor.urllib.request, "urlopen", refuse):
                    vendor.install()  # in place: no network, and nothing but the page's files stays
                self.assertEqual({p.name for p in (root / "page").iterdir()}, {"basisu_transcoder_module_st.wasm", "LICENSE", "NOTICE", "Zstandard-LICENSE"})

    def require_engine(self):
        """The engine is fetched, not committed (ADR 0073): tests that need its files fail loudly, never pass silently without them."""
        if not (demo.WEB / "vendor/three/build/three.module.js").is_file() or not (demo.WEB / "vendor/3d-tiles-renderer/build/index.three.js").is_file():
            self.fail("three.js and 3DTilesRendererJS are not in eng/map-demo/vendor. Run python3 eng/vendor-three.py (mise run test:demo does it first).")

    def vendor_module(self):
        spec = importlib.util.spec_from_file_location("vendor_three", Path(demo.__file__).parent / "vendor-three.py")
        vendor = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(vendor)
        return vendor

    def test_the_fetched_engine_files_are_served_and_nothing_else_under_the_vendor_folder(self):
        self.require_engine()
        for path in ("/vendor/three/build/three.module.js", "/vendor/three/build/three.core.js", "/vendor/three/examples/jsm/loaders/GLTFLoader.js",
                     "/vendor/three/LICENSE", "/vendor/3d-tiles-renderer/build/index.three.js", "/vendor/3d-tiles-renderer/build/index.three-plugins.js",
                     "/vendor/3d-tiles-renderer/LICENSE"):
            self.assertEqual(self.request(path)[0], 200, path)
        self.assertEqual(self.request("/vendor/three/build/three.module.js", "HEAD")[1]["Content-Type"], "text/javascript; charset=utf-8")
        # Only the listed files: not the packages' other files, no escape.
        for path in ("/vendor/three/package.json", "/vendor/three/build/three.webgpu.js", "/vendor/three/examples/jsm/controls/OrbitControls.js",
                     "/vendor/3d-tiles-renderer/build/index.r3f.js", "/vendor/three/../leaflet/leaflet.js", "/vendor/three/%2e%2e/%2e%2e/demo.py",
                     "/vendor/three/", "/vendor/3d-tiles-renderer/build/", "/vendor/three/build/three.module.js.map"):
            self.assertEqual(self.request(path)[0], 404, path)

    def test_without_the_fetched_engine_every_2d_page_works_and_the_3d_page_still_answers(self):
        with tempfile.TemporaryDirectory(prefix="anax-demo-web-") as web:
            for name in ("index.html", "view3d.html", "app.js"):
                (Path(web) / name).write_bytes((demo.WEB / name).read_bytes())
            with mock.patch.object(demo, "WEB", Path(web)):
                for path in ("/", "/classic", "/3d", "/api/map"):
                    self.assertEqual(self.request(path)[0], 200, path)
                for path in ("/vendor/three/build/three.module.js", "/vendor/three/LICENSE", "/vendor/3d-tiles-renderer/build/index.three.js"):
                    self.assertEqual(self.request(path)[0], 404, path)  # a plain 404, never a 500
        self.assertIn(b"vendor-three.py", (demo.WEB / "view3d-app.js").read_bytes())  # the page says what to run

    def test_engine_pins_notices_and_recorded_hashes_are_tracked(self):
        vendor = self.vendor_module()
        self.assertEqual([package["name"] for package in vendor.PACKAGES], ["three", "3d-tiles-renderer"])
        for package, (title, version, licence, text) in zip(vendor.PACKAGES, (("three.js", "0.187.0", "MIT", "MIT License"),
                                                                              ("3DTilesRendererJS", "0.5.5", "Apache-2.0", "Apache License"))):
            record = json.loads(vendor.list_path(package).read_text())
            self.assertEqual((record["name"], record["version"], record["license"]), (title, version, licence))
            self.assertEqual((record["version"], record["npmIntegrity"]), (package["version"], package["integrity"]))
            self.assertTrue(package["integrity"].startswith("sha512-"))
            files = [entry["file"] for entry in record["files"]]
            self.assertEqual(files, sorted(files))
            self.assertEqual(set(files), set(package["keep"]))
            for entry in record["files"]:
                self.assertRegex(entry["sha256"], r"[0-9a-f]{64}")
                self.assertFalse(entry["file"].startswith(("/", "..")) or ".." in entry["file"].split("/"))
            self.assertEqual(vendor.recorded(package), {entry["file"]: entry["sha256"] for entry in record["files"]})
            notices = demo.ROOT / package["notices"]
            self.assertIn(text, (notices / "LICENSE").read_text())
            self.assertTrue((notices / "NOTICE.md").is_file())
            # The static list the server answers from is exactly the tracked list plus the licence.
            served = {name for name in demo.STATIC if name.startswith(f"vendor/{package['name']}/")}
            self.assertEqual(served, {f"vendor/{package['name']}/{entry['file']}" for entry in record["files"]} | {f"vendor/{package['name']}/LICENSE"})
            # The fetched folder is ignored by git, so it can never be committed by accident.
            ignored = subprocess.run(["git", "check-ignore", "-q", f"{package['target']}/{package['keep'][0]}"], cwd=demo.ROOT)
            self.assertEqual(ignored.returncode, 0)
        self.assertFalse((demo.ROOT / "third-party/CesiumJS").exists() or (demo.ROOT / "eng/vendor-cesium.py").exists(), "CesiumJS is gone (ADR 0073)")

    def test_the_fetched_engine_is_exactly_the_recorded_build_with_its_licence(self):
        self.require_engine()
        vendor = self.vendor_module()
        for package in vendor.PACKAGES:
            root = demo.ROOT / package["target"]
            record = json.loads(vendor.list_path(package).read_text())
            on_disk = {str(path.relative_to(root)) for path in root.rglob("*") if path.is_file()} - {"LICENSE"}
            self.assertEqual({entry["file"] for entry in record["files"]}, on_disk)  # nothing unrecorded, nothing missing
            for entry in record["files"]:
                self.assertEqual(hashlib.sha256((root / entry["file"]).read_bytes()).hexdigest(), entry["sha256"], entry["file"])
            self.assertEqual((root / "LICENSE").read_bytes(), (demo.ROOT / package["notices"] / "LICENSE").read_bytes())
            self.assertTrue(vendor.folder_matches(package, vendor.recorded(package)))  # what makes the fetch a no-op
        self.assertIn("REVISION = '187'", (demo.WEB / "vendor/three/build/three.core.js").read_text()[:200000])

    def test_every_import_of_the_page_resolves_to_a_served_file(self):
        """The import map and each module's relative imports name only files the server will send (a missing entry is a blank page)."""
        self.require_engine()
        page = self.request("/3d")[2]
        imports = json.loads(re.search(rb'<script type="importmap">(.*?)</script>', page, re.S)[1])["imports"]
        imports = {key: urljoin("/3d", target) for key, target in imports.items()}  # the map's addresses are relative to the page (ADR 0089)
        pending = [target for key, target in imports.items() if not key.endswith("/")] + ["/view3d-app.js"]
        seen = set()
        while pending:
            path = pending.pop()
            if path in seen:
                continue
            seen.add(path)
            status, _, body = self.request(path)
            self.assertEqual(status, 200, path)
            for found in re.finditer(r"""(?:^|[;\s}])(?:import|export)\s[^'"`;]*?from\s*['"]([^'"]+)['"]|import\s*\(\s*['"]([^'"]+)['"]""", body.decode(), re.M):
                name = found[1] or found[2]
                if found[2] and path.startswith("/vendor/"):
                    continue  # a library's lazy import of an optional part (the vector-tile plugin), never loaded by this page
                if name.startswith("."):
                    pending.append(urljoin(path, name))
                else:
                    key = next((k for k in sorted(imports, key=len, reverse=True) if name == k or (k.endswith("/") and name.startswith(k))), None)
                    self.assertIsNotNone(key, f"{path} imports {name}, which the import map does not name")
                    pending.append(imports[key] + name[len(key):] if key.endswith("/") else imports[key])
        self.assertGreater(len(seen), 12)

    def test_the_conventions_the_page_relies_on_are_documented_in_map_demo_md(self):
        """ADR 0071: the demo page is the reference client, so every output convention its code reads is named in docs/map-demo.md."""
        text = (demo.ROOT / "docs/map-demo.md").read_text()
        start = text.index("\n### 3D output conventions\n")
        ends = [at for at in (text.find("\n### ", start + 5), text.find("\n## ", start + 5)) if at > 0]
        section = text[start:min(ends) if ends else len(text)]
        sources = "".join((demo.WEB / name).read_text() for name in sorted(demo.STATIC) if name.startswith("view3d") and name.endswith(".js"))
        markers = {found.upper() for found in re.findall(r"_ANAX[A-Za-z]+", sources, re.I)}
        keys = set(re.findall(r"extras\??\.(\w+)", sources)) | set(re.findall(r"extras\??\.ocean\??\.(\w+)", sources))
        self.assertTrue({"_ANAXWATER", "_ANAXPANE"} <= markers and {"environment", "waterNormal", "ocean", "height"} <= keys, (markers, keys))
        for name in sorted(markers | keys):
            self.assertIn(name, section, f"{name} is read by the 3D page but not described in docs/map-demo.md, 3D output conventions")
        for name in ("EXT_structural_metadata", "contents", "tileset.json", "ANAX_MULTIPLE_CONTENTS", "Content-Security-Policy",
                     "Grid-metre frame", "boundingVolume.box", "Unlit display values", "NoColorSpace", "row 0 north"):
            self.assertIn(name, section)
        # The region leaf names the first view is fitted from, and every look-file field parseLookFile accepts.
        self.assertIn(r"/^1-([0-9]+)-([0-9]+)-[0-9a-f]{16}\.glb$/", (demo.WEB / "view3d-logic.js").read_text())
        self.assertIn("`1-<x>-<y>-<hash>.glb`", section)
        aerial = (demo.WEB / "view3d-aerial.js").read_text()
        lists = re.findall(r"keysAre\(\w+, \[([^\]]*)\]", aerial)
        fields = {field for found in lists for field in re.findall(r"'(\w+)'", found)} | set(re.findall(r"withWater \? \['(\w+)'\]", aerial))
        self.assertTrue({"format", "regions", "ext", "water", "fog", "glint", "cells"} <= fields, fields)
        row = next(line for line in section.splitlines() if line.startswith("| Look file fields"))
        for field in sorted(fields):
            self.assertIn(f"`{field}`", row, f"the look file field {field} is read by parseLookFile but not named in docs/map-demo.md")

    def test_database_metadata_is_projected_and_failures_are_unknown(self):
        metadata = Mock()
        metadata.read.return_value = {"regions": [dict(x=1000, y=1001, name="Harbor", online=False,
            users=0, rating="Adult", password="never public", agentUUID="never public")]}
        self.server.source.metadata = metadata
        status, _, body = self.request("/api/regions")
        self.assertEqual(status, 200)
        result = json.loads(body)
        self.assertEqual(result["regions"][0]["name"], "Harbor")
        self.assertFalse(result["regions"][0]["online"])
        self.assertNotIn(b"never public", body)
        metadata.read.return_value = {"regions": [], "warning": demo.MetadataReader.WARNING}
        result = json.loads(self.request("/api/regions")[2])
        self.assertIsNone(result["regions"][0]["online"])
        self.assertIsNone(result["regions"][0]["users"])
        self.assertEqual(result["metadataWarning"], demo.MetadataReader.WARNING)


UUID = re.compile(rb"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")
MEMBER = "5d8a2c10-0000-4000-8000-0000000c0009"
# A look file of the renderer's shape (AerialLookFile.cs), cut down: every field it writes, numbers only but for the format.
LOOK = {"format": "anaximander-aerial", "version": 1, "void": 0, "sky": [1, 2, 3],
        "looks": [{"ext": [1], "scatter": [2], "reach": 3, "light": [4], "tone": [5], "hdr": 6,
                   "water": {"fog": [1], "thick": 2, "reflect": [3], "lean": [4], "sun": [5], "glint": [6]}}],
        "regions": [{"x": 1000, "y": 1000, "floor": 0, "water": 20, "cells": [0, 4096]}]}


class ExportFixture(unittest.TestCase):
    """A rendered map folder, a database stand-in and the export's helpers, shared by the tests below (it has no tests of its own)."""

    def setUp(self):
        if not (demo.WEB / "vendor/three/build/three.module.js").is_file():
            self.fail("three.js and 3DTilesRendererJS are not in eng/map-demo/vendor. Run python3 eng/vendor-three.py (mise run test:demo does it first).")
        self.temp = tempfile.TemporaryDirectory(prefix="anax-export-test-")
        base = Path(self.temp.name)
        self.root = base / "maps"
        self.root.mkdir()
        self.private = base / "private.toml"
        self.private.write_bytes(b"operator secrets")
        for name in ("map-1-1000-1000-objects.png", "map-1-1001-1000-objects.png", "map-1-999-1000-objects.png", "map-2-1000-1000-objects.png",
                     "map-1-1022-1000-objects.png", "ocean.png"):
            (self.root / name).write_bytes(b"image " + name.encode())
        (self.root / "map-1-1003-1000-objects.png").symlink_to(self.private)  # a link is never a tile
        (self.root / demo.RING_MANIFEST).write_text("anaximander-ocean-ring 2\n999,1000 1 2 3\n")
        (self.root / ".hidden.png").write_bytes(b"hidden bytes")
        (self.root / "operator.toml").write_bytes(b"operator secrets")
        (self.root / "notes.txt").write_bytes(b"not a tile")
        (self.root / "raw").mkdir()
        (self.root / "raw/map-1-1000-1000-objects.png").write_bytes(b"raw cache bytes")
        (self.root / "by_uuid").mkdir()
        (self.root / "by_uuid" / MEMBER).write_text("1022,1000")
        tiles = self.root / "3d"
        tiles.mkdir()
        self.current = {"1-1000-1000-0123456789abcdef.glb", "1-1000-1000-structure-0123456789abcdef.glb", "1-1001-1000-plants-0123456789abcdef.glb",
                        "ocean-0123456789abcdef.glb", "environment-0123456789abcdef.json", "water-normal-0123456789abcdef.png"}
        for name in self.current - {"environment-0123456789abcdef.json"}:
            (tiles / name).write_bytes(b"tile " + name.encode())
        (tiles / "environment-0123456789abcdef.json").write_text(json.dumps(LOOK))
        # Superseded content-addressed files the index no longer names, and names the viewer never serves.
        for name in ("1-1000-1000-fedcba9876543210.glb", "environment-fedcba9876543210.json", "water-normal-fedcba9876543210.png", ".tileset.json.tmp", "notes.json"):
            (tiles / name).write_bytes(b"superseded bytes")
        self.index = {"asset": {"version": "1.1"}, "geometricError": 1024, "root": {
            "extras": {"anaximander": {"environment": "environment-0123456789abcdef.json", "waterNormal": "water-normal-0123456789abcdef.png", "ocean": {"height": 20}}},
            "boundingVolume": {"box": [0] * 12}, "geometricError": 512, "children": [
                {"contents": [{"uri": "1-1000-1000-0123456789abcdef.glb"}, {"uri": "1-1000-1000-structure-0123456789abcdef.glb"}]},
                {"content": {"uri": "1-1001-1000-plants-0123456789abcdef.glb"}},
                {"content": {"uri": "ocean-0123456789abcdef.glb"}, "extras": {"anaximander": {"kind": "ocean"}}}]}}
        self.write_index(self.index)
        self.metadata = Mock()
        self.metadata.read.return_value = {"regions": [
            dict(x=1000, y=1000, name="Harbor <b>", online=True, users=3, rating="General", password="never public", agentUUID="11111111-2222-3333-4444-555555555555"),
            dict(x=1001, y=1000, name="Reef", online=False, users=0, rating="Mature")],
            "unlocated": [dict(id=MEMBER, name="Lost Isle", rating="Adult")]}
        self.out = base / "site" / "Anaximander2"
        self.out.parent.mkdir()
        self.credits = [{"title": "Rock <script>alert(1)</script>", "author": "A. Author", "authorUrl": "https://example.org/a",
                         "sourceUrl": "https://example.org/rock", "licence": "CC BY 4.0", "licenceUrl": "https://creativecommons.org/licenses/by/4.0/",
                         "changes": "Recoloured"}]

    def tearDown(self):
        self.temp.cleanup()

    def write_index(self, index):
        (self.root / "3d/tileset.json").write_text(json.dumps(index))

    def export(self, **options):
        import demo_export
        source = demo.MapSource(self.root, metadata=options.pop("metadata", self.metadata))
        options = {"render_commit": "3a0c3d6", "rendered": "2026-12-20", "log": lambda *_: None, "allow_modified": True, **options}
        return demo_export.export_site(self.out, source, **options)

    def snapshot(self, folder):
        return sorted((str(p.relative_to(folder)), p.is_symlink() or p.is_file() and p.read_bytes()) for p in Path(folder).rglob("*"))

    def files(self):
        return {p.relative_to(self.out).as_posix() for p in self.out.rglob("*") if p.is_file() or p.is_symlink()}

    def assert_nothing_written(self):
        self.assertFalse(self.out.exists() and any(self.out.iterdir()), "the output directory was written")
        self.assertEqual([p.name for p in self.out.parent.iterdir() if p != self.out], [], "a staging folder was left behind")

    def refused(self, message, **options):
        """Export, expect a refusal naming `message`, and check that nothing was written and the map folder is unchanged."""
        import demo_export
        before = self.snapshot(self.root)
        with self.assertRaisesRegex(demo_export.ExportError, message):
            self.export(**options)
        self.assert_nothing_written()
        self.assertEqual(self.snapshot(self.root), before)


class ExportTests(ExportFixture):
    """The static export (ADR 0089): what a published snapshot may hold, checked on the written tree itself, not on the export's own records."""

    def test_the_exported_tree_holds_only_public_files(self):
        before = self.snapshot(self.root)
        self.export(credits=self.credits)
        self.assertEqual(self.snapshot(self.root), before, "the map folder was written")
        files = self.files()
        # No hidden name, no by_uuid, no link anywhere; no configuration or cache bytes.
        for name in files:
            self.assertFalse(any(part.startswith(".") or part == "by_uuid" for part in name.split("/")), name)
            self.assertFalse((self.out / name).is_symlink(), name)
            data = (self.out / name).read_bytes()
            for secret in (b"operator secrets", b"never public", b"raw cache bytes", b"not a tile", b"superseded bytes", b"hidden bytes"):
                self.assertNotIn(secret, data, name)
        # The tiles are exactly the catalog's (ring and zoom tiles and the ocean included) and nothing else.
        catalog = json.loads((self.out / "api/map.json").read_bytes())
        listed = {f"tiles/{t['file']}" for t in catalog["tiles"]} | {f"tiles/{catalog['ocean']}"}
        self.assertEqual({n for n in files if n.startswith("tiles/")}, listed)
        self.assertEqual(listed, {f"tiles/{n}" for n in ("map-1-1000-1000-objects.png", "map-1-1001-1000-objects.png", "map-1-999-1000-objects.png",
                                                         "map-2-1000-1000-objects.png", "map-1-1022-1000-objects.png", "ocean.png")})
        # 3D: the index and exactly what it names; every name in the exported index resolves to an exported file.
        exported_index = json.loads((self.out / "3d/tileset.json").read_bytes())
        named = set()
        def walk(node):
            if isinstance(node, dict):
                for key, value in node.items():
                    if key == "uri":
                        named.add(value)
                    walk(value)
            elif isinstance(node, list):
                for value in node:
                    walk(value)
        walk(exported_index)
        named |= {exported_index["root"]["extras"]["anaximander"][k] for k in ("environment", "waterNormal")}
        self.assertEqual({n for n in files if n.startswith("3d/")}, {"3d/tileset.json"} | {f"3d/{n}" for n in named})
        self.assertEqual(named, self.current)
        # The web files: the launcher's static list less the live modules, the pages, the notices, the API files, the build record, the credits.
        web = {n for n in files if not n.startswith(("tiles/", "3d/", "api/"))}
        expected_web = (demo.STATIC - {"index.html", "view3d.html"} - {"live-overlay.js", "live-subscriber.js", "live-wire.js", "demo-sprites.js", "server-sprites.js"}
                        | {"index.html", "map.html", "classic.html", "3d.html", "build.json", "credits.json", "credits.html", "vendor/three/NOTICE.md",
                           "vendor/3d-tiles-renderer/NOTICE.md", "vendor/basis/NOTICE.md", "vendor/leaflet/provenance.json"})
        self.assertEqual(web, expected_web)
        self.assertEqual({n for n in files if n.startswith("api/")}, {"api/demo.json", "api/map.json", "api/regions.json"})
        # No identifier in any JSON (nor in any page or image), and no presence: names, ratings and positions only.
        for name in files:
            if not name.startswith("vendor/") and not name.endswith((".js", ".css")):
                self.assertIsNone(UUID.search((self.out / name).read_bytes()), name)
        regions = {(r["x"], r["y"]): r for r in catalog["regions"]}
        self.assertEqual(regions[(1000, 1000)], dict(z=1, x=1000, y=1000, file="map-1-1000-1000-objects.png", name="Harbor <b>", rating="General"))
        self.assertEqual(regions[(1022, 1000)]["name"], "Lost Isle")  # placed by the lookup file, which is read and never copied
        for name in ("api/map.json", "api/regions.json"):
            text = (self.out / name).read_text()
            for key in ('"users"', '"online"', '"password"', '"agentUUID"', '"id"'):
                self.assertNotIn(key, text, name)
        self.assertEqual(json.loads((self.out / "api/demo.json").read_bytes()), {"gridAuthority": None, "live": None, "static": True, "credits": True})
        build = json.loads((self.out / "build.json").read_bytes())
        self.assertEqual((build["rendered"], build["renderCommit"], build["repository"]), ("2026-12-20", "3a0c3d6", "https://github.com/kf6kjg/Anaximander2"))
        # Each page carries the launcher's policy as a meta tag (connect-src 'self', the 3D page's import-map hash, no frame-ancestors), the static
        # marker, relative addresses only, and, with credits, a link to the credits page.
        for page, is_3d in (("map.html", False), ("classic.html", False), ("3d.html", True)):
            text = (self.out / page).read_text()
            policy = re.search(r'<meta http-equiv="Content-Security-Policy" content="([^"]*)">', text)[1]
            self.assertEqual(policy, demo.page_policy(is_3d, meta=True, page=text.encode()))
            self.assertIn("connect-src 'self';", policy)
            self.assertNotIn("frame-ancestors", policy)
            self.assertEqual("'sha256-" in policy, is_3d)
            self.assertLess(text.index("Content-Security-Policy"), text.index("<link"))
            self.assertIn('<meta name="anaximander-static-site" content="1">', text)
            self.assertIn('href="credits.html"', text, page)
            description = re.findall(r'<meta name="description" content="([^"]*)">', text)
            self.assertEqual(len(description), 1, page)
            self.assertIn("snapshot", description[0])
            self.assertNotIn("local", description[0].lower(), page)
            self.assertIsNone(re.search(r'(?:href|src)="/(?!/)', text), page)
        for page in ("index.html", "classic.html"):  # the 2D page reads its own address to know which view it is; without a front page it is the front page too
            self.assertEqual((self.out / page).read_bytes(), (self.out / "map.html").read_bytes())
        # The credits as checked, every value escaped, every link without opener or referrer.
        self.assertEqual(json.loads((self.out / "credits.json").read_bytes()), self.credits)
        page = (self.out / "credits.html").read_text()
        self.assertNotIn("<script>", page)
        self.assertIn("Rock &lt;script&gt;alert(1)&lt;/script&gt;", page)
        links = re.findall(r"<a [^>]*>", page)
        external = [link for link in links if 'href="https:' in link]
        self.assertEqual(len(external), 3)
        self.assertTrue(all('rel="noopener noreferrer"' in link for link in external), external)

    def test_without_credits_or_a_database_the_snapshot_has_no_names_and_no_credits_page(self):
        self.export(metadata=None)
        files = self.files()
        self.assertFalse({"credits.html", "credits.json"} & files)
        for page in ("index.html", "map.html", "classic.html", "3d.html"):
            self.assertNotIn("credits.html", (self.out / page).read_text())
        self.assertFalse(json.loads((self.out / "api/demo.json").read_bytes())["credits"])
        self.assertTrue(all(r["name"] is None for r in json.loads((self.out / "api/map.json").read_bytes())["regions"]))

    def test_refusals_write_nothing(self):
        import demo_export
        self.out.mkdir()
        (self.out / "existing").write_text("x")
        with self.assertRaisesRegex(demo_export.ExportError, "empty"):
            self.export()
        (self.out / "existing").unlink()
        self.assert_nothing_written()
        cases = []
        cases.append(("a superseded or missing file", lambda: (self.root / "3d/ocean-0123456789abcdef.glb").unlink(), "missing"))
        for hostile in ("../private.toml", "sub/1-1000-1000-0123456789abcdef.glb", "https://example.org/x.glb", "child.json", "tileset.json"):
            cases.append((hostile, lambda hostile=hostile: self.write_index({**self.index, "root": {**self.index["root"], "content": {"uri": hostile}}}), "not a file"))
        cases.append(("an unreadable ring record", lambda: (self.root / demo.RING_MANIFEST).write_text("anaximander-ocean-ring 9\n"), "not recognised"))
        cases.append(("an identifier in a name", lambda: self.metadata.read.return_value["regions"][1].update(name="Reef " + MEMBER), "identifier"))
        for label, damage, message in cases:
            with self.subTest(label):
                saved = self.snapshot(self.root)
                metadata = json.loads(json.dumps(self.metadata.read.return_value))
                damage()
                with self.assertRaisesRegex(demo_export.ExportError, message):
                    self.export()
                self.assert_nothing_written()
                self.write_index(self.index)
                (self.root / "3d/ocean-0123456789abcdef.glb").write_bytes(b"tile ocean-0123456789abcdef.glb")
                (self.root / demo.RING_MANIFEST).write_text("anaximander-ocean-ring 2\n999,1000 1 2 3\n")
                self.metadata.read.return_value = metadata
                self.assertEqual(self.snapshot(self.root), saved)
        failing = Mock()
        failing.read.return_value = {"regions": [], "warning": demo.MetadataReader.WARNING}
        with self.assertRaisesRegex(demo_export.ExportError, "Region details unavailable"):
            self.export(metadata=failing)
        self.assert_nothing_written()
        inside = self.out
        self.out = self.root / "site"
        with self.assertRaisesRegex(demo_export.ExportError, "outside the map folder"):
            self.export()
        self.assertFalse((self.root / "site").exists())
        self.out = inside
        with self.assertRaisesRegex(demo_export.ExportError, "render-commit"):
            self.export(render_commit="main")

    def run_export(self, *extra):
        return subprocess.run([sys.executable, str(Path(demo.__file__)), "--export", str(self.out), "--maps", str(self.root), "--render-commit", "3a0c3d6",
                               "--rendered", "2026-12-20", "--allow-modified", *extra], capture_output=True, text=True, timeout=120)

    def test_a_bad_credits_file_stops_the_export_before_anything_is_written(self):
        good = self.credits[0]
        def without(field):
            return [{k: v for k, v in good.items() if k != field}]
        cases = {
            "not JSON": b"[{",
            "not a list": json.dumps({"credits": [good]}).encode(),
            "an empty list": b"[]",
            "an entry that is not an object": json.dumps(["Rock by A. Author"]).encode(),
            "no author": json.dumps(without("author")).encode(),
            "no source URL": json.dumps(without("sourceUrl")).encode(),
            "no licence": json.dumps(without("licence")).encode(),
            "no licence URL": json.dumps(without("licenceUrl")).encode(),
            "no title": json.dumps(without("title")).encode(),
            "an empty author": json.dumps([{**good, "author": "  "}]).encode(),
            "an http: source": json.dumps([{**good, "sourceUrl": "http://example.org/rock"}]).encode(),
            "a javascript: author URL": json.dumps([{**good, "authorUrl": "javascript:alert(1)"}]).encode(),
            "a data: licence URL": json.dumps([{**good, "licenceUrl": "data:text/html,x"}]).encode(),
            "a URL with a password": json.dumps([{**good, "sourceUrl": "https://user:pw@example.org/"}]).encode(),
            "a URL with a space": json.dumps([{**good, "sourceUrl": "https://example.org/a b"}]).encode(),
            "a relative URL": json.dumps([{**good, "sourceUrl": "//example.org/rock"}]).encode(),
            "an unknown field": json.dumps([{**good, "note": "x"}]).encode(),
            "a repeated key": b'[{"title": "a", "title": "b", "author": "x", "sourceUrl": "https://e.org", "licence": "l", "licenceUrl": "https://e.org"}]',
            "a number for a title": json.dumps([{**good, "title": 5}]).encode(),
            "a right-to-left override in a title": json.dumps([{**good, "title": "Rock\u202egnp.exe"}]).encode(),
            "a zero-width space in an author": json.dumps([{**good, "author": "A.\u200bAuthor"}]).encode(),
            "a bidirectional isolate in a licence": json.dumps([{**good, "licence": "\u2066CC0\u2069"}]).encode(),
            "a byte-order mark in changes": json.dumps([{**good, "changes": "Recoloured\ufeff"}]).encode(),
            "a line separator in a title": json.dumps([{**good, "title": "Rock\u2028Two"}]).encode(),
            "a C1 control in an author": json.dumps([{**good, "author": "A\u0085Author"}]).encode(),
            "a right-to-left mark in a URL": json.dumps([{**good, "sourceUrl": "https://example.org/\u200frock"}]).encode(),
            "a lone surrogate": b'[{"title": "\\ud800", "author": "x", "sourceUrl": "https://e.org", "licence": "l", "licenceUrl": "https://e.org"}]',
        }
        path = Path(self.temp.name) / "credits.json"
        for label, raw in cases.items():
            with self.subTest(label):
                path.write_bytes(raw)
                result = self.run_export("--credits", str(path))
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("--credits", result.stderr)
                self.assertFalse(self.out.exists())
                self.assertEqual(list(self.out.parent.iterdir()), [])
        path.write_bytes(json.dumps(self.credits).encode())
        result = self.run_export("--credits", str(path), "--no-database")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertTrue((self.out / "credits.html").is_file())

    def test_the_cli_refuses_what_a_published_page_must_not_carry(self):
        for extra in (["--live"], ["--grid-url", "http://127.0.0.1:8002"], ["--relay-url", "ws://127.0.0.1:1/live/v1/subscriber"], ["--sample"], ["--port", "0"]):
            with self.subTest(extra=extra):
                result = self.run_export(*extra)
                self.assertNotEqual(result.returncode, 0)
                self.assertFalse(self.out.exists())

    def test_the_index_and_look_file_hold_only_what_the_renderer_writes(self):
        # Both are published byte for byte, so a field or a string the renderer does not write refuses the export, whatever it holds.
        look = self.root / "3d/environment-0123456789abcdef.json"
        extras = self.index["root"]["extras"]["anaximander"]
        cases = {
            "an operator's note in the look file": (look, {**LOOK, "secret": "operator notes"}, "field"),
            "a path in the look file": (look, {**LOOK, "regions": [{**LOOK["regions"][0], "x": "../../private.toml"}]}, "value"),
            "a bare identifier in the look file": (look, {**LOOK, "sky": ["1f2e3d4c5b6a7980aabbccddeeff0011"]}, "value"),
            "another format of look file": (look, {**LOOK, "format": "look"}, "value"),
            "an identifier field in the index": (None, {"region": "C0FFEE00111122223333444455556666"}, "field"),
            "a hyphenated identifier field in the index": (None, {"region": "c0ffee00-1111-2222-3333-444455556666"}, "field"),
            "a path under a known field": (None, {"ocean": {"height": 20, "source": "../../private.toml"}}, "value"),
            "text under a known field": (None, {"ocean": {"height": 20, "kind": "Operator notes"}}, "value"),
        }
        for label, (path, value, message) in cases.items():
            with self.subTest(label):
                if path is None:
                    self.write_index({**self.index, "root": {**self.index["root"], "extras": {"anaximander": {**extras, **value}}}})
                else:
                    path.write_text(json.dumps(value))
                self.refused(message)
                self.write_index(self.index)
                look.write_text(json.dumps(LOOK))
        # A string the renderer writes that is shaped like a bare 128-bit identifier, either case, is caught by the scan of the written JSON.
        for label, value in {"lower case": "c0ffee00111122223333444455556666", "upper case": "C0FFEE00111122223333444455556666"}.items():
            with self.subTest(f"a hyphenless identifier in a region name, {label}"):
                saved = json.loads(json.dumps(self.metadata.read.return_value))
                self.metadata.read.return_value["regions"][1]["name"] = f"Reef {value}"
                self.refused("identifier")
                self.metadata.read.return_value = saved
        with self.subTest("a hyphenless identifier as an ocean source"):
            self.write_index({**self.index, "root": {**self.index["root"], "extras": {"anaximander": {**extras, "ocean": {
                "height": 20, "kind": "plain", "source": "c0ffee00111122223333444455556666"}}}}})
            self.refused("identifier")
            self.write_index(self.index)
        # Longer hex runs (hashes, colour tables) are not identifiers.
        self.write_index({**self.index, "root": {**self.index["root"], "extras": {"anaximander": {**extras, "ocean": {
            "height": 20, "kind": "plain", "source": "ocean-" + "0123456789abcdef" * 3}}}}})
        self.export()
        self.assertIn(b"0123456789abcdef" * 3, (self.out / "3d/tileset.json").read_bytes())

    def test_a_named_file_that_is_a_link_or_not_a_served_name_is_refused_clearly(self):
        base = Path(self.temp.name)
        tiles = self.root / "3d"
        def relink(path):
            target = base / ("real-" + path.name)
            path.rename(target)
            path.symlink_to(target)
            return lambda: (path.unlink(), target.rename(path))
        for label, path in {"a linked 3d folder": tiles, "a linked tileset": tiles / "tileset.json",
                            "a linked glb": tiles / "1-1000-1000-0123456789abcdef.glb", "a linked look file": tiles / "environment-0123456789abcdef.json",
                            "a linked water normal map": tiles / "water-normal-0123456789abcdef.png"}.items():
            with self.subTest(label):
                restore = relink(path)
                try:
                    self.refused("is a link")
                finally:
                    restore()
        for hostile in ("%2e%2e/1-1000-1000-0123456789abcdef.glb", "%2E%2E%2Fprivate.toml", "/etc/passwd", "1-1000-1000-0123456789abcdef.glb?x=1",
                        "..\\1-1000-1000-0123456789abcdef.glb", "data:model/gltf-binary;base64,AA==", "file:///etc/passwd", 5, None):
            with self.subTest(hostile=hostile):
                self.write_index({**self.index, "root": {**self.index["root"], "content": {"uri": hostile}}})
                self.refused("not a file")
        self.write_index(self.index)
        self.export()

    def test_a_region_the_render_does_not_have_is_not_published(self):
        # The launcher lists a region the database knows but the render lacks; on a snapshot that would be who was online at export time.
        self.metadata.read.return_value["regions"].append(dict(x=2000, y=2000, name="Online but unrendered", online=True, users=4, rating="General"))
        self.export()
        regions = json.loads((self.out / "api/map.json").read_bytes())["regions"]
        self.assertTrue(regions)
        self.assertTrue(all(region["file"] for region in regions), regions)
        self.assertNotIn((2000, 2000), {(region["x"], region["y"]) for region in regions})
        for path in self.out.rglob("*.json"):
            self.assertNotIn(b"Online but unrendered", path.read_bytes(), path)

    def test_a_failed_rename_leaves_the_output_directory_as_it_was(self):
        import demo_export
        self.out.mkdir()
        with mock.patch.object(demo_export.os, "rename", side_effect=OSError("injected rename failure")):
            with self.assertRaisesRegex(OSError, "injected"):
                self.export()
        self.assertTrue(self.out.is_dir(), "the empty output directory was lost")
        self.assert_nothing_written()
        self.export()  # and the same directory still takes an export
        self.assertTrue((self.out / "index.html").is_file())

    def test_the_export_names_only_committed_code(self):
        import demo_export
        head = "3a0c3d617d79c6be7c53ed1af99d3b26307dd13b"
        def state(status, commit=head):
            return lambda *args: commit if args[0] == "rev-parse" else status
        for label, git in {"an uncommitted change": state(" M eng/map-demo/app.js"), "an untracked file": state("?? eng/map-demo/extra.js"),
                           "no readable commit": state("", None), "no git at all": lambda *args: None}.items():
            with self.subTest(label), mock.patch.object(demo_export, "git", git):
                self.refused("uncommitted", allow_modified=False)
                self.export(allow_modified=True)
                record = json.loads((self.out / "build.json").read_bytes())
                self.assertTrue(record["exportModified"])
                shutil.rmtree(self.out)
        with mock.patch.object(demo_export, "git", state("")):
            self.export(allow_modified=False)
        record = json.loads((self.out / "build.json").read_bytes())
        self.assertEqual((record["exportCommit"], record["exportModified"]), (head, False))
        # The launcher's flag is needed for a test export from this (possibly modified) checkout, and only with --export.
        result = subprocess.run([sys.executable, str(Path(demo.__file__)), "--sample", "--allow-modified", "--port", "0"], capture_output=True,
                                text=True, timeout=60)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("go with --export", result.stderr)

    def test_the_data_files_have_only_names_the_publisher_takes(self):
        import demo_export
        self.export(credits=self.credits)
        files = self.files() - set(demo_export.viewer_plan(self.credits))
        self.assertTrue(all(demo_export.data_name(name) for name in files), files)
        self.assertEqual({name for name in files if not name.startswith(("tiles/", "3d/"))},
                         {"api/demo.json", "api/map.json", "api/regions.json", "build.json", "credits.json"})
        self.assertIn("3d/tileset.json", files)
        # A tile name outside the published character set (a space here) is refused.
        shutil.rmtree(self.out)
        source = demo.MapSource(self.root, pattern="map {Z} {X} {Y}", metadata=self.metadata)
        (self.root / "map 1 1000 1000.png").write_bytes(b"image")
        with self.assertRaisesRegex(demo_export.ExportError, "not a name"):
            demo_export.export_site(self.out, source, render_commit="3a0c3d6", rendered="2026-12-20", allow_modified=True, log=lambda *_: None)
        self.assert_nothing_written()

    def test_the_launcher_serves_the_same_credits_page_only_when_given(self):
        with demo.DemoServer(("127.0.0.1", 0), demo.MapSource(self.root), credits=self.credits) as server:
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            try:
                def get(path):
                    connection = http.client.HTTPConnection("127.0.0.1", server.server_port, timeout=5)
                    connection.request("GET", path)
                    response = connection.getresponse()
                    return response.status, dict(response.getheaders()), response.read()
                status, headers, page = get("/credits.html")
                self.assertEqual((status, headers["Content-Type"]), (200, "text/html; charset=utf-8"))
                self.assertIn("frame-ancestors 'none'", headers["Content-Security-Policy"])  # the launcher keeps its headers
                self.assertIn(b"Rock &lt;script&gt;", page)
                self.assertEqual(json.loads(get("/credits.json")[2]), self.credits)
                self.assertEqual(json.loads(get("/api/demo")[2]), {"gridAuthority": None, "live": None, "credits": True})
            finally:
                server.shutdown()
                thread.join()


REAL_RUN = subprocess.run


def jpeg(width=800, height=500, extra=b"", tail=b"picture"):
    """The bytes of a JPEG's headers, as far as the export reads them: size and segments."""
    frame = b"\xff\xc0\x00\x11\x08" + height.to_bytes(2, "big") + width.to_bytes(2, "big") + b"\x03" + bytes(9)
    return b"\xff\xd8\xff\xe0\x00\x10JFIF\x00" + bytes(9) + extra + frame + b"\xff\xda\x00\x02" + tail


FRONT = """
title = "Anaximander <2>"
lead = "A map & more."
hero = {file = "palace.jpg", alt = "A \\"palace\\"", caption = "Aurora", at = "x=256381&y=258941&zoom=2.9&z=45&heading=0&pitch=-32"}
[[section]]
title = "Seen <b>whole</b>"
text = '''
One paragraph
on two lines.

<script>alert(1)</script>
'''
compare = {before = "old.jpg", after = "new.jpg", before_label = "Viewer", after_label = "Anaximander", alt = "The falls."}
[[section]]
title = "From above"
pictures = [{file = "falls.jpg", alt = "Falls", at2d = "x=259456&y=258432&zoom=1.5"}, {file = "palace.jpg", alt = "Palace"}]
[[faq]]
question = "Is it <safe>?"
answer = '''
Yes & [no <b>](https://example.org/?a=1&b=2).

See [the update](update-3.1.0.html) & [credits](credits.html), not [this].'''
"""
FOUR = """
[[section]]
title = "Four ways"
compare = {before = "old.jpg", after = "new.jpg", before_below = "falls.jpg", after_below = "palace.jpg", before_label = "Viewer", after_label = "Map", above_label = "Wire", below_label = "Done", alt = "A pier."}
"""
UPDATE = """
title = "The 3D update"
lead = "Now in 3D."
date = 2026-12-28
hero = {file = "palace.jpg", alt = "A palace"}
[[notes]]
title = "New"
items = ["A 3D map & more", "Partial updates"]
"""


class PagesTests(ExportFixture):
    """The publisher's own front page and update pages (ADR 0104, eng/demo_pages.py)."""

    def setUp(self):
        super().setUp()
        self.folder = Path(self.temp.name) / "pages"
        (self.folder / "pictures").mkdir(parents=True)
        (self.folder / "front.toml").write_text(FRONT)
        (self.folder / "update-3.1.0.toml").write_text(UPDATE)
        (self.folder / "update-3.0.10.toml").write_text(UPDATE.replace("The 3D update", "An older one"))
        for name in ("palace", "old", "new", "falls", "unused"):
            (self.folder / f"pictures/{name}.jpg").write_bytes(jpeg(tail=name.encode()))

    def export_pages(self, **options):
        import demo_pages
        pages, pictures = demo_pages.load_pages(self.folder)
        return self.export(pages=pages, pictures=pictures, **options)

    def test_the_pages_are_written_with_their_pictures_and_the_map_keeps_its_own_page(self):
        self.export(credits=self.credits)
        plain = self.files()
        shutil.rmtree(self.out)
        self.export_pages(credits=self.credits)
        self.assertEqual(self.files() - plain, {"pages.json", "pages.css", "pages.js", "update-3.1.0.html", "update-3.0.10.html",
                                                *(f"pictures/{name}.jpg" for name in ("palace", "old", "new", "falls"))})
        self.assertEqual((self.out / "map.html").read_bytes(), (self.out / "classic.html").read_bytes())
        front = (self.out / "index.html").read_text()
        self.assertNotIn("anaximander-static-site", front)
        self.assertNotIn("alert(1)</script>", front)
        self.assertIn("<h2>Seen &lt;b&gt;whole&lt;/b&gt;</h2><p>One paragraph on two lines.</p><p>&lt;script&gt;alert(1)&lt;/script&gt;</p>", front)
        self.assertIn('alt="A &quot;palace&quot;"', front)
        self.assertIn("<details><summary>Is it &lt;safe&gt;?</summary><p>Yes &amp; <a href=\"https://example.org/?a=1&amp;b=2\" rel=\"noopener noreferrer\">no &lt;b&gt;</a>.</p>"
                      "<p>See <a href=\"update-3.1.0.html\">the update</a> &amp; <a href=\"credits.html\">credits</a>, not [this].</p></details>", front)
        self.assertIn('href="#faq"', front)
        self.assertIn('href="3d.html#x=256381&amp;y=258941&amp;zoom=2.9&amp;z=45&amp;heading=0&amp;pitch=-32"', front)
        self.assertIn('href="map.html#x=259456&amp;y=258432&amp;zoom=1.5"', front)
        self.assertLess(front.index("update-3.1.0.html"), front.index("update-3.0.10.html"), "the newest update is first")
        update = (self.out / "update-3.1.0.html").read_text()
        self.assertIn("/releases/tag/v3.1.0", update)
        self.assertIn("<li>A 3D map &amp; more</li>", update)
        self.assertIn('href="./#faq"', update)
        self.assertNotIn("<details>", update, "an update shows only its own questions")
        for name in ("index.html", "update-3.1.0.html", "update-3.0.10.html"):
            text = (self.out / name).read_text()
            policy = re.search(r'<meta http-equiv="Content-Security-Policy" content="([^"]*)">', text)[1]
            self.assertIn("script-src 'self';", policy)
            self.assertNotIn("unsafe", policy)
            self.assertIn('href="credits.html"', text)
            local = {link.split("#")[0] for link in re.findall(r'(?:href|src)="([^"]*)"', text) if not link.startswith(("https://", "data:", "#"))}
            self.assertLessEqual(local - {"./"}, self.files(), name)

    def test_a_comparison_of_four_pictures_has_a_cut_each_way(self):
        import demo_pages
        path = self.folder / "update-3.1.0.toml"
        path.write_text(UPDATE + FOUR)
        self.export_pages()
        page = (self.out / "update-3.1.0.html").read_text()
        for file, alt in (("old", "Viewer, Wire"), ("new", "Map, Wire"), ("falls", "Viewer, Done"), ("palace", "Map, Done")):
            self.assertRegex(page, f'<img src="pictures/{file}.jpg" [^>]*alt="A pier. {alt}."')
        self.assertEqual(page.count('<input type="range"'), 2)
        raw = (self.out / "pages.json").read_bytes()
        self.assertEqual(demo_pages.pages_json(demo_pages.parse_pages(raw)), raw)
        self.assertNotIn('class="pair four"', (self.out / "index.html").read_text())
        for wrong, message in ((FOUR.replace('below_label = "Done", ', ""), "missing below_label"), (FOUR.replace("falls.jpg", "gone.jpg"), "is not there")):
            path.write_text(UPDATE + wrong)
            with self.assertRaisesRegex(demo_pages.PagesError, message):
                demo_pages.load_pages(self.folder)
        path.write_text(UPDATE + FOUR)
        (self.folder / "pictures/falls.jpg").write_bytes(jpeg(801))
        with self.assertRaisesRegex(demo_pages.PagesError, "differ in size"):
            demo_pages.load_pages(self.folder)

    def test_a_folder_that_is_not_this_shape_is_refused(self):
        import demo_pages
        exif = b"\xff\xe1\x00\x08Exif\x00\x00"
        cases = [
            ("front.toml", FRONT.replace("lead =", "leed ="), "unknown fields: leed"),
            ("front.toml", FRONT.replace("lead = \"A map & more.\"", ""), "missing lead"),
            ("front.toml", FRONT.replace("Seen", "Se\u202een"), "invisible"),
            ("front.toml", FRONT.replace("&pitch=-32", "&pitch=javascript"), "part of a map address"),
            ("front.toml", FRONT.replace("old.jpg", "../old.jpg"), "picture's name"),
            ("front.toml", FRONT.replace("old.jpg", "gone.jpg"), "is not there"),
            ("front.toml", "title = ", "is not TOML"),
            ("front.toml", FRONT.replace("question =", "query ="), "unknown fields: query"),
            ("front.toml", FRONT.replace("Is it <safe>?", ""), "faq 1: question"),
            ("front.toml", FRONT.replace("(https://example.org", "(http://example.org"), "must be an https"),
            ("front.toml", FRONT.replace("(https://example.org/?a=1&b=2)", "(javascript:alert)"), "must be an https"),
            ("front.toml", FRONT.replace("(https://example.org", "(https://user:word@example.org"), "no user name"),
            ("front.toml", FRONT.replace("(credits.html)", "(credits.html )"), "not .words..address."),
            ("front.toml", FRONT.replace("(credits.html)", "(../secret.html)"), "must be an https"),
            ("front.toml", FRONT.replace("(update-3.1.0.html)", "(update-9.9.9.html)"), "which is not there"),
            ("update-3.1.0.toml", UPDATE.replace("2026-12-28", "2026"), "date must be"),
            ("update-3.1.toml", UPDATE, "is not a page's name"),
            ("pictures/new.jpg", jpeg(801), "differ in size"),
            ("pictures/new.jpg", jpeg(extra=exif), "metadata"),
            ("pictures/new.jpg", jpeg(extra=b"\xff\xfe\x00\x06home"), "metadata"),
            ("pictures/new.jpg", jpeg(200), "pixels a side"),
            ("pictures/new.jpg", b"\x89PNG", "not a JPEG"),
        ]
        for name, content, message in cases:
            path = self.folder / name
            before = path.read_bytes() if path.exists() else None
            path.write_bytes(content if isinstance(content, bytes) else content.encode())
            with self.subTest(name=name, message=message), self.assertRaisesRegex(demo_pages.PagesError, message):
                demo_pages.load_pages(self.folder)
            path.unlink() if before is None else path.write_bytes(before)
        demo_pages.load_pages(self.folder)
        (self.folder / "pictures/new.jpg").unlink()
        (self.folder / "pictures/new.jpg").symlink_to(self.folder / "pictures/old.jpg")
        with self.assertRaisesRegex(demo_pages.PagesError, "not a regular file"):
            demo_pages.load_pages(self.folder)

    def test_the_published_text_makes_the_same_pages_again(self):
        import demo_pages
        self.export_pages()
        raw = (self.out / "pages.json").read_bytes()
        pages = demo_pages.parse_pages(raw)
        self.assertEqual(demo_pages.pages_json(pages), raw)
        with self.assertRaises(demo_pages.PagesError):
            demo_pages.parse_pages(raw.replace(b'"lead"', b'"html"', 1))


class FakeDotnet:
    """Stands in for `dotnet` (a build and the metadata helper); every other command, git included, runs for real. `build` and `read` are what
    the build and the helper do: None for success (the helper then prints `output`), or an exception to raise."""

    def __init__(self, output=None, build=None, read=None):
        self.output, self.build, self.read, self.calls = output, build, read, []

    def __call__(self, command, **options):
        if command[0] != "dotnet":
            return REAL_RUN(command, **options)
        self.calls.append(command)
        failure = self.build if command[1] == "build" else self.read
        if failure is not None:
            raise failure
        return subprocess.CompletedProcess(command, 0, "" if command[1] == "build" else json.dumps(self.output), "")


def helper_failure(returncode=1):
    """What the real helper does when the database cannot be read: it prints a warning document and exits 1 (its stderr names the driver's error)."""
    return subprocess.CalledProcessError(returncode, ["dotnet", "/private/helper.dll", "/private/anax.toml"], output="",
                                         stderr="Access denied for user 'root'@'10.9.8.7'")


SECRET_SIGNS = ("/private", "10.9.8.7", "root", "Access denied", "anax.toml", "x.cs", "CS1002")


class SavedRegionsTests(ExportFixture):
    """Region details saved beside a render (ADR 0089, amended 2026-12-21): the save command, the fallback order, the file's strict reading, the
    export's choice of source, what a snapshot may then hold, and the two failures told apart."""

    def setUp(self):
        super().setUp()
        self.config = self.root.parent / "anax.toml"  # a path only: the helper is a stand-in
        self.helper = self.metadata.read.return_value
        self.helper["regions"].append(dict(x=2000, y=2000, name="Online but undrawn", online=True, users=4, rating="General"))
        self.saved_file = self.root / demo_regions.FILE_NAME
        self.stale = [dict(x=1000, y=1000, name="Saved Harbor", rating="Adult"), dict(x=1001, y=1000, name=None, rating="PG")]

    def run_main(self, *argv, dotnet=None):
        """demo.main() with these arguments in this process; returns (status, everything printed, including the exit message)."""
        out, err = io.StringIO(), io.StringIO()
        status = 0
        env = {k: v for k, v in os.environ.items() if k != "ANAX_CONFIG"}
        with (mock.patch.object(sys, "argv", ["demo.py", *argv]), mock.patch.dict(os.environ, env, clear=True), contextlib.redirect_stdout(out),
              contextlib.redirect_stderr(err), mock.patch.object(demo.subprocess, "run", dotnet or FakeDotnet(self.helper))):
            try:
                demo.main()
            except SystemExit as stop:
                status = stop.code if isinstance(stop.code, int) else 1
                err.write("" if isinstance(stop.code, int) else str(stop.code))
        return status, out.getvalue() + err.getvalue()

    def save(self, dotnet=None):
        return self.run_main("--save-regions", "--maps", str(self.root), "--config", str(self.config), dotnet=dotnet)

    def write_saved(self, regions=None):
        demo_regions.write(self.root, self.stale if regions is None else regions)
        return self.saved_file.read_bytes()

    def folder_files(self):
        return sorted(p.name for p in self.root.iterdir())

    def launcher_catalog(self, *argv, dotnet=None):
        """The catalog the launcher would serve for these arguments (its server is replaced by one that stops at once), and what it printed."""
        taken = {}

        class Stop:
            server_port = 0

            def __enter__(self):
                return self

            def __exit__(self, *_):
                return False

            def serve_forever(self):
                raise KeyboardInterrupt

        def listen(source, *_):
            taken["catalog"] = source.catalog()  # while the stand-in dotnet is still in place
            return Stop()
        with mock.patch.object(demo, "listen", listen), mock.patch.object(demo.signal, "signal"):
            status, text = self.run_main("--maps", str(self.root), *argv, dotnet=dotnet)
        self.assertEqual(status, 0, text)
        return taken["catalog"], text

    def names(self, catalog):
        return {(r["x"], r["y"]): tuple(r.get(key) for key in ("name", "rating", "online", "users")) for r in catalog["regions"] if r["file"]}

    # --- the save command

    def test_save_writes_exactly_the_documented_document_for_the_drawn_regions(self):
        before = self.folder_files()
        status, text = self.save()
        self.assertEqual(status, 0, text)
        raw = self.saved_file.read_bytes()
        document = json.loads(raw)
        # Exact keys; the drawn regions only (the offline member is placed by its lookup file; the undrawn registration and the ring tile are not there).
        self.assertEqual(list(document), ["format", "regions"])
        self.assertEqual(document["format"], 1)
        self.assertEqual(document["regions"], [dict(x=1000, y=1000, name="Harbor <b>", rating="General"),
                                                dict(x=1001, y=1000, name="Reef", rating="Mature"),
                                                dict(x=1022, y=1000, name="Lost Isle", rating="Adult")])
        for region in document["regions"]:
            self.assertEqual(list(region), ["x", "y", "name", "rating"])
        for forbidden in (b"online", b"users", b"password", b"agentUUID", b"never public", MEMBER.encode(), b"Online but undrawn", b"host", b"unlocated"):
            self.assertNotIn(forbidden, raw)
        self.assertEqual(demo_regions.read(self.root), document["regions"])
        self.assertEqual(oct(self.saved_file.stat().st_mode & 0o777), "0o644")
        self.assertEqual(self.folder_files(), sorted(before + [demo_regions.FILE_NAME]), "a temporary file was left behind")
        self.assertIn("Saved the names and ratings of 3 of 3 drawn regions", text)
        self.save()  # saving again writes the same bytes
        self.assertEqual(self.saved_file.read_bytes(), raw)

    def test_a_failed_read_exits_non_zero_and_leaves_an_existing_file_untouched(self):
        old = self.write_saved()
        build_error = subprocess.CalledProcessError(1, ["dotnet", "build", "/private/x.csproj"], stderr="/private/x.cs(1): error CS1002")
        for label, dotnet, expected in (
                ("the database cannot be read", FakeDotnet(self.helper, read=helper_failure()), "the database could not be read"),
                ("the read times out", FakeDotnet(self.helper, read=subprocess.TimeoutExpired("dotnet", 15)), "the database could not be read"),
                ("dotnet is missing", FakeDotnet(self.helper, build=FileNotFoundError(2, "No such file", "/private/dotnet")), "dotnet was not found"),
                ("the helper does not build", FakeDotnet(self.helper, build=build_error), "the .NET metadata helper could not be built")):
            with self.subTest(label):
                status, text = self.save(dotnet)
                self.assertNotEqual(status, 0)
                self.assertIn("not saved", text)
                self.assertIn(expected, text)
                for sign in SECRET_SIGNS:
                    self.assertNotIn(sign, text.replace(str(self.config), ""))
                self.assertEqual(self.saved_file.read_bytes(), old)
                self.assertEqual([n for n in self.folder_files() if n.startswith(".regions")], [])

    def test_nothing_that_matches_the_render_is_not_saved(self):
        old = self.write_saved()
        self.helper["regions"], self.helper["unlocated"] = [dict(x=2000, y=2000, name="Elsewhere", rating="PG")], []
        status, text = self.save()
        self.assertNotEqual(status, 0)
        self.assertIn("none of the 3 drawn regions", text)
        self.assertEqual(self.saved_file.read_bytes(), old)

    def test_an_invalid_name_is_not_saved_and_the_write_is_atomic(self):
        old = self.write_saved()
        self.helper["regions"][1]["name"] = "Re‮ef"  # a right-to-left override
        status, text = self.save()
        self.assertNotEqual(status, 0)
        self.assertEqual(self.saved_file.read_bytes(), old)
        self.assertNotIn("Re‮ef", text)
        self.helper["regions"][1]["name"] = "Reef"
        # A failure before or while replacing leaves the old file and no temporary file.
        for target in ("os.replace", "os.fsync"):
            with self.subTest(target), mock.patch(f"demo_regions.{target}", side_effect=OSError("injected")):
                status, text = self.save()
                self.assertNotEqual(status, 0)
                self.assertEqual(self.saved_file.read_bytes(), old)
                self.assertEqual([n for n in self.folder_files() if n.startswith(".regions")], [])
        self.assertEqual(self.save()[0], 0)
        self.assertNotEqual(self.saved_file.read_bytes(), old)

    def test_the_save_command_takes_no_other_mode(self):
        base = ["--save-regions", "--maps", str(self.root), "--config", str(self.config)]
        for argv in (["--save-regions", "--maps", str(self.root)], ["--save-regions", "--config", str(self.config)], base + ["--no-database"],
                     base + ["--export", str(self.out), "--render-commit", "3a0c3d6"], base + ["--live"], base + ["--sample"], base + ["--port", "0"]):
            with self.subTest(argv):
                dotnet = FakeDotnet(self.helper)
                self.assertNotEqual(self.run_main(*argv, dotnet=dotnet)[0], 0)
                self.assertFalse(self.saved_file.exists())
                self.assertEqual(dotnet.calls, [])

    # --- reading the saved file, strictly

    def test_the_saved_file_is_checked_strictly(self):
        good = {"format": 1, "regions": [dict(x=1000, y=1000, name="Harbor", rating="PG")]}

        def region(**changes):
            return {"format": 1, "regions": [{**good["regions"][0], **changes}]}

        def raw(value):
            return json.dumps(value).encode()
        cases = {
            "not JSON": b"[{", "not UTF-8": b"\xff\xfe{}", "a list": b"[]", "no format": raw({"regions": []}), "format 2": raw({**good, "format": 2}),
            "format as text": raw({**good, "format": "1"}), "format true": raw({**good, "format": True}), "an extra top-level key": raw({**good, "saved": "today"}),
            "regions not a list": raw({"format": 1, "regions": {}}), "a region that is not an object": raw({"format": 1, "regions": ["Harbor"]}),
            "an online key": raw(region(online=True)), "a users key": raw(region(users=3)), "an id key": raw(region(id=MEMBER)),
            "a missing rating": raw({"format": 1, "regions": [dict(x=1, y=1, name="A")]}), "a missing name": raw({"format": 1, "regions": [dict(x=1, y=1, rating="PG")]}),
            "x as text": raw(region(x="1000")), "x true": raw(region(x=True)), "x negative": raw(region(x=-1)),
            "x as a float": b'{"format":1,"regions":[{"x":1000.0,"y":1,"name":"A","rating":null}]}',
            "x too large": raw(region(x=16777216)), "y null": raw(region(y=None)),
            "the same position twice": raw({"format": 1, "regions": [good["regions"][0], good["regions"][0]]}),
            "a repeated key": b'{"format":1,"format":1,"regions":[]}',
            "a repeated key in a region": b'{"format":1,"regions":[{"x":1,"x":2,"y":1,"name":null,"rating":null}]}',
            "an empty name": raw(region(name="")), "a name as a number": raw(region(name=5)), "a long name": raw(region(name="N" * 257)),
            "a NUL in a name": raw(region(name="Har\u0000bor")), "a newline in a name": raw(region(name="Har\nbor")), "a bidi override": raw(region(name="Har‮bor")),
            "a zero-width space": raw(region(name="Har​bor")), "a line separator": raw(region(name="Har bor")),
            "a private-use character": raw(region(name="Harbor")), "an unassigned character": raw(region(name="Har͸bor")),
            "a lone surrogate": b'{"format":1,"regions":[{"x":1,"y":1,"name":"\\ud800","rating":null}]}',
            "a BOM in a rating": raw(region(rating="P﻿G")), "a rating as a list": raw(region(rating=["PG"])), "an empty rating": raw(region(rating="")),
            "a long rating": raw(region(rating="R" * 33)),
        }
        for label, content in cases.items():
            with self.subTest(label):
                self.saved_file.write_bytes(content)
                with self.assertRaises(demo_regions.SavedRegionsError) as caught:
                    demo_regions.read(self.root)
                self.assertNotIn(str(self.root), str(caught.exception))
                self.assertNotIn("Har", str(caught.exception))
        with mock.patch.object(demo_regions, "MAX_REGIONS", 1):
            self.saved_file.write_bytes(raw({"format": 1, "regions": [dict(x=1, y=1, name="A", rating=None), dict(x=2, y=1, name="B", rating=None)]}))
            self.assertRaises(demo_regions.SavedRegionsError, demo_regions.read, self.root)
        with mock.patch.object(demo_regions, "MAX_FILE_BYTES", 40):
            self.saved_file.write_bytes(raw(good))
            self.assertRaises(demo_regions.SavedRegionsError, demo_regions.read, self.root)
        self.saved_file.write_bytes(raw({"format": 1, "regions": [dict(x=1, y=1, name="Ünïcode 港", rating=None)]}))  # a good, non-ASCII name is accepted
        self.assertEqual(demo_regions.read(self.root)[0]["name"], "Ünïcode 港")
        self.saved_file.unlink()
        self.assertIsNone(demo_regions.read(self.root))

    def test_a_link_a_folder_or_a_pipe_is_not_a_saved_file(self):
        good = self.write_saved()
        elsewhere = self.root.parent / "elsewhere.json"
        elsewhere.write_bytes(good)
        self.saved_file.unlink()
        self.saved_file.symlink_to(elsewhere)
        self.assertRaises(demo_regions.SavedRegionsError, demo_regions.read, self.root)
        self.saved_file.unlink()
        self.saved_file.mkdir()
        self.assertRaises(demo_regions.SavedRegionsError, demo_regions.read, self.root)
        self.saved_file.rmdir()
        os.mkfifo(self.saved_file)
        self.assertRaises(demo_regions.SavedRegionsError, demo_regions.read, self.root)
        self.saved_file.unlink()

    # --- the launcher: live first, then the saved details

    def test_the_launcher_prefers_a_live_read_and_falls_back_to_the_saved_details(self):
        self.write_saved()
        # The live read works: its names, with presence, and no notice.
        catalog, _ = self.launcher_catalog("--config", str(self.config))
        self.assertEqual(self.names(catalog)[(1000, 1000)], ("Harbor <b>", "General", True, 3))
        self.assertNotIn("metadataNotice", catalog)
        self.assertIsNone(catalog["metadataWarning"])
        # The database cannot be read: the saved names, presence unknown (null, never 0 or false), a notice saying why.
        catalog, text = self.launcher_catalog("--config", str(self.config), dotnet=FakeDotnet(self.helper, read=helper_failure()))
        names = self.names(catalog)
        self.assertEqual((names[(1000, 1000)], names[(1001, 1000)]), (("Saved Harbor", "Adult", None, None), (None, "PG", None, None)))
        self.assertEqual(names[(1022, 1000)], (None, None, None, None))  # not in the saved file: no details
        self.assertIsNone(catalog["metadataWarning"])
        self.assertIn("saved with this render; the database could not be read", catalog["metadataNotice"])
        self.assertNotIn("dotnet", catalog["metadataNotice"])
        self.assertIn("the database could not be read", text)
        # dotnet is missing: the saved names, and the notice says that instead.
        catalog, text = self.launcher_catalog("--config", str(self.config), dotnet=FakeDotnet(self.helper, build=FileNotFoundError(2, "x", "/private/dotnet")))
        self.assertEqual(self.names(catalog)[(1000, 1000)], ("Saved Harbor", "Adult", None, None))
        self.assertIn("dotnet was not found", catalog["metadataNotice"])
        self.assertNotIn("database", catalog["metadataNotice"])
        # No --config, or --no-database: the saved names, and dotnet is not asked at all.
        for argv in ([], ["--config", str(self.config), "--no-database"]):
            with self.subTest(argv):
                dotnet = FakeDotnet(self.helper)
                catalog, text = self.launcher_catalog(*argv, dotnet=dotnet)
                self.assertEqual(self.names(catalog)[(1000, 1000)], ("Saved Harbor", "Adult", None, None))
                self.assertEqual(catalog["metadataNotice"], demo.SavedDetails.SAVED_NOTICE + ".")
                self.assertEqual(dotnet.calls, [])

    def test_without_saved_details_the_launcher_is_as_before(self):
        # A failing read and nothing saved: the failure's own warning (the two told apart), no notice.
        catalog, _ = self.launcher_catalog("--config", str(self.config), dotnet=FakeDotnet(self.helper, read=helper_failure()))
        self.assertEqual(catalog["metadataWarning"], demo.MetadataReader.WARNING)
        catalog, _ = self.launcher_catalog("--config", str(self.config), dotnet=FakeDotnet(self.helper, build=FileNotFoundError(2, "x", "/private/dotnet")))
        self.assertEqual(catalog["metadataWarning"], demo.MetadataReader.HELPER_WARNING)
        # No --config and nothing saved: no details at all.
        catalog, _ = self.launcher_catalog()
        self.assertEqual(set(self.names(catalog).values()), {(None, None, None, None)})
        self.assertIsNone(catalog["metadataWarning"])
        self.assertNotIn("metadataNotice", catalog)

    def test_an_invalid_saved_file_is_ignored_with_a_warning_by_the_launcher(self):
        self.saved_file.write_text('{"format": 1, "regions": [{"x": 1, "y": 1, "name": "Har\\u202ebor", "rating": null}]}')
        catalog, text = self.launcher_catalog("--no-database")
        self.assertIn("Saved region details (regions.json) ignored", text)
        self.assertNotIn("Har", text)
        self.assertEqual(set(self.names(catalog).values()), {(None, None, None, None)})
        # With a live read that works the file is not needed, but the warning is still given.
        catalog, text = self.launcher_catalog("--config", str(self.config))
        self.assertIn("ignored", text)
        self.assertEqual(self.names(catalog)[(1000, 1000)][0], "Harbor <b>")

    def test_the_pages_get_the_saved_notice_as_their_warning_line_and_a_real_warning_wins(self):
        self.write_saved()
        source = demo.MapSource(self.root, metadata=demo.SavedDetails(None, demo_regions.read(self.root)))
        raw = source.catalog()
        self.assertIsNone(raw["metadataWarning"])
        shown = demo.page_catalog(dict(raw))
        self.assertEqual(shown["metadataWarning"], raw["metadataNotice"])
        self.assertNotIn("metadataNotice", shown)
        self.assertEqual(demo.page_catalog({"metadataWarning": "real", "metadataNotice": "saved"})["metadataWarning"], "real")
        with demo.DemoServer(("127.0.0.1", 0), source) as server:
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            try:
                for path in ("/api/map", "/api/regions"):
                    connection = http.client.HTTPConnection("127.0.0.1", server.server_port, timeout=5)
                    connection.request("GET", path)
                    response = connection.getresponse()
                    body = json.loads(response.read())
                    connection.close()
                    self.assertEqual(body["metadataWarning"], raw["metadataNotice"], path)
                    self.assertTrue(all(r["online"] is None and r["users"] is None for r in body["regions"]), path)
            finally:
                server.shutdown()
                thread.join()

    # --- the export: its source of names

    def export_cli(self, *argv, dotnet=None):
        return self.run_main("--export", str(self.out), "--maps", str(self.root), "--render-commit", "3a0c3d6", "--rendered", "2026-12-20",
                             "--allow-modified", *argv, dotnet=dotnet)

    def exported_names(self):
        return {(r["x"], r["y"]): (r["name"], r["rating"]) for r in json.loads((self.out / "api/map.json").read_bytes())["regions"]}

    def test_the_export_reads_the_database_with_config_and_never_falls_back_silently(self):
        self.write_saved()
        status, text = self.export_cli("--config", str(self.config))
        self.assertEqual(status, 0, text)
        self.assertEqual(self.exported_names()[(1000, 1000)], ("Harbor <b>", "General"))
        self.assertIn("read from the database", text)
        shutil.rmtree(self.out)
        for label, dotnet, expected in (("database", FakeDotnet(self.helper, read=helper_failure()), "the database could not be read"),
                                        ("helper", FakeDotnet(self.helper, build=FileNotFoundError(2, "x", "/private/dotnet")), "dotnet was not found")):
            with self.subTest(label):
                status, text = self.export_cli("--config", str(self.config), dotnet=dotnet)
                self.assertNotEqual(status, 0)
                self.assertIn("Export refused", text)
                self.assertIn(expected, text)
                self.assert_nothing_written()
                for sign in SECRET_SIGNS:
                    self.assertNotIn(sign, text.replace(str(self.config), ""))

    def test_the_export_without_config_uses_the_saved_details_or_positions_only(self):
        self.write_saved()
        dotnet = FakeDotnet(self.helper)
        status, text = self.export_cli(dotnet=dotnet)
        self.assertEqual(status, 0, text)
        self.assertEqual(self.exported_names()[(1000, 1000)], ("Saved Harbor", "Adult"))
        self.assertEqual(self.exported_names()[(1001, 1000)], (None, "PG"))
        self.assertIn("the details saved with the render", text)
        self.assertEqual(dotnet.calls, [], "the database was asked")
        shutil.rmtree(self.out)
        status, text = self.export_cli("--config", str(self.config), "--no-database", dotnet=dotnet)  # --no-database drops --config
        self.assertEqual((status, self.exported_names()[(1000, 1000)]), (0, ("Saved Harbor", "Adult")))
        shutil.rmtree(self.out)
        self.saved_file.unlink()
        status, text = self.export_cli()
        self.assertEqual(status, 0, text)
        self.assertEqual(set(self.exported_names().values()), {(None, None)})
        self.assertIn("positions and tiles only", text)

    def test_the_grids_name_is_saved_with_the_render_and_needs_no_grid_afterwards(self):
        argv = ("--save-regions", "--maps", str(self.root), "--config", str(self.config), "--grid-url", "http://127.0.0.1:8002/")
        with mock.patch("demo.grid_name", return_value="Pelican Grid") as asked:
            status, text = self.run_main(*argv)
            self.assertEqual(status, 0, text)
            asked.assert_called_once_with("http://127.0.0.1:8002/")
        document = json.loads(self.saved_file.read_bytes())
        self.assertEqual((list(document), document["grid"]), (["format", "grid", "regions"], "Pelican Grid"))
        self.assertIn("and the grid's name, Pelican Grid,", text)
        self.assertEqual(demo_regions.read_document(self.root), ("Pelican Grid", document["regions"]))
        self.assertNotIn(b"8002", self.saved_file.read_bytes())
        # The launcher: the saved name, and a running grid is not asked. The export: the same name, its own --title before it.
        self.assertEqual(demo.saved_details(self.root, None).grid, "Pelican Grid")
        self.assertEqual(self.export_cli()[0], 0)
        self.assertEqual(json.loads((self.out / "api/map.json").read_bytes())["title"], "Pelican Grid")
        shutil.rmtree(self.out)
        self.assertEqual(self.export_cli("--title", "Harbor days")[0], 0)
        self.assertEqual(json.loads((self.out / "api/map.json").read_bytes())["title"], "Harbor days")
        # Given by hand, no grid is asked; a grid that does not answer costs the names nothing.
        with mock.patch("demo.grid_name", return_value=None):
            self.assertEqual(self.run_main(*argv, "--title", "By hand")[0], 0)
            self.assertEqual(demo_regions.read_document(self.root)[0], "By hand")
            status, text = self.run_main(*argv)
            self.assertEqual(status, 0, text)
        self.assertIn("did not give its name", text)
        self.assertEqual(list(json.loads(self.saved_file.read_bytes())), ["format", "regions"])
        for bad in (None, "", " ".join("x" * 60), 5, "a\u202eb", ["x"]):
            with self.subTest(bad):
                self.saved_file.write_text(json.dumps({"format": 1, "grid": bad, "regions": []}))
                self.assertRaises(demo_regions.SavedRegionsError, demo_regions.read, self.root)

    def test_an_invalid_saved_file_refuses_an_export_that_would_use_it(self):
        self.saved_file.write_text('{"format": 1, "regions": [{"x": 1, "y": 1, "name": "Har\\u200bbor", "rating": null, "online": true}]}')
        status, text = self.export_cli()
        self.assertNotEqual(status, 0)
        self.assertIn("Export refused", text)
        self.assertIn("saved region details", text)
        self.assertNotIn("Har", text)
        self.assertNotIn(str(self.root), text)
        self.assert_nothing_written()
        # With --config the database is the source and the file is not read at all.
        self.assertEqual(self.export_cli("--config", str(self.config))[0], 0)

    def test_a_snapshot_never_holds_the_saved_file_presence_or_identifiers(self):
        self.write_saved()
        saved = self.saved_file.read_bytes()
        for argv in ((), ("--config", str(self.config))):
            with self.subTest(argv):
                status, text = self.export_cli(*argv)
                self.assertEqual(status, 0, text)
                files = self.files()
                self.assertNotIn(demo_regions.FILE_NAME, files)
                for name in files:
                    data = (self.out / name).read_bytes()
                    self.assertNotEqual(data, saved, name)
                    self.assertNotIn(saved.strip(), data, name)
                    self.assertFalse(UUID.search(data), name)
                    self.assertNotIn(b"Online but undrawn", data, name)
                    self.assertNotIn(b'"format":1,"regions"', data, name)
                for name in ("api/map.json", "api/regions.json"):
                    for region in json.loads((self.out / name).read_bytes())["regions"]:
                        self.assertEqual(set(region), {"z", "x", "y", "file", "name", "rating"}, name)
                self.assertNotIn(b"metadataNotice", (self.out / "api/map.json").read_bytes())
                self.assertIsNone(json.loads((self.out / "api/map.json").read_bytes())["metadataWarning"])
                shutil.rmtree(self.out)

    # --- the two failures, told apart

    def test_the_helper_and_the_database_fail_with_different_warnings_that_leak_nothing(self):
        helper_failures = {"dotnet is not on the PATH": FakeDotnet(build=FileNotFoundError(2, "No such file or directory", "dotnet")),
                           "the build fails": FakeDotnet(build=subprocess.CalledProcessError(1, ["dotnet", "build", "/private/x.csproj"],
                                                                                              stderr="/private/x.cs(3): error CS1002")),
                           "the build times out": FakeDotnet(build=subprocess.TimeoutExpired(["dotnet", "build", "/private/x.csproj"], 120)),
                           "dotnet disappears": FakeDotnet({"regions": []}, read=FileNotFoundError(2, "No such file", "/private/dotnet")),
                           "dotnet cannot run the helper": FakeDotnet({"regions": []}, read=helper_failure(150))}
        database_failures = {"the helper exits 1": FakeDotnet(read=helper_failure(1)),
                             "the read times out": FakeDotnet(read=subprocess.TimeoutExpired("dotnet", 15)),
                             "the output is not JSON": FakeDotnet("{not json")}  # json.dumps of a string is still JSON text: patched below
        seen = {}
        for label, dotnet in {**helper_failures, **database_failures}.items():
            with self.subTest(label), mock.patch.object(demo.subprocess, "run", dotnet), contextlib.redirect_stdout(io.StringIO()) as printed:
                reader = demo.MetadataReader(self.config)
                with mock.patch.object(demo.json, "loads", side_effect=ValueError("bad")) if label == "the output is not JSON" else contextlib.nullcontext():
                    snapshot = reader.read()
            kind = "helper" if label in helper_failures else "database"
            console = printed.getvalue().replace("Preparing read-only MySQL region details…", "")
            self.assertEqual((reader.failure, snapshot["failure"]), (kind, kind), label)
            self.assertEqual(snapshot["warning"], demo.MetadataReader.HELPER_WARNING if kind == "helper" else demo.MetadataReader.WARNING)
            self.assertEqual(snapshot["regions"], [])
            seen[kind] = (snapshot["warning"], console)
            for sign in SECRET_SIGNS + ("/",):
                self.assertNotIn(sign, snapshot["warning"] + console, label)
        # The page's line and the console each name their own cause and not the other's.
        self.assertIn("dotnet was not found", seen["helper"][0])
        self.assertNotIn("database", seen["helper"][0])
        self.assertIn("the database could not be read", seen["database"][0])
        self.assertNotIn("dotnet", seen["database"][0])
        self.assertIn("dotnet was not found", seen["helper"][1])
        self.assertIn("mise exec --", seen["helper"][1])
        self.assertIn("the database could not be read", seen["database"][1])
        self.assertNotIn("dotnet", seen["database"][1])

    def test_the_console_is_told_once_and_a_recovery_clears_the_failure(self):
        outcomes = iter([helper_failure(), helper_failure(), None, helper_failure()])
        dotnet = FakeDotnet(self.helper)

        def run(command, **options):
            if command[1] != "build":
                dotnet.read = next(outcomes)
            return dotnet(command, **options)
        with mock.patch.object(demo.subprocess, "run", run), contextlib.redirect_stdout(io.StringIO()) as printed:
            reader = demo.MetadataReader(self.config)
            states = []
            for _ in range(4):
                reader.expires = 0
                reader.read()
                states.append(reader.failure)
        self.assertEqual(states, ["database", "database", None, "database"])
        self.assertEqual(printed.getvalue().count("the database could not be read"), 2)  # once per failure run, not once per read

    # --- which source tree the export may run from

    def test_a_folder_inside_another_repository_is_given_no_commit_of_its_own(self):
        import demo_export
        outer = self.root.parent / "outer"
        inner = outer / "artifacts/anax-src/0bf190c"  # a `git archive` snapshot: no .git of its own, but inside the showcase's repository
        inner.mkdir(parents=True)

        def run_git(*args):
            return REAL_RUN(["git", "-C", str(outer), "-c", "user.name=t", "-c", "user.email=t@example.org", *args], capture_output=True, text=True, check=True)
        run_git("init", "-q")
        run_git("commit", "-q", "--allow-empty", "-m", "the showcase")
        showcase_head = run_git("rev-parse", "HEAD").stdout.strip()
        with mock.patch.object(demo, "ROOT", inner):
            self.assertEqual(demo_export.git("rev-parse", "HEAD"), showcase_head)  # git looks upward: this is the trap
            self.assertFalse(demo_export.owns_checkout())
            with self.assertRaisesRegex(demo_export.ExportError, "uncommitted changes, or its commit cannot be read"):
                demo_export.build_record("3a0c3d6", "2026-12-20", demo_export.DEFAULT_REPOSITORY)
            record = demo_export.build_record("3a0c3d6", "2026-12-20", demo_export.DEFAULT_REPOSITORY, allow_modified=True)
            self.assertEqual((record["exportCommit"], record["exportModified"]), (None, True))
        with mock.patch.object(demo, "ROOT", outer):  # a checkout that is the top of its own work tree does own its commit
            self.assertTrue(demo_export.owns_checkout())
            record = demo_export.build_record("3a0c3d6", "2026-12-20", demo_export.DEFAULT_REPOSITORY)
            self.assertEqual((record["exportCommit"], record["exportModified"]), (showcase_head, False))
        self.assertTrue(demo_export.owns_checkout())  # and this checkout is its own


if __name__ == "__main__":
    unittest.main()
