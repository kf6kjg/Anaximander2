# 0015. Evaluate a lossless raw-cache migration

- Status: Superseded
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Modernization
- Implementation: Evaluation concluded in brief 04; versioned PNG selected in 0017
- Supersedes: None; if accepted and implemented, supersede only 0005's TIFF-cache choice
- Superseded by: [0017](0017-skia-ownership-and-png-zoom-caches.md)

## Context

Server-mode partial zoom updates reuse full-resolution TIFF intermediates to
preserve untouched quadrants. Skia cannot be assumed to encode that format. The
cache is rebuildable output, not source database persistence or a public tile URL.
The historical author rationale for TIFF is recorded in
[0005](0005-coordinate-tiles-and-zoom-hierarchy.md).

## Decision

Evaluate lossless PNG for new internal raw caches if retaining TIFF needs another
dependency. Before acceptance, verify actual encoder support, alpha/color/pixel
behavior, storage/load costs and partial-update correctness. Consider retaining
TIFF with an explicit codec versus rebuilding the cache as PNG; no choice is
implemented or final here.

A migration must version/isolate the new cache, deliberately decide whether old
TIFF reading is needed, document regeneration and retain public JPEG/PNG naming.
Old TIFFs must never be interpreted as PNG or authorize deletion of public/unrelated
files. Choose directory/metadata identity and rollback behavior with actual fixtures.

## Consequences

PNG could simplify Linux dependencies but change cache size/time and require an
initial rebuild. TIFF compatibility could avoid that rebuild at the cost of an
extra codec. Acceptance requires correct untouched quadrants, fresh/old cache
coexistence, crash/failure handling and a documented regeneration path. Add scoped
reciprocal supersession links only when the replacement takes effect.

## Evidence

- [WriteRawTile/LoadRawTile](../../Source/Anaximander/FileIO/TileImageWriter.cs),
  [partial composition](../../Source/Anaximander/TileZooming/SuperTileGenerator.cs), at `cb1b245`.
- `e283198` (2017-01-08) and `4698051` (2017-01-12), TIFF rationale/server-only use.
- [Selected imaging backend](0010-task-based-assets-and-skia-rendering.md);
  encoder/migration benchmarks and correctness tests are still pending.

### Evaluation concluded 2026-11-13

The selected Skia API has no TIFF encoder. Brief 04 implemented and tested
versioned lossless PNG, legacy-TIFF isolation and full zoom reconstruction on a
missing/corrupt new cache. See [0017](0017-skia-ownership-and-png-zoom-caches.md)
for the accepted choice and reciprocal scoped supersession of 0005. The evaluation
text above is preserved as the question that led to this decision.
