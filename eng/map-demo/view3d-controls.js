// Pure gesture arithmetic for the 3D page's map controls (ADR 0059, "Controls"). No Cesium and no DOM, so Node can test it.
// A view is the orbit state of view3d-logic.js: a pivot in grid metres (x east, y north, z up), a heading (clockwise from north),
// a pitch (negative looks down) and the distance from the pivot. The camera never rolls. Screen points are CSS pixels from the
// canvas's top-left corner; `shape` is {width, height, fovy}, the canvas and the vertical field of view.
import {PITCH_MAX, PITCH_MIN, RANGE_MAX, RANGE_MIN, DEFAULT_PITCH, STRAIGHT_DOWN} from './view3d-logic.js';

const TAU = 2 * Math.PI;
const clamp = (value, low, high) => Math.min(high, Math.max(low, value));
const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
const cross = (a, b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];

export const GROUND_CLEARANCE = 3;      // metres the camera keeps above the ground it has sampled
export const MIN_RAY_SLOPE = 0.02;      // a ray flatter than this (about 1 degree) is taken to miss the ground, not to hit it far away
// Held arrow keys move smoothly, as Google Maps': Left and Right turn, Up and Down slide forward and back over the ground, and Shift+Up and
// Shift+Down pitch the camera down and up. Each speeds up and
// slows down over KEY_RAMP_SECONDS with an eased (smoothstep) profile, so a tap gives a small, gentle move.
export const KEY_TURN_RATE = Math.PI / 3; // radians per second at full speed
export const KEY_SLIDE_RATE = 0.8;        // view distances per second at full speed
export const KEY_TILT_RATE = Math.PI / 4; // radians per second at full speed
export const KEY_RAMP_SECONDS = 0.35;
export const KEY_ZOOM = Math.SQRT1_2;   // + and - change the distance by this factor (half a zoom level)
export const DOUBLE_CLICK_ZOOM = 0.5;   // a double click halves the distance to the point (one zoom level)
export const MOUSE_ZOOM_PER_PIXEL = 0.0015;
export const PINCH_ZOOM_PER_PIXEL = 0.012; // trackpad pinch arrives as small ctrl+wheel deltas
export const TILT_PER_PIXEL = 0.005;    // radians of two-finger tilt per pixel
export const TOUCH_TILT_DEAD_PIXELS = 12;  // two fingers must move this far together before the view tilts
export const TOUCH_TWIST_DEAD_RADIANS = 0.14; // and twist this far before it rotates, so a pinch does not wobble the view

export const normalizeHeading = heading => ((heading % TAU) + TAU) % TAU;

/** The camera's axes in the grid frame: forward, right (always horizontal) and up. */
export function basis({heading, pitch}) {
  const [sh, ch, sp, cp] = [Math.sin(heading), Math.cos(heading), Math.sin(pitch), Math.cos(pitch)];
  const forward = [sh * cp, ch * cp, sp], right = [ch, -sh, 0];
  return {forward, right, up: cross(right, forward)};
}

export function cameraPosition(view) {
  const {forward} = basis(view);
  return [view.x - view.range * forward[0], view.y - view.range * forward[1], view.z - view.range * forward[2]];
}

/** The unit ray from the camera through a screen point. */
export function pixelRay(view, shape, px, py) {
  const {forward, right, up} = basis(view);
  const half = Math.tan(shape.fovy / 2);
  const nx = (2 * px / shape.width - 1) * half * shape.width / shape.height, ny = (1 - 2 * py / shape.height) * half;
  const direction = [0, 1, 2].map(i => forward[i] + right[i] * nx + up[i] * ny);
  const length = Math.hypot(...direction);
  return {origin: cameraPosition(view), direction: direction.map(v => v / length)};
}

/**
 * Where a grid point appears on the screen (CSS pixels from the canvas's top-left corner): the inverse of `pixelRay`. `depth` is its distance along the
 * view axis and `distance` its distance from the camera. Null for a point at or behind the camera's plane (`depth` under `near`).
 */
export function projectToScreen(view, shape, point, near = 0.01) {
  const {forward, right, up} = basis(view), eye = cameraPosition(view);
  const d = [point[0] - eye[0], point[1] - eye[1], point[2] - eye[2]];
  const depth = dot(d, forward);
  if (!(depth > near)) return null;
  const half = Math.tan(shape.fovy / 2);
  const nx = dot(d, right) / depth / (half * shape.width / shape.height), ny = dot(d, up) / depth / half;
  return {x: (nx + 1) * shape.width / 2, y: (1 - ny) * shape.height / 2, depth, distance: Math.hypot(...d)};
}

