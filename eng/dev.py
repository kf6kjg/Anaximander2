#!/usr/bin/env python3
"""Run development processes with private configuration and isolated writable state."""
import argparse
import json
import os
from pathlib import Path
import re
import secrets
import subprocess
import sys

ROOT = Path(__file__).resolve().parent.parent
PROJECT = ROOT / "Source/Anaximander/Anaximander.csproj"
RUNTIME = "mcr.microsoft.com/dotnet/aspnet@sha256:4b8a4aa9ede33b3a99dfe48c6155ccdad29fe3e840adc15b8b8ad7866a5d7153"


def private_write(path, content):
    # Exclusive creation preserves existing configurations, including symlink targets.
    with open(path, "x", opener=lambda name, flags: os.open(name, flags, 0o600)) as stream:
        stream.write(content)


def selected_config(workspace, argument):
    return Path(argument or os.environ.get("ANAX_CONFIG") or
                workspace / "config/Anaximander.toml").expanduser().resolve()


def build(workspace):
    if not os.environ.get("HalcyonLibraryRoot") or not os.environ.get("HalcyonSnapshotId"):
        sys.exit("Set HalcyonLibraryRoot and independently trusted HalcyonSnapshotId; see docs/halcyon-libraries.md.")
    subprocess.run(["dotnet", "publish", str(PROJECT), "-c", "Debug", "-r", "linux-x64",
                    "--self-contained", "false", f"-p:ArtifactsPath={workspace / 'container/build'}",
                    "-o", str(workspace / "container/app")], cwd=ROOT, check=True)
    # Restart only after the whole publish succeeds, not for each intermediate DLL write.
    (workspace / "container/build-complete").write_text(secrets.token_hex(16) + "\n")


def app_arguments(port, log, extra):
    # Dev runs always own their maps/cache and loopback listener, regardless of operator config.
    return [*extra, "--server-mode", "true", "--Server.ListenAddress", "127.0.0.1",
            "--Server.Port", str(port), "--Folders.MapTilePath", "maps",
            "--AssetsRead.DatabaseFolderPath", "assets", "--log-config", str(log)]


