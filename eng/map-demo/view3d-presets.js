// Recorded camera presets for the 3D page. Pure data and arithmetic, no
// Cesium and no DOM, so Node can test it and eng/fidelity can read it. view3d-presets-page.js is the page's only hook into it.
//
// A preset is a camera as the reference viewer (Firestorm) reports it: the eye in a region's local metres (x east, y north, z up),
// a heading in degrees clockwise from north, a pitch in degrees below the horizon (90 = straight down) and the vertical field of
// view in degrees (the viewer's default is 60). The same numbers frame the same view in Firestorm and in this page, so a shot from
// each can be compared. `target` is the point the camera looks at (what a scripted viewer camera takes as its focus); `water`
// marks the open water patch the water metrics sample (eng/fidelity). The eye numbers are rounded to 0.1 m.
//
// Region and height values are those of the development grid's output; presets for another grid are new entries.

const RAD = Math.PI / 180;
export const DEFAULT_FOV = 60;
export const REGION_SIZE = 256;
export const NAME_PATTERN = /^[a-z0-9][a-z0-9-]{0,63}$/;
const round = value => Math.round(value * 10) / 10;

// An eye that looks at `target` (region-local) from `distance` metres away along the given heading and pitch.
function lookAt(target, distance, heading, pitchDown) {
  const flat = Math.cos(pitchDown * RAD) * distance;
  return [round(target[0] - Math.sin(heading * RAD) * flat), round(target[1] - Math.cos(heading * RAD) * flat),
    round(target[2] + Math.sin(pitchDown * RAD) * distance)];
}

// The eye is always in its own region's local metres: a far eye moves to the region under it, and the target goes with it.
function preset(name, description, region, target, distance, heading, pitchDown, extra = {}) {
  const eye = lookAt(target, distance, heading, pitchDown);
  const shift = [Math.floor(eye[0] / REGION_SIZE), Math.floor(eye[1] / REGION_SIZE)];
  const move = (point, axis) => round(point[axis] - shift[axis] * REGION_SIZE);
  return Object.freeze({name, description, region: [region[0] + shift[0], region[1] + shift[1]], eye: [move(eye, 0), move(eye, 1), eye[2]],
    heading, pitchDown, fov: DEFAULT_FOV, target: [move(target, 0), move(target, 1), target[2]], ...extra});
}

// Region 1010,1000 is a flat test region: water at 40 m over a bed at 32 m (8 m deep) for y 144 to 176 and at 36 m (4 m deep) for y 128 to
// 144, with nothing standing in the strip. The 2D tile's water colour is already at its deep value from about 3 m. `water` is the patch the
// water metrics sample: the plane at `height`, a circle of `radius` m at `centre` (region-local x, y).
const WATER = {height: 40, centre: [128, 160], radius: 14};
const water = pitchDown => preset(`water-p${pitchDown}`, `Open water in region 1010,1000 from the west, pitch ${pitchDown}`, [1010, 1000],
  [128, 160, 40], 100, 90, pitchDown, {water: WATER});

export const PRESETS = Object.freeze([
  // Straight down, high enough to see a whole region (the viewer's draw distance must reach it).
  preset('land-down-1040-1010', 'Plain land, region 1040,1010, straight down at 300 m', [1040, 1010], [128, 128, 24], 276, 0, 90),
  preset('land-down-1000-1000', 'Land with a pond and a few prims, region 1000,1000, straight down at 300 m', [1000, 1000], [128, 128, 25], 275, 0, 90),
  preset('water-down-1010-1000', 'Open water in region 1010,1000, straight down at 140 m', [1010, 1000], [128, 160, 40], 100, 0, 90, {water: WATER}),
  // Oblique over water, the fresnel curve: pitch 10, 30 and 60 degrees below the horizon, 100 m from the patch.
  water(10), water(30), water(60),
  // Oblique over land, 120 m from the region centre, looking north.
  ...[10, 30, 60].map(pitchDown => preset(`land-p${pitchDown}`, `Plain land, region 1040,1010, looking north, pitch ${pitchDown}`,
    [1040, 1010], [128, 128, 24], 120, 0, pitchDown)),
  // ADR 0064: the development grid's two fog regions, straight down and looking north at pitch 30 and 10, for the page's aerial
  // perspective with the pass on and off (`?aerial=off`).
  ...[[1021, 1000], [1030, 1010]].flatMap(([rx, ry]) => [
    preset(`fog-down-${rx}-${ry}`, `Fog region ${rx},${ry}, straight down at 300 m`, [rx, ry], [128, 128, 22], 278, 0, 90),
    ...[30, 10].map(pitchDown => preset(`fog-p${pitchDown}-${rx}-${ry}`, `Fog region ${rx},${ry}, looking north, pitch ${pitchDown}`,
      [rx, ry], [128, 128, 22], 120, 0, pitchDown)),
  ]),
  // Overviews like the owner's, where the void beside the regions must show only the sky and region edges must hold.
  preset('far-p20-1021-1000', 'Overview of the fog regions from about 1.7 km, looking north, pitch 20', [1021, 1000], [128, 128, 22], 1700, 0, 20),
  preset('far-p30-1022-1004', 'Overview of the grid from about 5 km, looking north, pitch 30', [1022, 1004], [128, 128, 22], 5000, 0, 30),
  preset('far-down-1022-1004', 'The grid straight down from 5 km', [1022, 1004], [128, 128, 22], 5000, 0, 90),
  // The fog-box approach (owner 2026-12-15): the fog region reads as a white cuboid from afar and its shapes appear as the camera closes in.
  preset('approach-1000-1021-1000', 'The fog region from 1000 m, looking north, pitch 20', [1021, 1000], [128, 128, 22], 1000, 0, 20),
  preset('approach-500-1021-1000', 'The fog region from 500 m, looking north, pitch 20', [1021, 1000], [128, 128, 22], 500, 0, 20),
  preset('approach-250-1021-1000', 'The fog region from 250 m, looking north, pitch 20', [1021, 1000], [128, 128, 22], 250, 0, 20),
  preset('approach-100-1021-1000', 'The fog region from 100 m, looking north, pitch 20', [1021, 1000], [128, 128, 22], 100, 0, 20),
]);

