# Install from the release archive

For operators who run Anaximander directly on a machine, without a container. The [container](../README.md#run-the-application) is
the shorter way: with the archive you install the runtime yourself and set up the user and the service. The program is the same.

The archive is for Linux x64. The examples use the folders `/opt/anaximander` for the program, `/etc/anaximander` for the configuration and
`/var/lib/anaximander` for what it writes. Any others will do, but keep the configuration and the maps **outside** the
program's folder, so that you can replace the program later.

## 1. Install the runtime

The program needs the **.NET 11 and ASP.NET Core 11 runtimes**. On Linux the ASP.NET Core runtime package brings the .NET
runtime with it; see [Microsoft's install guide](https://learn.microsoft.com/dotnet/core/install/linux). Check that both
are there, each with a version that starts with 11.0:

```sh
dotnet --list-runtimes     # Microsoft.AspNetCore.App 11.0.x and Microsoft.NETCore.App 11.0.x
```

## 2. Install the program

Take the newest version number from the [releases page](https://github.com/kf6kjg/Anaximander2/releases), without the `v`, and put it in
the first line:

```sh
VERSION=X.Y.Z
curl -fLO "https://github.com/kf6kjg/Anaximander2/releases/download/v$VERSION/Anaximander-$VERSION-linux-x64.tar.gz"
curl -fLO "https://github.com/kf6kjg/Anaximander2/releases/download/v$VERSION/Anaximander-$VERSION-linux-x64.tar.gz.sha256"
sha256sum -c "Anaximander-$VERSION-linux-x64.tar.gz.sha256"
```

The last command must answer `OK`. Then unpack it, and create a user and folders for it:

```sh
sudo mkdir -p "/opt/anaximander-$VERSION"
sudo tar -xzf "Anaximander-$VERSION-linux-x64.tar.gz" -C "/opt/anaximander-$VERSION" --strip-components=1
sudo ln -sfn "/opt/anaximander-$VERSION" /opt/anaximander

sudo useradd --system --home-dir /var/lib/anaximander --shell /usr/sbin/nologin anaximander
sudo install -d -o anaximander -g anaximander /var/lib/anaximander
sudo install -d -o root -g anaximander -m 750 /etc/anaximander
```

## 3. Create the database account and the configuration

Create the account as in [step 2 of the README](../README.md#2-create-a-read-only-database-account), and write the configuration as in
[step 3](../README.md#3-write-the-configuration), with two differences:

- `localhost` works here, for servers on the same machine.
- Say where the maps go:

  ```toml
  [Folders]
  MapTilePath = "/var/lib/anaximander/maptiles"
  ```

Save it as `/etc/anaximander/Anaximander.toml`. It holds passwords, so let only the program read it:

```sh
sudo chown root:anaximander /etc/anaximander/Anaximander.toml
sudo chmod 640 /etc/anaximander/Anaximander.toml
```

The archive has a sample with every setting, `Anaximander.sample.toml`. If you give relative paths, they start from the
folder the program is **started in**, not from the configuration file's.

## 4. Draw the map

Start the grid's regions first: a region that is offline and was never drawn cannot be placed on the map. Then run:

```sh
cd /var/lib/anaximander
sudo -u anaximander dotnet /opt/anaximander/Anaximander.dll --config /etc/anaximander/Anaximander.toml
echo $?
```

This is **batch mode**: it draws the map once and exits. It logs to the screen and to `Anaximander.log` in the folder you
started it in. The exit code 0 means success, 1 that something failed while running (the log says what), and 2 that the
configuration is wrong or that another Anaximander is using the output folder.

The tiles are now in `/var/lib/anaximander/maptiles`. [Serve them](../README.md#5-serve-the-files) with that folder as the `root`, and
[show them to people](../README.md#6-show-it-to-people).

## 5. Keep it up to date

Choose one of these. Either way only the regions that changed are drawn again.

- **Batch mode on a schedule.** Run the command of step 4 from cron or a systemd timer. If a run is still busy when the
  next one starts, the second draws nothing and exits with code 2.
- **Server mode.** The program stays running, and the grid tells it when a region changes. Add
  this to the configuration, and [set it up as a service](configuration-and-lifecycle.md#run-it-as-a-service):

  ```toml
  [Startup]
  ServerMode = true

  [Server]
  ListenAddress = "192.0.2.10"        # leave this out to listen on this machine only
  APIKeys = "a-long-random-key"       # whoever sends notifications must present it
  ```

  It listens on port 6473. `http://ADDRESS:6473/health/ready` answers 200 once the map is up to date for the first time.
  The grid sends the notifications as in [step 7 of the README](../README.md#7-keep-it-up-to-date), with port 6473 in place of 8080.

To stop it, send SIGTERM or press Ctrl+C, and wait for it to exit before you start another on the same folder.
To move to a newer version, see [upgrade and roll back](upgrade.md#with-the-archive).
