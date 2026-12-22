// Reflections (ADR 0076 amended): the engine-free half. The page draws the opaque scene again for a water plane in view, seen from the eye
// mirrored under that plane and kept only above it (view3d-planes.js with `keep: 'above'` and `mirror`), and the water shader reads that picture in place
// of the sky where it has content (view3d-water-glsl.js, MIRROR). This file holds what Node tests: the quality ladder that chooses how much of that the
// frame can afford, the choice of planes, and the mirror's geometry, which the shader repeats.
//
// The ladder. Four tiers: `best` (a full-resolution mirror for the ocean and the most prominent other water height), `full` (the same at half
// resolution), `reduced` (a quarter-resolution mirror for the ocean only) and `off` (the sky alone, as before reflections). It is chosen from the measured frame
// time (the interval between two frames drawn in consecutive animation frames, which is what the eye sees) with hysteresis, so that it never flickers:
// - it drops a tier after DROP_FRAMES frames in a row slower than DROP_MS (that happens while the camera moves, or tiles load: a still page draws nothing);
// - it climbs a tier only once the camera has settled (no motion for SETTLE_MS), from PROBE_FRAMES fresh frames at the tier it is on whose smoothed time
//   is under CLIMB_MS, well below DROP_MS;
// - a tier it dropped from is not tried again for a while: RETRY_MS, doubling each time it fails, to RETRY_MAX_MS; a tier that holds through its probe
//   resets that wait, so the ladder drops while the camera moves and climbs back once it settles;
// - the first frame after a change is not measured, and neither is one in which the page loaded something (a tile, a picture, a shader program: the page
//   passes no `ms` for it): loading is slow at every tier, and a drop for it would only make the page compile more;
// - a tier is drawn once its shader programs are ready, and until then the last one is, with the ladder on hold (`ladderHold`, ADR 0095).
// It starts at `off`, so a page whose frames are slow (software WebGL) never draws a mirror unless asked. `?reflections=` and
// `anax3d.setReflections` pin a tier.

/** The tiers, lowest first. */
export const TIERS = ['off', 'reduced', 'full', 'best'];
/** The most vertical planes given a mirror of their own in a frame: from outside, a raised water box shows at most two sides. */
export const PANE_SLOTS = 2;
/**
 * What each tier draws: the most horizontal mirror planes a frame, their size as a share of the drawing buffer, whether planes other than the ocean's
 * count, and the most vertical pane planes with a mirror of their own (the lower tiers give panes the hazed sky).
 */
export const TIER_SETTINGS = {
  off: {planes: 0, scale: 0, others: false, panes: 0},
  reduced: {planes: 1, scale: 0.25, others: false, panes: 0},
  full: {planes: 2, scale: 0.5, others: true, panes: PANE_SLOTS},
  best: {planes: 2, scale: 1, others: true, panes: PANE_SLOTS},
};
export const START_TIER = 'off';
/** A frame slower than this (ms) counts as slow. 30 frames a second. */
export const DROP_MS = 1000 / 30;
/** The smoothed frame time (ms) a tier must stay under before the ladder climbs from it. 50 frames a second: the gap to DROP_MS is the hysteresis. */
export const CLIMB_MS = 1000 / 50;
/** Slow frames in a row that drop a tier. */
export const DROP_FRAMES = 3;
/** Fresh frames at a tier before it may climb, and that a tier just climbed to must hold before it counts as kept. */
export const PROBE_FRAMES = 4;
/** How long the camera must have been still before the ladder climbs (ms). */
export const SETTLE_MS = 500;
/** The first wait before a tier dropped from is tried again (ms), and the longest. */
export const RETRY_MS = 2000, RETRY_MAX_MS = 64000;
/** The weight of a new frame in the smoothed frame time. */
export const SMOOTHING = 0.25;
/** A plane gets a mirror only while the eye is at least this far above it (m): from below or level, its surface is not seen. */
export const EYE_CLEARANCE = 0.05;
/** The share of the wave normal's tilt the mirror is read with (1: the slope the sky is reflected about; the pre-agreed fallback lowers it). */
export const MIRROR_WAVE = 1;
/** How far along the reflected ray the shader aims the wave-offset read where the mirror shows nothing straight above the water point (m). */
export const MIRROR_REACH = 2048;

