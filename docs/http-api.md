# HTTP API

For operators, and for anyone who writes a program that tells Anaximander about changes. In server mode it listens for **change
notifications**: "something changed in this region, look again". It draws what needs drawing and answers when the map is up to date.

Halcyon simulators send these notifications from version 10.1.0 on, when their `[MapNotices]` section has the address and the key. You then need this page only
to set up the listener or to find out why a notification fails.

Server mode is off by default. [Run it as a service](configuration-and-lifecycle.md#run-it-as-a-service) shows how to turn it on.

## Try it

Ask whether the server is ready, then report a change of the terrain and of an object in one region. Use your API key and the region's UUID:

```sh
curl http://localhost:6473/health/ready

curl -i -X POST http://localhost:6473/updateregion/11111111-2222-3333-4444-555555555555 \
  -H "Authorization: a-long-random-key" \
  -H "Content-Type: application/json" \
  -d '{"changes":["TerrainElevation","Prim"]}'
```

The second answers `204 No Content` once the map is up to date. Send a notification only after the change was saved to the database, because
that is where the server looks.

## Requests

| Request | Key | Answer |
| --- | --- | --- |
| `GET /health/live`, `/health/startup`, `/health/ready` | No | 200 or 503 with a short JSON text. See [health checks](containers.md#health-checks) |
| `GET /test` | No | 200 with the text `OK` |
| `GET /maprules` | No | 200 with the [rules](#rules-for-simulators) for any region |
| `GET /maprules/REGION-UUID` | No | 200 with the rules for one region |
| `POST /updateregion/REGION-UUID` | Yes | 204 when the map is up to date |
| `POST /updateregion/REGION-UUID?force=true` | Yes | The same, but [draws without comparing](#forcing-an-update) |

The key goes into the `Authorization` header as it is, without `Bearer` or any other word before it. The body of a `POST` is a JSON object with one field,
`changes`: 1 to 64 names of [categories](#change-categories-and-published-rules).

### Answers to a notification

| Status | Meaning | What to do |
| --- | --- | --- |
| 204 | The map is up to date. For a change that is only to an environment: it is [scheduled](#environment-changes-wait) | Nothing |
| 400 | The UUID, the body, a category or `force` is wrong, or the content type is not JSON | Correct the request |
| 403 | The key is missing or wrong | Correct the key |
| 413 | The body is larger than `MaxRequestBodyBytes` | Send less |
| 429 | The queue is full | Wait as long as `Retry-After` says (1 second), then try again, waiting longer each time |
| 500 | The update failed. The server's log says why. A region that is not in the grid's list fails too | Look at the log. Trying again is safe |
| 502 | The server has no handler for updates | Not expected from Anaximander itself; look for a proxy in between |
| 503 | The first map is not finished, or the server is stopping | Try again later |

Sending a notification twice does no harm. So if a connection is lost before the answer arrives, send it again.

## What an update draws

The server compares the named region, and the regions around it, with what their tiles were drawn from. It draws those that
[have to be drawn](configuration-and-lifecycle.md#partial-updates), and then the zoomed-out tiles above them.

So 204 does not always mean that something was drawn. A door that a script opened draws nothing. Neither does the `RegionStart` of a region
that comes back as it was. The categories you send do not limit what is compared.

### Forcing an update

`?force=true` draws the named region, the regions around it and their 3D tiles without comparing. Use it when you want a small change to show that the
server would otherwise leave for later. It is drawn at once, also when the only category is `Environment`.

`force=false` is the same as leaving it out. Any other value, or giving it twice, is answered with 400.

## Change categories and published rules

| Category | Send it when |
| --- | --- |
| `RegionStart` | a region came online |
| `RegionStop` | a region went offline |
| `TerrainElevation` | the shape of the land changed |
| `TerrainTexture` | the textures of the land changed |
| `Prim` | objects changed |
| `Environment` | the sky, water or day cycle (EEP) of the region or one of its parcels was set or removed |

Spell the names exactly like this. Any other name, a number or a different case is answered with 400, and nothing is done. A name given twice counts once.

### Environment changes wait

Scripts can change an environment many times a minute, so a notification whose **only** category is `Environment` is not drawn at once:

- It is answered with 204 as soon as it is scheduled. The answer does not say when the picture will be current, and a failure later
  is only logged.
- The first one for a region starts a wait of `[Server] EnvironmentRenderDelaySeconds` (default 600). Others that arrive in that time join it and
  do not make it longer. Then the region is updated once.
- One that arrives while that update is waiting its turn or running starts one more wait.
- With a delay of 0, every notification is handled at once.
- A notification with `Environment` **and** another category is handled at once, and ends a wait for that region, since the update reads the
  environment anyway.
- While [environments are off](configuration-and-lifecycle.md#region-environments), it is answered with 204 and nothing is done, because the
  picture cannot change. If they are off because `"auto"` found nothing, the server looks once more first. (With a delay of 0 it is handled like
  any other notification.)
- A UUID that the server does not know is handled at once, and fails if the region is not in the grid.

Waits are kept in memory. They are lost when the server stops, and the next start finds the change by itself. The reasons are in [ADR 0037](adr/0037-delayed-environment-renders.md).

### Rules for simulators

`/maprules` and `/maprules/REGION-UUID` tell a simulator which events to report. The list `info.pushNotifyEvents` holds:

| Event | Category to send |
| --- | --- |
| `ValidatedPrimDBUpdate` | `Prim` |
| `TerrainUpdate` | `TerrainElevation`, `TerrainTexture` |
| `EnvironmentUpdate` | `Environment` |

The list is fixed. Older versions of Anaximander do not know `Environment` and answer 400 to it, so send it only to a server whose rules name
`EnvironmentUpdate` ([ADR 0032](adr/0032-environment-change-notification.md)).

The JSON uses camel case, with names for choices and `null` for fields without a value.

## Set up the listener

All settings are in the [`[Server]` table](configuration-reference.md#server).

**Keys.** `APIKeys` needs at least one key; separate several with commas. Spaces around a key do not count. Keys are never logged. Treat them as
passwords: without TLS they cross the network in clear text.

**Address.** By default the server listens on this machine only. Set `ListenAddress` to one of the machine's IP addresses to accept others, or to
`0.0.0.0` for all, and let your firewall admit only the simulators.

**TLS in the program.** Set `UseSSL = true` and `CertificatePath` to a PFX file that holds the certificate and its key, with
`CertificatePassword` if it has one. The program does not obtain or renew certificates.

**TLS in a proxy.** Leave `UseSSL` off, listen on an internal address, and set `AdvertisedBaseUri` to the address that callers use, for example
`https://maps.example.net/anax`. If it has a path, as here, the proxy has to remove that path before it passes the request on. The program does not read
forwarding headers.

**The address it gives out.** Without `AdvertisedBaseUri`, the server names itself by `Domain`, `UseSSL` and the port. If `Domain` is a name
other than `localhost`, set `ListenAddress` too, because the server cannot listen on a name.

## How updates are handled

For maintainers, and for those who write a sender.

- **One at a time.** One worker takes updates in order of arrival, and does the reading, the drawing, the zoomed-out tiles and the cleanup. Up to
  `UpdateQueueCapacity` more (default 32) wait. Updates are not merged, except those that wait as environment changes. Those take no place in the
  queue, and never run at the same time as another update.
- **Fresh reads.** Each update reads the grid's list of regions again first.
- **A caller that gives up** cancels its update. Files that were already replaced stay.
- **Stopping.** The server takes no more work, cancels what it accepted and waits for the worker. Callers that are still connected get 503. It
  releases the output folder only when nothing writes to it any more.
- **Strict input.** A JSON body with an unknown field, a field given twice or a number for a name is refused with 400.
- **Errors say little.** An answer never holds an exception's text. The web framework's own logging is off, so that no request header ends up in a log.

`mise run test-http` tests all this over real HTTP and HTTPS connections, without a database.
[Integration tests](integration-tests.md) cover updates that change the database.
