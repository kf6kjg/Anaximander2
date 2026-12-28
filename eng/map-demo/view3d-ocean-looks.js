// The water look of the ocean near land (ADR 0098, 0101): where a region's water stands at the ocean's level, the water's own look (its fog, reflectance, sun and
// display step) gives way to the grid default's over LOOK_METRES, so the water changes gradually and not in a line. It is the water's look alone: what lies under the
// water, a region's ground and the cliff at its edge, is shown as it is. This file is engine-free, so Node can test it.
import {LEVEL_STEP} from './view3d-water-ray.js';

/** How far a region's water look reaches into the ocean beside it (m). */
export const LOOK_METRES = 128;

/** Whether a region (of the parsed look file) holds its water at the ocean's height. */
export const level = (region, ocean) => Boolean(region) && Number.isFinite(ocean) && Math.abs(region.water - ocean) <= LEVEL_STEP;

/**
 * The water looks the ocean is shaded with at the grid point (x, y): the grid default's far from land, and near a region at the ocean's level that region's, at
 * its nearest point, fading out over LOOK_METRES (oceanLooks of view3d-water-glsl.js). `lookAt(x, y)` is a region's look at a point of it. Returns [{look,
 * weight}], the grid default's (`voidLook`) first, the weights adding up to 1; of the regions' looks at most two, the first two met from the south-west.
 */
export function oceanLooks(x, y, {regions, ocean, voidLook, lookAt}) {
  const cx = Math.floor(x / 256), cy = Math.floor(y / 256), found = [{look: voidLook, weight: 0}];
  let nearest = Infinity, sum = 0;
  for (let j = -1; j <= 1; j++) {
    for (let i = -1; i <= 1; i++) {
      if (!level(regions.get(`${cx + i},${cy + j}`), ocean)) continue;
      const west = (cx + i) * 256, south = (cy + j) * 256;
      const at = [Math.min(Math.max(x, west + 0.5), west + 255.5), Math.min(Math.max(y, south + 0.5), south + 255.5)];
      const d = Math.hypot(Math.max(west - x, 0, x - west - 256), Math.max(south - y, 0, y - south - 256));
      if (d >= LOOK_METRES) continue;
      const look = lookAt(...at), weight = lookShare(d) / (d * d + 0.01);
      let slot = found.find(f => f.look === look);
      if (!slot) { if (found.length === 3) continue; found.push(slot = {look, weight: 0}); }
      slot.weight += weight;
      sum += weight;
      nearest = Math.min(nearest, d);
    }
  }
  const share = nearest < Infinity ? lookShare(nearest) : 0;
  for (const slot of found) slot.weight *= sum > 0 ? share / sum : 0;
  found[0].weight += 1 - share;
  return found;
}
/** The share a region's water look has of the ocean's at `d` metres from it: 1 at its edge, 0 from LOOK_METRES. */
export const lookShare = d => { const t = Math.min(Math.max(d / LOOK_METRES, 0), 1); return 1 - t * t * (3 - 2 * t); };
