# Tiles from before ADR 0078

`water-region-bake9.glb` is a region water tile as BakeVersion 9 wrote it (commit e418000, `Glb.WriteWater` with its baked picture): a terrain primitive,
a water primitive with a baked water texture (`baseColorTexture`, no `baseColorFactor`), a pane primitive with `TEXCOORD_0` and a pane ramp texture,
a skirt primitive (`_ANAXSKIRT`) and a `bed` property in the structural metadata schema. 19 KB.

It was made once by running the e418000 writer on a 16 px drape of the unit-test terrain `10 + 0.1 * (x + y)` with water at 21 m (28 submerged texels).
The current writer cannot produce it. `Tiles3DWaterTests` reads it to guard the reader's compatibility paths: skipping the skirt and the pane texture
coordinates, the baked water picture's mean as the water colour, and composing a parent from it.
