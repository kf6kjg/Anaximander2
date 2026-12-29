// The path of a view ray behind a water surface or a pane (ADR 0101), the same for region water, raised water, its panes and the page's ocean. It is the reference
// of `followRay` in view3d-water-glsl.js, line for line, over the pieces of view3d-water.js: the bed trace, the structure field, Snell's law.
//
// A ray in water ends only at something that exists: the ground, the cliff under a region's edge (the page's walls, ADR 0077), a structure or a plant, or nothing, which
// is the water's own deep colour. It runs in legs. A leg in the water is traced against the bed of the surface's own tile and against the structure field; past the
// tile, and for the ocean, which has no tile, it is marched through the depth the opaque pass drew. It goes through any column whose water stands at its height (a region's, a
// neighbour's, the ocean's), and where it comes to the water's top or to an open side it is bent into the air, or reflected whole beyond the critical angle, and
// goes on. In the air it meets what the opaque pass drew, else the next water below it, else the sky.
//
// What the data cannot say. The march knows only what the camera sees: where the ray goes behind something or off the screen, a ray still on its first leg shows what
// the unbent ray meets there (a thing that is drawn, a little out of place) if it heads into a region or starts in the ocean, and anything else the deep colour or, in
// the air, the water or sky ahead. The next water below shows as flat water (`waterSeen` in the shader), without its waves.
//
// This file is engine-free, so Node can test it.
import {PANE_STEP, UNKNOWN_DEPTH, WALK_COLUMNS, bedLimit, fieldFor, fresnel, marchThickness, planeTolerance, refract, IOR, soundAt, traceBed, traceField} from './view3d-water.js';

/** Water levels within this many metres are one level: no open side between them (the server's TileMesh.PaneThreshold, up to which it draws no pane). */
export const LEVEL_STEP = 0.25;
/** The most legs of a ray (three in the water, so two reflections, and one in the air; after them, the deep colour). */
export const MOST_LEGS = 4;
/** The march's steps, spaced quadratically (fine near its start), and the halvings of the step that crosses. */
export const RAY_STEPS = 12, RAY_REFINE = 7;
/** The farthest a march in the air looks (m), where nothing drawn behind its start says how far that is; else AIR_REACH times as far as that. */
export const AIR_FAR = 1024, AIR_REACH = 3;
/** How far from a region (m) a thing that hangs out over its edge is looked for; farther out in the void nothing stands. */
export const OVERHANG = 16;
/** How far across a region's line a drawn point may lie and still be in the ray's own column: metres, or a share of its view depth. */
export const COLUMN_SLACK = 0.1, COLUMN_SLACK_SHARE = 0.002;

const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
const along = (a, d, s) => [a[0] + d[0] * s, a[1] + d[1] * s, a[2] + d[2] * s];
const minus = (a, b) => [a[0] - b[0], a[1] - b[1], a[2] - b[2]];
const unit = v => { const l = Math.hypot(...v); return v.map(c => c / l); };
const clamp = (v, lo, hi) => Math.min(Math.max(v, lo), hi);
const cell = c => Math.floor(c / 256);

/** The length of water of extinction `kd` after which less than one level in 255 of what is behind comes through (m). */
export const clearLength = kd => kd > 0 ? Math.log(255) / (-Math.log(0.98) * kd) : Infinity;

/**
 * A ray through the columns of water from `start` along the unit `dir`: the water of its own column stands at `top`, `waterIn(cx, cy)` gives a column's height (null: none)
 * and `met` how far along something stands (Infinity: nothing). Returns {exit, s, axis, h, land}: 'scene' at what stands, 'top' at the water's surface, 'face' at an open
 * side (`axis` 0 across x, 1 across y), or 'deep' (s Infinity); h the height of the water it was in last, `land` where along it the first region (`regionAt`) stands. A step of up to LEVEL_STEP between two waters is no side.
 */
