"""Configuration and process ownership for the optional map demo feed."""
from contextlib import contextmanager
import ipaddress
from pathlib import Path
import re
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


@contextmanager
def synthetic_feed(root, regions):
    with TemporaryDirectory(prefix="anax-demo-live-") as workspace:
        build = Path(workspace) / "build"
        project = root / "eng/map-demo/live-host/DemoLive.csproj"
        subprocess.run(["dotnet", "build", str(project), "--nologo", "-c", "Release",
                        f"-p:ArtifactsPath={build}", "-o", str(Path(workspace) / "app")],
                       cwd=root, stdout=None, check=True)
        coords = [f"{region['x']},{region['y']}" for region in regions]
        with subprocess.Popen(["dotnet", str(Path(workspace) / "app/DemoLive.dll"), *coords],
                              cwd=root, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                              text=True, start_new_session=True) as child:
            try:
                if not select.select([child.stdout], [], [], 15)[0]:
                    raise ValueError("The synthetic relay did not start within 15 seconds.")
                line = child.stdout.readline().strip()
                if not line:
                    raise ValueError("The synthetic relay exited before it announced its endpoint.")
                yield relay_endpoint(line)
            finally:
                child.stdin.close()
                try:
                    child.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    child.terminate()
                    try:
                        child.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        child.kill()
                        child.wait()