/** Where a ray meets the horizontal plane at height `z`, or null if it points away from it or runs almost along it. */
export function rayPlane({origin, direction}, z) {
  if (direction[2] > -MIN_RAY_SLOPE || origin[2] <= z) return null;
  const t = (z - origin[2]) / direction[2];
  return [origin[0] + direction[0] * t, origin[1] + direction[1] * t, z];
}

/** The ground point under a screen point: the picked point if there is one, else the plane through the pivot. */
export function groundPoint(view, shape, px, py, picked = null) {
  return picked ?? rayPlane(pixelRay(view, shape, px, py), view.z);
}

/** Left-drag: slide the view so `grab`, the ground point picked when the drag began, is under the cursor again. Exact for a plane. */
export function grabPan(view, shape, grab, px, py) {
  const hit = rayPlane(pixelRay(view, shape, px, py), grab[2]);
  return hit ? {...view, x: view.x + grab[0] - hit[0], y: view.y + grab[1] - hit[1]} : view;
}

/**
 * Zoom about a ground point: the camera moves along its line to `target` and keeps its heading and pitch, so the target stays under the
 * same pixel. `factor` below 1 zooms in. The distance is held between `limits.rangeMin` and `limits.rangeMax`.
 */
export function zoomAbout(view, target, factor, limits = {}) {
  const range = clamp(view.range * factor, limits.rangeMin ?? RANGE_MIN, limits.rangeMax ?? RANGE_MAX);
  const scale = range / view.range;
  const camera = cameraPosition(view), {forward} = basis(view);
  const moved = [0, 1, 2].map(i => target[i] + scale * (camera[i] - target[i]));
  return {...view, range, x: moved[0] + range * forward[0], y: moved[1] + range * forward[1], z: moved[2] + range * forward[2]};
}

export const turnBy = (view, radians) => ({...view, heading: normalizeHeading(view.heading + radians)});
export const tiltBy = (view, radians) => ({...view, pitch: clamp(view.pitch + radians, PITCH_MIN, PITCH_MAX)});

/** How far along the view direction a point is from the camera: the depth of a picked point. */
export function depthOf(view, point) {
  const camera = cameraPosition(view);
  return dot([point[0] - camera[0], point[1] - camera[1], point[2] - camera[2]], basis(view).forward);
}

/** The same camera with its pivot moved to `depth` metres along the view direction (a picked depth at the screen centre). */
export function anchorAtDepth(view, depth) {
  if (!(depth >= RANGE_MIN / 4) || !Number.isFinite(depth)) return view;
  const camera = cameraPosition(view), {forward} = basis(view);
  return {...view, range: depth, x: camera[0] + depth * forward[0], y: camera[1] + depth * forward[1], z: camera[2] + depth * forward[2]};
}

/**
 * The limits every view obeys (`clampPitch: false` is for a camera the page was told to take, as in `anax3d.setView`, whose callers may ask for
 * exactly straight down): pitch between straight down and just above the horizon, the distance within `rangeMin` and `rangeMax`,
 * and the camera above the ground (`floor`, the grid height of the ground under the camera, if known). Too low a camera is lifted by
 * moving the pivot up with it, so it follows the ground over a hill instead of stopping.
 */
export function constrainView(view, {rangeMin = RANGE_MIN, rangeMax = RANGE_MAX, floor = null, clampPitch = true} = {}) {
  const next = {...view, heading: normalizeHeading(view.heading), pitch: clampPitch ? clamp(view.pitch, PITCH_MIN, PITCH_MAX) : view.pitch,
    range: clamp(view.range, rangeMin, rangeMax)};
  if (Number.isFinite(floor)) {
    const deficit = floor + GROUND_CLEARANCE - cameraPosition(next)[2];
    if (deficit > 0) next.z += deficit;
  }
  return next;
}

/** The farthest zoom-out for a tileset whose framing view is `fittedRange` away: three times that, and at least 30 km. */
export function maximumRange(fittedRange) { return clamp(Math.max(3 * fittedRange, 30000), RANGE_MIN, RANGE_MAX); }

/** The exponent of a wheel event's zoom (the distance is multiplied by e^exponent). Ctrl+wheel is a trackpad pinch. */
export function wheelExponent({deltaY, deltaMode = 0, ctrlKey = false}) {
  const pixels = deltaMode === 1 ? deltaY * 33 : deltaMode === 2 ? deltaY * 800 : deltaY;
  return ctrlKey ? clamp(pixels, -60, 60) * PINCH_ZOOM_PER_PIXEL : clamp(pixels, -300, 300) * MOUSE_ZOOM_PER_PIXEL;
}

