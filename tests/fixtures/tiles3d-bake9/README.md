# Tiles from before ADR 0078

`water-region-bake9.glb` is a region water tile as BakeVersion 9 wrote it (commit 6ec61b11, `Glb.WriteWater` with its baked picture): a terrain primitive,
a water primitive with a baked water texture (`baseColorTexture`, no `baseColorFactor`), a pane primitive with `TEXCOORD_0` and a pane ramp texture,
a skirt primitive (`_ANAXSKIRT`) and a `bed` property in the structural metadata schema. 19 KB.

It was made once by running the 6ec61b11 writer on a 16 px drape of the unit-test terrain `10 + 0.1 * (x + y)` with water at 21 m (28 submerged texels).
The current writer cannot produce it. `Tiles3DWaterTests` reads it to guard the reader's compatibility paths: skipping the skirt and the pane texture
coordinates, the baked water picture's mean as the water colour, and composing a parent from it.

# A tile from before ADR 0094

`water-region-bake10.glb` is a region water tile as BakeVersion 10 wrote it (commit c24a6d89): the depth code, the lit share and the sun share in the red, green and
blue of one RGBA PNG. 3 KB. It was made once by running that commit's `RegionTilesetOutput` on a 32 px drape of the same terrain with the default environment.
`Tiles3DWaterTests` reads it to show that it holds what the tile written now holds and that a parent composed from it is the same.