export function waterWalk(start, dir, top, met, waterIn, regionAt = () => true) {
  const at = [0, 1].map(k => cell(start[k] + dir[k] * PANE_STEP));
  const next = [0, 1].map(k => dir[k] > 0 ? ((at[k] + 1) * 256 - start[k]) / dir[k] : dir[k] < 0 ? (at[k] * 256 - start[k]) / dir[k] : Infinity);
  let h = top, land = regionAt(at[0], at[1]) ? 0 : Infinity;
  for (let i = 0; i < WALK_COLUMNS; i++) {
    const axis = next[0] < next[1] ? 0 : 1, leave = next[axis], up = dir[2] > 0 ? Math.max((h - start[2]) / dir[2], 0) : Infinity;
    if (met <= leave && met <= up && met < Infinity) return {exit: 'scene', s: met, axis: -1, h, land};
    if (up <= leave && up < Infinity) return {exit: 'top', s: up, axis: -1, h, land};
    if (leave === Infinity) break;
    at[axis] += Math.sign(dir[axis]);
    next[axis] += 256 / Math.abs(dir[axis]);
    const water = waterIn(at[0], at[1]);
    if (land === Infinity && regionAt(at[0], at[1])) land = leave;
    if (water === null || (start[2] + dir[2] * leave >= water && Math.abs(water - h) > LEVEL_STEP)) return {exit: 'face', s: leave, axis, h, land};
    h = water;
  }
  return {exit: 'deep', s: Infinity, axis: -1, h, land};
}

/** How far a ray in the air from `start` along `dir` goes to the next water (its surface, or the side of water that stands higher): Infinity for none. `ocean`: its height or null. */
export function waterAhead(start, dir, waterIn, ocean) {
  const at = [0, 1].map(k => cell(start[k] + dir[k] * PANE_STEP));
  const next = [0, 1].map(k => dir[k] > 0 ? ((at[k] + 1) * 256 - start[k]) / dir[k] : dir[k] < 0 ? (at[k] * 256 - start[k]) / dir[k] : Infinity);
  let enter = 0;
  for (let i = 0; i < WALK_COLUMNS; i++) {
    const axis = next[0] < next[1] ? 0 : 1, leave = next[axis], water = waterIn(at[0], at[1]);
    if (water !== null) {
      if (start[2] + dir[2] * enter < water - 1e-3) return enter;
      const down = dir[2] < 0 ? Math.max((water - start[2]) / dir[2], enter) : Infinity;
      if (down <= leave) return down;
    }
    if (leave === Infinity) return Infinity;
    at[axis] += Math.sign(dir[axis]);
    next[axis] += 256 / Math.abs(dir[axis]);
    enter = leave;
  }
  return ocean !== null && dir[2] < 0 ? Math.max((ocean - start[2]) / dir[2], enter) : Infinity;
}

/**
 * The march of a ray through what the camera sees: from `start` along `dir` over `span` metres, RAY_STEPS steps. `sceneAlong(ray)` is the view depth drawn along the
 * camera ray (Infinity: nothing, NaN: off the screen), `lo` and `hi` the heights between which what is met may stand (the ray's own side of the water's surface). The first
 * step behind what is drawn is refined; it is a hit when the ray is at most `marchThickness` behind it, and the drawn point stands in the ray's own column, or
 * within COLUMN_SLACK of it, but over the void (`regionAt` false there) never back over the line it came across: a ray that has gone out over a region's edge does not meet the rim it left. Returns {kind: 'hit', s, sample}, 'nothing' (the
 * camera sees through the ray's whole stretch) or 'lost' (it ends behind something, or off the screen).
 */