/** What a key does when the map has focus, or null. Arrows pan, Shift+arrows turn and tilt, + and - zoom, Home returns to the first view. */
export function keyAction({key, shiftKey = false, altKey = false, ctrlKey = false, metaKey = false}) {
  if (altKey || ctrlKey || metaKey) return null;
  // Held motions, as in Google Maps (owner, 2026-12-15; Ctrl, Alt and Cmd leave the arrows to the browser). Left and Right turn with or
  // without Shift: Left turns the camera anticlockwise seen from above (the heading falls), as a drag to the left does. Up slides forward and
  // Down back; with Shift, Up pitches the camera down (toward straight down) and Down pitches it up (toward the horizon).
  const holds = {ArrowLeft: ['turn', -1], ArrowRight: ['turn', 1], ArrowUp: shiftKey ? ['tilt', -1] : ['slide', 1],
    ArrowDown: shiftKey ? ['tilt', 1] : ['slide', -1]};
  if (holds[key]) return {type: 'hold', axis: holds[key][0], direction: holds[key][1]};
  if (key === '+' || key === '=') return {type: 'zoom', factor: KEY_ZOOM};
  if (key === '-' || key === '_') return {type: 'zoom', factor: 1 / KEY_ZOOM};
  if (key === 'Home') return {type: 'home'};
  return null;
}

/** A held motion's speed (-1 to 1) after `seconds`, moved toward `target` at a steady rate that reaches full speed in KEY_RAMP_SECONDS. */
export function rampSpeed(speed, target, seconds) {
  const step = seconds / KEY_RAMP_SECONDS;
  return speed < target ? Math.min(target, speed + step) : Math.max(target, speed - step);
}

/** The eased share of full speed for a ramped speed: smoothstep, so the motion starts and stops without a jolt. */
export const easedSpeed = speed => Math.sign(speed) * (Math.abs(speed) ** 2) * (3 - 2 * Math.abs(speed));

/** The view slid `metres` along the ground in the heading's direction (negative slides back); the pitch, distance and height stay. */
export const slideForward = (view, metres) => ({...view, x: view.x + Math.sin(view.heading) * metres, y: view.y + Math.cos(view.heading) * metres});

/** The change between two readings of two touch points: the scale of their distance, their twist (positive is clockwise on screen) and the midpoint. */
export function twoFingers(before, after) {
  const span = ([a, b]) => Math.hypot(b.x - a.x, b.y - a.y), angle = ([a, b]) => Math.atan2(b.y - a.y, b.x - a.x);
  const mid = ([a, b]) => ({x: (a.x + b.x) / 2, y: (a.y + b.y) / 2});
  let twist = angle(after) - angle(before);
  twist = twist - TAU * Math.round(twist / TAU);
  const [from, to] = [mid(before), mid(after)];
  return {scale: span(before) > 0 ? span(after) / span(before) : 1, twist, midpoint: to, dx: to.x - from.x, dy: to.y - from.y};
}

/** A view part of the way between two, turning the short way round for the heading and halving distances geometrically. At t = 1 it is the end
 * view exactly: the short turn's arithmetic can leave the heading a rounding error off (about one start heading in ten), and the compass, the tilt
 * button and the browser suite expect exactly north and exactly straight down (the compass check once failed at random). */
export function lerpView(from, to, t) {
  if (t >= 1) return {x: to.x, y: to.y, z: to.z, heading: normalizeHeading(to.heading), pitch: to.pitch, range: to.range};
  const mix = (a, b) => a + (b - a) * t;
  const turn = ((to.heading - from.heading + Math.PI) % TAU + TAU) % TAU - Math.PI;
  return {x: mix(from.x, to.x), y: mix(from.y, to.y), z: mix(from.z, to.z), heading: normalizeHeading(from.heading + turn * t),
    pitch: mix(from.pitch, to.pitch), range: from.range * (to.range / from.range) ** t};
}

export const easeOut = t => 1 - (1 - t) ** 3;
export const northUp = view => ({...view, heading: 0});
/** The tilt button: straight down becomes the default tilt, any tilt becomes exactly straight down, as the first view is. */
export const toggleTilt = view => ({...view, pitch: view.pitch <= PITCH_MIN + 0.05 ? DEFAULT_PITCH : STRAIGHT_DOWN});

/** What a pointer press starts: right or middle button, or Ctrl or Cmd with the left, rotates and tilts; anything else pans. */
export function dragKind({pointerType = 'mouse', button = 0, ctrlKey = false, metaKey = false}) {
  if (pointerType !== 'mouse') return 'pan';
  return button === 1 || button === 2 || ctrlKey || metaKey ? 'rotate' : 'pan';
}
