# Anaximander2 documentation

These guides describe the application and its maintained workflows. Tool and
package versions are pinned in repository configuration; earlier implementation
reports and test-run logs are available through [Git history](history.md).

## Operate

| Guide | Use it to |
| --- | --- |
| [Configuration and lifecycle](configuration-and-lifecycle.md) | Configure TOML, environment/CLI overrides, paths, shutdown and logging |
| [Configuration defaults](configuration-reference.md) | Look up setting names, types and defaults |
| [HTTP API](http-api.md) | Configure the listener and send authenticated change notifications |
| [Containers](containers.md) | Run the image with Compose or Kubernetes and configure health probes |
| [Live map relay](live-map-relay.md) | Run and configure the separate live map relay: endpoints, limits, security notes |
| [Upgrade and rollback](upgrade.md) | Migrate an older installation while preserving its data |

## Develop and release

| Guide | Use it to |
| --- | --- |
| [Building](building.md) | Install prerequisites, build, test and publish locally |
| [Developing](developing.md) | Run with hot reload or watched containers against a local grid |
| [Map demo](map-demo.md) | Explore public 2D tiles with the independent read-only Leaflet viewer |
| [Halcyon libraries](halcyon-libraries.md) | The published Halcyon library packages, their locked versions and how to update them |
| [Integration tests](integration-tests.md) | Verify published processes against disposable MySQL/WHIP services |
| [Delivery](delivery.md) | Package verified archives and run the GitHub Actions workflow |

## Understand the implementation

| Guide | Covers |
| --- | --- |
| [Architecture](architecture.md) | Data flow, project boundaries and resource ownership |
| [Rendering](rendering.md) | Current rendering rules, assets, environments, water and ocean, lights and shadows, plants, image output, zoom caches and pixel verification |
| [Database compatibility](database-compatibility.md) | Routing, persisted formats and authoritative cleanup |
| [Architecture decisions](adr/README.md) | Decisions and their rationale, including historical context |
| [History](history.md) | Project lineage and access to previous documentation |

Keep operational guides aligned with the code. Record architectural reasoning in
ADRs, and leave superseded progress reports and one-off measurements in Git history.
