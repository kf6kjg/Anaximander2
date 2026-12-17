// Aerial perspective, sky and the display step on the 3D page (ADR 0064). The renderer writes derived, quantized look values
// (3d/environment-<hash>.json, named by tileset.json's root extras); this module decodes them and evaluates the 2D tile's haze (E3,
// ADR 0034 and 0049) per pixel along every view path. The pure functions mirror Source/Anaximander/Environment/AerialLook.cs and
// AerialHaze.cs line for line and are checked against the C# reference's golden vectors (testdata/aerial-golden.json). The page's haze pass, the
// same arithmetic in GLSL, is written for three.js (ADR 0073). Nothing here reads or ships an environment setting: only the file's integer codes.
// ADR 0070: when the index names an ocean (its root's extras), the void outside every region is one more fog box with the grid default's
// look, from the ocean's height up to that height plus the look's reach, and the ocean's plane ends a sightline as a region's water does; so the far
// ocean is hazed to the horizon and meets the sky.

export const FORMAT = 'anaximander-aerial';
// Schema 3 (ADR 0068) adds each look's water values; schema 4 (ADR 0069) has the same shape with each value's jitter keyed on its own code under a
// private salt; schema 2 is still read, with no water.
export const VERSION = 4, VERSIONS = [2, 3, 4];
// The column walk's bounds: region columns crossed per sightline, and cell samples inside parcel-split columns (at most
// SPLIT_PIECES in one column, SPLIT_BUDGET over the sightline). Boxes past MAX_COLUMNS columns are left out.
export const MAX_COLUMNS = 64, SPLIT_PIECES = 8, SPLIT_BUDGET = 32, REGION = 256;
export const GLOW_KNOTS = [0, 1 / 64, 1 / 16, 1 / 8, 1 / 4, 1 / 2, 1, 1.5, 2];
export const SKY_ROWS = 17, SKY_COLUMNS = 8;
export const CELLS = 64;
// The page's window of regions around the pivot, and the parcel-split regions in it that get their own cell map.
export const WINDOW = 64, ATLAS_SIDE = 16, ATLAS_SLOTS = ATLAS_SIDE * ATLAS_SIDE;
const ADDITIVE_CAP = 10;

const clamp = (v, lo, hi) => Math.min(Math.max(v, lo), hi);
export const srgbToLinear = c => c <= 0.04045 ? c / 12.92 : Math.pow((c + 0.055) / 1.055, 2.4);
export const linearToSrgb = c => c <= 0.0031308 ? c * 12.92 : 1.055 * Math.pow(c, 1 / 2.4) - 0.055;

/** A unit direction (grid axes: x east, y north, z up) from whole-degree azimuth (clockwise from north) and elevation. */
export function direction(azimuth, elevation) {
  const a = azimuth * Math.PI / 180, e = elevation * Math.PI / 180;
  return [Math.sin(a) * Math.cos(e), Math.cos(a) * Math.cos(e), Math.sin(e)];
}

/** The values a look's integer codes stand for (AerialLook.Decode). */
export function decodeLook(look) {
  const scatter = [];
  for (let k = 0; k < GLOW_KNOTS.length; k++) scatter.push([0, 1, 2].map(c => look.scatter[3 * k + c] / 1024));
  return {
    ext: look.ext.map(code => Math.pow(2, code / 128 - 24)),
    scatter,
    reach: look.reach,
    light: direction(look.light[0], look.light[1]),
    tone: look.tone.map(t => t / 4096),
    hdr: look.hdr / 256,
  };
}

/** The values a look's water codes stand for (WaterLook.Decode). */
export function decodeWater(w) {
  const a = w.sun[0] * Math.PI / (180 * 4), e = w.sun[1] * Math.PI / (180 * 4);
  const glint = c => (c <= 0 ? 0 : Math.pow(2, c / 16 - 24));
  return {
    fog: w.fog.map(c => c / 1024),
    thick: Math.pow(2, w.thick / 128 - 24),
    reflect: w.reflect.map(r => r / 64),
    lean: [w.lean[0] / 256, w.lean[1] / 256],
    light: [Math.sin(a) * Math.cos(e), Math.cos(a) * Math.cos(e), Math.sin(e)],
    base: w.glint.slice(0, 3).map(glint),
    sunlit: w.glint.slice(3, 6).map(glint),
    alpha: glint(w.glint[6]),
  };
}

