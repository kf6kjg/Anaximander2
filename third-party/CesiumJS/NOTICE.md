# CesiumJS (3D demo page)

CesiumJS 1.148.1, Apache-2.0, copyright 2011-2026 CesiumJS Contributors:
https://github.com/CesiumGS/cesium

`LICENSE.md` and `ThirdParty.json` are the files of that name from the npm package, unmodified. Its
`LICENSE.md` carries the Apache License 2.0 and the notices of the third-party code built into CesiumJS
(Knockout, earcut, pako, protobuf and others), which apply to the vendored build.

Anaximander uses CesiumJS only in the local 3D demo page (ADR 0059), which is development tooling outside the
solution and outside the published service and release archive. The build is not committed: `eng/vendor-cesium.py`
fetches the unmodified built files into the git-ignored `eng/map-demo/vendor/cesium/` with `npm pack cesium@1.148.1`
(or the registry tarball `cesium-1.148.1.tgz`, or `--tarball`), refuses anything that does not match the pinned npm
integrity `sha512-Lvx3l9KRI6QiPf8E/lkL869a/JzfjOVNeTEtmaqPsOo2Z2jXKets8LrsASCP5D9NgiFa0MCKKOQYGSgbRzWN3g==`, checks the
files against the SHA-256 list in `vendored-files.json` here, and copies `LICENSE.md` beside them. Keep the licence
with any copy of the demo.

Not fetched: the ES module builds, the unminified build, TypeScript types, most Assets (globe, sky and lens-flare
textures, other credit logos), the widget images and other stylesheets, the zip worker and Google Earth parser.
The page shows CesiumJS's own credit logo, which is the engine's attribution.
