# 0095. The 3D page keeps drawing while it loads

- Status: Accepted
- Date: 2026-12-22
- Recorded: 2026-12-22
- Kind: Change
- Historical evidence: Not applicable
- Implementation: owner, 2026-12-22. New in `eng/map-demo/`: `view3d-programs.js` (`createPrograms`, `createPulse`, `drawnSignature`),
  `view3d-pictures.js` (`createPictures`, `bitmapOptions`, `bitmapsExact`), `view3d-caustics-trace.js` and `view3d-caustics-worker.js`. Changed: `view3d-page.js` (the
  gate, `prepareTile`, `compiling`, `buildCaustics`, `restoreContext`), `view3d-water-pass.js` (`gate`, `programEntries`, `plainCausticArray`, `causticTextureSteps`),
  `view3d-tiles.js`, `view3d-budget.js` (`arrive`, `modelBytes`), `view3d-structure-caustics.js` (`dress`, `definesAt`), `view3d-reflect.js` (`ladderHold`),
  `view3d-caustics.js` (`causticArrayBytes`, the trace in steps), `view3d-field.js`, `view3d-engine.js`, `view3d-haze.js`, `view3d-bounds.js`, and the static list of
  `eng/demo.py`. Tests: `view3d-programs.test.js`, `view3d-pictures.test.js`, `view3d-caustics-trace.test.js`, additions to `view3d-water-pass.test.js`,
  `view3d-budget.test.js` and `view3d-reflect.test.js`, and the ADR 0095 block of `eng/test-demo-browser.mjs --only-3d`. Not run on a phone, in Firefox or in Safari
- Extends: [0087](0087-underwater-sunlight.md) (where the caustic patterns are traced) and
  [0076](0076-water-and-ocean-drawn-by-the-page.md) (when the reflection ladder measures and changes)
- Supersedes: in part, [0073](0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md): tile pictures decoded by an image element from a blob URL (now the fallback)
- Superseded by: None
- Extended by: [0096](0096-ktx2-pictures-and-quantized-structure-meshes.md): KTX2 pictures go through the same uploads, their blocks made by a worker

## Context