/** The scatter colour at glow argument q, linear between the knots. */
export function scatterAt(values, q) {
  q = clamp(q, 0, 2);
  let k = 0;
  while (k < GLOW_KNOTS.length - 2 && q > GLOW_KNOTS[k + 1]) k++;
  const t = clamp((q - GLOW_KNOTS[k]) / (GLOW_KNOTS[k + 1] - GLOW_KNOTS[k]), 0, 1);
  return [0, 1, 2].map(c => values.scatter[k][c] + (values.scatter[k + 1][c] - values.scatter[k][c]) * t);
}

/** The display step of an encoded value through the 17-point tone table. */
export function toneForward(values, encoded) {
  const x = clamp(encoded, 0, 1) * 16;
  const k = Math.min(Math.floor(x), 15);
  return values.tone[k] + (values.tone[k + 1] - values.tone[k]) * (x - k);
}

/** The tone table's inverse: the encoded value whose display is `displayed` (the lowest, on a flat stretch). */
export function toneInverse(values, displayed) {
  const tone = values.tone;
  if (displayed <= tone[0]) return 0;
  for (let k = 0; k < 16; k++) {
    if (displayed > tone[k + 1]) continue;
    const span = tone[k + 1] - tone[k];
    return (k + (span > 0 ? (displayed - tone[k]) / span : 0)) / 16;
  }
  return 1;
}

const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];

/**
 * The path's transmittance and additive haze colour through the fog boxes in turn from the eye (AerialHaze.Along): `pieces` is a list of
 * [look values, metres inside that look's box]. Beer-Lambert with no cap; each piece's in-scatter is dimmed by everything in front of it.
 */
export function along(pieces, dir, eyeDir) {
  const t = [1, 1, 1], a = [0, 0, 0];
  for (const [look, d] of pieces) {
    const l = look.light;
    const q = 1 - dot(eyeDir, [l[1], Math.max(l[2], -0.1), l[0]]) * Math.max(0, dot(dir, l));
    const s = scatterAt(look, q);
    for (let c = 0; c < 3; c++) {
      const tr = Math.exp(-look.ext[c] * d);
      a[c] += s[c] * t[c] * (1 - tr);
      t[c] *= tr;
    }
  }
  return {transmittance: t, additive: a.map(v => Math.min(v, ADDITIVE_CAP))};
}

/** `srgb_to_linear(2 * additive)`, clamped to 1 first with no HDR scale, else times it. */
export const inscatter = (additive, hdr) =>
  additive.map(c => hdr === 0 ? srgbToLinear(clamp(c * 2, 0, 1)) : srgbToLinear(Math.max(c * 2, 0)) * hdr);

/**
 * Linear light after a path's haze, before the display step (the middle of AerialHaze.Apply): `linear` channels times the path's transmittance
 * (its red channel, as the reference does) plus the in-scatter at the surface look's HDR scale, clamped to 0..1. `haze` is `along`'s result.
 */
export function hazeLinear(linear, haze, hdr) {
  const b = inscatter(haze.additive, hdr);
  return linear.map((c, i) => {
    const hazed = c * haze.transmittance[0] + b[i];
    return clamp(Number.isNaN(hazed) ? 0 : hazed, 0, 1);
  });
}

/** The displayed colour (channels 0..1) of a drawn colour after its path's haze (AerialHaze.Apply), `pieces` as `along` takes them. */
export function apply(drawn, surface, pieces, dir, eyeDir) {
  const linear = drawn.map(c => srgbToLinear(toneInverse(surface, c)));
  return hazeLinear(linear, along(pieces, dir, eyeDir), surface.hdr).map(c => toneForward(surface, linearToSrgb(c)));
}

const isInt = v => Number.isInteger(v);
const ints = (v, count, lo, hi) => Array.isArray(v) && v.length === count && v.every(x => isInt(x) && x >= lo && x <= hi);
const keysAre = (o, keys) => o && typeof o === 'object' && !Array.isArray(o) && Object.keys(o).join() === keys.join();

