# 3DTilesRendererJS (3D demo page)

3DTilesRendererJS (npm `3d-tiles-renderer`) 0.5.5, Apache-2.0, copyright NASA-AMMOS and contributors:
https://github.com/NASA-AMMOS/3DTilesRendererJS

`LICENSE` is the file of that name from the npm package, unmodified. The package carries no separate `NOTICE` file, so there is none to keep
with it (checked against the 0.5.5 tarball); its `LICENSE` is the Apache License 2.0.

Anaximander uses it only in the local 3D demo page (ADR 0073), which is development tooling outside the solution and outside the published
service and release archive. The build is not committed: `eng/vendor-three.py` fetches the unmodified files into the git-ignored
`eng/map-demo/vendor/3d-tiles-renderer/` with `npm pack 3d-tiles-renderer@0.5.5` (or the registry tarball, or `--tarball 3d-tiles-renderer=PATH`),
refuses anything that does not match the pinned npm integrity
`sha512-d6UNwdoZbPAcDatyvuX93RrNEPegLoKl6DbzmrFzREqV4riohpUXj5QSN7Pmfv72jc3Z3x75m/jHLsldR/qpdw==`, checks the files against the SHA-256 list in
`vendored-files.json` here, and copies `LICENSE` beside them. Keep the licence with any copy of the demo.

Kept: the `three` and `three/plugins` entry points (`build/index.three.js`, `build/index.three-plugins.js`) and the four shared chunks they
import. The package's own runtime dependencies (`pbf`, `pmtiles`, `@mapbox/vector-tile`) are bundled into those chunks, so nothing else is fetched.
Not fetched: the other engines' entry points (Babylon.js, PlayCanvas, react-three-fiber), source maps and the unbuilt `src/`.

The demo's static export (`eng/demo.py --export`, ADR 0089) publishes the same unmodified files with this notice and `LICENSE` beside them,
in a public snapshot of the demo.