The page froze while tiles loaded (owner's report, 2026-12-20). A trace showed three causes: shader compilation, five sixths of the blocked time on a first visit;
picture decoding and copying, most of the rest; and the caustic pattern trace. One of the water's programs takes two to eight seconds to compile, and three.js
compiles at the first draw, so every one stopped the page. There were many, because the first load drew the water with no haze term, then with it, then with a
structure field, then with caustics, and each step of the reflection ladder changed the programs again. The slow frames this caused moved the ladder, which caused more.

No settled picture may change by a pixel, and what is shown on the way must not be wrong: no holes, no black surfaces.

## Decision

**Nothing is drawn with a program that is not ready.** `renderer.compile` with the material's future defines makes the very program a later draw looks up, and
`KHR_parallel_shader_compile` says when it is done. The page asks for the programs a change needs, goes on drawing what it drew, and changes over when all are ready:

- *A tile* counts as loaded, and so takes its parent's place, once its materials' programs are made and its pictures are on the card. Until then its parent stays.
- *The water pass* holds one config: refraction, mirror, reflected haze and caustic tier. A gate holds a new one back until its programs are ready. Before the first,
  the tiles' own flat water and the flat ocean show, as with `?water=off`. The first config is the final one, so the steps in between are never compiled.
- *The first frame* waits for the first tiles, since the sea alone has holes where the regions belong, and then up to half a second for the water's programs, so that a
  returning visitor does not see the flat water flash. The water's programs are asked for after those tiles, or the driver would hold the card before anything shows.
- *The ladder* is on hold while its last change waits. Its programs are made one at a time while the page rests. Frames in which the page loaded something are not measured.
- *The structure field's part* of a water shader is asked for first, since that program also draws right where there is no field. The one without it follows.
- *Caustics* need no program of their own while their patterns are traced: the shader reads the normal map from an array of one layer and draws none.

A program is never dropped again. One that nobody asked for still draws, and right, but blocks as before; `anax3d.stats.programsMissed` counts those, and the browser check
wants none. After 60 s a program that never reports ready is used all the same. Without the extension the first uses block one at a time, with frames between.

**Calls that wait for the GPU process are kept away from a compile.** A driver may hold that process while it finishes a program, and then any call that needs an answer
waits as long. The page sends fences, asks about them later and never waits for one: a new program's first use, an upload and a gesture's depth read go ahead only when
the last fence came back. A few frames are left out when a finished program finds no such moment.

**Under a camera at rest the page draws only when something changed**, also while tiles load. It used to draw every frame until all were in, which left the card less time for
the uploads.

**Pictures are decoded and uploaded away from the frames.** The glTF loader gets a texture with only a size. The page then decodes three pictures at a time with
`createImageBitmap` from the file's bytes, with no premultiplied alpha and no colour conversion, copies each in strips of 2 MiB for at most 6 ms a frame, and closes it. A tile's
pictures are therefore never all in memory decoded. Where the browser does not read both options, or a two-texel sample shows that it does not keep to them or
to a part upload, an image element decodes, as before. A tile the cache would throw away on arrival is dropped before its pictures are uploaded.

**The caustic trace runs in a module worker** from a file of the page's origin. `script-src 'self'` allows that without a `worker-src`, so neither the launcher's policy nor the
snapshot's changes. If the worker cannot start, fails or is silent for 60 s, the page traces in slices of 6 ms. Both give the same bytes.

**`data-all-tiles-loaded` stays honest.** It is true only when nothing that will change the settled picture is being made: `data-programs-busy` and
`anax3d.stats.compiling` say so. A higher tier of an unpinned ladder does not count, as before. Switches set through `anax3d` are drawn by the next frame whatever they wait for,
because checks and measurements read the picture right after them.

**A lost WebGL context loads the tileset again.** The decoded pictures are gone by then, so three.js cannot upload them a second time. What belonged to the old context is let
go while it is lost.

## Consequences

Measured on the showcase render of 2026-12-22 (0.25 m cells) with headless Chrome 158 on an RTX 4070 Ti (ANGLE on OpenGL), on a busy machine, two runs each; the page
before this change first. "Cold" has no stored shader programs, as on a first visit.

| | Long tasks, total | Longest task | Frames over 50 ms | Longest gap between frames |
| --- | --- | --- | --- | --- |
| Owner's reported view, cold | 25 to 30 s → 0.7 to 1.5 s | 10.2 → 0.25 s | 33 to 35 → 16 to 27 | 8.8 to 10.3 → 2.9 to 6.8 s |
| Then a 12 s flight, cold | 27 to 31 s → 0.2 to 1.0 s | 11.1 → 0.11 s | 15 to 21 → 26 to 65 | 9.4 to 11.1 → 1.2 to 2.4 s |
| Owner's reported view, warm | 9 s → 0.6 to 1.4 s | 2.0 → 0.3 s | 28 to 29 → 13 to 38 | 1.8 to 2.0 → 2.2 to 2.9 s |
| Then a 12 s flight, warm | 10 to 12 s → 0.2 to 0.3 s | 2.0 → 0.08 s | 56 to 57 → 29 to 60 | 2.0 → 0.9 to 1.7 s |
| Lantern Deep, cold | 28 to 29 s → 0.8 s | 13.2 → 0.2 s | 30 → 16 | 13.1 to 13.2 → 3.0 s |
| Lantern Deep, warm | 4.2 s → 0.7 s | 1.7 → 0.2 s | 15 to 18 → 14 to 17 | 1.6 to 1.7 → 1.4 to 3.0 s |

- **The page's own thread is free; the screen is not always.** The longest gaps left are the driver's (below), and with stored programs the longest one is no shorter than it was.
- **Loading is not always quicker.** Cold, the reported view settles in 16 to 29 s instead of 28 to 32 s and Lantern Deep in 14 to 15 s instead of 31 s. Warm, the first takes about as
  long as before (13 to 20 s against 14 to 15 s) and Lantern Deep longer (11 s against 8.4 s), because its pictures are spread over the frames.
- **More of the card's memory is in use**, 150 to 270 MiB in three views: a tile's pictures are uploaded when it loads, and formerly when it was first drawn, which the
  coarser tiles behind a view never were. The tile budget always counted them.

- **What still stops frames.** On NVIDIA's OpenGL driver a program's compile holds Chrome's GPU process for about its last third, and its first draw may hold it
  again, also when the program was stored. Nothing on the screen moves then, though the page's own thread runs on. Only shorter shaders or fewer of them would reduce it. The two worst are the water's pane and
  surface with the structure field (7.6 and 5.0 s to compile, against about 1 s without refraction).
- On a first visit the flat water shows for as long as the water's programs take. It then changes over once.
- The page holds every program it makes, a few dozen.
- The weight learnt from a tile dropped while its second content was still being read was that of its terrain alone, and the budget then let an 1,835 MiB tile in.
  That was possible before and became common with tiles that are read for longer. It is fixed here.

### Not done

- Merging variants (the mirror or a caustic tier chosen by a uniform instead of a define) would save programs, but may change the last bit of a pixel and costs
  software WebGL time on every fragment.
- Geometry is still uploaded at a tile's first draw. It is small beside the pictures.

## Evidence

- Settled frames compared byte for byte with the page at `bf6e74c3`, both with a 5,000 MiB tile budget so that the same tiles are held: 12 views at `best`, and 6 at each of
  `full`, `reduced`, `off`, `water=off` and `caustics=off` with `full`: 42 of 42 identical, and after the last changes to the page 30 of 30 (`best`, `full`, `reduced`, `off`). The reported view has two outcomes in the old page, 2 levels apart in 2,250 pixels,
  depending on what the browser showed before; compared in a fresh browser each, the two pages agree.
- `eng/test-demo-browser.mjs --only-3d`, ADR 0095 block: no program asked for before the browser reported it done, none made by a draw, the worker used, at most two tasks over a
  second, and the same picture after a lost and restored context. It passes on the machine's GPU.
- One of the water's programs alone, compiled in the background while a frame a tick was cleared: frames stopped once, for the last 0.7 s of 2.3 s, however rarely the page asked.
- Causes: trace of 2026-12-22: 82 % of the blocked time of a cold load and 93 % of a cold flight was shader compilation.
