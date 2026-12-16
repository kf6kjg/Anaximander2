# 0069. Key each look value's jitter on that value alone, under a private per-installation salt

- Status: Accepted
- Date: 2026-12-16
- Recorded: 2026-12-16
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `Environment/LookSalt.cs` (new: the salt, its keyed step, its private file, its derivation from the database configuration), `AerialLook.Derive`, `WaterLook.Derive` and
  `AerialSky.Table` (a salt argument; the per-look SHA-256 stream and `AerialLook.Jitter` removed), `AerialRegion.From` and `AerialLookFile.Write`
  (the salt passed through; look file schema 4), `FileIO/RegionTilesetOutput.cs` and `Tiles3D/Structures/RegionStructureBaker.cs` (the salt, and
  its one-way fingerprint in the structure reuse key), `Program.cs` (the stored salt beside the processed store, else the derived one), `StructureBake.BakeVersion` 7, the
  page's `view3d-aerial.js` (reads schema 4 too). Container-free C# tests (`LookJitterTests`) and the Node and browser page tests; golden vectors
  re-recorded with a fixed test salt. Not run against an operator grid; the development grid was not rendered (the look file's shape is unchanged)
- Extends: [0025](0025-private-processed-region-store.md) (the salt is one more private file in the processed store's directory)
- Supersedes: in part, [0064](0064-aerial-perspective-sky-and-display-step-in-3d.md): "steps by a SHA-256 stream keyed by a fixed label and the look's
  own pre-jitter codes" and the sky table's "jittered ... the same way"; in part, [0068](0068-view-dependent-demo-water-over-a-baked-fallback.md):
  the water values' "content-keyed jitter of ADR 0064" and the consequence "the jitter hides a setting in one look only ... recorded for the owner, not
  addressed here". The jitter's size (-1, 0 or +1 of a step), its distribution, the quantization and the CIE76 bound of 1.0 stand
- Superseded by: in part, [0072](0072-skirt-bottoms-follow-the-edge-terrain-and-the-look-salt-comes-from-the-configuration.md): the salt's source (a 32-byte CSPRNG salt kept in the processed store) is now always derived from the database connection strings, with the store file only pinning it

## Context

The owner's rule (2026-12-14) is that environment settings are artist data: only derived, roughed-up values may ship, and recovering the source
settings must be impractical. ADR 0064 quantized each look's values and moved each by -1, 0 or +1 steps from a SHA-256 stream keyed by the look's own
codes, so one look's table gave its settings only roughly (a line fit of one look's reflectance table returned the fresnel scale 0.39 to 0.42 and the
offset 0.49 to 0.51 for 0.4 and 0.5). The stream differed from look to look, so where many looks share a setting (the development grid's 35 looks share
the EEP default water) the errors were independent and averaged away: the mean of the 35 fits gave 0.4015 and 0.4992 (ADR 0068, Consequences). The
values of ADR 0064 had the same weakness.

The owner decided (2026-12-16) to key each value's jitter on that value's own input alone, so identical settings always ship the identical coarsened
number and averaging across looks gains nothing, and asked whether the key could be computed from public information.

**It could.** The code is open. The key (a fixed label and quantized codes) is public data: the label, the field and the codes a candidate setting
quantizes to. Under the per-look key, an observer who guesses a whole look's settings (the EEP defaults are public, for one) reproduces its stream and
inverts every shipped value exactly. Under the owner's per-value key it is worse: each value can be tested alone, so the shipped value `q + step(q)` is
inverted to the quantized `q` by trying at most three candidates, and the jitter protects nothing beyond the quantization.

## Decision

**Per-value keying.** The step of every jittered value is a function of the value's field name, its position in the field and its own quantized code,
and of nothing else: not the other values of the look, not the frame. A setting shared by many looks therefore ships as one number whichever looks
carry it. The values are, in `AerialLook`: `ext` (3), `scatter` (27), `reach`, `light` (2), `tone` (17, kept non-decreasing afterwards as before) and
`hdr` (0 stays 0); in `WaterLook`: `fog` (3), `thick`, `reflect` (9), `lean` (2), `sun` (2) and `glint` (7, code 0 stays 0); and the sky table's 408
bytes (`AerialSky`), each keyed on its position and its byte.

**A private salt.** The step is one byte of `HMAC-SHA256(salt, label, index, code)` modulo 3, minus 1: the distribution ADR 0064 set. The salt is 32
bytes from the operating system's CSPRNG (`LookSalt`), generated once and kept in `.anaximander.look-salt` in the processed store's directory
(`Folders.ProcessedDataPath`, ADR 0025: private, owner-only permissions on Unix, never served). Where no processed store is open (the shipped
configuration leaves `ProcessedDataPath` blank, and a container has no persistent user data to keep a file in), nothing is stored: the salt is derived
with HKDF-SHA256 from the private database connection strings (`MasterDatabaseConnectionString` and `RDBConnectionStringPartial`, each length-prefixed),
with the fixed info label "anaximander look salt v1". Those strings are private and stable per installation, so the salt is the same at every start with
no file; they are used for the derivation only and never kept, logged or published. It is stable across runs, so output stays deterministic for an
installation, and it is never logged, published or part of a published name (`ToString` hides it; only a one-way keyed fingerprint enters the private
structure reuse key). A missing, short, damaged or unreadable stored file is replaced by a new salt with one warning, and a store directory that cannot
be written gives a salt for that run only, with the same warning. **Every content address that depends on it then changes once**: the look file's name and the 3D tiles that carry look values (the
water panes' colour ramp; the structure reuse key holds the fingerprint, so every region is baked again). Tests use a fixed test salt.

**Versions.** The look file is schema 4 (the same shape as schema 3; the reader accepts exactly 4, the page reads 2, 3 and 4), so a file of the old
keying is never taken for a current one, and `StructureBake.BakeVersion` is 7 (every region is baked and drawn again once, tile names change).

## Consequences

- Averaging gains nothing: on a synthetic set of 35 looks sharing every water setting and differing in the sun, the mean fit of the reflectance
  tables was 0.3994 and 0.4996 under the old keying (one look: 0.3927 and 0.4948; the fits ranged 0.3875 to 0.4125) and is exactly each look's own fit,
  0.3958 and 0.4948, now.
- A value now carries a fixed offset per quantized code, so two settings one step apart can ship in the other order or as one number (the owner's
  keying; the tone table is made non-decreasing as before). Shipped values stay within one step of the quantized code, and the CIE76 bound holds.
- An installation that loses its salt file (a new volume, a deleted directory) publishes new look values, once. With no processed
  store, changing either database connection string (a new password, a new host) gives a new salt and renames the look files once, with no warning;
  the derived salt is as private as those strings, which are no better kept than the configuration file. Switching between a processed store and none
  also changes the salt once. Two installations of one grid shipping different values for one setting is expected. Holding two published files from different salts, an
  observer can average them, so the salt should be kept.
- The salt does not make the values exact-proof: it removes the free inversion and the averaging, and leaves the quantization and one step of
  uncertainty per value, as ADR 0064 intended. Someone who obtains the salt file can undo the jitter (not the quantization).
- Regions carried over from the published look file across a salt change keep their old-salt values until they are drawn again; the structure
  reuse key changes with the salt, so the next render draws them all.

## Evidence

- [`LookSalt`](../../Source/Anaximander/Environment/LookSalt.cs), [`AerialLook`](../../Source/Anaximander/Environment/AerialLook.cs),
  [`WaterLook`](../../Source/Anaximander/Environment/WaterLook.cs).
- [`LookJitterTests`](../../Source/UnitTests/Environment/LookJitterTests.cs): looks sharing a setting ship the same code; the averaged fit of 35
  looks equals one look's; different salts give different codes; the salt's file, stability, regeneration and warning; with no store the derived salt is stable, differs with the connection string and is never
  persisted; nothing published, in a
  published tile folder, or printed contains the salt.
