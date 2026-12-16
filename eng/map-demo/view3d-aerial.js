// Aerial perspective, sky and the display step on the 3D page (ADR 0064). The renderer writes derived, quantized look values
// (3d/environment-<hash>.json, named by tileset.json's root extras); this module decodes them and evaluates the 2D tile's haze (E3,
// ADR 0034 and 0049) per pixel along every view path. The pure functions mirror Source/Anaximander/Environment/AerialLook.cs and
// AerialHaze.cs line for line and are checked against the C# reference's golden vectors (testdata/aerial-golden.json); the shader
// below is the same arithmetic in GLSL. Nothing here reads or ships an environment setting: only the file's integer codes.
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

/** The displayed colour (channels 0..1) of a drawn colour after its path's haze (AerialHaze.Apply), `pieces` as `along` takes them. */
export function apply(drawn, surface, pieces, dir, eyeDir) {
  const linear = drawn.map(c => srgbToLinear(toneInverse(surface, c)));
  const {transmittance, additive} = along(pieces, dir, eyeDir);
  const b = inscatter(additive, surface.hdr);
  return linear.map((c, i) => {
    const hazed = c * transmittance[0] + b[i];
    return toneForward(surface, linearToSrgb(clamp(Number.isNaN(hazed) ? 0 : hazed, 0, 1)));
  });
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
  const empty = voidBox(parsed);
  const column = (cx, cy) => parsed.regions.get(`${cx},${cy}`) ?? empty;
  if (!boundsOf.has(parsed)) boundsOf.set(parsed, boxBounds(parsed.regions.values(), empty));
  const bounds = boundsOf.get(parsed);
  let dist = drawn, water = false;
  if (seen && dir[2] < 0) walkColumns(cam, dir, drawn, (cx, cy, s0, s1) => {
    if (beyond(bounds, cam, dir, cx, cy, s0)) return false;
    const r = column(cx, cy);
    if (!r) return true;
    const sw = (r.water - cam[2]) / dir[2];
    if (sw >= s0 && sw < s1) { dist = sw; water = true; return false; }
    return true;
  });
  const pieces = [];
  let budget = SPLIT_BUDGET;
  const box = (r, look, a, b) => {
    const inside = clipToSlab(cam, dir, a, b, r.floor, boxTop(parsed, r, look));
    if (inside) pieces.push([look, inside[1] - inside[0]]);
  };
  let stopped = false;
  const reached = walkColumns(cam, dir, dist, (cx, cy, s0, s1) => {
    if (beyond(bounds, cam, dir, cx, cy, s0)) { stopped = true; return false; }
    const r = column(cx, cy);
    if (!r) return true;
    if (!r.cells || budget <= 0) { box(r, r.common, s0, s1); return true; }
    // The cells are sampled only where the ray is within the tallest box the region can have.
    const span = clipToSlab(cam, dir, s0, s1, r.floor, r.water + 256);
    if (!span) return true;
    const length = span[1] - span[0], n = Math.max(1, Math.min(Math.ceil(length / 4), SPLIT_PIECES, budget));
    budget -= n;
    for (let k = 0; k < n; k++) {
      const a = span[0] + k * length / n, b = span[0] + (k + 1) * length / n, m = (a + b) / 2;
      box(r, lookAt(parsed, cam[0] + dir[0] * m, cam[1] + dir[1] * m), a, b);
    }
    return true;
  });
  // The walk is bounded (MAX_COLUMNS): past it the ray is taken to run on through the void, so the far ocean and the sky above it
  // are hazed to the horizon.
  if (empty && !stopped && reached < dist) box(empty, empty.common, reached, dist);
  return {dist, water, pieces};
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
  return {table, atlas, atlasSide: side, dropped, zRange: near.length || empty ? b.z : [1, -1], rect, voidColumn};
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

// The pass, as one full-screen PostProcessStage. Grid positions are relative to the camera's region (u_camRegion, absolute region index)
// so single precision holds; the eye-to-grid rotation is built in doubles every frame.
export const FRAGMENT_SHADER = `
uniform sampler2D colorTexture;
uniform sampler2D depthTexture;
uniform sampler2D u_lookTex;
uniform sampler2D u_regionTex;
uniform sampler2D u_cellTex;
uniform sampler2D u_skyTex;
uniform vec2 u_tan;
uniform mat3 u_eyeToGrid;
uniform vec3 u_camLocal;
uniform vec2 u_camRegion;
uniform vec2 u_window;
uniform float u_void;
uniform vec3 u_background;  // the clear colour (the sky's horizon colour, as bytes)
uniform float u_waterTiles; // 1 with a schema 3 look file: the tiles' water is translucent
uniform vec2 u_zRange;  // the heights every fog box in the window lies within
uniform vec4 u_rect;    // the window columns (x0, y0, x1, y1) holding every fog box; empty when x0 > x1
uniform vec3 u_voidCol; // a column with no region: (-2 nothing, or -3 the ocean's void box and plane; water height; floor)
in vec2 v_textureCoordinates;
const float NODEPTH = 1.0e30;
const int MAX_COLUMNS = ${MAX_COLUMNS};
const int SPLIT_PIECES = ${SPLIT_PIECES};
const int SPLIT_BUDGET = ${SPLIT_BUDGET};
uniform float u_mode;   // 0 the pass; diagnostics: 1 no haze (drawn colour or sky), 2 drawn/through a box/clear and distance, 3 haze terms

float viewDepth(vec2 uv) {
  float r = texture(depthTexture, uv).r;
  if (r >= 0.9999999) return NODEPTH;
  return exp2(r * czm_log2FarDepthFromNearPlusOne) - 1.0 + czm_currentFrustum.x;
}
// The region texel of camera-region-local point p: (uniform or common look, water, atlas slot or -1 for one look or -2 for no region,
// lowest terrain); no region outside the window.
vec4 regionAt(vec3 p, out vec2 local) {
  vec2 off = floor(p.xy / 256.0);
  local = p.xy - off * 256.0;
  vec2 reg = u_camRegion + off - u_window;
  if (reg.x < 0.0 || reg.y < 0.0 || reg.x > ${WINDOW - 1}.0 || reg.y > ${WINDOW - 1}.0) return vec4(u_void, u_voidCol.y, u_voidCol.x, u_voidCol.z);
  return texelFetch(u_regionTex, ivec2(reg), 0);
}
int lookAt(vec3 p) {
  vec2 local;
  vec4 r = regionAt(p, local);
  if (r.z < 0.0) return int(r.x + 0.5);
  int slot = int(r.z + 0.5);
  ivec2 c = ivec2(clamp(floor(local / 4.0), 0.0, 63.0));
  vec4 v = texelFetch(u_cellTex, ivec2((slot % ${ATLAS_SIDE}) * 64 + c.x, (slot / ${ATLAS_SIDE}) * 64 + c.y), 0);
  return int(v.r * 255.0 + 0.5) + 256 * int(v.g * 255.0 + 0.5);
}
float toneOf(int look, int k) { return texelFetch(u_lookTex, ivec2(11 + k / 4, look), 0)[k - (k / 4) * 4]; }
float toneForward(int look, float e) {
  float x = clamp(e, 0.0, 1.0) * 16.0;
  int k = min(int(floor(x)), 15);
  float a = toneOf(look, k), b = toneOf(look, k + 1);
  return a + (b - a) * (x - float(k));
}
float toneInverse(int look, float d) {
  float a = toneOf(look, 0);
  if (d <= a) return 0.0;
  for (int k = 0; k < 16; k++) {
    float b = toneOf(look, k + 1);
    if (d <= b) { float span = b - a; return (float(k) + (span > 0.0 ? (d - a) / span : 0.0)) / 16.0; }
    a = b;
  }
  return 1.0;
}
float s2l(float c) { return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4); }
float l2s(float c) { return c <= 0.0031308 ? c * 12.92 : 1.055 * pow(c, 1.0 / 2.4) - 0.055; }
vec3 scatterAt(int look, float q) {
  float knots[9] = float[9](0.0, 1.0 / 64.0, 1.0 / 16.0, 1.0 / 8.0, 0.25, 0.5, 1.0, 1.5, 2.0);
  q = clamp(q, 0.0, 2.0);
  int k = 0;
  for (int i = 0; i < 7; i++) if (q > knots[k + 1]) k++;
  float t = clamp((q - knots[k]) / (knots[k + 1] - knots[k]), 0.0, 1.0);
  return mix(texelFetch(u_lookTex, ivec2(2 + k, look), 0).rgb, texelFetch(u_lookTex, ivec2(3 + k, look), 0).rgb, t);
}
vec3 skyOf(vec3 dir) {
  vec3 light = texelFetch(u_lookTex, ivec2(1, int(u_void + 0.5)), 0).xyz;
  float row = clamp(dir.z, -1.0, 1.0) * 8.0 + 8.0;
  float column = acos(clamp(dot(dir, light), -1.0, 1.0)) / 3.14159265 * 7.0;
  return texture(u_skyTex, vec2((column + 0.5) / ${SKY_COLUMNS}.0, (row + 0.5) / ${SKY_ROWS}.0)).rgb;
}

// The early exit (beyond in JS): from column c (offset from the camera's region), entered at s0, the ray reaches no box of the window.
bool beyond(ivec2 c, vec3 dir, float s0) {
  vec2 w = floor(u_camRegion + 0.5) + vec2(c) - floor(u_window + 0.5);
  float z = u_camLocal.z + dir.z * s0;
  return u_rect.x > u_rect.z || (w.x < u_rect.x && dir.x <= 0.0) || (w.x > u_rect.z && dir.x >= 0.0) ||
    (w.y < u_rect.y && dir.y <= 0.0) || (w.y > u_rect.w && dir.y >= 0.0) ||
    (z > u_zRange.y && dir.z >= 0.0) || (z < u_zRange.x && dir.z <= 0.0);
}
// The region texel of column c (offset from the camera's region), as regionAt.
vec4 columnAt(ivec2 c) {
  ivec2 reg = ivec2(floor(u_camRegion + 0.5)) + c - ivec2(floor(u_window + 0.5));
  if (reg.x < 0 || reg.y < 0 || reg.x > ${WINDOW - 1} || reg.y > ${WINDOW - 1}) return vec4(u_void, u_voidCol.y, u_voidCol.x, u_voidCol.z);
  return texelFetch(u_regionTex, reg, 0);
}
// One piece of the sightline: len metres inside one fog box, eye outward (AerialHaze.Along; Beer-Lambert, no cap).
void piece(int look, float len, vec3 eyeDir, vec3 dir, inout vec3 T, inout vec3 A) {
  vec3 ext = texelFetch(u_lookTex, ivec2(0, look), 0).xyz;
  vec3 l = texelFetch(u_lookTex, ivec2(1, look), 0).xyz;
  float q = 1.0 - dot(eyeDir, vec3(l.y, max(l.z, -0.1), l.x)) * max(0.0, dot(dir, l));
  vec3 tr = exp(-ext * len);
  A += scatterAt(look, q) * T * (1.0 - tr);
  T *= tr;
}
// The stretch [a, b] of the ray clipped to heights [lo, hi] (clipToSlab); empty when b <= a.
vec2 slab(vec3 dir, float a, float b, float lo, float hi) {
  if (dir.z == 0.0) return u_camLocal.z >= lo && u_camLocal.z <= hi ? vec2(a, b) : vec2(0.0);
  float t1 = (lo - u_camLocal.z) / dir.z, t2 = (hi - u_camLocal.z) / dir.z;
  return vec2(max(a, min(t1, t2)), min(b, max(t1, t2)));
}
// The ray's piece inside one look's box over a region (r: its texel), if any.
void boxPiece(int look, vec4 r, float a, float b, vec3 eyeDir, vec3 dir, inout vec3 T, inout vec3 A, inout int pieces) {
  vec2 inside = slab(dir, a, b, r.w, r.y + texelFetch(u_lookTex, ivec2(0, look), 0).w);
  if (inside.y <= inside.x) return;
  piece(look, inside.y - inside.x, eyeDir, dir, T, A);
  pieces++;
}

void main() {
  vec4 base = texture(colorTexture, v_textureCoordinates);
  vec2 ndc = v_textureCoordinates * 2.0 - 1.0;
  vec3 ray = vec3(ndc.x * u_tan.x, ndc.y * u_tan.y, -1.0);   // eye space, per unit of view depth
  vec3 eyeDir = normalize(ray);
  vec3 dg = u_eyeToGrid * ray;                              // grid axes, per unit of view depth
  float rayLen = length(dg);
  vec3 dir = dg / rayLen;
  float zs = viewDepth(v_textureCoordinates);
  bool drawn = zs < NODEPTH * 0.5;
  // Something drawn without depth (a colour other than the clear colour): only the page's translucent water
  // leaves colour without depth.
  vec3 off = abs(base.rgb - u_background);
  bool waterOnly = u_waterTiles > 0.5 && !drawn && max(off.r, max(off.g, off.b)) > 1.5 / 255.0;
  // The surface: what was drawn, or the sky (nothing drawn: the ray runs on through every box it crosses).
  float dist = drawn ? zs * rayLen : NODEPTH;
  // The column walk (a 2D DDA over the 256 m region columns, relative to the camera's region; walkColumns and pathPieces in JS).
  vec2 delta = vec2(dir.x != 0.0 ? 256.0 / abs(dir.x) : NODEPTH, dir.y != 0.0 ? 256.0 / abs(dir.y) : NODEPTH);
  vec2 first = vec2(dir.x > 0.0 ? (256.0 - u_camLocal.x) / dir.x : dir.x < 0.0 ? -u_camLocal.x / dir.x : NODEPTH,
    dir.y > 0.0 ? (256.0 - u_camLocal.y) / dir.y : dir.y < 0.0 ? -u_camLocal.y / dir.y : NODEPTH);
  ivec2 stepTo = ivec2(dir.x > 0.0 ? 1 : -1, dir.y > 0.0 ? 1 : -1);
  // 1. The water plane: the first region column whose plane the ray crosses inside that column, before the drawn surface.
  // Also where only the water was drawn.
  if ((drawn || waterOnly) && dir.z < 0.0) {
    ivec2 c = ivec2(0);
    vec2 next = first;
    float s0 = 0.0;
    for (int i = 0; i < MAX_COLUMNS; i++) {
      if (beyond(c, dir, s0)) break;
      float s1 = min(min(next.x, next.y), dist);
      vec4 r = columnAt(c);
      if (r.z > -1.5 || r.z < -2.5) { float sw = (r.y - u_camLocal.z) / dir.z; if (sw >= s0 && sw < s1) { dist = sw; drawn = true; base.a = 1.0; break; } }
      if (s1 >= dist) break;
      if (next.x < next.y) { c.x += stepTo.x; next.x += delta.x; } else { c.y += stepTo.y; next.y += delta.y; }
      s0 = s1;
    }
  }
  // 2. Beer-Lambert through every fog box the ray crosses before the surface, in order from the eye, no cap.
  vec3 T = vec3(1.0), A = vec3(0.0);
  int pieces = 0;
  {
    ivec2 c = ivec2(0);
    vec2 next = first;
    float s0 = 0.0;
    int budget = SPLIT_BUDGET;
    bool ended = false;
    for (int i = 0; i < MAX_COLUMNS; i++) {
      // Outside the boxes' columns and not heading back, above every box and not falling, or below every floor and not rising: done.
      if (beyond(c, dir, s0)) { ended = true; break; }
      float s1 = min(min(next.x, next.y), dist);
      vec4 r = columnAt(c);
      if (r.z > -1.5 || r.z < -2.5) {
        if (r.z < -0.5 || budget <= 0) boxPiece(int(r.x + 0.5), r, s0, s1, eyeDir, dir, T, A, pieces);
        else {
          vec2 span = slab(dir, s0, s1, r.w, r.y + 256.0);
          if (span.y > span.x) {
            float len = span.y - span.x;
            int n = max(1, min(min(int(ceil(len / 4.0)), SPLIT_PIECES), budget));
            budget -= n;
            for (int k = 0; k < SPLIT_PIECES; k++) {
              if (k >= n) break;
              float a = span.x + float(k) * len / float(n), b = span.x + float(k + 1) * len / float(n);
              boxPiece(lookAt(u_camLocal + dir * (0.5 * (a + b))), r, a, b, eyeDir, dir, T, A, pieces);
            }
          }
        }
      }
      s0 = s1;
      if (s1 >= dist) { ended = true; break; }
      if (next.x < next.y) { c.x += stepTo.x; next.x += delta.x; } else { c.y += stepTo.y; next.y += delta.y; }
    }
    // The walk is bounded: past it the ray runs on through the ocean's void, so the far ocean and the sky above it are hazed to the horizon.
    if (u_voidCol.x < -2.5 && !ended) boxPiece(int(u_void + 0.5), vec4(u_void, u_voidCol.y, -3.0, u_voidCol.z), s0, dist, eyeDir, dir, T, A, pieces);
  }
  if (u_mode > 1.5 && u_mode < 2.5) {   // red: 1 drawn, 0.5 sky through a box, 0 clear sky; green and blue: log2 of the drawn distance
    if (!drawn) { out_FragColor = vec4(pieces > 0 ? 0.5 : 0.0, 0.0, 0.0, 1.0); return; }
    float v = floor(clamp(log2(max(dist, 1.0)) / 32.0, 0.0, 1.0) * 65535.0);
    out_FragColor = vec4(1.0, floor(v / 256.0) / 255.0, mod(v, 256.0) / 255.0, 1.0);
    return;
  }
  vec3 shownBase = drawn ? base.rgb : skyOf(dir);
  if (u_mode > 0.5 && u_mode < 1.5) { out_FragColor = vec4(drawn ? base.rgb : shownBase, 1.0); return; }
  if (pieces == 0 && u_mode < 2.5) { out_FragColor = vec4(shownBase, drawn ? base.a : 1.0); return; }
  // 3. The surface's look (the void look for the sky); 4. the display step undone.
  int s = drawn ? lookAt(u_camLocal + dir * dist) : int(u_void + 0.5);
  vec3 linear = vec3(s2l(toneInverse(s, shownBase.r)), s2l(toneInverse(s, shownBase.g)), s2l(toneInverse(s, shownBase.b)));
  A = min(A, vec3(10.0));
  float hdr = texelFetch(u_lookTex, ivec2(1, s), 0).w;
  vec3 b = hdr == 0.0 ? clamp(A * 2.0, 0.0, 1.0) : max(A * 2.0, 0.0);
  b = vec3(s2l(b.r), s2l(b.g), s2l(b.b)) * (hdr == 0.0 ? 1.0 : hdr);
  if (u_mode > 2.5) { out_FragColor = vec4(T.r, l2s(clamp(b.g, 0.0, 1.0)), l2s(clamp(b.b, 0.0, 1.0)), 1.0); return; }
  vec3 hazed = clamp(linear * T.r + b, 0.0, 1.0);
  // 5. Displayed again through the surface's tone table.
  out_FragColor = vec4(toneForward(s, l2s(hazed.r)), toneForward(s, l2s(hazed.g)), toneForward(s, l2s(hazed.b)), drawn ? base.a : 1.0);
}`;

/**
 * Installs the pass on a CesiumJS scene and returns its controller: `load(file)` (a parsed JSON look file, or null to remove the pass),
 * `setEnabled(on)` (true, false, or a diagnostic for tests: 'sky' no haze (the drawn colour, or the sky where nothing was drawn), 'mask' red
 * 255 where something was drawn (log2 of its distance in green and blue), 128 where the sky is seen through a fog box, 0 for clear sky, 'haze' the
 * haze terms T.r, in-scatter green and blue), `state()`. `tileset()` gives the tileset whose model matrix maps the grid frame; `pivot()` the view's pivot in
 * grid metres (the region window follows it).
 */
const MODES = {sky: 1, mask: 2, haze: 3};

export function createAerial(Cesium, scene, {tileset, pivot, onBackground}) {
  const camera = scene.camera;
  const st = {
    mat: new Cesium.Matrix3(), camLocal: new Cesium.Cartesian3(), camRegion: new Cesium.Cartesian2(), tan: new Cesium.Cartesian2(),
    window: new Cesium.Cartesian2(), void: 0, zRange: new Cesium.Cartesian2(1, -1), rect: new Cesium.Cartesian4(1, 1, 0, 0), voidCol: new Cesium.Cartesian3(-2, 0, 0),
    background: new Cesium.Cartesian3(),
  };
  let parsed = null, stage = null, enabled = true, textures = null, windowOrigin = null, dropped = 0, name = null;
  const worldToGrid = new Cesium.Matrix4(), eyeToGrid = new Cesium.Matrix4(), t3 = new Cesium.Cartesian3();
  const sampler = filter => new Cesium.Sampler({minificationFilter: filter, magnificationFilter: filter,
    wrapS: Cesium.TextureWrap.CLAMP_TO_EDGE, wrapT: Cesium.TextureWrap.CLAMP_TO_EDGE});
  const texture = (width, height, data, datatype, filter = Cesium.TextureMinificationFilter.NEAREST) => new Cesium.Texture({
    context: scene.context, width, height, pixelFormat: Cesium.PixelFormat.RGBA, pixelDatatype: datatype, flipY: false,
    source: {width, height, arrayBufferView: data}, sampler: sampler(filter)});
  const destroy = () => { if (textures) for (const t of Object.values(textures)) t?.destroy(); textures = null; };

  function buildWindow(centre) {
    const origin = [centre[0] - WINDOW / 2, centre[1] - WINDOW / 2];
    const w = regionWindow(parsed, origin);
    textures.region?.destroy();
    textures.cell?.destroy();
    textures.region = texture(WINDOW, WINDOW, w.table, Cesium.PixelDatatype.FLOAT);
    textures.cell = texture(w.atlasSide, w.atlasSide, w.atlas, Cesium.PixelDatatype.UNSIGNED_BYTE);
    if (w.dropped && w.dropped !== dropped) console.warn(`3D aerial perspective: ${w.dropped} parcel-split regions near the view use one look each`);
    dropped = w.dropped;
    windowOrigin = origin;
    st.zRange = new Cesium.Cartesian2(w.zRange[0], w.zRange[1]);
    st.rect = new Cesium.Cartesian4(w.rect[0], w.rect[1], w.rect[2], w.rect[3]);
    st.voidCol = new Cesium.Cartesian3(...w.voidColumn);
    st.window = new Cesium.Cartesian2(origin[0], origin[1]);
    // The page's water reads the same window.
    for (const listener of listeners) listener({parsed, window: w, origin});
  }
  const listeners = [];

  function update() {
    if (!parsed || !stage) return;
    const set = tileset();
    if (!set) return;
    Cesium.Matrix4.inverseTransformation(set.modelMatrix, worldToGrid);
    Cesium.Matrix4.multiply(worldToGrid, camera.inverseViewMatrix, eyeToGrid);
    Cesium.Matrix4.getMatrix3(eyeToGrid, st.mat);
    Cesium.Matrix4.getTranslation(eyeToGrid, t3);
    const rx = Math.floor(t3.x / 256), ry = Math.floor(t3.y / 256);
    st.camRegion = new Cesium.Cartesian2(rx, ry);
    st.camLocal = new Cesium.Cartesian3(t3.x - rx * 256, t3.y - ry * 256, t3.z);
    const ty = Math.tan(camera.frustum.fovy / 2);
    st.tan = new Cesium.Cartesian2(ty * camera.frustum.aspectRatio, ty);
    // The window follows the pivot: rebuilt when its region leaves the window's middle half.
    const p = pivot() ?? {x: t3.x, y: t3.y};
    const centre = [Math.floor(p.x / 256), Math.floor(p.y / 256)];
    if (!windowOrigin || Math.abs(centre[0] - windowOrigin[0] - WINDOW / 2) > WINDOW / 4 ||
      Math.abs(centre[1] - windowOrigin[1] - WINDOW / 2) > WINDOW / 4) buildWindow(centre);
  }
  scene.preRender.addEventListener(update);

  function install() {
    if (stage || !parsed || !enabled) return;
    stage = new Cesium.PostProcessStage({name: 'anax-aerial', fragmentShader: FRAGMENT_SHADER, uniforms: {
      u_lookTex: () => textures.look, u_regionTex: () => textures.region, u_cellTex: () => textures.cell, u_skyTex: () => textures.sky,
      u_tan: () => st.tan, u_eyeToGrid: () => st.mat, u_camLocal: () => st.camLocal, u_camRegion: () => st.camRegion,
      u_window: () => st.window, u_void: () => st.void, u_zRange: () => st.zRange, u_rect: () => st.rect, u_voidCol: () => st.voidCol, u_mode: () => MODES[enabled] ?? 0, u_background: () => st.background, u_waterTiles: () => (parsed?.water ? 1 : 0)}});
    scene.postProcessStages.add(stage);
  }
  function uninstall() {
    if (stage) scene.postProcessStages.remove(stage);
    stage = null;
  }

  return {
    load(file, fileName = null, {ocean = null} = {}) {
      uninstall();
      destroy();
      parsed = file ? parseLookFile(file, {ocean}) : null;
      name = file ? fileName : null;
      windowOrigin = null;
      if (parsed) {
        const looks = lookTable(parsed);
        textures = {
          look: texture(looks.width, looks.height, looks.data, Cesium.PixelDatatype.FLOAT),
          sky: texture(SKY_COLUMNS, SKY_ROWS, skyTable(parsed), Cesium.PixelDatatype.UNSIGNED_BYTE, Cesium.TextureMinificationFilter.LINEAR),
        };
        st.void = parsed.void;
        const horizon = horizonColour(parsed);
        st.background = new Cesium.Cartesian3(horizon[0] / 255, horizon[1] / 255, horizon[2] / 255);
        // The region window and cell atlas exist before the pass is installed: a frame drawn before the next preRender update (or while the
        // tileset is being rebuilt after a new index, when update() returns early) would otherwise bind undefined textures and stop rendering.
        const p = pivot();
        buildWindow(p ? [Math.floor(p.x / 256), Math.floor(p.y / 256)] : [0, 0]);
        install();
      }
      onBackground(parsed ? horizonColour(parsed) : null);
      scene.requestRender();
    },
    setEnabled(on) {
      enabled = on in MODES ? on : Boolean(on);
      if (on) install(); else uninstall();
      onBackground(parsed && on ? horizonColour(parsed) : null);
      scene.requestRender();
    },
    state: () => ({file: name, on: Boolean(stage), mode: typeof enabled === 'string' ? enabled : null, looks: parsed?.looks.length ?? 0, regions: parsed?.regions.size ?? 0, dropped, ocean: parsed?.ocean ?? null}),
    // The page's water shares the decoded file, the camera frame and the region window.
    parsed: () => parsed,
    frame: () => st,
    onWindow(listener) { listeners.push(listener); if (parsed && windowOrigin) listener({parsed, window: regionWindow(parsed, windowOrigin), origin: windowOrigin}); },
    /** The water height (grid metres) of the listed region under a grid point, or null. */
    waterAt(x, y) { return parsed?.regions.get(`${Math.floor(x / 256)},${Math.floor(y / 256)}`)?.water ?? null; },
  };
}