/**
 * Checks and decodes a look file (schema 2). Returns {looks, sky, regions: Map("x,y" -> region), void}; each region has its lowest
 * terrain and water height (m), its
 * cell map (Uint16Array, row-major from the south row, or null when the region has one look), its uniform or most common look.
 * Throws on anything outside schema 1.
 */
export function parseLookFile(file, {ocean = null} = {}) {
  if (!keysAre(file, ['format', 'version', 'void', 'sky', 'looks', 'regions'])) throw new Error('not a look file');
  if (file.format !== FORMAT || !VERSIONS.includes(file.version)) throw new Error('unsupported look file');
  if (!ints(file.sky, SKY_ROWS * SKY_COLUMNS * 3, 0, 255)) throw new Error('bad sky table');
  if (!Array.isArray(file.looks) || file.looks.length === 0) throw new Error('no looks');
  const withWater = file.version >= 3;
  const looks = file.looks.map(l => {
    if (!keysAre(l, ['ext', 'scatter', 'reach', 'light', 'tone', 'hdr', ...(withWater ? ['water'] : [])]) || !ints(l.ext, 3, 0, 4096) || !ints(l.scatter, 27, 0, 65535) ||
      !isInt(l.reach) || l.reach < 10 || l.reach > 256 || !ints(l.light, 2, -90, 359) || l.light[0] < 0 || l.light[1] > 90 || !ints(l.tone, 17, 0, 4096) || !isInt(l.hdr) ||
      l.hdr < 0 || l.hdr > 4096) throw new Error('bad look');
    const w = l.water;
    if (withWater && (!keysAre(w, ['fog', 'thick', 'reflect', 'lean', 'sun', 'glint']) || !ints(w.fog, 3, 0, 1024) || !isInt(w.thick) || w.thick < 0 ||
      w.thick > 4096 || !ints(w.reflect, 9, 0, 4095) || !ints(w.lean, 2, -65535, 65535) ||
      // The sun: azimuth 0..359 3/4 degrees, elevation capped at +-90 (quarter degrees).
      !ints(w.sun, 2, -360, 1439) || w.sun[0] < 0 || w.sun[1] > 360 || !ints(w.glint, 7, 0, 768))) throw new Error('bad water look');
    return {...decodeLook(l), water: withWater ? decodeWater(w) : null};
  });
  if (!isInt(file.void) || file.void < 0 || file.void >= looks.length) throw new Error('bad void look');
  const regions = new Map();
  for (const r of file.regions) {
    if (!keysAre(r, ['x', 'y', 'floor', 'water', 'cells']) || !isInt(r.x) || !isInt(r.y) || !isInt(r.floor) || !isInt(r.water) || !Array.isArray(r.cells) ||
      r.cells.length % 2) throw new Error('bad region');
    const cells = new Uint16Array(CELLS * CELLS);
    const counts = new Map();
    let at = 0;
    for (let i = 0; i < r.cells.length; i += 2) {
      const look = r.cells[i], run = r.cells[i + 1];
      if (!isInt(look) || look < 0 || look >= looks.length || !isInt(run) || run < 1 || at + run > cells.length) throw new Error('bad cells');
      cells.fill(look, at, at + run);
      at += run;
      counts.set(look, (counts.get(look) ?? 0) + run);
    }
    if (at !== cells.length) throw new Error('bad cells');
    const common = [...counts.entries()].sort((p, q) => q[1] - p[1] || p[0] - q[0])[0][0];
    // top: the highest box over the region, its water plus the largest reach of its looks.
    const top = r.water / 256 + Math.max(...[...counts.keys()].map(look => looks[look].reach));
    regions.set(`${r.x},${r.y}`, {x: r.x, y: r.y, floor: r.floor / 256, water: r.water / 256, top, cells: counts.size > 1 ? cells : null, common});
  }
  if (ocean !== null && !(Number.isFinite(ocean) && Math.abs(ocean) <= 4096)) throw new Error('bad ocean height');
  // The ocean's height (grid metres), or null for no ocean: the void then has no fog box and no water plane (an output without a 3D ocean).
  return {looks, sky: file.sky, regions, void: file.void, water: withWater, ocean};
}

