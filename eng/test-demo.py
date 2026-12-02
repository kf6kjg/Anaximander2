#!/usr/bin/env python3
"""Disposable HTTP and filesystem-boundary checks for the independent map demo."""
import hashlib
import http.client
import json
import os
from pathlib import Path
import tempfile
import threading
import unittest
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

    def request(self, path, method="GET"):
        connection = http.client.HTTPConnection("127.0.0.1", self.server.server_port, timeout=5)
        try:
            connection.request(method, path)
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