def compose(workspace):
    version = subprocess.check_output(["docker", "compose", "version", "--short"], text=True).strip()
    numbers = re.search(r"(\d+)\.(\d+)\.(\d+)", version)
    if not numbers or tuple(map(int, numbers.groups())) < (2, 32, 0):
        sys.exit("Development containers require Docker Compose 2.32.0+ (develop.watch action: restart).")
    project = os.environ.get("ANAX_DEV_PROJECT", "anaximander-dev")
    return ["docker", "compose", "--project-name", project, "--project-directory", str(ROOT),
            "-f", str(ROOT / "deploy/compose.dev.yaml"), "-f", str(workspace / "compose.local.json")]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["init", "host", "build", "container", "down", "logs"])
    parser.add_argument("--config", help="Private TOML/INI; also accepts ANAX_CONFIG")
    args, extra = parser.parse_known_args()
    if extra[:1] == ["--"]:
        extra = extra[1:]
    if extra and args.action not in ("host", "container"):
        parser.error("Application arguments are supported only by host and container.")
    workspace = Path(os.environ.get("ANAX_DEV_ROOT", ROOT / "artifacts/dev")).expanduser().resolve()
    config = selected_config(workspace, args.config)
    if args.action == "init":
        config.parent.mkdir(parents=True, exist_ok=True)
        sample = (ROOT / "Source/Anaximander/Anaximander.sample.toml").read_text()
        sample = sample.replace('Data Source=hostos;', 'Data Source=127.0.0.1;')
        sample = sample.replace('APIKeys = ""', f'APIKeys = "{secrets.token_urlsafe(32)}"')
        try:
            private_write(config, sample)
        except FileExistsError:
            sys.exit("Configuration already exists; it was left unchanged.")
        print(f"Created {config}. Set your local grid database and WHIP settings before starting.")
        return
    if args.action == "build":
        build(workspace)
        return
    if args.action in ("down", "logs"):
        if not (workspace / "compose.local.json").is_file():
            sys.exit("No development container configuration exists; run mise run dev:container first.")
        os.execvp("docker", [*compose(workspace), *(["down"] if args.action == "down" else ["logs", "--follow"])])
    if not config.is_file():
        sys.exit("Dev configuration missing; run mise run dev:init or set ANAX_CONFIG/--config.")
    try:
        port = int(os.environ.get("ANAX_DEV_PORT", "6473"))
        if not 1 <= port <= 65535:
            raise ValueError()
    except ValueError:
        sys.exit("ANAX_DEV_PORT must be 1..65535.")
    mode = "host" if args.action == "host" else "container"
    data = workspace / mode / "data"
    (data / "assets").mkdir(parents=True, exist_ok=True)
    if mode == "host":
        if not os.environ.get("HalcyonLibraryRoot") or not os.environ.get("HalcyonSnapshotId"):
            sys.exit("Set HalcyonLibraryRoot and independently trusted HalcyonSnapshotId; see docs/halcyon-libraries.md.")
        env = dict(os.environ, DOTNET_WATCH_RESTART_ON_RUDE_EDIT="1",
                   DOTNET_WATCH_SUPPRESS_LAUNCH_BROWSER="1")
        # MSBuild paths are absolute because the process works from its private data directory.
        env["HalcyonLibraryRoot"] = str(Path(env["HalcyonLibraryRoot"]).resolve())
        env["ArtifactsPath"] = str(workspace / "host/build")
        os.chdir(data)
        command = ["dotnet", "watch", "--non-interactive", "--project", str(PROJECT),
                   "--no-launch-profile", "--", "--config", str(config),
                   *app_arguments(port, ROOT / "deploy/container/container-log4net.config", extra)]
        os.execvpe("dotnet", command, env)
    if sys.platform != "linux":
        sys.exit("Development containers are verified on Linux x64 with host networking; see docs/developing.md.")
    # Validate the prerequisite before spending time publishing.
    command = compose(workspace)
    build(workspace)
    container_config = "/config/Anaximander" + config.suffix
    environment = {key: value for key, value in os.environ.items() if key.upper().startswith("ANAX__")}
    environment["ANAX_HEALTHCHECK_URL"] = f"http://127.0.0.1:{port}/health/ready"
    service = {
        "image": RUNTIME,
        "user": f"{os.getuid()}:{os.getgid()}",
        "environment": environment,
        "command": ["dotnet", "/app/Anaximander.dll", "--config", container_config,
                    *app_arguments(port, "/dev-log.config", extra)],
        "volumes": [
            {"type": "bind", "source": str(workspace / "container/app"), "target": "/app", "read_only": True},
            {"type": "bind", "source": str(config), "target": container_config, "read_only": True},
            {"type": "bind", "source": str(data), "target": "/data"},
            {"type": "bind", "source": str(ROOT / "deploy/container/container-log4net.config"),
             "target": "/dev-log.config", "read_only": True},
        ],
        "develop": {"watch": [
            {"path": str(workspace / "container/build-complete"), "action": "restart"},
        ]},
    }
    generated = workspace / "compose.local.json"
    if generated.exists():
        generated.unlink()
    # Compose interpolates dollars even in JSON. Preserve literal paths/arguments/secrets.
    model = json.dumps({"services": {"anax-dev": service}}, indent=2).replace("$", "$$")
    private_write(generated, model + "\n")
    # Recreate so atomic editor replacements of the config file get a fresh bind mount.
    os.execvp("docker", [*command, "up", "--force-recreate", "--watch"])


if __name__ == "__main__":
    try:
        main()
    except (OSError, subprocess.CalledProcessError) as error:
        sys.exit(f"Development command failed ({type(error).__name__}). Check the prerequisite/tool output above.")
