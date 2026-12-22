# 0056. Anax renders live demo sprites at map density

- Status: Accepted
- Date: 2026-12-01
- Kind: Change
- Extends: [0054](0054-synthetic-demo-scale-and-sprites.md), [0045](0045-live-map-relay.md)
- Extended by: [0057](0057-light-live-sprites-for-every-heading.md); [0088](0088-live-map-orientation-and-the-producer-appearance-snapshot.md), which replaces `root_yaw` with the full root orientation and writes the producer's snapshot contract; [0092](0092-animated-objects-as-a-still-frame.md): a sprite of an animated object shows its rest pose

## Decision

Opt into the sprite demonstration with `--sample --live --sprites`. The
simulator-free stand-in exposes the current permitted appearance of a physical
linkset or vehicle over an authenticated private endpoint. The snapshot holds
the linkset's prim rows in its root's frame, with the meaning of the database
columns: full shape, texture entry, extra parameters and materials. Anax draws
them through the region tile renderer's own per-prim path onto a canonical
north-facing transparent PNG, so every renderer change reaches sprites too.
There is no separate sprite renderer and no flat-colour part; the stand-in tints
the built-in blank texture as a real prim would. The live web server serves the
PNG alongside its subscriber stream; a relay without a renderer has no sprite
route. The region tile file service has its own read-only path. The
demonstration uses loopback and disposable processes. A real grid needs its own
deployment hardening and simulator work.

Advertise sprite references and quantized root yaw as a negotiated feed feature.
Bind the public reference to the current live epoch and appearance. Publish it
with motion and retire it on a hide, removal, stale region, or loss of
individual detail. Use private appearance revisions for deduplication so an
index rotation can reuse a completed image. Serve PNGs with `Cache-Control:
no-store`. Leaflet uses the root pivot and actual dimensions in meters to rotate
and place the image. Draw markers below six CSS pixels and while images are
unavailable. Classic uses the People layer described in
[0055](0055-limit-classic-to-firestorm-world-map.md).

At admission, limit starts to one per ten seconds globally, one per minute per
region, and one per 15 minutes per linkset. Cache a rejected snapshot, but not a
failed source read or missed render deadline: that linkset may start again after
one minute. Allow one active job and eight waiting, deduplicate across viewers,
and give tile work priority. Use at most four pixels per meter or the region
tile density, whichever is lower. Fit the result uniformly into a 64 × 64 pixel
PNG. Bound input and render work as well as output pixels, and keep sprite image
storage in memory. An asset prim over the sprite's triangle share is omitted, as
in a tile. Drain the private renderer through shutdown before releasing its
resources.

## Verification

[Demo verification commands](../map-demo.md#verification) exercise the owned
stand-in and Anax on loopback.