export const presetNames = () => PRESETS.map(entry => entry.name);
export const findPreset = name => PRESETS.find(entry => entry.name === name) ?? null;

const finite = value => typeof value === 'number' && Number.isFinite(value);

// `?camera=regionX,regionY,localX,localY,z,heading,pitchDown[,fov]` is a camera that is not in the table, in the same units.
// Anything malformed is refused rather than guessed.
export function parseCameraParam(text) {
  if (typeof text !== 'string' || text.length > 200 || !/^[-+0-9.eE,]+$/.test(text)) return null;
  const parts = text.split(',').map(part => (part === '' ? NaN : Number(part)));
  if (parts.length !== 7 && parts.length !== 8) return null;
  const [rx, ry, lx, ly, z, heading, pitchDown, fov = DEFAULT_FOV] = parts;
  if (![rx, ry, lx, ly, z, heading, pitchDown, fov].every(finite)) return null;
  if (!Number.isInteger(rx) || !Number.isInteger(ry) || rx < 0 || ry < 0 || rx > 16777215 || ry > 16777215) return null;
  if (Math.abs(lx) > 10000 || Math.abs(ly) > 10000 || z < -1000 || z > 100000) return null;
  if (pitchDown < 0 || pitchDown > 90 || fov < 10 || fov > 120) return null;
  return Object.freeze({name: 'custom', description: 'Camera from the URL', region: [rx, ry], eye: [lx, ly, z],
    heading: ((heading % 360) + 360) % 360, pitchDown, fov, target: null});
}

// The camera a page URL asks for: {preset} for a known name or a valid camera, {error} for a bad one, {} for none.
export function presetFromSearch(search) {
  const params = new URLSearchParams(search);
  const name = params.get('preset'), camera = params.get('camera');
  if (name !== null) {
    const found = NAME_PATTERN.test(name) ? findPreset(name) : null;
    return found ? {preset: found} : {error: `Unknown camera preset. Known presets: ${presetNames().join(', ')}.`};
  }
  if (camera !== null) {
    const parsed = parseCameraParam(camera);
    return parsed ? {preset: parsed} : {error: 'The camera parameter is not regionX,regionY,localX,localY,z,heading,pitchDown[,fov].'};
  }
  return {};
}

// The eye in grid metres (the frame of ADR 0058: region (0,0)'s south-west corner is the origin).
export const eyeGrid = ({region, eye}) => ({x: region[0] * REGION_SIZE + eye[0], y: region[1] * REGION_SIZE + eye[1], z: eye[2]});

// The unit direction the camera looks along, in grid axes (x east, y north, z up).
export function lookDirection({heading, pitchDown}) {
  const h = heading * RAD, p = pitchDown * RAD;
  return [Math.sin(h) * Math.cos(p), Math.cos(h) * Math.cos(p), -Math.sin(p)];
}

// The page's orbit state (view3d-logic.js) for a camera: the pivot sits `range` metres along the look direction from the eye, so
// the camera is exactly at the eye and further dragging orbits about a point in front of it.
export function viewForPreset(spec) {
  const eye = eyeGrid(spec), d = lookDirection(spec);
  const range = Math.max(8, spec.target ? Math.hypot(spec.target[0] - spec.eye[0], spec.target[1] - spec.eye[1], spec.target[2] - spec.eye[2]) : 100);
  return {x: eye.x + d[0] * range, y: eye.y + d[1] * range, z: eye.z + d[2] * range,
    heading: spec.heading * RAD, pitch: -spec.pitchDown * RAD, range};
}

// The eye an orbit view puts the camera at (the inverse of viewForPreset), in grid metres.
export function eyeOfView({x, y, z, heading, pitch, range}) {
  return {x: x - Math.sin(heading) * Math.cos(pitch) * range, y: y - Math.cos(heading) * Math.cos(pitch) * range, z: z - Math.sin(pitch) * range};
}

// CesiumJS's `fov` is the horizontal angle when the canvas is wider than tall, and the vertical angle otherwise; the viewer's field of
// view is the vertical one. This is the `fov` that gives the wanted vertical angle at an aspect ratio (width / height).
export function frustumFov(fovyRadians, aspect) {
  return aspect <= 1 ? fovyRadians : 2 * Math.atan(Math.tan(fovyRadians / 2) * aspect);
}

// What the capture guide and the fidelity scripts need of each preset, as plain data (eng/fidelity/presets.json).
export function exportPresets() {
  return PRESETS.map(entry => ({...entry, eyeGrid: eyeGrid(entry)}));
}
