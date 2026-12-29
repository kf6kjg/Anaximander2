#!/usr/bin/env python3
"""The public demo's publisher (ADR 0103, eng/demo_publish.py): the request signature against Amazon's published examples, the checks that refuse a
folder the export would not write, and the upload, its order, the live check and the pruning against an owned bucket and web server on loopback."""
import contextlib
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import threading
import unittest
from unittest import mock
from urllib.parse import parse_qs, unquote, urlsplit
from xml.sax.saxutils import escape

sys.path.insert(0, str(Path(__file__).resolve().parent))
import demo  # noqa: E402
import demo_export  # noqa: E402
import demo_pages  # noqa: E402
import demo_publish  # noqa: E402

HEAD = "3a0c3d617d79c6be7c53ed1af99d3b26307dd13b"
LOOK = {"format": "anaximander-aerial", "version": 1, "void": 0, "sky": [1, 2, 3], "looks": [], "regions": []}
CREDITS = [{"title": "Rock", "author": "A. Author", "sourceUrl": "https://example.org/rock", "licence": "CC BY 4.0",
            "licenceUrl": "https://creativecommons.org/licenses/by/4.0/"}]
GLB, OLD_GLB = "3d/1-1000-1000-0123456789abcdef.glb", "3d/1-1000-1000-fedcba9876543210.glb"
# A JPEG's headers, as far as the checks read them: 800 by 500, no metadata.
PICTURE = b"\xff\xd8\xff\xc0\x00\x11\x08\x01\xf4\x03\x20\x03" + bytes(9) + b"\xff\xda\x00\x02picture"
EMPTY = hashlib.sha256(b"").hexdigest()


class SignatureTests(unittest.TestCase):
    """The examples of "Signature Calculations for the Authorization Header" in Amazon's S3 API reference: values this code did not make."""

    def sign(self, method, path, query, payload=EMPTY, **headers):
        headers = {"host": "examplebucket.s3.amazonaws.com", "x-amz-content-sha256": payload, "x-amz-date": "20130524T000000Z",
                   **{name.replace("_", "-"): value for name, value in headers.items()}}
        value = demo_publish.authorization(method, path, query, headers, payload, "AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", "us-east-1")
        return value.rsplit("Signature=", 1)[1]

    def test_amazons_examples(self):
        self.assertEqual(self.sign("GET", "/test.txt", {}, range="bytes=0-9"), "f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41")
        self.assertEqual(self.sign("GET", "/", {"lifecycle": ""}), "fea454ca298b7da1c68078a5d1bdbfbbe0d65c699e0f91ac7a200a0136783543")
        self.assertEqual(self.sign("GET", "/", {"max-keys": 2, "prefix": "J"}), "34b48302e7b5fa45bde8084f4b7868a86f0a534bc59db6670ed5711ef69dc6f7")
        self.assertEqual(self.sign("PUT", "/test%24file.text", {}, hashlib.sha256(b"Welcome to Amazon S3.").hexdigest(),
                                   date="Fri, 24 May 2013 00:00:00 GMT", x_amz_storage_class="REDUCED_REDUNDANCY"),
                         "98ad721746da40c64f1a55b78f14c238d841ea1380cd77a1b5971af0ece108bd")


