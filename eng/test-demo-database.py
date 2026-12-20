#!/usr/bin/env python3
"""Verify demo metadata against one owned, disposable MySQL container."""
import json
from pathlib import Path
import subprocess
import tempfile
import time

ROOT = Path(__file__).resolve().parent.parent
IMAGE = "mysql@sha256:a81d043930e51745522bd5c430961cf8286f0a23f0a9a2a6e0108f7ea71b0902"


def run(args, **kwargs):
    return subprocess.run(args, check=True, capture_output=True, text=True, **kwargs)


def main():
    container = None
    with tempfile.TemporaryDirectory(prefix="anax-demo-mysql-") as workspace:
        work = Path(workspace)
        try:
            run(["dotnet", "build", str(ROOT / "eng/map-demo/backend/DemoMetadata.csproj"),
                 "-c", "Release", "--nologo", "-v", "quiet", "-p:RestoreLockedMode=true",
                 f"-p:ArtifactsPath={work / 'build'}"])
            dll = work / "build/bin/DemoMetadata/release/DemoMetadata.dll"
            container = run(["docker", "run", "--rm", "-d", "-e", "MYSQL_ALLOW_EMPTY_PASSWORD=yes",
                             "-p", "127.0.0.1::3306", IMAGE]).stdout.strip()
            deadline = time.monotonic() + 90
            while True:
                ready = subprocess.run(["docker", "exec", container, "mysql", "-h127.0.0.1", "-uroot", "-e", "SELECT 1"],
                                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                if ready.returncode == 0:
                    break
                if time.monotonic() > deadline:
                    raise RuntimeError("Owned MySQL container did not become ready.")
                time.sleep(.5)
            port = json.loads(run(["docker", "inspect", container]).stdout)[0]["NetworkSettings"]["Ports"]["3306/tcp"][0]["HostPort"]

            def sql(text):
                run(["docker", "exec", "-i", container, "mysql", "-uroot"], input=text)

            # Core discovery tables are the repository's exact recorded definitions.
            # The following projections use the selected agents/definitions/settings
            # columns from Halcyon's base schemas (read-only inspection at 6d08c8a4).
            sql("CREATE DATABASE demo_core; CREATE DATABASE demo_rdb; USE demo_core; SET SESSION sql_mode='';\n" +
                (ROOT / "tests/fixtures/database/core.sql").read_text() + """
                CREATE TABLE agents (UUID varchar(36) PRIMARY KEY, agentOnline tinyint NOT NULL,
                    currentRegion varchar(36) NOT NULL);
                CREATE TABLE region_definitions (id char(36) PRIMARY KEY, name varchar(32) NOT NULL,
                    locX int unsigned NOT NULL, locY int unsigned NOT NULL);
                INSERT INTO estate_map VALUES ('00000000-0000-0000-0000-000000000001',1),
                    ('00000000-0000-0000-0000-000000000002',1),
                    ('00000000-0000-0000-0000-000000000003',1);
                INSERT INTO regions (uuid,regionHandle,regionName,locX,locY,access)
                    VALUES ('00000000-0000-0000-0000-000000000001',0,'Harbor',10,20,0);
                INSERT INTO region_definitions VALUES
                    ('00000000-0000-0000-0000-000000000001','Old name',9,20),
                    ('00000000-0000-0000-0000-000000000002','Quiet Island',11,20);
                INSERT INTO agents VALUES
                    ('00000000-0000-0000-0000-000000000011',1,'00000000-0000-0000-0000-000000000001'),
                    ('00000000-0000-0000-0000-000000000012',1,'00000000-0000-0000-0000-000000000001'),
                    ('00000000-0000-0000-0000-000000000013',0,'00000000-0000-0000-0000-000000000001'),
                    ('00000000-0000-0000-0000-000000000014',1,'00000000-0000-0000-0000-000000000002');
                USE demo_rdb;
                CREATE TABLE regionsettings (regionUUID char(36) PRIMARY KEY, maturity int NOT NULL);
                INSERT INTO regionsettings VALUES ('00000000-0000-0000-0000-000000000001',1),
                    ('00000000-0000-0000-0000-000000000002',0);
                CREATE USER 'demo'@'%' IDENTIFIED BY 'owned-fixture-password';
                GRANT SELECT ON demo_core.* TO 'demo'@'%';
                GRANT SELECT ON demo_rdb.* TO 'demo'@'%';
                """)
            sql(f"USE demo_core; INSERT INTO RdbHosts VALUES (1,'127.0.0.1:{port}'); "
                "INSERT INTO RegionRdbMapping VALUES ('00000000-0000-0000-0000-000000000002',1);")
            master = f"Server=127.0.0.1;Port={port};Database=demo_core;User ID=demo;Password=owned-fixture-password;SSL Mode=None"
            partial = "Server={0};Database=demo_rdb;User ID=demo;Password=owned-fixture-password;SSL Mode=None"
            config = work / "private.toml"
            config.write_text("[Database]\nMasterDatabaseConnectionString=" + json.dumps(master) +
                              "\nRDBConnectionStringPartial=" + json.dumps(partial) + "\n")
            config.chmod(0o600)

            def read(success=True):
                result = subprocess.run(["dotnet", str(dll), str(config)], capture_output=True, text=True)
                assert (result.returncode == 0) == success, result.stderr
                assert "owned-fixture-password" not in result.stdout + result.stderr
                assert "currentRegion" not in result.stdout and "UUID" not in result.stdout
                return json.loads(result.stdout)

            # Member 3 is an offline member of an older core: no registration, no definition. It has
            # no location here; the launcher places it from the renderer's by_uuid lookup file.
            assert read()["unlocated"] == [dict(id="00000000-0000-0000-0000-000000000003", name=None, rating=None)]
            rows = read()["regions"]
            assert rows == [dict(x=10, y=20, name="Harbor", online=True, users=2, rating="Mature"),
                            dict(x=11, y=20, name="Quiet Island", online=False, users=0, rating="PG")]
            sql("UPDATE demo_rdb.regionsettings SET maturity=2 WHERE regionUUID='00000000-0000-0000-0000-000000000001'; "
                "UPDATE demo_core.agents SET agentOnline=0 WHERE UUID='00000000-0000-0000-0000-000000000012';")
            assert read()["regions"][0]["rating"] == "Adult"
            assert read()["regions"][0]["users"] == 1
            sql("DROP TABLE demo_core.region_definitions;")
            legacy = read()
            assert len(legacy["regions"]) == 1  # Legacy discovery: online regions only have a location,
            assert len(legacy["unlocated"]) == 2  # the offline members are placed by the lookup files.
            sql("RENAME TABLE demo_core.agents TO demo_core.unavailable_agents;")
            failure = read(False)
            assert failure["regions"] == [] and failure["warning"]
            print("MySQL demo checks passed: SELECT-only credentials, routed maturity, offline definitions, "
                  "aggregate users, location-less offline members, refresh changes, legacy schema and sanitized failure.")
        finally:
            if container:
                subprocess.run(["docker", "rm", "-f", container], stdout=subprocess.DEVNULL, check=True)


if __name__ == "__main__":
    main()
