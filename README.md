> Modernization: work on `modernize/dotnet11`. The five-project .NET 11 SDK
> solution is `Anaximander.slnx`; Debug/Release, tests and Linux published startup
> pass through brief 08, including TOML, incremental refresh and real WHIP/MySQL
> integration with source-isolated published processes. Release packaging remains.
> See [build commands and remaining work](docs/modernization/sdk-projects.md)
> and the [verified library prerequisite](docs/modernization/halcyon-libraries.md).
> See [configuration, migration and lifecycle](docs/modernization/configuration-and-lifecycle.md)
> and [integration commands and evidence](docs/modernization/integration-tests.md).
> Historical build/release instructions below describe the legacy application.

<div style="float:right">
<a href="https://ci.appveyor.com/project/kf6kjg/anaximander2">Appveyor <img alt="Appveyor Build Status" src="https://ci.appveyor.com/api/projects/status/github/kf6kjg/anaximander2?svg=true&branch=master" style="display:block;"/></a>
</div>

Anaximander the Grid Cartographer is a map tile generator for [Halcyon][]-based servers using C# utilizing parallel processing and advanced tree data structures to generate only what is needed in as short a time as possible.

For installation and building instructions, please see the [Anaximander2 wiki][wiki].

For the history buffs: [Anaximander][] was an early Greek scholar and philosopher who is credited as being one of, if not the, first to draw a map of the world.

[Halcyon]: https://github.com/HalcyonGrid/halcyon
[wiki]: https://github.com/kf6kjg/Anaximander2/wiki
[Anaximander]: http://en.wikipedia.org/wiki/Anaximander

# Supported operating systems

At this time, only the following operating systems are being supported and tested, as I am only one guy on one computer:

* Ubuntu Linux 16.04 and newer

Open source contributions are very welcome - especially as regards testing and correcting for other operating systems.

Architecture and modernization decisions are recorded in [docs/adr](docs/adr/README.md).
