#!/usr/bin/env python3
"""Container-free checks of the release script's version and tag rules (ADR 0084). Packaging itself is verified by `release.py --verify`."""
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
import release

SCRIPT = Path(release.__file__)


class VersionTests(unittest.TestCase):
    def test_release_and_candidate_tags_name_their_version(self):
        self.assertEqual(release.version_from_tag("v3.0.0"), "3.0.0")
        self.assertEqual(release.version_from_tag("v3.0.0-rc.1"), "3.0.0-rc.1")
        self.assertEqual(release.version_from_tag("v10.20.30-beta.x-1.2"), "10.20.30-beta.x-1.2")
        self.assertEqual(release.version_from_tag("v0.0.0"), "0.0.0")

    def test_other_tags_are_refused(self):
        # The workflow's tag glob v*.*.* matches several of these; the script is the gate.
        for tag in ["3.0.0", "V3.0.0", "v3.0", "v3.0.0.1", "v03.0.0", "v3.00.0", "v3.0.0-", "v3.0.0-rc..1", "v3.0.0+build", "v3.0.0-rc_1", "vx.y.z", "v3.0.0 "]:
            with self.subTest(tag=tag), self.assertRaises(ValueError):
                release.version_from_tag(tag)

    def test_existing_versions_still_validate(self):
        for version in ["1.0.0-ci", "1.0.0-candidate", "3.0.0"]:
            self.assertTrue(re.fullmatch(release.VERSION_PATTERN, version), version)


class CommandLineTests(unittest.TestCase):
    def run_script(self, *args):
        return subprocess.run([sys.executable, "-I", str(SCRIPT), *args], capture_output=True, text=True, env=dict(os.environ))

    def test_print_version_packages_nothing(self):
        result = self.run_script("--tag", "v3.0.0-rc.1", "--print-version")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout, "3.0.0-rc.1\n")

    def test_a_malformed_tag_fails_before_packaging(self):
        result = self.run_script("--tag", "v3.0", "--print-version")
        self.assertEqual(result.returncode, 2)
        self.assertIn("not a release tag", result.stderr)

    def test_version_and_tag_are_exclusive(self):
        result = self.run_script("--version", "3.0.0", "--tag", "v3.0.0", "--print-version")
        self.assertEqual(result.returncode, 2)

    def test_an_existing_tag_must_name_head(self):
        with tempfile.TemporaryDirectory(prefix="anax-release-test-") as tmp:
            git = lambda *args: subprocess.check_output(["git", "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", "-c", "tag.gpgsign=false", *args], cwd=tmp, text=True).strip()
            git("init", "-q")
            git("commit", "-q", "--allow-empty", "-m", "first")
            first = git("rev-parse", "HEAD")
            git("tag", "-a", "-m", "annotated", "v1.0.0")
            git("commit", "-q", "--allow-empty", "-m", "second")
            second = git("rev-parse", "HEAD")
            release.require_tag_names("v1.0.0", first, cwd=tmp)  # an annotated tag resolves to its commit
            release.require_tag_names("v2.0.0", second, cwd=tmp)  # a tag not made yet is not a mismatch
            with self.assertRaises(ValueError):
                release.require_tag_names("v1.0.0", second, cwd=tmp)

if __name__ == "__main__":
    unittest.main()
