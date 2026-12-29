# Anaximander

Anaximander draws web maps of a [Halcyon](https://github.com/HalcyonGrid/halcyon) virtual-world grid. It reads the
grid's MySQL databases and its asset server, draws every region from above, and writes ordinary image files that any web
server can publish:

- **2D map tiles:** one picture for each region (a 256 m square of the world), and zoomed-out pictures that cover more
  and more regions. With the default settings the files have the names that viewers such as Firestorm ask for, so the
  same folder serves the in-viewer world map and a web page.
- **3D map tiles:** the same grid as a [3D Tiles](https://docs.ogc.org/cs/22-025r4/22-025r4.html) model of ground, water and
  buildings, for a 3D page. On by default; one setting turns it off.

**See it: [anaxdemo.halcyongrid.xyz](https://anaxdemo.halcyongrid.xyz/)** shows a whole grid drawn by Anaximander, as a
[3D map](https://anaxdemo.halcyongrid.xyz/3d.html) and a [flat one](https://anaxdemo.halcyongrid.xyz/map.html), next to what
a viewer shows.

Anaximander is a separate program. It does not run inside the simulator, and it only reads the databases. The repository and the
container image are named Anaximander2, because an [earlier program](docs/history.md) has the plain name.

The [map viewers](docs/map-demo.md) in this repository are **demo grade**: a starting point for your own, not reviewed for production.

## Is it for you?

It suits you if you run a Halcyon grid, or administer one, and can give the program:

- **a Linux x64 machine.** That is the only platform it has been tested on;
- **read access to the grid's MySQL databases:** the core database, and the region databases that hold terrain and objects;
- **network access to the grid's WHIP server.** WHIP is the asset server Halcyon uses for textures, sculpts and meshes;
- **a web server** of your own, such as nginx, to publish the files. Anaximander does not serve them.

What it draws: terrain, water, objects built from prims (the basic building blocks), sculpts and meshes, Linden trees and
grass. If the grid stores EEP settings (the viewers' sky, sun and water settings for a region), each region is lit and
shadowed by its own; if not, you get the classic unlit map. It does not draw avatars, or physical and temporary objects,
and it leaves out shapes it cannot draw with certainty. [Rendering](docs/rendering.md) has the details.

Size and time depend on the grid. As a guide, on a busy 32-thread machine drawing everything took about 6 minutes for 127
regions in 2D, and about 5½ minutes for 12 regions in 2D and 3D, at the default resolution. Later runs draw only the regions that
[changed](docs/configuration-and-lifecycle.md#partial-updates). A 15-region grid at four times the default resolution, with
3D, used about 2.3 GiB of memory.

## Run the application

These steps take you from nothing to a map on your web server, with the ready-made container image. It holds the program and
everything that it needs. If you would rather not use a container, [install from the release archive](docs/install-from-archive.md).
To change the program itself, see [developing it](#develop-it).

The examples keep everything in `/srv/anaximander`. Any other folder will do.

### 1. Get the container ready

You need [Docker with Compose](https://docs.docker.com/engine/install/) on the machine. Check that both answer:

```sh
docker --version
docker compose version
```

If Docker refuses your user, put `sudo` in front of the `docker` commands here.

Take the newest version number from the [releases page](https://github.com/kf6kjg/Anaximander2/releases), without the `v`, and put it in
the first line:

```sh
VERSION=X.Y.Z
sudo install -d -o "$(id -u)" -g "$(id -g)" /srv/anaximander
cd /srv/anaximander
curl -fLO "https://raw.githubusercontent.com/kf6kjg/Anaximander2/v$VERSION/deploy/compose.yaml"

cat > .env <<END
ANAX_IMAGE=ghcr.io/kf6kjg/anaximander2:$VERSION
ANAX_CONFIG_DIR=/srv/anaximander/config
ANAX_DATA_DIR=/srv/anaximander/data
END

# The program runs as user 1654 in the container, not as root.
sudo install -d -o 1654 -g 1654 -m 700 config
sudo install -d -o 1654 -g 1654 data
```

Compose reads the `.env` file by itself whenever you run it in this folder.

### 2. Create a read-only database account

Anaximander only sends `SELECT` statements, so give it an account that can do nothing else. Run this as a MySQL
administrator. The name after the `@` is the machine that Anaximander runs on. Replace it, the password and, if yours
differ, the schema names: here `halcyon` is the core database and `halcyon_rdb` the region database.

```sql
CREATE USER 'anaximander'@'maps.example.net' IDENTIFIED BY 'a-long-password';
GRANT SELECT ON halcyon.* TO 'anaximander'@'maps.example.net';
GRANT SELECT ON halcyon_rdb.* TO 'anaximander'@'maps.example.net';
```

If the region databases are on several MySQL servers, create the same account on each.

If MySQL runs on the same machine as the container, it sees the container's own address, usually one that starts with 172. Use
`'anaximander'@'172.%'` then.

### 3. Write the configuration

Save this as `Anaximander.toml`, with your own hosts and passwords. Everything you leave out keeps its default.

```toml
[Database]
MasterDatabaseConnectionString = "Data Source=db.example.net;Database=halcyon;User ID=anaximander;Password=a-long-password;"
# The region databases. No server here: regions that Halcyon maps to another database host are read from
# that host, and the others from the server above. Name the schema and the account.
RDBConnectionStringPartial = "Database=halcyon_rdb;User ID=anaximander;Password=a-long-password;"

[AssetsRead]
Servers = "main"          # the name of the [Upstreams.…] table below

[Upstreams.main]
Host = "whip.example.net"
Port = 32700
Password = "the-whip-password"

[Server]
APIKeys = "a-long-random-key"       # whoever tells the program that a region changed must present it

# Remove this table to write the 3D map as well. It takes more time, memory and disk space.
[Tiles3D]
Enabled = false
```

**Do not write `localhost`** for a server on the same machine: in a container, that means the container itself. Use the
machine's name or network address.

The file holds passwords, so put it where only the program can read it, and delete the copy:

```sh
sudo install -o 1654 -g 1654 -m 400 Anaximander.toml config/
rm Anaximander.toml
```

The [setting reference](docs/configuration-reference.md) explains every setting, and there is a
[sample with all of them](Source/Anaximander/Anaximander.sample.toml).

### 4. Draw the map

Start the grid's regions first: a region that is offline and was never drawn cannot be placed on the map. Then run:

```sh
docker compose up -d
docker compose logs -f     # Ctrl+C stops the log, not the program
```

The program draws the whole map, then stays running and waits to hear about changes. `docker compose ps` says *healthy* once
the map is there. If it says *restarting*, the log says what is wrong, usually a setting or a password.

You should now have one `map-1-X-Y-objects.jpg` for each region, where X and Y are the region's grid coordinates:

```sh
ls data/maps
```

`map-2-…` and up are the zoomed-out tiles, and `ocean.jpg` is the picture for places without a region.

### 5. Serve the files

Publish the folder with your web server. Do **not** serve names that start with a dot: they are the program's own records.
The `raw` folder is a private cache too. For nginx:

```nginx
server {
    listen 80;
    server_name maps.example.net;
    root /srv/anaximander/data/maps;

    location ~ /\. { deny all; }
    location ^~ /raw/ { deny all; }
}
```

Reload the web server and ask for one of your regions, here the one at 1000, 1000:

```sh
curl -I http://maps.example.net/map-1-1000-1000-objects.jpg     # 200 OK
```

That is a rendered map, served. [Output files](docs/configuration-and-lifecycle.md#output-files) lists everything in the folder.

### 6. Show it to people

- **In the viewers' world map.** Give Halcyon the web address of the folder, with a slash at the end:
  `MapImageServerURI` in the simulators' `[SimulatorFeatures]` section, and `map_server_uri` in the user server's
  configuration. Viewers ask for the default JPEG names, so keep `ImageFormat` and `TileNameFormat` as they are.
- **On a web page.** You need a page that knows the tile names. The [map demo](docs/map-demo.md) in this repository has
  two 2D viewers and a 3D page to start from. To look at your map right away, on the machine that holds it, you need only Git
  and Python 3.12 or later:

  ```sh
  git clone https://github.com/kf6kjg/Anaximander2.git
  cd Anaximander2
  python3 eng/demo.py --no-database --maps /srv/anaximander/data/maps     # open the address it prints
  ```

### 7. Keep it up to date

Choose one of these. Either way only the regions that changed are drawn again.

- **Let the grid tell it.** The program is already listening, on port 8080 of this machine. Halcyon simulators send the
  notifications themselves from version 10.1.0 on, when their `[MapNotices]` section has the address and the key from step 3. For
  other senders, see the [HTTP API](docs/http-api.md).
- **Draw on a schedule.** Stop the running program with `docker compose down`, and have cron run this in `/srv/anaximander`
  instead. It draws what changed and exits:

  ```sh
  docker compose run --rm -T anax --config /config/Anaximander.toml \
    --log-config /app/container-log4net.config --server-mode false
  ```

To move to a newer version, see [upgrade and roll back](docs/upgrade.md). [Containers](docs/containers.md) has more about the
image, health checks and Kubernetes.

## Develop it

For developers who want to build Anaximander or change it. You need [mise](https://mise.jdx.dev/) (which installs the right .NET SDK),
Python 3.12 or later, Git, and access to nuget.org.

```sh
git clone https://github.com/kf6kjg/Anaximander2.git
cd Anaximander2
mise install
mise run restore    # locked: fails if a package differs from the committed lock files
mise run build
mise run test       # needs no containers or databases
```

[Building and testing](docs/building.md) covers the rest, and [running while you edit](docs/developing.md) covers
development against a local grid.

## Documentation

- To run it: [configuration and lifecycle](docs/configuration-and-lifecycle.md), [setting reference](docs/configuration-reference.md),
  [containers](docs/containers.md), [install from the archive](docs/install-from-archive.md), [HTTP API](docs/http-api.md),
  [upgrade and roll back](docs/upgrade.md)
- To show live avatars and vehicles on a map: the [live map relay](docs/live-map-relay.md), a separate optional program. It needs simulators
  that send live positions, which no Halcyon release does yet
- To understand or change it: [architecture](docs/architecture.md), [rendering](docs/rendering.md),
  [architecture decisions](docs/adr/README.md)

The [documentation index](docs/README.md) lists every page.

## License

Anaximander is licensed under the [MIT License](LICENSE), except for third-party code: `third-party/PrimMesher`
(derived from LibreMetaverse's PrimMesher, under its own BSD-style license; see its `LICENSE.txt` and `NOTICE.md`) and
the separately licensed LGPL-2.1-only plant-table generator in `eng/plant-templates` (see its `NOTICE`), which is a
development tool and is not part of the application or its releases.
