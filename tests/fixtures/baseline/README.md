# Synthetic characterization fixtures

All data/images in this directory were created for this repository on 2026-11-13
by a generator kept in Git history (below), without input
from a database, operator cache, third-party artwork or existing map. The author
of these synthetic fixtures dedicates them to the public domain under
[CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/).
The generator/verifier code uses the repository's MIT license.
`manifest.json` records SHA-256 and the actual Pillow/libjpeg/OpenJPEG versions.

These are **source-derived contracts and independent reference calculations**,
not captured legacy renders. Pillow's codec outputs were executed; the legacy
renderer, CSJ2K, Skia and CoreJ2K have not processed these inputs yet.

- `terrain.f64le`: 256×256 little-endian doubles, x outer/y inner, height in
  meters `10 + x/2 + y/8`. SW (0,0)=10, NW (0,255)=41.875,
  SE (255,0)=137.5, NE (255,255)=169.375. Interior (13,29)=20.125.
  The asymmetry detects axis swaps. Binary layout follows Terrain.cs;
  elevations/water/texture settings are not serialized in this heightfield.
- `linked-prim.json`: root at (100,120,30), rotated +90° about Z; child offset
  (8,2,4), local rotation +45°, scale (4,2,6). Expected world center (98,128,34),
  rotation +135°; four XY corners listed in local corner order
  (-X,-Y),(-X,+Y),(+X,+Y),(+X,-Y). Top Z=37. All quaternions use XYZW.
  Inputs model `ComputeWorldPosition/Rotation`; this is not a DB texture-entry
  blob or proof of OBB visibility/sorting/rasterization.
- `nw/ne/sw/se.png`: four 8×8 solid tiles, respectively red/green/blue/yellow.
  Grid coordinates (1000,1001)/(1001,1001)/(1000,1000)/(1001,1000) belong to
  parent Z=2 origin (1000,1000). `quadrants-expected.png` is the derived 16×16
  unscaled assembly. Its top row is north. Real tiles default to 256×256;
  production composition builds 512×512 then reduces to 256×256. Use interior
  samples when comparing a scaled image; interpolation seams are not specified.
- `overlay.png`: 2×2 RGBA with alpha 0,128,255,64 in image row order. On opaque
  blue, source-over expected RGBA is (0,0,255,255), (128,0,127,255),
  (0,255,0,255), (0,0,255,255). This is a composition oracle, not a claim about
  the terrain water shader's HSV interpolation.
- `texture-source.png`: 8×8 RGB gray ramp `16*x + 8*y` in image coordinates.
  `texture.jpg` is quality 95, no chroma subsampling, baseline/non-progressive.
  `texture.jp2` uses reversible/lossless JPEG 2000. The corresponding
  `texture-*-decoded.rgb` files hold 8×8×3 RGB bytes in top-down row order,
  measured with Pillow. JP2 must match source exactly; JPEG has maximum channel
  error 2 against source (other decoders may differ by 1 from reference bytes).
- `protocol.json`: illustrative requests/rules/error JSON, raw Authorization,
  UUID lookup text and intended statuses. It explicitly marks the broken global
  UUID dispatch and unexecuted wire formatting. No credential is real.

From the repository root, with Python 3 and Pillow with JPEG/JPEG2000 support:

```sh
git show d0dd7e6:scripts/verify-baseline-fixtures.py > scripts/verify-baseline-fixtures.py
git show d0dd7e6:scripts/generate-baseline-fixtures.py > scripts/generate-baseline-fixtures.py
python3 scripts/verify-baseline-fixtures.py
python3 scripts/generate-baseline-fixtures.py /tmp/anax-fixtures-new
```

Generation needs Pillow (recorded version 12.1.1); no host stack is installed by
these scripts. Regeneration may differ in encoded bytes across codec versions;
compare decoded pixels before deliberately updating hashes/reference bytes.
The verifier reads committed files and never rewrites expected results.

This fixture-first foundation deliberately introduces no application interfaces
or new NuGet dependencies while the six projects remain legacy. Later NUnit
unit tests should consume these files through the real reader, transform,
renderer and host; reference validation passing is not port acceptance.
MySQL/WHIP tests belong in the Integration category and require a separately
available Docker-compatible runtime. Unit tests must not install that runtime.
