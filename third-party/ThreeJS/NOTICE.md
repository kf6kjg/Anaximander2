# three.js (3D demo page)

three.js 0.187.0, MIT, copyright 2010-2026 three.js authors: https://github.com/mrdoob/three.js

`LICENSE` is the file of that name from the npm package, unmodified.

Anaximander uses three.js only in the local 3D demo page (ADR 0073), which is development tooling outside the solution and outside the published
service and release archive. The build is not committed: `eng/vendor-three.py` fetches the unmodified files into the git-ignored
`eng/map-demo/vendor/three/` with `npm pack three@0.187.0` (or the registry tarball, or `--tarball three=PATH`), refuses anything that does not
match the pinned npm integrity `sha512-Qiu7R+Cmh8CstZsY1uJOSWnVlfo7ZtNLV7mF8Jltk3LB3AtDu9cRZlcnRKkAk8Y4z6KKw35z7Y7Urd7jWY8etA==`, checks the files
against the SHA-256 list in `vendored-files.json` here, and copies `LICENSE` beside them. Keep the licence with any copy of the demo.

The npm package ships no minified build, so the kept files are the package's own ES modules, unmodified: `build/three.core.js`,
`build/three.module.js` and the add-ons the glTF loader imports (`GLTFLoader`, `BufferGeometryUtils`, `SkeletonUtils`, `Pass`). Everything else
(WebGPU and node builds, the other add-ons, source maps, types) is not fetched.

The demo's static export (`eng/demo.py --export`, ADR 0089) publishes the same unmodified files with this notice and `LICENSE` beside them,
in a public snapshot of the demo.
