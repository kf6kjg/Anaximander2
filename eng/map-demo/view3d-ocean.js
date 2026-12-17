// The page-drawn ocean (ADR 0076 amended). Outside every region the page draws bottomless water at the
// ocean's height (the index root's `extras.anaximander.ocean.height`) itself, with the water pass's own shader (view3d-water-glsl.js, kind 'ocean'): the
// same waves, Snell's law, Fresnel, fog and sun glint as a region's water, the same haze after it, so nothing changes where a region's water meets it.
// This file holds the engine-free arithmetic (the coast fade, which mirrors OceanRing.Weight and OceanRing.Distance, and the occupancy of the regions),
// the rule by which the page recognises the server's ocean nodes (it skips them), and the controller that owns the mesh and the occupancy texture.
// `THREE` is passed in, so Node can test the arithmetic without the engine.
import {FAR_RIPPLE} from './view3d-water.js';

/** The width of the coast fade in metres: the ripple strength falls from 1 at a region's edge to 0 at this distance (OceanRing.Radius x 256 m). */
export const COAST_METRES = 256;
/**
 * The ocean's bend near land (ADR 0076 amended): with no clipped source of its plane, the ocean bends its view ray within OCEAN_BEND_NEAR
 * metres of a region, fading the bend out by OCEAN_BEND_FAR (`oceanBendShare`). Only there does anything lie under it to be seen: a region's walls,
 * which stand at its edge, and what the ray meets past them, so the ocean's view lines up with the bent region water beside it. Farther out the
 * bottomless water shows its own colour, and the march that finds what the bent ray meets is not paid for (on SwiftShader it cost the pit's view,
 * all near-land ocean within 256 m, a fifth of its frame).
 */
export const OCEAN_BEND_NEAR = 32, OCEAN_BEND_FAR = 64;
/** The share of the bend the ocean takes at `distance` metres from the nearest region (Infinity: none near). */
export const oceanBendShare = distance => {
  if (!Number.isFinite(distance)) return 0;
  const t = Math.min(Math.max((distance - OCEAN_BEND_NEAR) / (OCEAN_BEND_FAR - OCEAN_BEND_NEAR), 0), 1);
  return 1 - t * t * (3 - 2 * t);
};
/** The occupancy texture's side in regions (R8, 512 x 512 = 256 KB around the view), and how far the view may drift from its middle before it is rebuilt. */
export const OCCUPANCY_SIDE = 512, REBUILD_DRIFT = OCCUPANCY_SIDE / 4;

const clamp = (v, lo, hi) => Math.min(Math.max(v, lo), hi);

/** OceanRing.Weight: the far tile's weight (smoothstep, 0 at the coast, 1 from 256 m). The ripple strength is one minus it. */
export function oceanWeight(metres) {
  const t = clamp(metres / COAST_METRES, 0, 1);
  return t * t * (3 - 2 * t);
}

/**
 * OceanRing.Distance over the neighbours: the distance in metres from the grid point (x, y) to the nearest region square among the nine cells around and
 * including the one it lies in (`occupied(rx, ry)` says whether a cell holds a region), or Infinity when none does. Only those can be nearer than 256 m,
 * which is how the server's ring tiles were made (OceanRing.Neighbours). The ocean is never drawn in an occupied cell, so the point's own cell only counts
 * (distance 0) for a point on a region's edge.
 */
export function coastDistance(x, y, occupied) {
  const cx = Math.floor(x / 256), cy = Math.floor(y / 256);
  let best = Infinity;
  for (let dy = -1; dy <= 1; dy++) {
    for (let dx = -1; dx <= 1; dx++) {
      if (occupied(cx + dx, cy + dy)) {
        const west = (cx + dx) * 256, south = (cy + dy) * 256;
        const ex = Math.max(west - x, 0, x - (west + 256)), ey = Math.max(south - y, 0, y - (south + 256));
        best = Math.min(best, Math.hypot(ex, ey));
      }
    }
  }
  return best;
}

/** The ripple strength at a point (0..1): 1 at a region's edge, 0 from 256 m and over open sea (the server's `1 - OceanRing.Weight`, 0 on the far tile). */
export function oceanRipple(x, y, occupied) {
  const d = coastDistance(x, y, occupied);
  return d === Infinity ? 0 : 1 - oceanWeight(d);
}

