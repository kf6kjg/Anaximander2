// How the 3D page draws a terrain skirt (ADR 0075): the arithmetic of the skirt material, with no engine and no DOM so Node can test it.
// The tile ships, per skirt vertex, the drape coordinate of the edge point it hangs from and its depth in metres below that column's edge top
// (`_ANAXSKIRT`, 0 at the top). The page reads the drape's colour at the edge from a coarse mip, darkens it with the depth (the owner's rule of
// ADR 0074, unchanged) and adds faint strata from the grid position alone. Nothing here comes from the region or an environment: the edge colour,
// the depth and the position are all the function has. view3d-skirt-glsl.js is this file in GLSL, line for line; the golden vectors of
// view3d-skirt.test.js pin both.

/** The gradient: brightness falls linearly from 1 at the top to DEEPEST_SHARE of the edge colour at DARKEN_DEPTH metres and holds (ADR 0074). */
export const DARKEN_DEPTH = 20, DEEPEST_SHARE = 0.35;
/**
 * The edge colour comes from the drape's mip chain: the mip level the screen would pick (floored at 0) plus MIP_BIAS levels, so a texel is a
 * few metres of the edge (2^4.5 texels of 0.25 m is about 5.7 m), and never coarser than MIP_CAP, so a skirt seen from far away does not take
 * the colour of land far inland.
 */
export const MIP_BIAS = 4.5, MIP_CAP = 6;
/** The wave field repeats every PERIOD metres in x and y (a divisor of the region's 256 m is not needed: the whole function is periodic, so a reduced coordinate is exact). */
export const PERIOD = 1024;
const TAU = 2 * Math.PI;
/**
 * The strata. Layers of thickness LAYERS[k].thickness metres (a "band" is one layer: a lightness picked by a hash of its index, with soft edges),
 * their boundaries warped by the height noise and by two wave fields in x and y so they undulate; the lightness added by each is at most `amplitude`
 * either way. The grain is smooth noise at a finer scale. Total range: plus or minus the sum of the amplitudes (0.119).
 */
export const LAYERS = [
  {thickness: 3.1, amplitude: 0.045, salt: 1, field: 0},   // thick beds on the first wave field
  {thickness: 0.95, amplitude: 0.032, salt: 2, field: 1},  // between the two fields
  {thickness: 0.33, amplitude: 0.02, salt: 3, field: 2},   // thin beds on the second
];
export const GRAIN = [
  {scale: 17, offset: 0, amplitude: 0.012, salt: 4, field: 2},
  {scale: 41, offset: 7.31, amplitude: 0.01, salt: 5, field: 1},
];
export const BAND_EDGE = 0.25;   // the share of a band's thickness over which it blends into the next
export const WARP_SHARE = 0.4;   // how far (in bands) the height noise bends a boundary, and over how many bands it varies
export const WARP_SPAN = 2.7;
export const STRATA_AMPLITUDE = LAYERS.reduce((sum, layer) => sum + layer.amplitude, 0) + GRAIN.reduce((sum, grain) => sum + grain.amplitude, 0);

const clamp = (v, lo, hi) => Math.min(Math.max(v, lo), hi);
const smooth = t => t * t * (3 - 2 * t);

/** The brightness share a skirt keeps `depth` metres under its top: 1 at the top, DEEPEST_SHARE from DARKEN_DEPTH down. */
export const shade = depth => 1 - (1 - DEEPEST_SHARE) * clamp(depth, 0, DARKEN_DEPTH) / DARKEN_DEPTH;

/** The mip level the page reads the edge colour at, from the level the screen's own footprint would pick (any real number). */
export const mipLevel = natural => Math.min(Math.max(natural, 0) + MIP_BIAS, MIP_CAP);

/** A coordinate reduced into [0, PERIOD): the strata are periodic, so this does not change them, and a 32-bit float keeps its precision. */
export const reduce = value => value - PERIOD * Math.floor(value / PERIOD);

/** A hash of a whole number and a salt into [0, 1), in integer arithmetic so every platform agrees (the GLSL does the same on uints). */
export function hash(i, salt) {
  let h = Math.imul(i, 0x27d4eb2d) ^ Math.imul(salt, 0x165667b1);
  h ^= h >>> 15; h = Math.imul(h, 0x85ebca6b);
  h ^= h >>> 13; h = Math.imul(h, 0xc2b2ae35);
  h ^= h >>> 16;
  return (h >>> 8) / 16777216;
}

/** Smooth value noise on a line, in [-1, 1]: the hashes of the two whole numbers around `t`, blended by smoothstep. */
export function noise(t, salt) {
  const i = Math.floor(t), f = t - i;
  return 2 * (hash(i, salt) + (hash(i + 1, salt) - hash(i, salt)) * smooth(f)) - 1;
}

/** One layer's lightness in [-1, 1] at `t` layers up: a hash of the layer's number, blending into the next layer over BAND_EDGE of the layer. */
export function band(t, salt) {
  const i = Math.floor(t), f = t - i;
  const s = smooth(clamp((f - (1 - BAND_EDGE)) / BAND_EDGE, 0, 1));
  return 2 * (hash(i, salt) + (hash(i + 1, salt) - hash(i, salt)) * s) - 1;
}

/** The two wave fields (metres of height) at grid (x, y): sums of plane waves whose wave numbers are whole numbers over PERIOD. */
export function waves(x, y) {
  const w = (a, b, phase) => Math.sin((a * x + b * y) * (TAU / PERIOD) + phase);
  return [
    0.9 * w(8, 3, 1.3) + 0.45 * w(24, -17, 4.1) + 0.2 * w(40, 29, 0.7),
    0.7 * w(5, -7, 2.2) + 0.35 * w(19, 23, 5.5) + 0.15 * w(53, -31, 3.3),
  ];
}

/** The layer position of height `h` for a layer of `thickness`: h / thickness, bent by slow noise so the thickness varies. */
const layerPosition = (h, thickness, salt) => h / thickness + WARP_SHARE * noise(h / (thickness * WARP_SPAN), salt + 16);

/**
 * The strata's lightness multiplier at the grid point (x, y, z), metres, 1 plus or minus at most STRATA_AMPLITUDE. A function of the position
 * alone: continuous across tile and region seams, the same on every machine, and nothing about the region goes in.
 */
export function strata(x, y, z) {
  const [w1, w2] = waves(reduce(x), reduce(y));
  const fields = [w1, 0.5 * (w1 + w2), w2];
  let light = 0;
  for (const {thickness, amplitude, salt, field} of LAYERS) light += amplitude * band(layerPosition(z + fields[field], thickness, salt), salt);
  for (const {scale, offset, amplitude, salt, field} of GRAIN) light += amplitude * noise((z + fields[field]) * scale + offset, salt);
  return 1 + light;
}

/**
 * The colour of a skirt pixel: the edge colour (display values, 0 to 1, read from the drape's mip) darkened by the depth and, when `withStrata`,
 * by the strata at the pixel's grid position. Display values in, display values out, drawn raw as the page draws everything.
 */
export function skirtColour(edge, depth, x, y, z, withStrata = true) {
  const k = shade(depth) * (withStrata ? strata(x, y, z) : 1);
  return edge.map(c => clamp(c * k, 0, 1));
}