/** A tier's name from a URL parameter or the API, or null (not a tier: the ladder chooses). */
export const parseTier = value => (typeof value === 'string' && TIERS.includes(value.trim().toLowerCase()) ? value.trim().toLowerCase() : null);

/** The ladder's state before any frame: at `pinned` when given (a tier name), else at START_TIER, choosing. */
export function ladderState(pinned = null, now = 0) {
  const pin = parseTier(pinned);
  return {tier: pin ?? START_TIER, pinned: pin, cost: null, samples: 0, slow: 0, skip: 0, trial: false, lastMotion: now, retryAt: {}, wait: {}, costs: {}};
}

const above = tier => TIERS[TIERS.indexOf(tier) + 1] ?? null;
const below = tier => TIERS[TIERS.indexOf(tier) - 1] ?? null;
const enter = (state, tier, extra = {}) => ({...state, tier, cost: null, samples: 0, slow: 0, skip: 1, trial: false, ...extra});

/** Pin the ladder at a tier, or let it choose again (null, 'auto' or anything that is not a tier) from the tier it is at. */
export function pinLadder(state, pinned) {
  const pin = parseTier(pinned);
  return pin ? enter(state, pin, {pinned: pin}) : {...enter(state, state.tier), pinned: null};
}

/**
 * The ladder after one event: `{now, moving}` and, for a frame drawn right after another, `ms`, the interval between them. Without `ms` it is a tick
 * (an animation frame that drew nothing, or a frame whose interval does not count): the ladder may still climb, since a settled page draws nothing.
 */
export function ladderStep(state, {now, ms = null, moving = false}) {
  if (state.pinned) return state;
  let s = moving ? {...state, lastMotion: now} : state;
  if (Number.isFinite(ms)) {
    if (s.skip > 0) return {...s, skip: s.skip - 1};
    const cost = s.cost === null ? ms : s.cost + SMOOTHING * (ms - s.cost);
    s = {...s, cost, samples: s.samples + 1, slow: ms > DROP_MS ? s.slow + 1 : 0, costs: {...s.costs, [s.tier]: cost}};
    const lower = below(s.tier);
    if (s.slow >= DROP_FRAMES && lower) {
      const left = s.tier, wait = s.wait[left] ?? RETRY_MS;
      return enter(s, lower, {retryAt: {...s.retryAt, [left]: now + wait}, wait: {...s.wait, [left]: Math.min(wait * 2, RETRY_MAX_MS)}});
    }
    if (s.trial && s.samples >= PROBE_FRAMES && s.slow === 0) s ={...s, trial: false, wait: {...s.wait, [s.tier]: RETRY_MS}};
  }
  const next = above(s.tier);
  if (next && !s.trial && now - s.lastMotion >= SETTLE_MS && s.samples >= PROBE_FRAMES && s.cost < CLIMB_MS && now >= (s.retryAt[next] ?? -Infinity)) {
    return enter(s, next, {trial: true});
  }
  return s;
}

/** The ladder while its last change waits for its shader programs (ADR 0095): nothing is measured or changed, only the camera's motion is noted. */
export const ladderHold = (state, {now, moving = false}) => (moving && !state.pinned ? {...state, lastMotion: now} : state);

/**
 * Whether the ladder needs frames drawn to measure (the page draws them even when nothing else changed): while a tier just climbed to is on trial, or
 * while the tier it is on has too few fresh frames to climb from and the tier above may be tried.
 */
export function ladderWantsFrames(state, now) {
  if (state.pinned) return false;
  if (state.trial || state.skip > 0) return true;
  const next = above(state.tier);
  return Boolean(next) && state.samples < PROBE_FRAMES && now >= (state.retryAt[next] ?? -Infinity);
}

