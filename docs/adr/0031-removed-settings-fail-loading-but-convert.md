# 0031. Name removed settings: fail when loading, drop with a note when converting

- Status: Accepted
- Date: 2026-11-18
- Recorded: 2026-11-18
- Kind: Change
- Implementation: `ConfigurationLoader` (removed-settings table), `LegacyIniReader`, `--convert-ini`; tests in `ConfigurationTests`; behavior described in [configuration and lifecycle](../configuration-and-lifecycle.md)
- Supersedes: None. Refines [0013](0013-toml-transition-and-cooperative-lifecycle.md) (the INI conversion command and validation of keys) and [0026](0026-coarse-prim-meshes-and-depth.md) (removal of `MapTileInfo.RenderTechnique`) without changing either decision.
- Superseded by: None

## Context

[0013](0013-toml-transition-and-cooperative-lifecycle.md) validates configuration keys and offers a
one-release INI-to-TOML conversion. [0026](0026-coarse-prim-meshes-and-depth.md) removed the second
renderer and its `MapTileInfo.RenderTechnique` selector and said existing configurations must remove it.
Neither says what a removed key looks like to an operator. In practice an old INI that still set it
failed the converter with the same message as a typo ("unknown configuration setting"), pointing at a
line and nothing else. Silently ignoring a removed key while loading would be worse: a service could run
with a configuration that no longer means what its author wrote, which is exactly what failing on
unknown settings prevents. A converter is different: its job is to carry a configuration forward, and
a setting that no longer exists has nothing to carry.

## Decision

Keep a small table of settings that were removed on purpose, each with the replacement advice.

- **Loading** (TOML, INI, command line, environment) still fails on a removed key, as on any unknown
  key, but the error names the key, says it was removed and says what to do instead.
- **Converting** (`--convert-ini`) drops a removed key, reports it on standard error with its location,
  records the note in the header of the generated TOML, and continues. The conversion still refuses any
  key that never existed, and still never overwrites its output.
- A setting is added to the table in the same change that removes it, with the ADR that removed it.
  `MapTileInfo.RenderTechnique` is the first entry.

## Consequences

An operator migrating an old INI gets a TOML plus a visible list of what was dropped, instead of
editing and re-running once per removed key. A stale TOML still fails loudly. The table is code that
must be maintained with each removal; an unlisted removal degrades to today's generic message, never to
silent acceptance. The converter copies comments through unchanged, so a comment that described a
dropped key can remain in the header of the output.

## Evidence

- `ConfigurationTests`: removed keys fail loading with advice in INI and TOML; converting drops the key,
  notes it, keeps other settings and writes the note into the TOML; unknown keys still fail both;
  nothing is written for a rejected input.
- Observed with an operator INI carrying `RenderTechnique` after [0026](0026-coarse-prim-meshes-and-depth.md).
