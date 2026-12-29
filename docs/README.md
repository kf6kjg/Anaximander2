# Anaximander documentation

New here? Start with the [README](../README.md): it says what Anaximander is and takes you, step by step, to a first map
on your web server, with the container image. The pages below go further.

## Run it

For grid operators.

| Page | Read it to |
| --- | --- |
| [Configuration and lifecycle](configuration-and-lifecycle.md) | Choose and override settings, run it as a service, and learn what it draws, writes and logs |
| [Setting reference](configuration-reference.md) | Look up a setting: its values, its default and what it does |
| [Install from the release archive](install-from-archive.md) | Run it without a container |
| [Containers](containers.md) | Run the image with Docker, Compose or Kubernetes, with health checks |
| [HTTP API](http-api.md) | Tell a running server that a region changed |
| [Upgrade and roll back](upgrade.md) | Move from 3.0 or 2.x to a newer version, or back |
| [Map demo](map-demo.md) | Look at your map with the 2D and 3D demo viewers (demo grade, not for production) |
| [Live map relay](live-map-relay.md) | Show avatars and vehicles moving on a map, with a separate optional program |

## Build and change it

For developers and maintainers.

| Page | Read it to |
| --- | --- |
| [Architecture](architecture.md) | Learn the parts, the data flow and the rules that hold them together |
| [Building and testing](building.md) | Install the tools, build, test and publish on your machine |
| [Developing](developing.md) | Run it from source against a local grid, restarting as you edit |
| [Rendering](rendering.md) | Know what is drawn, and exactly how |
| [Database compatibility](database-compatibility.md) | Know which tables are read, and how stored values are interpreted |
| [Integration tests](integration-tests.md) | Test the published program against real MySQL and WHIP servers |
| [Halcyon libraries](halcyon-libraries.md) | See which Halcyon packages are used, and update them |
| [Delivery](delivery.md) | Package, check and publish a release |
| [Fidelity capture](fidelity-capture.md) | Compare a tile with what a viewer shows |
| [Live map load tests](live-map-load.md) | Measure how many viewers one relay serves |
| [Architecture decisions](adr/README.md) | Find out why something is the way it is |
| [History](history.md) | See where the project comes from, and find removed documents |

The formats and rules between the live map's programs are specified in [live-map](live-map/README.md).

When you change the program, change its page here in the same commit. Record a decision and its reasons as an architecture
decision; leave measurements and progress to the commit message.