/**
 * The void's fog box when the index names an ocean: a column with no region has the grid default's look from the ocean's height up
 * to that height plus the look's reach, and the ocean's plane at that height. Shaped like a region so the walk treats it as one. Null without an ocean.
 */
export function voidBox(parsed) {
  if (parsed.ocean === null || parsed.ocean === undefined) return null;
  return {x: NaN, y: NaN, floor: parsed.ocean, water: parsed.ocean, top: parsed.ocean + parsed.looks[parsed.void].reach, cells: null, common: parsed.void};
}

/**
 * Where a set of regions' boxes can be: the rectangle of their columns [x0, y0, x1, y1] and the heights [lowest floor, highest top]. With
 * no region, x0 > x1 and nothing is anywhere.
 */
export function boxBounds(regions, voidBoxOf = null) {
  const b = {rect: [Infinity, Infinity, -Infinity, -Infinity], z: [Infinity, -Infinity]};
  for (const r of regions) {
    b.rect = [Math.min(b.rect[0], r.x), Math.min(b.rect[1], r.y), Math.max(b.rect[2], r.x), Math.max(b.rect[3], r.y)];
    b.z = [Math.min(b.z[0], r.floor), Math.max(b.z[1], r.top)];
  }
  // The void's box is in every column: no column is outside the boxes' rectangle, and its heights count.
  if (voidBoxOf) {
    b.rect = [-Infinity, -Infinity, Infinity, Infinity];
    b.z = [Math.min(b.z[0], voidBoxOf.floor), Math.max(b.z[1], voidBoxOf.top)];
  }
  return b;
}

/**
 * The walk's early exit: true when, from column (cx, cy) entered at s0 on, the ray can reach no box of `bounds`: the
 * column is outside the rectangle and the ray is not heading back towards it, or the ray is above the highest top and not falling, or below
 * the lowest floor and not rising. It only stops walks that would find nothing more, so the result is the same with or without it. The
 * shader makes the same test against its window's regions.
 */
export function beyond(bounds, cam, dir, cx, cy, s0) {
  const [x0, y0, x1, y1] = bounds.rect, z = cam[2] + dir[2] * s0;
  if (x0 > x1) return true;
  return (cx < x0 && dir[0] <= 0) || (cx > x1 && dir[0] >= 0) || (cy < y0 && dir[1] <= 0) || (cy > y1 && dir[1] >= 0) ||
    (z > bounds.z[1] && dir[2] >= 0) || (z < bounds.z[0] && dir[2] <= 0);
}
const boundsOf = new WeakMap();

/** The look of the 4 m cell holding grid point (x, y), as the shader finds it. */
export function lookAt(parsed, x, y) {
  const r = parsed.regions.get(`${Math.floor(x / 256)},${Math.floor(y / 256)}`);
  if (!r) return parsed.void;
  if (!r.cells) return r.common;
  const lx = x - Math.floor(x / 256) * 256, ly = y - Math.floor(y / 256) * 256;
  return r.cells[Math.floor(ly / 4) * CELLS + Math.floor(lx / 4)];
}

/**
 * Walks a ray across the 256 m region columns (a 2D DDA) from grid point `cam` along unit `dir` up to `limit` metres, at most MAX_COLUMNS
 * columns. `visit(cx, cy, s0, s1)` gets each column and the stretch [s0, s1] of the ray inside it, and returns false to stop. Returns how
 * far the walk got. The shader's walk is the same arithmetic, relative to the camera's region.
 */
export function walkColumns(cam, dir, limit, visit) {
  let cx = Math.floor(cam[0] / REGION), cy = Math.floor(cam[1] / REGION);
  const stepX = dir[0] > 0 ? 1 : -1, stepY = dir[1] > 0 ? 1 : -1;
  const deltaX = dir[0] !== 0 ? REGION / Math.abs(dir[0]) : Infinity, deltaY = dir[1] !== 0 ? REGION / Math.abs(dir[1]) : Infinity;
  let nextX = dir[0] > 0 ? ((cx + 1) * REGION - cam[0]) / dir[0] : dir[0] < 0 ? (cx * REGION - cam[0]) / dir[0] : Infinity;
  let nextY = dir[1] > 0 ? ((cy + 1) * REGION - cam[1]) / dir[1] : dir[1] < 0 ? (cy * REGION - cam[1]) / dir[1] : Infinity;
  let s0 = 0;
  for (let i = 0; i < MAX_COLUMNS; i++) {
    const s1 = Math.min(nextX, nextY, limit);
    if (visit(cx, cy, s0, s1) === false) return s1;
    if (s1 >= limit) return limit;
    if (nextX < nextY) { cx += stepX; nextX += deltaX; } else { cy += stepY; nextY += deltaY; }
    s0 = s1;
  }
  return s0;
}

