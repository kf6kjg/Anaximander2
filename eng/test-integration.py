#!/usr/bin/env python3
"""Publish and test without touching operator state. Requires an explicitly selected snapshot."""
import hashlib
import json
import os
from pathlib import Path
import platform
import subprocess
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parent.parent


def main():
    started = time.monotonic()
    try:
        subprocess.run(["docker", "info"], check=True, stdout=subprocess.DEVNULL,
                       stderr=subprocess.PIPE, timeout=20)
    except (OSError, subprocess.SubprocessError) as error:
        sys.exit(f"Integration tests require a running Docker engine accessible to this user. Start Docker and retry mise run test:integration. ({error})")
    if sys.platform != "linux" or platform.machine() not in ("x86_64", "amd64"):
        sys.exit("The isolated process tests currently require Linux x64 and Docker host networking.")
    runtime = json.loads((ROOT / "tests/fixtures/whip/provenance.json").read_text())["process_image"]
    # Pull before the bounded process-start check, so a cold download is not mistaken for a hung app.
    available = subprocess.run(["docker", "image", "inspect", runtime], stdout=subprocess.DEVNULL,
                               stderr=subprocess.DEVNULL, timeout=20)
    if available.returncode:
        subprocess.run(["docker", "pull", runtime], check=True, timeout=240)
    with tempfile.TemporaryDirectory(prefix="anax-integration-") as temporary:
        workspace = Path(temporary)
        publish = workspace / "published"
        artifacts = f"-p:ArtifactsPath={workspace / 'build'}"
        subprocess.run(["dotnet", "publish", "Source/Anaximander/Anaximander.csproj",
                        "-c", "Release", "-r", "linux-x64", "--self-contained", "false",
                        artifacts, "-o", str(publish)], cwd=ROOT, check=True)
        manifest = json.loads((publish / "halcyon-provenance/manifest.json").read_text())
        expected = os.environ.get("HalcyonSnapshotId")
        if manifest["id"] != expected:
            sys.exit("Published provenance differs from the explicitly selected HalcyonSnapshotId.")
        hashes = {}
        for name in ("Chattel.dll", "Chattel-AssetTools.dll", "Halcyon.Whip.Client.dll"):
            digest = hashlib.sha256((publish / name).read_bytes()).hexdigest()
            if digest != manifest["files"]["net11.0/" + name]:
                sys.exit(f"Published {name} differs from the selected snapshot.")
            hashes[name] = digest
        print(json.dumps({"snapshot_id": expected, "published_dll_sha256": hashes,
                          "runtime_image": runtime}), flush=True)
        env = dict(os.environ, ANAX_PROCESS_APP_DLL=str(publish / "Anaximander.dll"),
                   ANAX_TEST_CONTAINER_USER=f"{os.getuid()}:{os.getgid()}")
        subprocess.run(["dotnet", "test", "Anaximander.slnx", "-c", "Release", artifacts,
                        "--filter", "TestCategory=Integration", *sys.argv[1:]],
                       cwd=ROOT, env=env, check=True)
    print(f"Integration command completed in {time.monotonic() - started:.1f}s", flush=True)


if __name__ == "__main__":
    main()
