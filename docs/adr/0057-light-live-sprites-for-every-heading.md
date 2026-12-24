# 0057. Light live sprites for every heading and shadow them on the ground

- Status: Accepted
- Date: 2026-12-06
- Recorded: 2026-12-06
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `LightGrade` yaw-averaged grade threaded through `EnvironmentLook` and `PixelEnvironment.BuildLooks`; `OBBRenderer.RenderSpriteAsync`; the `anXs` chunk in `Sprites/SpritePng`; region environment lookup in `SpriteHost` and its wiring in `Program`; `readSpriteLight`, `groundShadow` and the overlay in the map demo. Container-free unit tests and the demo's headless Chrome check (Evidence); not run against an operator grid
- Supersedes: None
- Superseded by: [0099](0099-surfaces-lit-with-their-own-smooth-normals.md), in part: the normal averaged over the headings is the smooth one where the viewer has one, and it is measured in the linkset's metres, not in the picture's stretched ones
- Extends: [0056](0056-anax-rendered-live-demo-sprites.md)
- See also: [0088](0088-live-map-orientation-and-the-producer-appearance-snapshot.md): the heading that selects the sprite's rotation is now derived from the full root orientation; the lighting here is unchanged

## Context

[0056](0056-anax-rendered-live-demo-sprites.md) draws a live linkset through the tile renderer's per-prim path and the viewer turns the image
to the object's heading. A tile's lighting is baked in ([0043](0043-light-and-shadow-every-region.md),
[0049](0049-the-default-environment-follows-eep.md)) and so are its cast shadows ([0035](0035-environment-shadows-from-a-height-field.md)).
Baking a sun into a sprite would be wrong as soon as it turns: the lit side and its shadow would turn with it. An unlit sprite does not match the
lit scenery under it, and without a shadow a vehicle floats above a map whose static objects all cast one.

Owner direction, 2026-12-06: light sprites from the sun the region's tile was rendered with, and cast an approximate ground shadow from the
object's height. Self-shadowing and a region height map were discussed. Self-shadowing is deferred: at 64 pixels it mostly darkens a truck bed,
and in the browser it would duplicate the height-field sweep of [0035](0035-environment-shadows-from-a-height-field.md). A region height map
for the browser is not sent: it would reopen the 2026-11-18 decision to deliver no height or normal surface for viewer lighting.

## Decision

**Lighting in Anax.** A sprite is graded by the region's resolved environment frame, the one that lit its tile, with the tile's own
`LightGrade`. The sky's irradiance is averaged over 32 evenly spaced headings of each face normal, so the picture is right whichever way the object
faces. A face pointing straight up is lit exactly as the tile lights flat ground. The frame's haze applies, as on the tile. Scene lights, cast
shadows and water fog belong to places in the region, so a sprite has none of them. Without an environment, because rendering is disabled or the
region is unknown, the sprite is unlit as its tile is. The simulator-free demonstration uses the default environment frame, because its sample
tiles are not Anax renders.

**Ground shadow in the viewer.** When the frame's light can cast shadows, the sprite PNG carries a private ancillary chunk `anXs`. It holds the
direction toward the light, the shadow's opacity and the height of each pixel's top surface above the linkset's lowest point. The opacity is the
share of light that a shadow removes from flat open ground under that frame, expressed as black over sRGB with a 2.2 gamma, because the viewer's
canvas blends there. The viewer throws each pixel's top away from the light onto a flat plane at the object's base, turned into the sprite's own
axes for its current heading. It rebuilds that mask when the heading moves by a 256th of a turn, the feed's yaw step. It draws the mask under the
sprite with the same scale and pivot. A shadow is cut at 64 source pixels, and a light below about 3 degrees casts none. The chunk travels inside
the image, so the relay, its cache and the response headers are unchanged, and any PNG reader still decodes the picture.

## Consequences

Sprites match the tone of the lit tile beneath them at every heading and cast shadows in the same direction as the tile's own. The averaging
removes heading-dependent shading from sloped faces, which a top-down view barely shows. The flat-ground shadow is right for an object on or
near the ground. An object high above sloping or lower ground, such as an aircraft, casts its shadow at the wrong place: the feed does not carry
the ground height under it. A parcel with its own environment can light its part of the tile differently, and its sprites still use the
region's frame. A shadow falls on the scenery but not on other sprites drawn before it.

## Evidence

- `Source/UnitTests/Rendering/SpriteTests.cs`: a flat face is shaded exactly as the tile shades it; two sloped faces a quarter turn apart differ
  under the tile's grade and match under the sprite's; an unlit sprite carries no chunk; a lit truck carries the frame's light direction,
  a partial shadow opacity and heights measured from its lowest point.
- `eng/map-demo/server-sprites.test.js`: the chunk is found among other chunks and must match the image size; a shadow falls away from the light
  and turns with the sprite; a low light or a flat object casts none; a long shadow is cut at 64 pixels.
- `mise run test:demo:browser -- --sprites`: Leaflet draws the ground shadow under the Anax-rendered truck with partial opacity.