/** The share of each wave layer's slope kept at a ripple strength: FAR_RIPPLE at 0, all of it at 1 (`flatten` of view3d-water.js). */
export const waveKeep = ripple => FAR_RIPPLE + (1 - FAR_RIPPLE) * clamp(Number.isNaN(ripple) ? 0 : ripple, 0, 1);

/**
 * The occupancy texture's contents: a square of `OCCUPANCY_SIDE` regions whose first texel is the region `origin` ([x, y]), 255 where a region of the look
 * file stands and 0 elsewhere (row j from the south, as the haze pass's region window). `regions` is the parsed look file's Map.
 */
export function occupancyTable(regions, origin) {
  const data = new Uint8Array(OCCUPANCY_SIDE * OCCUPANCY_SIDE);
  for (const {x, y} of regions.values()) {
    const i = x - origin[0], j = y - origin[1];
    if (i >= 0 && j >= 0 && i < OCCUPANCY_SIDE && j < OCCUPANCY_SIDE) data[j * OCCUPANCY_SIDE + i] = 255;
  }
  return data;
}

/** The region the occupancy square starts at for a view over region (cx, cy): the square is centred on it. */
export const occupancyOrigin = (cx, cy) => [cx - OCCUPANCY_SIDE / 2, cy - OCCUPANCY_SIDE / 2];

/** Whether the view over region (cx, cy) has drifted far enough from the square's middle that it must be rebuilt (or none exists). */
export const needsRebuild = (origin, cx, cy) => !origin || Math.abs(cx - origin[0] - OCCUPANCY_SIDE / 2) > REBUILD_DRIFT || Math.abs(cy - origin[1] - OCCUPANCY_SIDE / 2) > REBUILD_DRIFT;

const OCEAN_FILE = /^ocean-(?:ring-[0-9]+-[0-9]+-|far-)?[0-9a-f]{16}\.glb$/;

/**
 * Whether a tileset node is one of the server's ocean tiles (ring, far or R's plain tile). Such a node carries `extras.anaximander.ocean` with a `kind`
 * (the root's `ocean` holds only the height) or a content name that is one of the owned ocean names. The page skips these nodes when it draws the ocean
 * itself: the renderer never fetches them (`oceanSkipPlugin`).
 */
export function isOceanNode(tile) {
  const mark = tile?.extras?.anaximander?.ocean;
  if (mark && typeof mark === 'object' && typeof mark.kind === 'string') return true;
  const uri = String(tile?.content?.uri ?? '');
  return OCEAN_FILE.test(uri.slice(uri.lastIndexOf('/') + 1));
}

/**
 * The tileset plugin that drops the ocean nodes' content (3DTilesRendererJS runs `preprocessNode` after its own, so the node's flags are already set):
 * the node stays in the tree as an empty leaf and nothing is requested for it. Used only when the page draws the ocean (`createTileset({skipOcean})`).
 */
export function oceanSkipPlugin() {
  return {
    name: 'ANAX_SKIP_OCEAN',
    skipped: 0,
    preprocessNode(tile) {
      if (!isOceanNode(tile) || !tile.content) return;
      if (!tile.internal) throw new Error('3DTilesRendererJS no longer gives a tile .internal before plugins run (ANAX_SKIP_OCEAN).');
      delete tile.content;
      tile.internal.hasContent = tile.internal.hasRenderableContent = tile.internal.hasUnrenderableContent = false;
      this.skipped++;
    },
  };
}

/** The diagnostic modes of `setOcean`: 'coast' draws the fade (red the ripple strength, green the distance / 256 m, blue 1 where a region is near). */
export const OCEAN_MODES = {coast: 1};

/**
 * The ocean's controller. `haze` and `water` are the haze and water controllers (their textures and per-frame camera frame are shared; the water pass
 * must have run `update` first), `makeMaterial(kind, uniforms)` builds the shader material for 'ocean' (in the water pass, over the scene) or 'flat' (in the
 * opaque pass, with the water pass off). `sync()` follows the look file; `update(view)` runs before each frame.
 */