export function marchSeen(start, dir, span, {eye, forward, sceneAlong, regionAt = () => false, lo = -Infinity, hi = Infinity}) {
  const er = minus(start, eye), z0 = dot(er, forward), rate = dot(dir, forward);
  const read = s => { const q = along(er, dir, s); return dot(q, forward) > 0 ? sceneAlong(unit(q)) : NaN; };
  let front = 0, frontGap = Infinity, wasFront = true;
  for (let k = 1; k <= RAY_STEPS; k++) {
    const s = span * (k / RAY_STEPS) ** 2, z = read(s);
    if (Number.isNaN(z)) return {kind: 'lost'};
    if (!(z <= z0 + s * rate)) { front = s; frontGap = z - (z0 + s * rate); wasFront = true; continue; }
    let back = s, backZ = z, ahead = front, gap = wasFront ? frontGap : Infinity;
    if (wasFront) {
      for (let j = 0; j < RAY_REFINE; j++) {
        const mid = (ahead + back) / 2, zm = read(mid);
        if (!(zm <= z0 + mid * rate)) { ahead = mid; gap = zm - (z0 + mid * rate); } else { back = mid; backZ = zm; }
      }
    }
    wasFront = false;
    const behind = z0 + back * rate - backZ;
    if (!(behind <= marchThickness(backZ)) || (rate >= 0 && backZ < z0)) continue;
    const seen = unit(along(er, dir, back)), q = along(eye, seen, backZ / dot(seen, forward)), r = along(start, dir, back);
    const slack = Math.max(COLUMN_SLACK, COLUMN_SLACK_SHARE * backZ), off = [0, 1].map(i => Math.abs(q[i] - (cell(r[i]) + 0.5) * 256) - 128);
    // Over the void what it has gone past is the rim it left, however near, and also where a pixel on the outline puts the rim a little outside its line.
    const left = !regionAt(cell(r[0]), cell(r[1])) && off.some((o, i) => { const onward = (q[i] - r[i]) * Math.sign(dir[i]); return (o > 0 && onward < 0) || (o > -slack && onward < -slack); });
    if (left || Math.max(...off) > slack || q[2] < lo - planeTolerance(backZ) || q[2] > hi + planeTolerance(backZ)) continue;
    const cross = Number.isFinite(gap) && gap + behind > 0 ? ahead + (back - ahead) * gap / (gap + behind) : back;
    return {kind: 'hit', s: cross, sample: unit(along(er, dir, cross))};
  }
  return {kind: wasFront ? 'nothing' : 'lost'};
}

/**
 * Snell's law out of the water for the ray `dir` at the interface whose unit normal `n` points out of it: {dir, reflected, through}: reflected whole beyond the critical
 * angle, else `through` the share of its light that comes in from the air (Fresnel; it falls to 0 at the critical angle).
 */
export function outOfWater(dir, n) {
  const c = dot(dir, n), k = 1 - IOR * IOR * (1 - c * c);
  return k < 0 ? {dir: along(dir, n, -2 * c), reflected: true, through: 1}
    : {dir: along(dir.map(d => d * IOR), n, Math.sqrt(k) - IOR * c), reflected: false, through: 1 - fresnel(Math.sqrt(k))};
}

/**
 * The whole path. `input` {view (unit, eye to fragment), distance, forward (the camera's unit axis), eye, normal (the interface's, facing the eye), pane, top (the height
 * of the fragment's water), sceneZ (the view depth drawn along the view ray), on (false: unbent), fade(sample) (the share of the bend kept near the screen's edge)}; `scene` {sceneAlong,
 * sceneBelow (the same for what is seen in the water; sceneAlong when absent), waterIn(cx, cy) (a column's water, or null), regionAt(cx, cy), exitNormal(point) (the surface's
 * upward normal), ocean (its height or null), bed (`traceBed`'s; absent for the ocean and a tile without one), field (`traceField`'s), bottom (the lowest anything
 * stands), clear (the length after which the water hides all), land (how far from the fragment, across, the nearest region
 * stands; 0 in one)}. Heights and points are grid metres.
 *
 * Returns {ends: 'bed' | 'structure' | 'scene' | 'water' | 'sky' | 'nothing', path (metres of water; Infinity for nothing), seen, behind, share, legs, bend, air}: `behind` is {bed} the
 * grid point, {structure} the field's hit, {sample} the camera ray whose pixel shows, {water: {point,
 * dir, distance, path, sample}} the next water met in the air (`path` the metres to what is drawn under its surface at `sample`, or Infinity) or {sky} its direction;
 * `share` is how much of that shows, the rest being the deep colour: what fades out at the screen's edge, and out of the water the light its surface sends back into it;
 * `legs` [{from, dir, length, wet}]; `bend` the last {dir, reflected} at an interface; `air` {from, dir, length} the leg in the air (Infinity: to the sky).
 */
