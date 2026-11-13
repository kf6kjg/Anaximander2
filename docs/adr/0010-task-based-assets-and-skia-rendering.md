# 0010. Use task-based asset reads and Skia/CoreJ2K rendering

- Status: Accepted
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Modernization
- Implementation: Not started; source still uses callback waits and GDI+
- Supersedes: None; historical behavior in 0003/0004 has not been replaced
- Superseded by: None

## Context

The current image pipeline uses GDI+ and CSJ2K. Modern AssetTools returns an
SKBitmap, while Chattel's callback overload intentionally blocks until completion.
The application's wait after callback registration therefore cannot bound the
whole read. The static texture dictionary lacks an explicit native-image lifetime.

## Decision

Await Chattel's Task-returning GetAssetAsync with cancellation and a bounded read
deadline. Keep serial groups of parallel upstreams, local-store compatibility,
fallback colors and retry after misses. Remove Cloud Files construction and
reject configured `Type=cf` with an actionable migration error. A timeout/failure
must remain distinguishable from an asset miss.

Use AssetTools `ToImage()` with caller-owned SKBitmap and SkiaSharp/CoreJ2K for
Linux images; remove CSJ2K registration and System.Drawing.Common as the rendering
engine. Keep OBB geometry, filters, terrain blending, world transforms, image/grid
orientation and public JPEG/PNG contracts. This backend port does not select a
successor to the author's placeholder OBB algorithm.

Retain useful decoded-texture reuse with bounded memory, explicit ownership and
disposal, and coordinated same-ID access. Do not cache misses or permanent fallback
colors under the real ID, or dispose images while another render uses them.
Specific eviction/lease design remains Proposed pending concurrency/resource
measurements. Library wait cancellation does not imply aborted backend transport;
connector lifetime and shutdown must account for outstanding operations.

Publish images and UUID lookup files through same-directory temporary replacement,
keeping the last good result on failure. Internal TIFF replacement remains Proposed
in [0015](0015-lossless-raw-cache-migration.md); public naming is independent of
that choice. Preserve pixel/alpha semantics and test geometry/opaque colors
exactly, with documented JPEG/resampling tolerances.

## Consequences

This aligns decoding and drawing without a Linux GDI+ dependency, at the cost of
native library packaging and explicit unmanaged resource ownership. Byte-identical
JPEG is not promised. Keeping callbacks or merely replacing Bitmap types would
leave deadline and lifetime problems unresolved. No image equivalence, memory
stability or cancellation/shutdown behavior has been demonstrated yet.

## Evidence

- [Texture](../../Source/Anaximander/Texture/Texture.cs),
  [renderer](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs),
  [writer](../../Source/Anaximander/FileIO/TileImageWriter.cs), at `cb1b245`.
- Halcyon [task/callback contract](../../../halcyon/docs/chattel/adr/0011-first-successful-read-and-callback-contract.md),
  [consumer audit](../../../halcyon/docs/chattel/modernization/consumer-read-audit.md),
  [reader API](../../../halcyon/InWorldz/Chattel/ChattelReader.cs),
  [AssetTools API](../../../halcyon/InWorldz/Chattel-AssetTools/StratusAssetExtensions.cs),
  [imaging decision](../../../halcyon/docs/adr/0014-skiasharp-and-corej2k-for-imaging.md),
  inspected 2026-11-13. Halcyon's no-simulator-cache policy is not adopted here.
- Pending evidence: synthetic geometry/quadrants/alpha tests, real JPEG 2000 decode,
  retry/timeouts/shared-read tests, repeated native-resource workload and Linux publish.
