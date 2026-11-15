# History and remaining work

Research date: 2026-11-14. This repository's sole configured remote is
[kf6kjg/Anaximander2](https://github.com/kf6kjg/Anaximander2); GitHub identifies it
as an independent repository, not a fork. The archived
[kf6kjg/Anaximander](https://github.com/kf6kjg/Anaximander) is its predecessor.
Halcyon remains a separate simulator/library repository. Its general issue queue
is outside this cartographer inventory. Historical architecture evidence is in
ADRs 0001–0007; accepted directions do not certify runtime completion.

The 2016 work established direct DB reads, coordinates, public tiles and the
notification boundary. The 2017 batch/server split made a persistent listener
optional. `e2831988224527cd1ddf08c98eb8045e4d2834f9` changed partial zoom updates
to retain raw full-resolution images: its actual patch adds raw-folder reads and
writes, and its author reports TIFF avoided color changes observed with BMP.
ADR 0017 replaces that storage with tested lossless PNG without erasing the
reason for keeping high-quality intermediate children.

`b2687431bf1a8a81a17cf0e0ed6333b3c11237dd` (2019-01-27) corrects same-host
RDB routing: the diff derives a missing host from the main connection while
retaining separate RDB credentials/database. This was not a source DB schema
migration. Current separate-server and same-host fixture checks preserve this
boundary with MySqlConnectionStringBuilder rather than brittle string splitting.
`e8812a1e8b10db2b6320261fa33ede334625afcf` fixes MaxParallism consistently
in sample and consumers; `626c39318dcc41a3c81c2cb0ae167faecdcc3e75` clarifies
that DatabaseFolderPath is an asset cache, not the map database.
`13d6dd0fa720fe025e1486f43c7d2de24be5d118` changes only the protobuf-net
binding redirect from 2.3.0 to 2.3.7. It is not a terrain format conversion.

The local `origin/realrender` tip `3597068` contains a RenderXF experiment;
its renderer still has “TODO: build prims”. `origin/dotnet5` (`ed883aa`) changes
project targets/dependencies. Neither patch establishes a complete modern Linux
renderer. They were inspected rather than silently transplanted. OBB remains
the supported renderer. The modernization commits `7ab0eee`, `3627a87`,
`fbef0cd`, `8362fc1` and `9392c07` supply actual pixel, DB, HTTP, lifecycle and
real-service process evidence; SDK conversion alone did not complete the port.

The wiki was actually cloned and read at
`e1140b9f572947d346989205fada5f1bfcf80050` (Home.md only). Its server-WIP,
INI/exe.config and AppVeyor/Travis release instructions describe legacy behavior.
Maintained [build](modernization/sdk-projects.md), [upgrade](upgrade.md) and
[delivery](delivery.md) instructions supersede those operator steps. The external
wiki has not been edited. GitHub Actions replaces AppVeyor by current owner
instruction; automatic releases were not authorized.

Open feature requests for full geometry, depth intersection, alpha, shadows,
void-edge rendering and offline overlays remain distinct from runtime migration.
For example [#8](https://github.com/kf6kjg/Anaximander2/issues/8) asks for real
prims; bounding-box pixels cannot establish that feature as fixed.
[#18](https://github.com/kf6kjg/Anaximander2/issues/18) has direct atomic-write
and concurrent image-read evidence on this branch, but its proposed closure
should wait for integration/publication. The full dated issue/PR disposition
list and proposed owner actions live in the external modernization handoff folder.
No issue was closed, PR merged, message posted or repository archived by this work.