class Host:
    """A bucket's S3 interface under /demo and, on a second port, the public address that serves it as the custom domain does."""

    def __init__(self):
        self.held, self.log, self.fail, self.spoil, self.page = {}, [], {}, {}, 3
        host = self

        class Quiet(BaseHTTPRequestHandler):
            def log_message(self, *_):
                pass

            def answer(self, status, body=b"", headers=()):
                self.send_response(status)
                for name, value in {"Content-Length": str(len(body)), **dict(headers)}.items():
                    self.send_header(name, value)
                self.end_headers()
                if self.command != "HEAD":
                    self.wfile.write(body)

        class S3(Quiet):
            def handle_one(self):
                parts = urlsplit(self.path)
                body = self.rfile.read(int(self.headers.get("Content-Length") or 0))
                name = unquote(parts.path).removeprefix("/demo").removeprefix("/")
                host.log.append((self.command, name))
                given = self.headers["Authorization"]
                signed = {key: self.headers[key] for key in given.split("SignedHeaders=")[1].split(",")[0].split(";")}
                query = {key: values[0] for key, values in parse_qs(parts.query, keep_blank_values=True).items()}
                payload = hashlib.sha256(body).hexdigest()
                if given != demo_publish.authorization(self.command, parts.path, query, signed, payload, "key", "secret", "auto"):
                    return self.answer(403, b"<Error><Code>SignatureDoesNotMatch</Code></Error>")
                if host.fail.get(name, 0):
                    host.fail[name] -= 1
                    return self.answer(503, b"<Error><Code>SlowDown</Code></Error>")
                if self.command == "PUT":
                    host.held[name] = (body, {"Content-Type": self.headers["Content-Type"], "Cache-Control": self.headers["Cache-Control"]})
                    return self.answer(200, headers={"ETag": f'"{hashlib.md5(body).hexdigest()}"'})
                if self.command == "DELETE":
                    host.held.pop(name, None)
                    return self.answer(204)
                names, start = sorted(host.held), int(query.get("continuation-token", 0))
                items = "".join(f"<Contents><Key>{escape(n)}</Key><Size>{len(host.held[n][0])}</Size><ETag>&quot;{hashlib.md5(host.held[n][0]).hexdigest()}&quot;</ETag></Contents>"
                                for n in names[start:start + host.page])
                more = start + host.page < len(names)
                self.answer(200, (f'<ListBucketResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/"><IsTruncated>{str(more).lower()}</IsTruncated>{items}'
                                  + (f"<NextContinuationToken>{start + host.page}</NextContinuationToken>" if more else "") + "</ListBucketResult>").encode())
            do_GET = do_PUT = do_DELETE = handle_one

        class Public(Quiet):
            def do_GET(self):
                name = unquote(urlsplit(self.path).path).lstrip("/") or "index.html"
                if name not in host.held:
                    return self.answer(404)
                body, headers = host.held[name]
                self.answer(200, host.spoil.get(name, body), headers)
            do_HEAD = do_GET

        self.servers = [ThreadingHTTPServer(("127.0.0.1", 0), handler) for handler in (S3, Public)]
        for server in self.servers:
            threading.Thread(target=server.serve_forever, daemon=True).start()
        self.endpoint, self.url = (f"http://127.0.0.1:{server.server_port}" for server in self.servers)
        self.url += "/"

    def bucket(self, secret="secret"):
        return demo_publish.Bucket(self.endpoint, "demo", "key", secret)

    def close(self):
        for server in self.servers:
            server.shutdown()
            server.server_close()


class PublishTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        if not (demo.WEB / "vendor/three/build/three.module.js").is_file():
            raise unittest.SkipTest("three.js is not vendored; run python3 eng/vendor-three.py (mise run test:demo does it first).")
        cls.shared = tempfile.TemporaryDirectory(prefix="anax-publish-test-")
        maps = cls.maps = Path(cls.shared.name) / "maps"
        (maps / "3d").mkdir(parents=True)
        for name in ("map-1-1000-1000-objects.png", "map-1-1001-1000-objects.png", "ocean.png"):
            (maps / name).write_bytes(b"image " + name.encode())
        (maps / GLB).write_bytes(b"glb")
        (maps / OLD_GLB).write_bytes(b"superseded")
        (maps / "3d/environment-0123456789abcdef.json").write_text(json.dumps(LOOK))
        (maps / "3d/tileset.json").write_text(json.dumps({"asset": {"version": "1.1"}, "root": {
            "extras": {"anaximander": {"environment": "environment-0123456789abcdef.json"}}, "content": {"uri": "1-1000-1000-0123456789abcdef.glb"}}}))
        metadata = mock.Mock()
        metadata.read.return_value = {"regions": [dict(x=1000, y=1000, name="Harbor", online=True, users=3, rating="General")]}
        cls.exported, cls.with_pages = Path(cls.shared.name) / "exported", Path(cls.shared.name) / "with-pages"
        shown = {"file": "palace.jpg", "alt": "A palace"}
        pages = demo_pages.check_pages({"front": {"title": "Front", "lead": "A lead.", "hero": shown},
                                        "update-3.1.0": {"title": "An update", "lead": "A lead.", "date": "2026-12-28", "hero": shown}})
        with mock.patch.object(demo_export, "git", lambda *args: HEAD if args[0] == "rev-parse" else ""):
            for out, own in ((cls.exported, {}), (cls.with_pages, {"pages": pages, "pictures": {"palace.jpg": PICTURE}})):
                demo_export.export_site(out, demo.MapSource(maps, metadata=metadata), render_commit="3a0c3d6", rendered="2026-12-20",
                                        credits=CREDITS, log=lambda *_: None, **own)

    @classmethod
    def tearDownClass(cls):
        cls.shared.cleanup()

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="anax-publish-test-")
        self.addCleanup(self.temp.cleanup)
        self.site = Path(self.temp.name) / "site"
        shutil.copytree(self.exported, self.site)
        self.host = Host()
        self.addCleanup(self.host.close)
        patched = mock.patch.object(demo_publish.time, "sleep")
        self.sleep = patched.start()
        self.addCleanup(patched.stop)

    def names(self):
        return {path.relative_to(self.site).as_posix() for path in self.site.rglob("*") if path.is_file()}

    def publish(self, **options):
        self.said = []
        return demo_publish.publish(self.site, self.host.bucket(), self.host.url, log=self.said.append, **options)

    def refused(self, message, **options):
        with self.assertRaisesRegex(demo_export.ExportError, message):
            self.publish(**options)

    def test_the_bucket_holds_the_site_and_a_second_run_sends_nothing(self):
        changed, deleted = self.publish()
        self.assertEqual(set(changed), self.names())
        self.assertEqual(deleted, [])
        self.assertEqual({name: held[0] for name, held in self.host.held.items()}, {name: (self.site / name).read_bytes() for name in self.names()})
        kinds = {name: tuple(held[1].values()) for name, held in self.host.held.items()}
        self.assertEqual(kinds[GLB], ("model/gltf-binary", demo.CACHE_IMMUTABLE))
        self.assertEqual(kinds["3d/environment-0123456789abcdef.json"], ("application/json", demo.CACHE_IMMUTABLE))
        for name, kind in {"3d/tileset.json": "application/json", "index.html": "text/html; charset=utf-8", "build.json": "application/json",
                           "tiles/ocean.png": "image/png", "app.js": "text/javascript; charset=utf-8"}.items():
            self.assertEqual(kinds[name], (kind, demo.CACHE_REVALIDATE), name)
        self.host.log.clear()
        self.assertEqual(self.publish(), ([], []))
        self.assertEqual({method for method, _ in self.host.log}, {"GET"})
        self.assertEqual(set(self.publish(force=True)[0]), self.names())

    def test_nothing_is_named_before_it_is_there(self):
        self.publish()
        order = [name for method, name in self.host.log if method == "PUT"]
        steps = [demo_publish.group(name) for name in order]
        self.assertEqual(steps, sorted(steps))
        self.assertEqual({name for name in order if demo_publish.group(name) == 2},
                         {"index.html", "map.html", "classic.html", "3d.html", "credits.html", "credits.json", "build.json", "3d/tileset.json", "api/demo.json",
                          "api/map.json", "api/regions.json"})
        self.assertEqual({name for name in order if demo_publish.group(name) == 0}, {GLB, "3d/environment-0123456789abcdef.json"})

    def test_a_site_with_its_own_pages_is_checked_and_published_too(self):
        shutil.rmtree(self.site)
        shutil.copytree(self.with_pages, self.site)
        self.publish()
        self.assertEqual(set(self.host.held), self.names())
        self.assertLessEqual({"index.html", "update-3.1.0.html", "map.html", "pages.json", "pictures/palace.jpg"}, set(self.host.held))
        self.assertEqual(self.host.held["pictures/palace.jpg"][1]["Content-Type"], "image/jpeg")
        self.assertEqual({demo_publish.group(name) for name in ("update-3.1.0.html", "pages.json")}, {2})
        self.assertEqual(demo_publish.group("pictures/palace.jpg"), 1)
        self.host.log.clear()
        text = json.loads((self.site / "pages.json").read_bytes())
        cases = {
            "a page that is not its text": (("update-3.1.0.html", b"<html></html>"), "not this checkout's"),
            "text that is not its page": (("pages.json", demo_pages.pages_json({**text, "front": {**text["front"], "lead": "Another."}})), "not this checkout's"),
            "text the export would not write": (("pages.json", json.dumps(text).encode()), "pages.json"),
            "a picture with metadata": (("pictures/palace.jpg", PICTURE[:2] + b"\xff\xe1\x00\x04me" + PICTURE[2:]), "metadata"),
            "a picture no page shows": (("pictures/other.jpg", PICTURE), "pictures"),
            "a page without its text": (("pages.json", None), "pictures|unexpected|not this checkout's"),
        }
        for label, ((name, content), message) in cases.items():
            with self.subTest(label):
                before = (self.site / name).read_bytes() if (self.site / name).exists() else None
                (self.site / name).unlink() if content is None else (self.site / name).write_bytes(content)
                self.refused(message)
                self.assertEqual(self.host.log, [])
                (self.site / name).unlink(missing_ok=True) if before is None else (self.site / name).write_bytes(before)

    def test_a_failed_upload_stops_before_the_pages(self):
        self.host.fail[GLB] = 99
        self.refused("SlowDown")
        self.assertFalse({name for name in self.host.held if demo_publish.group(name) > 0})
        self.assertEqual(self.host.log.count(("PUT", GLB)), demo_publish.ATTEMPTS)
        self.host.fail[GLB] = 2  # a server that recovers is tried again
        self.publish()
        self.assertEqual(set(self.host.held), self.names())

    def test_wrong_credentials_are_refused_at_once(self):
        with self.assertRaisesRegex(demo_export.ExportError, "SignatureDoesNotMatch") as caught:
            demo_publish.publish(self.site, self.host.bucket("hidden-secret"), self.host.url, log=lambda *_: None)
        self.assertNotIn("hidden-secret", str(caught.exception))
        self.assertEqual(len(self.host.log), 1)

    def test_a_dry_run_changes_nothing(self):
        self.host.held[OLD_GLB] = (b"superseded", {})
        changed, deleted = self.publish(dry_run=True, prune=True)
        self.assertEqual((set(changed), deleted), (self.names(), [OLD_GLB]))
        self.assertEqual({method for method, _ in self.host.log}, {"GET"})
        self.assertEqual(set(self.host.held), {OLD_GLB})

    def test_only_superseded_data_is_deleted_and_only_when_asked(self):
        for name in (OLD_GLB, "tiles/map-1-1-1-objects.png", "notes/private.txt", "old-script.js"):
            self.host.held[name] = (b"old", {})
        self.publish()
        self.assertLessEqual({OLD_GLB, "tiles/map-1-1-1-objects.png", "notes/private.txt", "old-script.js"}, set(self.host.held))
        self.assertIn("notes/private.txt, old-script.js", " ".join(self.said))
        self.assertEqual(self.publish(prune=True)[1], [OLD_GLB, "tiles/map-1-1-1-objects.png"])
        self.assertEqual(set(self.host.held), self.names() | {"notes/private.txt", "old-script.js"})

    def test_a_live_site_that_differs_is_reported_and_nothing_is_pruned(self):
        self.host.held[OLD_GLB] = (b"old", {})
        for name, body in {"index.html": b"<html>rewritten</html>", GLB: b"longer than before", "3d/tileset.json": b"{}"}.items():
            with self.subTest(name):
                self.host.spoil = {name: body}
                self.refused("not the file that was published", prune=True)
                self.assertIn(OLD_GLB, self.host.held)

    def test_a_folder_the_export_would_not_write_is_refused_before_the_bucket_is_asked(self):
        build = json.loads((self.site / "build.json").read_bytes())
        catalog = json.loads((self.site / "api/map.json").read_bytes())
        settings = json.loads((self.site / "api/demo.json").read_bytes())
        look = "3d/environment-0123456789abcdef.json"
        outside = Path(self.temp.name) / "outside.glb"
        outside.write_bytes(b"glb")
        def write(name, value):
            path = self.site / name
            path.parent.mkdir(exist_ok=True)
            path.write_bytes(value if isinstance(value, bytes) else json.dumps(value).encode())
        def link(name, target):
            (self.site / name).unlink()
            (self.site / name).symlink_to(target)
        def fifo(name):
            (self.site / name).unlink()
            os.mkfifo(self.site / name)
        cases = {
            "an unexpected file": (lambda: write("notes.txt", b"x"), "unexpected name"),
            "an unexpected folder": (lambda: write("config/Anaximander.toml", b"x"), "unexpected name"),
            "a hidden file": (lambda: write("tiles/.ring.png", b"x"), "unexpected name"),
            "a linked tile": (lambda: link(GLB, outside), "link"),
            "a pipe": (lambda: fifo("tiles/ocean.png"), "not a regular file"),
            "a superseded 3D file": (lambda: write(OLD_GLB, b"superseded"), "3D files"),
            "a tile the catalog does not list": (lambda: write("tiles/map-1-1002-1000-objects.png", b"x"), "tiles"),
            "a listed tile, missing": (lambda: (self.site / "tiles/map-1-1001-1000-objects.png").unlink(), "tiles"),
            "a named 3D file, missing": (lambda: (self.site / GLB).unlink(), "missing"),
            "an operator's field in the look file": (lambda: write(look, {**LOOK, "note": "x"}), "field"),
            "presence in the catalog": (lambda: write("api/map.json", {**catalog, "regions": [{**catalog["regions"][0], "online": True}]}), "fields"),
            "a live feed": (lambda: write("api/demo.json", {**settings, "live": {"url": "wss://x"}}), "settings"),
            "unannounced credits": (lambda: write("api/demo.json", {**settings, "credits": False}), "credits"),
            "credits that are not the checked list": (lambda: write("credits.json", CREDITS), "credits.json"),
            "an export from uncommitted code": (lambda: write("build.json", {**build, "exportModified": True}), "uncommitted"),
            "an export without a commit": (lambda: write("build.json", {**build, "exportCommit": None}), "uncommitted"),
            "a build record with an extra field": (lambda: write("build.json", {**build, "host": "workstation"}), "build record"),
            "no catalog": (lambda: (self.site / "api/map.json").unlink(), "no api/map.json"),
            "an identifier in a tile": (lambda: write(GLB, b"5d8a2c10-0000-4000-8000-0000000c0009"), "identifier"),
            "another script": (lambda: write("app.js", b"alert(1)"), "not this checkout's"),
            "another page": (lambda: write("index.html", b"<html></html>"), "not this checkout's"),
            "a missing script": (lambda: (self.site / "app.js").unlink(), "missing"),
        }
        for label, (damage, message) in cases.items():
            with self.subTest(label):
                damage()
                self.refused(message)
                self.assertEqual(self.host.log, [])
                shutil.rmtree(self.site)
                shutil.copytree(self.exported, self.site)

    def test_the_command_line_wants_credentials_and_a_root_https_address(self):
        for value in ("http://example.org/", "https://example.org/demo/", "https://user:pw@example.org/", "https://example.org/?x", "example.org"):
            with self.subTest(value), self.assertRaises(demo_export.ExportError):
                demo_publish.public_url(value)
        self.assertEqual(demo_publish.public_url("https://example.org"), "https://example.org/")
        env = {name: value for name, value in os.environ.items() if not name.startswith("R2_")}
        result = subprocess.run([sys.executable, str(Path(demo_publish.__file__)), str(self.site)], env=env, capture_output=True, text=True, timeout=60)
        self.assertEqual(result.returncode, 1)
        self.assertIn("R2_ACCOUNT_ID", result.stderr)


if __name__ == "__main__":
    unittest.main()
