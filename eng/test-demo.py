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
