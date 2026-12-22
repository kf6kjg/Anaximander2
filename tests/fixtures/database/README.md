# Halcyon database compatibility inputs

`core.sql` and `region.sql` contain exact CREATE TABLE statements extracted from
Halcyon's tracked `bin/halcyon-core-base.sql` and `bin/halcyon-rdb-base.sql`.
`provenance.json` records the observed HEAD and SHA-256 of each source file and
the persistence writer. Only documentation changes were dirty at inspection;
Halcyon's HEAD advanced independently during this session. File hashes identify
the actual inputs. No simulator assembly, library source, owner dump or credential
was imported. SQL schemas retain their source licensing; fixtures contain no rows.

`region-terrain-materials.sql` is a synthesized equivalent of the `region_terrain_materials` table Halcyon's region upgrade 4 creates (PBR
terrain, ADR 0083), with no rows; `provenance.json` records the reference file's hash.

`parcel_environment` in `region-environment.sql` and the `land` table in `land.sql` (the base dump's statement, unchanged) back the parcel
environment read (ADR 0036); `provenance.json` records the Halcyon sources cited for the bitmap layout and the
parcel override gate.

`primitems.sql` is the base dump's object inventory table, unchanged and without rows, for the read of animated objects' animations (ADR 0092).

Tests insert entirely synthetic rows into two disposable MySQL containers, with
separate core/local-region schemas and an independently routed remote-region
server. The pinned official image digest is in provenance.json. Existing containers
are neither used nor cleaned. There is no connection to a running grid database.

`texture-entry-v1.bin` was generated once from synthetic constants by the real
LibreMetaverse 1.2.5.188 / matching Types and StructuredData packages, in an isolated
net11.0 console under /tmp. Its legacy OpenMetaverse generator source is retained
as `texture-entry-generator.cs.txt`; package DLLs are not committed. Dependencies
came from official NuGet flat-container version/package URLs. The binary is not
regenerated through LibreMetaverse 3 during tests. It pins default texture UUID,
RGBA quantization and face-2 UUID/color overrides across the namespace/immutable
struct migration. The synthetic output is CC0-1.0; generator code uses repository
MIT terms. Regenerate deliberately with the recorded legacy packages, then inspect
the decoded values/hash; do not silently rewrite it using the current decoder.

The terrain bytes remain `../baseline/terrain.f64le`, generated independently as
little-endian doubles `10 + x/2 + y/8`, x outer/y inner. Halcyon's writer uses
BinaryWriter.Write(double) in that order, replacing exact zero with double.Epsilon.
No Thoosa/protobuf terrain decoder is involved.