export function waterRay(input, scene) {
  const {view, distance, forward, eye, top} = input, {sceneAlong, waterIn, bed = null, bottom = -Infinity, clear = Infinity, ocean = null, land = 0} = scene;
  const sceneBelow = scene.sceneBelow ?? sceneAlong, regionAt = scene.regionAt ?? ((cx, cy) => waterIn(cx, cy) !== null), field = fieldFor(scene.field ?? null, top);
  const start = along(eye, view, distance), z = distance * dot(view, forward), legs = [];
  const unbent = Number.isFinite(input.sceneZ) ? Math.max(distance * (input.sceneZ / Math.max(z, 1e-6) - 1), 0) : Infinity;
  const sound = q => { const r = minus(q, eye); return soundAt(sceneBelow(unit(r)), dot(r, forward)); };
  let path = 0, bend = null, share = 1;
  const nothing = () => ({ends: 'nothing', path: Infinity, seen: false, behind: null, share: 1, legs, bend});
  const shows = (ends, behind, extra = {}) => ({ends, path, seen: true, behind, share, legs, bend, ...extra});
  // What a leg in the air comes to: what is drawn at `s` along it (Infinity: nothing), else the next water, else the sky.
  const inAir = (from, dir, s, sample) => {
    const water = waterAhead(from, dir, waterIn, ocean), length = Math.min(s, water), air = {from, dir, length};
    legs.push({from, dir, length, wet: false});
    if (s <= water && s < Infinity) return shows('scene', {sample}, {air});
    if (water < Infinity) return shows('water', {water: {point: along(from, dir, water), dir, distance: legs.reduce((sum, leg) => sum + leg.length, distance), path: s - water, sample}}, {air});
    return shows('sky', {sky: dir}, {air});
  };
  const straight = () => {
    legs.length = 0;
    [bend, share] = [null, 1];
    const walk = waterWalk(start, view, top, unbent, waterIn);
    legs.push({from: start, dir: view, length: walk.s, wet: true});
    path = walk.s;
    return walk.exit === 'scene' ? shows('scene', {sample: view}) : walk.exit === 'deep' ? nothing() : inAir(along(start, view, walk.s), view, unbent - walk.s, view);
  };
  if (input.on === false || input.on === 0) return straight();
  let n = input.normal;
  if (!n || !(dot(view, n) < -1e-3)) n = input.pane ? view.map(c => -c) : [0, 0, 1];
  let o = start, d = refract(view, n), h = top, wet = true, lo = -Infinity;
  for (let leg = 0; leg < MOST_LEGS; leg++) {
    if (!wet) {
      const er = minus(o, eye), z0 = dot(er, forward), rate = dot(d, forward), zs = dot(er, forward) > 0 ? sceneAlong(unit(er)) : NaN;
      const m = marchSeen(o, d, zs > z0 && Number.isFinite(zs) && rate > 0 ? AIR_REACH * (zs - z0) / rate : AIR_FAR, {eye, forward, sceneAlong, regionAt, lo});
      return inAir(o, d, m.kind === 'hit' ? m.s : Infinity, m.sample);
    }
    // The tile's bed, then the way through the water, to the bed or to an interface.
    const inTile = bed !== null && [0, 1].every(k => { const c = k ? bed.y0 : bed.x0; return o[k] >= c - 0.01 && o[k] <= c + bed.size + 0.01; });
    const limit = bed ? bedLimit(o, d, h, bed.range) : Infinity, b = inTile ? traceBed(o, d, bed, limit) : {kind: 'exit', s: 0};
    // Over a bed of unknown depth (a tile from before depth ranges were stated) the whole ray is the unbent one.
    if (b.kind === 'unknown' || (inTile && b.kind === 'exit' && h - bed.heightAt(b.point[0], b.point[1]) > UNKNOWN_DEPTH / 2)) return straight();
    const walk = waterWalk(o, d, h, b.kind === 'hit' ? b.s : Infinity, waterIn, regionAt);
    // Past the tile: what the camera sees along the ray, as far as the water goes and is clear.
    let m = {kind: 'nothing'};
    // Nothing stands in the void but what hangs out over a region's edge: a ray is marched from where it comes to a region, or from its start near one.
    const from = leg === 0 && land > OVERHANG ? Math.max(b.s, walk.land - 1) : b.s;
    // An open side stands in the plane of the cliff under it: a ray that comes to that plane at the cliff has met the cliff.
    const past = walk.exit === 'face' ? planeTolerance(distance + path + walk.s) : 0;
    const span = from < walk.s ? Math.min(walk.s + past - from, clear - path - from, d[2] < 0 ? (o[2] + d[2] * from - bottom) / -d[2] : Infinity, WALK_COLUMNS * 256) : 0;
    if (b.kind === 'exit' && span > 0) m = marchSeen(along(o, d, from), d, span, {eye, forward, sceneAlong: sceneBelow, regionAt, hi: walk.h});
    // The structures of the field as far as that; one the camera sees too is taken from the field, unless something stands clearly before it.
    const f = field ? traceField(o, d, field, Math.min(limit, walk.s, m.kind === 'hit' ? from + m.s + marchThickness(distance) : Infinity), sound) : {kind: 'none'};
    if (f.kind === 'hit') {
      path += f.s;
      legs.push({from: o, dir: d, length: f.s, wet: true});
      return shows('structure', {structure: f});
    }
    if (m.kind === 'hit') {
      let s = from + m.s, dir = d, sample = m.sample;
      if (leg === 0 && input.fade) {
        // Near the screen's edge, past which the march knows nothing, the view slides to the unbent ray, or fades out where that meets nothing.
        const kept = clamp(input.fade(sample), 0, 1);
        if (Number.isFinite(unbent)) {
          const slide = (a, c) => unit(along(a.map(x => x * (1 - kept)), c, kept));
          [s, dir, sample] = [unbent + (s - unbent) * kept, slide(view, d), slide(view, sample)];
        } else share = kept;
      }
      path += s;
      legs.push({from: o, dir, length: s, wet: true});
      return shows('scene', {sample});
    }
    legs.push({from: o, dir: d, length: walk.s, wet: true});
    path += walk.s;
    if (walk.exit === 'scene') return shows('bed', {bed: b.point});
    if (walk.exit === 'deep') {
      const past = along(o, d, b.s + 0.5);
      if (leg === 0 && m.kind === 'lost' && Number.isFinite(unbent) && (!inTile || regionAt(cell(past[0]), cell(past[1])))) {
        return straight();
      }
      return nothing();
    }
    // The interface: the surface under its waves, or an open side.
    const e = along(o, d, walk.s);
    let out = walk.exit === 'top' ? scene.exitNormal(e) : [walk.axis === 0 ? Math.sign(d[0]) : 0, walk.axis === 1 ? Math.sign(d[1]) : 0, 0];
    if (!(dot(d, out) > 1e-3)) out = [0, 0, 1];
    bend = outOfWater(d, out);
    if (bend.reflected && walk.exit === 'top' && !(bend.dir[2] < 0)) bend.dir = [d[0], d[1], -d[2]];
    wet = bend.reflected;
    share = bend.through;
    lo = walk.exit === 'top' ? e[2] : -Infinity;
    [o, d, h] = [e, bend.dir, walk.h];
  }
  return nothing();
}

/** The share of the caustics a drawn point under the water carries: ground inside a region 1, its edge, where the cliff stands, none, and nothing outside. */
export function groundShare(x, y, regionAt) {
  if (!regionAt(cell(x), cell(y))) return 0;
  const inside = Math.min(...[x, y].map(c => { const l = c - 256 * cell(c); return Math.min(l, 256 - l); })), t = clamp((inside - 0.1) / 0.5, 0, 1);
  return t * t * (3 - 2 * t);
}