export function createOcean({THREE, haze, water, makeMaterial}) {
  const U = value => ({value});
  // The ocean reads the refraction source of its own plane (view3d-planes.js; `bindRefraction`), like a region's surface.
  // And its own plane's mirror (`bindMirror`).
  const own = {u_occ: U(null), u_occOrigin: U(new THREE.Vector2()), u_oceanHeight: U(0), u_oceanMode: U(0), refrColor: U(null), refrDepth: U(null), u_refrOn: U(0),
    ...(water.mirrorUniforms?.() ?? {})};
  const uniforms = {...water.uniforms, ...own};
  const materials = {ocean: makeMaterial('ocean', uniforms), flat: makeMaterial('flat', uniforms)};
  const geometry = new THREE.PlaneGeometry(2, 2); // the full-screen quad: the vertex shader takes its corners as they are
  const mesh = new THREE.Mesh(geometry, materials.ocean);
  mesh.frustumCulled = false;
  mesh.matrixAutoUpdate = false;
  mesh.visible = false;
  mesh.name = 'anax-ocean';
  let requested = true, mode = 0, texture = null, origin = null, parsed = null, drawn = 'none';

  const drawable = () => Boolean(requested && parsed?.ocean !== null && parsed?.ocean !== undefined && parsed?.water && haze.textures?.look);
  function rebuild(cx, cy) {
    texture?.dispose();
    origin = occupancyOrigin(cx, cy);
    texture = new THREE.DataTexture(occupancyTable(parsed.regions, origin), OCCUPANCY_SIDE, OCCUPANCY_SIDE, THREE.RedFormat, THREE.UnsignedByteType);
    texture.minFilter = texture.magFilter = THREE.NearestFilter;
    texture.colorSpace = THREE.NoColorSpace;
    texture.generateMipmaps = false;
    texture.flipY = false;
    texture.needsUpdate = true;
    own.u_occ.value = texture;
    own.u_occOrigin.value.set(origin[0], origin[1]);
  }
  return {
    mesh,
    get requested() { return requested; },
    get mode() { return mode === OCEAN_MODES.coast ? 'coast' : null; },
    /** How the ocean draws now: 'water' (over the scene in the water pass), 'flat' (the deep colour into the opaque pass) or 'none'. */
    get drawn() { return drawn; },
    get on() { return drawn !== 'none'; },
    get height() { return parsed?.ocean ?? null; },
    /** The occupancy square's first region, or null. */
    get origin() { return origin && [...origin]; },
    /** The look file changed: the square is rebuilt at the next update. */
    sync() { parsed = haze.parsed(); texture?.dispose(); texture = origin = null; own.u_occ.value = null; },
    /** true, false, or 'coast' (the diagnostic). */
    setMode(next) { requested = Boolean(next); mode = OCEAN_MODES[next] ?? 0; own.u_oceanMode.value = mode; },
    /** Before each frame (after the water pass's own update): the square follows the view's region, and the mesh goes to the layer of the pass in force. */
    update(view, waterActive) {
      if (!drawable()) { mesh.visible = false; drawn = 'none'; return; }
      const cx = Math.floor(view[0] / 256), cy = Math.floor(view[1] / 256);
      if (needsRebuild(origin, cx, cy)) rebuild(cx, cy);
      own.u_oceanHeight.value = parsed.ocean;
      mesh.visible = true;
      drawn = waterActive ? 'water' : 'flat';
      mesh.material = waterActive ? materials.ocean : materials.flat;
      mesh.layers.set(waterActive ? water.layer : 0);
    },
    /** The ocean's refraction source: `source` {texture, depthTexture, share} of its plane, or null (the unbent ray, read from the opaque target A). */
    bindRefraction(target, source) {
      own.refrColor.value = source?.texture ?? target.texture;
      own.refrDepth.value = source?.depthTexture ?? target.depthTexture;
      own.u_refrOn.value = source?.share ?? 0;
    },
    /** The ocean's mirror: `source` {texture, depthTexture, share, height} of its plane, or null (the sky alone). */
    bindMirror(source) {
      if (!own.mirrorColor) return;
      own.mirrorColor.value = source?.texture ?? null;
      own.mirrorDepth.value = source?.depthTexture ?? null;
      own.u_mirrorOn.value = source?.share ?? 0;
      own.u_mirrorHeight.value = source?.height ?? 0;
    },
    dispose() { texture?.dispose(); geometry.dispose(); materials.ocean.dispose(); materials.flat.dispose(); mesh.removeFromParent(); },
  };
}