/** The stretch [a, b] of a ray (from `cam` along `dir`) clipped to heights [floor, top]; null when nothing is left. */
export function clipToSlab(cam, dir, a, b, floor, top) {
  if (dir[2] === 0) return cam[2] >= floor && cam[2] <= top && b > a ? [a, b] : null;
  const t1 = (floor - cam[2]) / dir[2], t2 = (top - cam[2]) / dir[2];
  const lo = Math.max(a, Math.min(t1, t2)), hi = Math.min(b, Math.max(t1, t2));
  return hi > lo ? [lo, hi] : null;
}

/** The top of a look's fog box over a region: its water height plus the look's reach (min(256, max_y)). */
export const boxTop = (parsed, region, look) => region.water + parsed.looks[look].reach;

/**
 * The sightline of one pixel, as the pass evaluates it (owner 2026-12-15: fog boxes). `drawn` is the distance (m) to what was
 * drawn, or Infinity where nothing was (then the sky is the surface). With something drawn, the surface is the first water plane of a listed
 * region that the ray crosses inside that region's column before the drawn surface (columns with no region have no water),
 * else the drawn surface. `seen` (ADR 0068) is whether anything was drawn at all: the page's water is translucent and writes no
 * depth, so a pixel can have colour (not the clear colour) but no depth where only the water was drawn (its far edge over the void, the bed beyond the
 * region); there the water plane still ends the sightline. `pieces` are [look index, metres] from the eye outward: the ray's length inside each fog box it crosses before
 * the surface. A region column is one box with the region's look (a parcel-split column is cut into equal parts each with its middle cell's
 * look, where the ray is within the region's tallest possible box, SPLIT_PIECES per column and SPLIT_BUDGET per sightline, then
 * the column's most common look), from the region's lowest terrain up to
 * its water height plus the look's reach. Columns with no region have no box; boxes past MAX_COLUMNS columns are left out.
 */
export function pathPieces(parsed, cam, dir, drawn, seen = Number.isFinite(drawn)) {
  const bounds = boundsFor(parsed);
  let dist = drawn, water = false;
  if (seen && dir[2] < 0) walkColumns(cam, dir, drawn, (cx, cy, s0, s1) => {
    if (beyond(bounds, cam, dir, cx, cy, s0)) return false;
    const r = columnOf(parsed, cx, cy);
    if (!r) return true;
    const sw = (r.water - cam[2]) / dir[2];
    if (sw >= s0 && sw < s1) { dist = sw; water = true; return false; }
    return true;
  });
  return {dist, water, pieces: boxStretches(parsed, cam, dir, dist).map(([look, a, b]) => [look, b - a])};
}

const columnOf = (parsed, cx, cy) => parsed.regions.get(`${cx},${cy}`) ?? voidBox(parsed);
function boundsFor(parsed) {
  if (!boundsOf.has(parsed)) boundsOf.set(parsed, boxBounds(parsed.regions.values(), voidBox(parsed)));
  return boundsOf.get(parsed);
}

/**
 * The fog boxes a ray from `cam` along unit `dir` crosses before `dist` (pathPieces' walk, the water plane aside), as stretches [look, a, b] in metres
 * from `cam`, in order outward. `cut` splits the walk there: the stretch of a column on either side of the cut is split into its cell
 * samples on its own, from the one budget, so the stretches before the cut are exactly those of a walk that ends at the cut.
 */