/**
 * How many solids a texel of the structure fields holds (view3d-field.js, ADR 0076 amended 2026-12-22), a step under the ladder's lowest tier: 2, but 1 while
 * the camera moves in frames slower than FIELD_SLOW_MS (smoothed) with no mirror left to drop, which spares three of the field's draws of the structures and
 * joins a thing that floats to what it floats over. It is 2 again once the camera has settled, when the ladder climbs, and always where the tier is
 * pinned: a still picture never has the streaks. `before`: what it was; `now`: the time (ms).
 */
export const FIELD_SLOW_MS = 100;
export function fieldSolids(state, before, now) {
  if (state.pinned || state.tier !== TIERS[0] || now - state.lastMotion >= SETTLE_MS) return 2;
  return state.slow >= DROP_FRAMES && state.cost > FIELD_SLOW_MS ? 1 : before;
}

/**
 * The planes a tier draws mirrors for, ranked for `choosePlanes` of view3d-planes.js (its `distance` is the rank: the ocean first, then the other water
 * heights by how much of the view they cover). `regions` are the water surfaces' planes in view [{key, height, distance, area}] (`area`, their share of
 * the view), `ocean` the ocean's plane {key, height} while it draws over the scene, or null; `eyeZ` the eye's grid height. Only planes the eye is above
 * by EYE_CLEARANCE count; a region's water at the ocean's height shares the ocean's mirror; `others` false (the `reduced` tier) keeps the ocean alone.
 */
export function rankMirrorPlanes({regions = [], ocean = null, eyeZ, others = true}) {
  const seen = h => eyeZ - h >= EYE_CLEARANCE;
  const ranked = [];
  if (ocean && seen(ocean.height)) ranked.push({key: ocean.key, height: ocean.height, distance: 0});
  if (!others) return ranked;
  const rest = regions.filter(r => seen(r.height) && !(ocean && r.key === ocean.key)).sort((a, b) => b.area - a.area || a.distance - b.distance || a.key - b.key);
  rest.forEach((r, i) => ranked.push({key: r.key, height: r.height, distance: 1 + i}));
  return ranked;
}

/** A plane's share of the view: the solid angle of a water surface's bounding sphere, as a share of a hemisphere (0 to 1), summed per plane by the caller. */
export const viewShare = (radius, distance) => {
  const s = radius / Math.max(distance, radius, 1e-6);
  return 1 - Math.sqrt(1 - s * s);
};

// The mirror's geometry. The eye's frame in grid axes is M (columns right, up, back: the camera's matrixWorld rotation, `u_eyeToGrid`). The mirror is
// drawn by a camera at the eye reflected about the plane z = h, whose axes are the eye's reflected with right reversed, so that they stay a rotation
// (the scene is drawn as it is, faces culled as usual): Mv = F M G with F = diag(1, 1, -1) and G = diag(-1, 1, 1). view3d-planes.js builds that camera;
// view3d-water-glsl.js (`mirrorEye`) repeats this function.

/** The mirror camera's axes (right, up, back, grid axes) from the eye's. */
export const mirrorAxes = (right, up, back) => [[-right[0], -right[1], right[2]], [up[0], up[1], -up[2]], [back[0], back[1], -back[2]]];

/**
 * A grid point in the mirror camera's eye space: `eye` the eye's grid position, `axes` its [right, up, back], `h` the plane's height. The shader's
 * `mirrorEye`: G Mᵀ F (x − e′), e′ the eye reflected about the plane.
 */
export function mirrorEye(point, eye, axes, h) {
  const d = [point[0] - eye[0], point[1] - eye[1], point[2] - (2 * h - eye[2])];
  const f = [d[0], d[1], -d[2]];
  const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
  return [-dot(axes[0], f), dot(axes[1], f), dot(axes[2], f)];
}

/** The mirror picture's texel (0..1) of a point in the mirror camera's eye space, `tan` the tangents of the half field of view; null behind it. */
export const mirrorTexel = (q, tan) => (q[2] < 0 ? [0.5 + 0.5 * q[0] / (-q[2] * tan[0]), 0.5 + 0.5 * q[1] / (-q[2] * tan[1])] : null);

