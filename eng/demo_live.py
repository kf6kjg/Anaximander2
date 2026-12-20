"""Configuration and process ownership for the optional map demo feed."""
from contextlib import ExitStack, contextmanager
import ipaddress
import json
import os
from pathlib import Path
import re
import secrets
import select
import subprocess
from tempfile import TemporaryDirectory
from urllib.parse import urlsplit


def url_parts(value, schemes):
    if (not value.isascii() or re.search(r"[\x00-\x20\x7f\\]", value)
            or "?" in value or "#" in value):
        raise ValueError("Use a URL without spaces, credentials, query or fragment.")
    url = urlsplit(value)
    if url.scheme not in schemes or not url.hostname or url.username is not None:
        raise ValueError(f"Use an absolute {' or '.join(schemes)} URL without credentials.")
    if url.netloc.endswith(":") or url.port == 0:
        raise ValueError("Use a port from 1 to 65535.")
    host = url.hostname
    if ":" in host:
        if "%" in host:
            raise ValueError("Use an IPv6 address without a scope identifier.")
        host = f"[{ipaddress.IPv6Address(host).compressed}]"
    elif not re.fullmatch(r"[a-z0-9](?:[a-z0-9.-]*[a-z0-9.])?", host):
        raise ValueError("Use an IP address or ASCII hostname.")
    return url, f"{host}:{url.port}" if url.port else host


def grid_authority(value):
    if value is None:
        return None
    url, authority = url_parts(value, ("http", "https"))
    if url.path not in ("", "/"):
        raise ValueError("The grid URL is its login origin, without a path.")
    return authority


def relay_endpoint(value):
    if value is None:
        return None
    url, authority = url_parts(value, ("ws", "wss"))
    if not re.fullmatch(r"(?:/[a-zA-Z0-9._~-]+)*/live/v1/subscriber", url.path):
        raise ValueError("Use the subscriber WebSocket URL ending in /live/v1/subscriber.")
    return f"{url.scheme}://{authority}{url.path}"


def sprite_endpoint(subscriber):
    url, authority = url_parts(subscriber, ("ws", "wss"))
    scheme = "http" if url.scheme == "ws" else "https"
    return f"{scheme}://{authority}{url.path.removesuffix('/subscriber')}/sprites"


def private_endpoint(value, path):
    url, authority = url_parts(value, ("http",))
    if url.hostname != "127.0.0.1" or not url.port or url.path != path:
        raise ValueError("A sprite process announced an invalid private endpoint.")
    return f"http://{authority}{path}"


def build_helper(root, project, output, workspace):
    subprocess.run(["dotnet", "build", str(project), "--nologo", "-c", "Release",
                    "-p:RestoreLockedMode=true", f"-p:ArtifactsPath={workspace / 'build'}", "-o", str(output)],
                   cwd=root, stdout=None, check=True)


@contextmanager
def child_process(command, cwd, env):
    with subprocess.Popen(command, cwd=cwd, env=env, stdin=subprocess.PIPE,
                          stdout=subprocess.PIPE, text=True, start_new_session=True) as child:
        try:
            yield child
        finally:
            child.stdin.close()
            if child.poll() is None and '--sprite-demo' in command:
                child.terminate()
            try:
                child.wait(timeout=5)
            except subprocess.TimeoutExpired:
                child.terminate()
                try:
                    child.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    child.kill()
                    child.wait()


def announcement(child, label):
    if not select.select([child.stdout], [], [], 15)[0]:
        raise ValueError(f"{label} did not start within 15 seconds.")
    line = child.stdout.readline().strip()
    if not line:
        raise ValueError(f"{label} exited before it announced its endpoint.")
    return line


@contextmanager
def synthetic_feed(root, regions, sprite_pixels=None):
    with TemporaryDirectory(prefix="anax-demo-live-") as temporary, ExitStack() as processes:
        workspace = Path(temporary)
        helper = workspace / "app"
        project = root / "eng/map-demo/live-host/DemoLive.csproj"
        build_helper(root, project, helper, workspace)
        coords = [f"{region['x']},{region['y']}" for region in regions]
        if sprite_pixels is None:
            child = processes.enter_context(child_process(["dotnet", str(helper / "DemoLive.dll"), *coords], root, None))
            yield relay_endpoint(announcement(child, "The synthetic relay"))
            return

        anax = workspace / "anax"
        build_helper(root, root / "Source/Anaximander/Anaximander.csproj", anax, workspace)
        env = dict(os.environ, ANAX_DEMO_SPRITE_RENDER_KEY=secrets.token_hex(32),
                   ANAX_DEMO_SPRITE_SNAPSHOT_KEY=secrets.token_hex(32),
                   ANAX_DEMO_TILE_PIXELS=str(sprite_pixels), ANAX_DEMO_SPRITE_PORT="0")
        child = processes.enter_context(child_process(["dotnet", str(helper / "DemoLive.dll"), "--sprites", *coords], workspace, env))
        endpoints = json.loads(announcement(child, "The synthetic relay"))
        subscriber = relay_endpoint(endpoints["subscriberUrl"])
        snapshot = private_endpoint(endpoints["snapshotUrl"], "/internal/sprites/snapshot")
        process = processes.enter_context(child_process(["dotnet", str(anax / "Anaximander.dll"), "--sprite-demo"],
                                                        workspace, dict(env, ANAX_DEMO_SPRITE_SNAPSHOT_URL=snapshot)))
        line = announcement(process, "The Anax sprite renderer")
        prefix = "ANAX_SPRITE_ENDPOINT="
        if not line.startswith(prefix):
            raise ValueError("The Anax sprite renderer did not announce its endpoint.")
        render = private_endpoint(line[len(prefix):], "/internal/sprites/render")
        child.stdin.write(render + "\n")
        child.stdin.flush()
        yield subscriber