function boxStretches(parsed, cam, dir, dist, cut = Infinity) {
  const empty = voidBox(parsed), bounds = boundsFor(parsed);
  const stretches = [];
  let budget = SPLIT_BUDGET;
  const box = (r, look, a, b) => {
    const inside = clipToSlab(cam, dir, a, b, r.floor, boxTop(parsed, r, look));
    if (inside) stretches.push([look, inside[0], inside[1]]);
  };
  // [s0, s1] either side of the cut (one part when the cut is outside it).
  const sides = (s0, s1) => (cut > s0 && cut < s1 ? [[s0, cut], [cut, s1]] : [[s0, s1]]);
  let stopped = false;
  const reached = walkColumns(cam, dir, dist, (cx, cy, s0, s1) => {
    if (beyond(bounds, cam, dir, cx, cy, s0)) { stopped = true; return false; }
    const r = columnOf(parsed, cx, cy);
    if (!r) return true;
    for (const [a0, b0] of sides(s0, s1)) {
      if (!r.cells || budget <= 0) { box(r, r.common, a0, b0); continue; }
      // The cells are sampled only where the ray is within the tallest box the region can have.
      const span = clipToSlab(cam, dir, a0, b0, r.floor, r.water + 256);
      if (!span) continue;
      const length = span[1] - span[0], n = Math.max(1, Math.min(Math.ceil(length / 4), SPLIT_PIECES, budget));
      budget -= n;
      for (let k = 0; k < n; k++) {
        const a = span[0] + k * length / n, b = span[0] + (k + 1) * length / n, m = (a + b) / 2;
        box(r, lookAt(parsed, cam[0] + dir[0] * m, cam[1] + dir[1] * m), a, b);
      }
    }
    return true;
  });
  // The walk is bounded (MAX_COLUMNS): past it the ray is taken to run on through the void, so the far ocean and the sky above it
  // are hazed to the horizon.
  if (empty && !stopped && reached < dist) for (const [a0, b0] of sides(reached, dist)) box(empty, empty.common, a0, b0);
  return stretches;
}

/**
 * The haze of a reflected leg (ADR 0076 amended): the ray from the water point `origin` along the reflected ray `dir`, through the fog
 * boxes it crosses, as the haze pass would walk it for an eye at the water point. `cut` is how far along it the mirror found what it reflects
 * (Infinity: nothing, the sky); `near` are the pieces [look, metres] before the cut, which haze what the mirror shows, and `near` then `far` are the
 * whole leg to the sky (to `limit`), which haze the reflected sky. The stretch from the eye to the water point is the haze pass's own, so a leg
 * starts at the water and nothing is hazed twice.
 */
export function legPieces(parsed, origin, dir, cut = Infinity, limit = Infinity) {
  const near = [], far = [];
  for (const [look, a, b] of boxStretches(parsed, origin, dir, limit, cut)) (b <= cut ? near : far).push([look, b - a]);
  return {near, far};
}

/**
 * The eye-space direction the haze's glow term reads for a reflected leg: the leg seen by the mirror camera, which is the eye reflected about the
 * mirror's plane (normal `n`, grid axes) with its right reversed (view3d-reflect.js). `axes` are the eye's [right, up, back]. For a flat mirror this is
 * the eye's own view direction with its right component reversed.
 */
export function legEyeDir(dir, n, axes) {
  const k = 2 * dot(dir, n), f = [dir[0] - k * n[0], dir[1] - k * n[1], dir[2] - k * n[2]];
  return [-dot(axes[0], f), dot(axes[1], f), dot(axes[2], f)];
}

/** The look table: 16 RGBA float texels per look (ext + reach, light + hdr, 9 scatter knots, 17 tone points in 5 texels). */
export function lookTable(parsed) {
  const width = 16, data = new Float32Array(width * parsed.looks.length * 4);
  parsed.looks.forEach((l, i) => {
    const o = i * width * 4;
    data.set([...l.ext, l.reach], o);
    data.set([...l.light, l.hdr], o + 4);
    l.scatter.forEach((s, k) => data.set([...s, 0], o + 8 + 4 * k));
    data.set(l.tone, o + 44);
  });
  return {width, height: parsed.looks.length, data};
}