// Mirrors for the vertical panes, the open sides of raised or lowered water at a region's edge. A pane lies in a plane x = c or y = c (a
// region edge) and faces out of its region; the eye outside sees it and its reflection of what stands on the eye's side. Such a plane is mirrored as
// the water's planes are, with the axis it is across in place of z: `axis` 0 is the plane x = coord, 1 the plane y = coord.

/** The mirror camera's axes (right, up, back) for the vertical plane across `axis` (0: x, 1: y): the eye's axes reflected, right reversed. */
export const paneMirrorAxes = (right, up, back, axis) => {
  const f = v => v.map((c, k) => (k === axis ? -c : c));
  return [f(right).map(c => -c), f(up), f(back)];
};

/** A grid point in the eye space of the mirror camera of the vertical plane {axis, coord}: G Mᵀ F (x − e′), F reversing the axis, e′ = F about it. */
export function paneMirrorEye(point, eye, axes, plane) {
  const mirrored = eye.map((c, k) => (k === plane.axis ? 2 * plane.coord - c : c));
  const d = point.map((c, k) => c - mirrored[k]).map((c, k) => (k === plane.axis ? -c : c));
  const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
  return [-dot(axes[0], d), dot(axes[1], d), dot(axes[2], d)];
}

/** A pane plane's key: one per axis, coordinate (to the centimetre) and facing, as a number (choosePlanes of view3d-planes.js sorts by it). */
export const paneKey = (axis, coord, outward) => (axis + 1) * 1e9 + (outward > 0 ? 5e8 : 0) + Math.round(coord * 100);

/**
 * The vertical planes of a pane mesh's triangles: `points(i)` gives vertex i in grid metres, `index` the triangles' vertex indices (or null: three in
 * a row), `centre` a grid point inside the pane's region (its water), from which each plane faces away. Returns [{axis, coord, outward, lo, hi}], `lo`
 * and `hi` the rectangle's corners [along, z] (along the edge: y for axis 0, x for axis 1). Triangles in no such plane are left out.
 */
export function panePlanesOf(points, count, index, centre) {
  const planes = new Map();
  const triangles = index ? index.length / 3 : count / 3;
  for (let t = 0; t < triangles; t++) {
    const p = [0, 1, 2].map(k => points(index ? index[3 * t + k] : 3 * t + k));
    for (const axis of [0, 1]) {
      const c = p[0][axis];
      if (!p.every(q => Math.abs(q[axis] - c) < 0.01)) continue;
      const coord = Math.round(c * 100) / 100, outward = coord >= centre[axis] ? 1 : -1, key = paneKey(axis, coord, outward);
      const plane = planes.get(key) ?? {axis, coord, outward, lo: [Infinity, Infinity], hi: [-Infinity, -Infinity]};
      for (const q of p) {
        const along = q[1 - axis];
        plane.lo = [Math.min(plane.lo[0], along), Math.min(plane.lo[1], q[2])];
        plane.hi = [Math.max(plane.hi[0], along), Math.max(plane.hi[1], q[2])];
      }
      planes.set(key, plane);
      break;
    }
  }
  return [...planes.values()];
}

/**
 * The pane planes a tier mirrors: `panes` the pane planes in view [{key, axis, coord, outward, area}] (one per key, `area` their share of
 * the view), `eye` the eye's grid position. Only planes the eye is outside of (on the side the pane faces, by EYE_CLEARANCE) count: from inside the
 * water or behind a pane its face is not seen as an outer face. The planes covering most of the view first, at most `cap`; their `distance` is the rank.
 */
export function rankPanePlanes({panes = [], eye, cap = PANE_SLOTS}) {
  return panes.filter(p => (eye[p.axis] - p.coord) * p.outward >= EYE_CLEARANCE).sort((a, b) => b.area - a.area || a.key - b.key).slice(0, cap)
    .map((p, i) => ({key: p.key, axis: p.axis, coord: p.coord, outward: p.outward, distance: i}));
}
