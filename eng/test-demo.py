#!/usr/bin/env python3
"""Disposable HTTP and filesystem-boundary checks for the independent map demo."""
import base64
import gzip
import hashlib
import http.client
import importlib.util
import json
import os
import re
from pathlib import Path
import subprocess
import tempfile
import threading
import unittest
from unittest import mock
from urllib.parse import urljoin
from unittest.mock import Mock

import demo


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
        # ADR 0073: the page's one inline script is its import map; the policy names it by hash and allows no eval, workers or WebAssembly.
        match = re.search(rb'<script type="importmap">(.*?)</script>', page[2], re.S)
        self.assertIsNotNone(match)
        self.assertEqual(len(re.findall(rb"<script(?![^>]*\bsrc=)", page[2])), 1, "the import map is the only inline script")
        digest = "sha256-" + base64.b64encode(hashlib.sha256(match[1]).digest()).decode()
        policy = page[1]["Content-Security-Policy"]
        self.assertIn(f"script-src 'self' '{digest}';", policy)
        self.assertIn("img-src 'self' data: blob:", policy)
        for forbidden in ("unsafe-eval", "wasm-unsafe-eval", "worker-src", "script-src 'self' 'unsafe-inline'"):
            self.assertNotIn(forbidden, policy)
        imports = json.loads(match[1])["imports"]
        self.assertEqual(set(imports), {"three", "three/addons/", "3d-tiles-renderer/three", "3d-tiles-renderer/three/plugins"})
        for target in imports.values():
            self.assertTrue(target.startswith(("/vendor/three/", "/vendor/3d-tiles-renderer/")), target)
        # Nothing else gets the hash or blob: images: the 2D pages, the scripts and the tiles keep the strict policy.
        for path in ("/", "/classic", "/app.js", "/vendor/leaflet/leaflet.js", "/api/demo", "/view3d-page.js", "/view3d.css", "/3d/tileset.json"):
            strict = self.request(path)[1].get("Content-Security-Policy")
            if strict is None:
                continue
            self.assertIn("script-src 'self';", strict, path)
            self.assertNotIn("eval", strict, path)
            self.assertNotIn("blob:", strict, path)
        for path in ("/view3d-app.js", "/view3d-page.js", "/view3d-engine.js", "/view3d-input.js", "/view3d-tiles.js", "/view3d-multicontent.js", "/view3d-logic.js",
                     "/view3d-controls.js", "/view3d-aerial.js", "/view3d-aerial-glsl.js", "/view3d-haze.js", "/view3d-skirt.js", "/view3d-skirt-glsl.js", "/view3d-wall.js", "/view3d-water.js", "/view3d.css", "/view3d-presets.js", "/view3d-presets-page.js", "/view3d-stats.js"):
            self.assertEqual(self.request(path)[0], 200, path)
        for path in ("/vendor/cesium/Cesium.js", "/Workers/x.js"):
            self.assertEqual(self.request(path)[0], 404, path)

    def test_the_policy_hash_follows_the_import_map_it_is_computed_from(self):
        with tempfile.TemporaryDirectory(prefix="anax-demo-web-") as web:
            source = (demo.WEB / "view3d.html").read_text()
            (Path(web) / "view3d.html").write_text(source.replace('"three": "/vendor/three/', '"three": "/vendor/three2/'))
            with mock.patch.object(demo, "WEB", Path(web)):
                changed = self.request("/3d")[1]["Content-Security-Policy"]
            (Path(web) / "view3d.html").write_text("<!doctype html><title>no import map</title>")
            with mock.patch.object(demo, "WEB", Path(web)):
                none = self.request("/3d")[1]["Content-Security-Policy"]
        original = self.request("/3d")[1]["Content-Security-Policy"]
        self.assertNotEqual(changed, original)
        self.assertIn("script-src 'self' 'sha256-", changed)
        self.assertIn("script-src 'self';", none, "a page with no import map gets no inline script at all")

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


if __name__ == "__main__":
    unittest.main()