/**
 * The window of WINDOW x WINDOW regions whose south-west region is `origin`: per region (uniform or most common look, water height,
 * atlas slot, -1 for a listed region with one look or -2 for no region, lowest terrain), and the cell atlas of up to ATLAS_SLOTS parcel-split regions (look index in R + 256 G). Split
 * regions past that fall back to their most common look; `dropped` counts them.
 */
export function regionWindow(parsed, origin) {
  const table = new Float32Array(WINDOW * WINDOW * 4);
  // A column with no region: -2 for nothing, or -3 for the ocean's void, a fog box and a water plane at the ocean's height.
  const empty = voidBox(parsed), voidColumn = empty ? [-3, empty.water, empty.floor] : [-2, 0, 0];
  for (let i = 0; i < WINDOW * WINDOW; i++) table.set([parsed.void, voidColumn[1], voidColumn[0], voidColumn[2]], i * 4);
  const side = ATLAS_SIDE * CELLS, atlas = new Uint8Array(side * side * 4);
  let slots = 0, dropped = 0;
  const near = [...parsed.regions.values()]
    .filter(r => r.x >= origin[0] && r.x < origin[0] + WINDOW && r.y >= origin[1] && r.y < origin[1] + WINDOW)
    .sort((a, b) => Math.hypot(a.x - origin[0] - WINDOW / 2, a.y - origin[1] - WINDOW / 2) - Math.hypot(b.x - origin[0] - WINDOW / 2, b.y - origin[1] - WINDOW / 2));
  for (const r of near) {
    let slot = -1;
    if (r.cells && slots < ATLAS_SLOTS) {
      slot = slots++;
      const sx = (slot % ATLAS_SIDE) * CELLS, sy = Math.floor(slot / ATLAS_SIDE) * CELLS;
      for (let cy = 0; cy < CELLS; cy++) for (let cx = 0; cx < CELLS; cx++) {
        const look = r.cells[cy * CELLS + cx], o = ((sy + cy) * side + sx + cx) * 4;
        atlas[o] = look & 255; atlas[o + 1] = look >> 8;
      }
    } else if (r.cells) dropped++;
    table.set([r.common, r.water, slot, r.floor], ((r.y - origin[1]) * WINDOW + (r.x - origin[0])) * 4);
  }
  // Where the window's boxes can be (boxBounds, the rectangle relative to the window), for the walk's early exit: zRange the heights, rect
  // the columns; with no region the rectangle is empty (x0 > x1).
  const b = boxBounds(near, empty);
  // With the ocean's void in every column the boxes' rectangle is the whole window and more.
  const rect = empty ? [-1e9, -1e9, 1e9, 1e9] : near.length ? [b.rect[0] - origin[0], b.rect[1] - origin[1], b.rect[2] - origin[0], b.rect[3] - origin[1]] : [1, 1, 0, 0];
  // The rectangle of the listed regions alone (window-relative; empty when none), outside which a reflected leg crosses only the void's box.
  const listed = boxBounds(near);
  const regionRect = near.length ? [listed.rect[0] - origin[0], listed.rect[1] - origin[1], listed.rect[2] - origin[0], listed.rect[3] - origin[1]] : [1, 1, 0, 0];
  return {table, atlas, atlasSide: side, dropped, zRange: near.length || empty ? b.z : [1, -1], rect, regionRect, voidColumn};
}

/** The sky table as an RGBA byte texture, SKY_COLUMNS wide, row 0 the lowest elevation. */
export function skyTable(parsed) {
  const data = new Uint8Array(SKY_ROWS * SKY_COLUMNS * 4);
  for (let i = 0; i < SKY_ROWS * SKY_COLUMNS; i++) data.set([parsed.sky[3 * i], parsed.sky[3 * i + 1], parsed.sky[3 * i + 2], 255], i * 4);
  return data;
}

/** The sky's horizon colour, mean over the angles (the page's background behind silhouettes). */
export function horizonColour(parsed) {
  const row = 8, c = [0, 0, 0];
  for (let k = 0; k < SKY_COLUMNS; k++) for (let i = 0; i < 3; i++) c[i] += parsed.sky[(row * SKY_COLUMNS + k) * 3 + i] / SKY_COLUMNS;
  return c.map(v => Math.round(v));
}
