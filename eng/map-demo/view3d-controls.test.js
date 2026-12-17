import assert from 'node:assert/strict';
import test from 'node:test';
import {PITCH_MAX, PITCH_MIN} from './view3d-logic.js';
import {DOUBLE_CLICK_ZOOM, GROUND_CLEARANCE, KEY_RAMP_SECONDS, anchorAtDepth, basis, cameraPosition, constrainView, depthOf, dragKind, grabPan,
  easeOut, easedSpeed, groundPoint, keyAction, lerpView, northUp, rampSpeed, slideForward, maximumRange, normalizeHeading, pixelRay, rayPlane, tiltBy, toggleTilt, turnBy, twoFingers, wheelExponent,
  zoomAbout} from './view3d-controls.js';

const shape = {width: 1000, height: 800, fovy: Math.PI / 3};
const near = (actual, expected, tolerance = 1e-6) => assert.ok(Math.abs(actual - expected) <= tolerance, `${actual} vs ${expected}`);
const nearAll = (actual, expected, tolerance = 1e-6) => expected.forEach((value, i) => near(actual[i], value, tolerance));
const view = {x: 1000, y: 2000, z: 20, heading: 0.7, pitch: -0.8, range: 500};

test('the camera basis is orthonormal, level, and agrees with heading and pitch', () => {
  const {forward, right, up} = basis(view);
  near(Math.hypot(...forward), 1); near(Math.hypot(...right), 1); near(Math.hypot(...up), 1);
  near(forward[0] * right[0] + forward[1] * right[1] + forward[2] * right[2], 0);
  assert.equal(right[2], 0, 'the camera never rolls');
  assert.ok(up[2] > 0);
  nearAll(basis({heading: 0, pitch: 0}).forward, [0, 1, 0]);                // north
  nearAll(basis({heading: Math.PI / 2, pitch: 0}).forward, [1, 0, 0]);      // east
  nearAll(basis({heading: 0, pitch: -Math.PI / 2}).forward, [0, 0, -1]);    // straight down
  nearAll(cameraPosition({x: 0, y: 0, z: 0, heading: 0, pitch: -Math.PI / 2, range: 10}), [0, 0, 10]);
});

test('the centre pixel looks at the pivot and the pixel rays fan out by the field of view', () => {
  const centre = pixelRay(view, shape, 500, 400);
  nearAll(centre.direction, basis(view).forward);
  nearAll(centre.origin, cameraPosition(view));
  // The top edge is half the vertical field of view above the centre.
  const top = pixelRay(view, shape, 500, 0).direction, forward = basis(view).forward;
  near(Math.acos(top[0] * forward[0] + top[1] * forward[1] + top[2] * forward[2]), Math.PI / 6);
  // The right edge is half the horizontal field of view to the right of the centre.
  const edge = pixelRay(view, shape, 1000, 400).direction;
  near(Math.atan(Math.tan(Math.PI / 6) * 1000 / 800), Math.acos(edge[0] * forward[0] + edge[1] * forward[1] + edge[2] * forward[2]), 1e-9);
});

test('a ray meets the ground plane below it, and misses it when level, rising or already below the plane', () => {
  nearAll(rayPlane({origin: [0, 0, 10], direction: [0, 0.6, -0.8]}, 0), [0, 7.5, 0]);
  assert.equal(rayPlane({origin: [0, 0, 10], direction: [0, 1, 0]}, 0), null);
  assert.equal(rayPlane({origin: [0, 0, 10], direction: [0, 0.6, 0.8]}, 0), null);
  assert.equal(rayPlane({origin: [0, 0, 10], direction: [0, 0.9995, -0.01]}, 0), null, 'almost along the ground counts as a miss');
  assert.equal(rayPlane({origin: [0, 0, -1], direction: [0, 0.6, -0.8]}, 0), null);
  // The pivot is on the plane through itself, at the middle of the screen.
  nearAll(groundPoint(view, shape, 500, 400), [view.x, view.y, view.z], 1e-6);
  assert.deepEqual(groundPoint(view, shape, 500, 400, [1, 2, 3]), [1, 2, 3]);
});

test('a grab-pan keeps the grabbed ground point under the cursor, for any heading, pitch and drag', () => {
  for (const heading of [0, 0.7, 2.5, 5]) for (const pitch of [-1.5, -0.8, -0.3]) {
    const start = {...view, heading, pitch};
    const grab = groundPoint(start, shape, 640, 500);
    for (const [px, py] of [[700, 520], [400, 450], [640, 700]]) {
      const moved = grabPan(start, shape, grab, px, py);
      const under = groundPoint(moved, shape, px, py);
      nearAll(under, grab, 1e-6);
      near(moved.z, start.z, 0);
      assert.equal(moved.range, start.range);
    }
  }
  // A drag to a point above the horizon cannot hold the ground, and changes nothing.
  const low = {...view, pitch: -0.1};
  assert.equal(grabPan(low, shape, groundPoint(low, shape, 500, 700), 500, 0), low);
  // Grabbing terrain above the pivot plane also holds exactly, on the plane through the grab.
  const raised = [1200, 2300, 60];
  nearAll(rayPlane(pixelRay(grabPan(view, shape, raised, 300, 300), shape, 300, 300), 60), raised, 1e-6);
});

test('zooming about a ground point keeps it under the same pixel, and obeys the distance limits', () => {
  const target = groundPoint(view, shape, 300, 600);
  for (const factor of [0.5, 0.9, 1.3]) {
    const zoomed = zoomAbout(view, target, factor);
    near(zoomed.range, view.range * factor);
    nearAll(groundPoint(zoomed, shape, 300, 600), target, 1e-6);
    assert.equal(zoomed.heading, view.heading);
    assert.equal(zoomed.pitch, view.pitch);
  }
  assert.equal(zoomAbout(view, target, 1e-9, {rangeMin: 8, rangeMax: 1000}).range, 8);
  assert.equal(zoomAbout(view, target, 1e9, {rangeMin: 8, rangeMax: 1000}).range, 1000);
  // At the limit the target still stays put.
  nearAll(groundPoint(zoomAbout(view, target, 1e-9, {rangeMin: 8}), shape, 300, 600), target, 1e-6);
  near(zoomAbout(view, target, DOUBLE_CLICK_ZOOM).range, 250);
});

test('turning wraps, tilting stops at straight down and just above the horizon, and constraining enforces both', () => {
  near(turnBy({heading: 0.1}, -0.3).heading, 2 * Math.PI - 0.2);
  near(normalizeHeading(7 * Math.PI), Math.PI);
  assert.equal(tiltBy({pitch: -0.5}, 10).pitch, PITCH_MAX);
  assert.equal(tiltBy({pitch: -0.5}, -10).pitch, PITCH_MIN);
  assert.ok(PITCH_MAX < 0 && PITCH_MAX > -0.2, 'the highest tilt stays below the horizon and close to it');
  assert.ok(PITCH_MIN > -Math.PI / 2 && PITCH_MIN < -1.5, 'straight down, not quite, so the heading stays defined');
  const constrained = constrainView({...view, pitch: 1, heading: -1, range: 1e9}, {rangeMin: 8, rangeMax: 5000});
  assert.equal(constrained.pitch, PITCH_MAX);
  assert.equal(constrained.range, 5000);
  near(constrained.heading, 2 * Math.PI - 1);
  assert.equal(constrainView({...view, range: 1}).range, 8);
  assert.equal(constrainView({...view, pitch: -Math.PI / 2}, {clampPitch: false}).pitch, -Math.PI / 2, 'a camera the page was told to take may look straight down');
});

test('a camera below the ground is lifted above it by moving the pivot, and one above it is left alone', () => {
  const low = {x: 0, y: 0, z: 5, heading: 0, pitch: -0.2, range: 100};
  assert.ok(cameraPosition(low)[2] < 30);
  const lifted = constrainView(low, {floor: 40});
  near(cameraPosition(lifted)[2], 40 + GROUND_CLEARANCE);
  near(lifted.z - low.z, 40 + GROUND_CLEARANCE - cameraPosition(low)[2]);
  assert.equal(lifted.range, low.range);
  assert.equal(lifted.pitch, low.pitch);
  assert.equal(constrainView(low, {floor: 0}).z, low.z);
  assert.equal(constrainView(low, {floor: null}).z, low.z);
  assert.equal(constrainView(low, {}).z, low.z);
});

test('re-anchoring moves the pivot along the view direction without moving the camera', () => {
  const hit = groundPoint(view, shape, 500, 400);
  const deeper = anchorAtDepth(view, depthOf(view, hit) + 100);
  nearAll(cameraPosition(deeper), cameraPosition(view), 1e-6);
  near(deeper.range, view.range + 100);
  assert.equal(anchorAtDepth(view, -5), view);
  assert.equal(anchorAtDepth(view, NaN), view);
  near(depthOf(view, [view.x, view.y, view.z]), view.range);
});

test('the farthest zoom-out follows the framing view, with a floor and a ceiling', () => {
  assert.equal(maximumRange(1000), 30000);
  assert.equal(maximumRange(50000), 150000);
  assert.equal(maximumRange(5e6), 2e6);
});

test('wheel zoom is proportional for a mouse, stronger and smaller-stepped for a trackpad pinch, and bounded', () => {
  const notch = wheelExponent({deltaY: 100});
  assert.ok(notch > 0 && wheelExponent({deltaY: -100}) === -notch);
  near(wheelExponent({deltaY: 3, deltaMode: 1}), wheelExponent({deltaY: 99}), 1e-12);
  assert.equal(wheelExponent({deltaY: 1e6}), wheelExponent({deltaY: 300}));
  assert.ok(wheelExponent({deltaY: 5, ctrlKey: true}) > wheelExponent({deltaY: 5}) * 5, 'a pinch moves more per pixel of delta');
  assert.equal(wheelExponent({deltaY: 1e6, ctrlKey: true}), wheelExponent({deltaY: 60, ctrlKey: true}));
});

test('keys: held arrows turn and slide, Shift+Up and Shift+Down pitch, plus and minus zoom, other chords are left to the browser', () => {
  for (const shiftKey of [false, true]) {
    assert.deepEqual(keyAction({key: 'ArrowLeft', shiftKey}), {type: 'hold', axis: 'turn', direction: -1}, 'Left turns anticlockwise, Shift or not');
    assert.deepEqual(keyAction({key: 'ArrowRight', shiftKey}), {type: 'hold', axis: 'turn', direction: 1});
  }
  assert.deepEqual(keyAction({key: 'ArrowUp'}), {type: 'hold', axis: 'slide', direction: 1});
  assert.deepEqual(keyAction({key: 'ArrowDown'}), {type: 'hold', axis: 'slide', direction: -1});
  assert.deepEqual(keyAction({key: 'ArrowUp', shiftKey: true}), {type: 'hold', axis: 'tilt', direction: -1}, 'Shift+Up pitches the camera down');
  assert.deepEqual(keyAction({key: 'ArrowDown', shiftKey: true}), {type: 'hold', axis: 'tilt', direction: 1});
  assert.ok(keyAction({key: '+'}).factor < 1 && keyAction({key: '='}).factor < 1);
  assert.ok(keyAction({key: '-'}).factor > 1 && keyAction({key: '_'}).factor > 1);
  assert.equal(keyAction({key: '+', shiftKey: true}).type, 'zoom', 'plus is Shift+= on most keyboards');
  assert.deepEqual(keyAction({key: 'Home'}), {type: 'home'});
  for (const modifier of ['ctrlKey', 'metaKey', 'altKey']) assert.equal(keyAction({key: 'ArrowLeft', [modifier]: true}), null, modifier);
  assert.equal(keyAction({key: 'a'}), null);
  assert.equal(keyAction({key: 'Tab'}), null);
});

test('held motion ramps its speed up and down over the ramp time with an eased profile, and slides along the heading', () => {
  near(rampSpeed(0, 1, KEY_RAMP_SECONDS / 2), 0.5);
  assert.equal(rampSpeed(0.9, 1, KEY_RAMP_SECONDS), 1, 'never past the target');
  assert.equal(rampSpeed(0.2, 0, KEY_RAMP_SECONDS), 0, 'stops exactly');
  near(rampSpeed(0.5, -1, KEY_RAMP_SECONDS / 4), 0.25);
  assert.equal(easedSpeed(0), 0); assert.equal(easedSpeed(1), 1); assert.equal(easedSpeed(-1), -1); near(easedSpeed(0.5), 0.5);
  assert.ok(easedSpeed(0.1) < 0.05, 'a gentle start');
  const slid = slideForward({...view, heading: Math.PI / 2}, 10);
  near(slid.x, view.x + 10); near(slid.y, view.y); assert.equal(slid.z, view.z); assert.equal(slid.pitch, view.pitch);
  near(slideForward({...view, heading: 0}, -10).y, view.y - 10, 1e-9);
});

test('two fingers: the scale, the clockwise twist (without a jump at the half turn) and the midpoint move', () => {
  const before = [{x: 100, y: 100}, {x: 300, y: 100}];
  const spread = twoFingers(before, [{x: 50, y: 100}, {x: 350, y: 100}]);
  near(spread.scale, 1.5); near(spread.twist, 0); near(spread.dx, 0); near(spread.dy, 0);
  const turned = twoFingers(before, [{x: 100, y: 100}, {x: 200, y: 200}]); // the second finger moves clockwise on screen
  assert.ok(turned.twist > 0);
  const across = twoFingers([{x: 0, y: 0}, {x: -10, y: 0.01}], [{x: 0, y: 0}, {x: -10, y: -0.01}]);
  assert.ok(Math.abs(across.twist) < 0.01, 'the angle wraps instead of jumping by a full turn');
  const lifted = twoFingers(before, before.map(p => ({x: p.x + 5, y: p.y - 30})));
  near(lifted.dy, -30); near(lifted.dx, 5); near(lifted.scale, 1); near(lifted.twist, 0);
  assert.equal(twoFingers([{x: 1, y: 1}, {x: 1, y: 1}], before).scale, 1, 'coincident fingers have no scale');
});

test('the compass, tilt toggle and animation helpers', () => {
  const tilted = {...view, heading: 2};
  assert.equal(toggleTilt({...view, pitch: PITCH_MIN}).pitch, -Math.PI / 4);
  assert.equal(toggleTilt({...view, pitch: -0.3}).pitch, -Math.PI / 2, 'any tilt goes to exactly straight down, as the first view is');
  assert.equal(toggleTilt({...view, pitch: -Math.PI / 2}).pitch, -Math.PI / 4);
  const halfway = lerpView(tilted, {...tilted, heading: 0, pitch: PITCH_MIN, range: 2000}, 0.5);
  near(halfway.heading, 1);
  near(halfway.range, Math.sqrt(500 * 2000), 1e-6);
  // The heading takes the short way round: from 350 to 10 degrees passes north.
  near(lerpView({...view, heading: 6.1}, {...view, heading: 0.2}, 0.5).heading, normalizeHeading((6.1 + 0.2 + 2 * Math.PI) / 2));
  assert.deepEqual(lerpView(view, {...view, x: 5}, 0), {...view, heading: normalizeHeading(view.heading)});
  // The end of an animation is the end view exactly, whatever the start: the compass gives heading 0 and the tilt button exactly straight down (the
  // short turn's arithmetic alone left about one start heading in ten a rounding error off north).
  for (let i = 0; i < 2000; i++) {
    const start = {...view, heading: i * 0.0031415, pitch: -0.2 - (i % 13) * 0.1, range: 100 + i};
    const north = lerpView(start, northUp(start), easeOut(1));
    assert.deepEqual([north.heading, north.pitch, north.range], [0, start.pitch, start.range]);
    assert.equal(lerpView(start, toggleTilt(start), easeOut(1)).pitch, toggleTilt(start).pitch);
  }
});

test('a mouse press pans, except the right or middle button or Ctrl or Cmd, which rotate; touch and pen always pan', () => {
  assert.equal(dragKind({button: 0}), 'pan');
  assert.equal(dragKind({button: 2}), 'rotate');
  assert.equal(dragKind({button: 1}), 'rotate');
  assert.equal(dragKind({button: 0, ctrlKey: true}), 'rotate');
  assert.equal(dragKind({button: 0, metaKey: true}), 'rotate');
  assert.equal(dragKind({button: 0, shiftKey: true}), 'pan');
  assert.equal(dragKind({pointerType: 'touch', button: 0, ctrlKey: true}), 'pan');
  assert.equal(dragKind({pointerType: 'pen', button: 2}), 'pan');
});

test('projectToScreen is the inverse of pixelRay, and puts the pivot in the middle of the canvas', async () => {
  const {projectToScreen} = await import('./view3d-controls.js');
  for (const v of [view, {...view, pitch: -Math.PI / 2, heading: 0}, {...view, heading: 4, pitch: -0.2, range: 30}]) {
    const middle = projectToScreen(v, shape, [v.x, v.y, v.z]);
    nearAll([middle.x, middle.y], [500, 400], 1e-6);
    near(middle.depth, v.range, 1e-6);
    for (const [px, py] of [[10, 20], [900, 700], [333, 111]]) {
      const ray = pixelRay(v, shape, px, py);
      const point = ray.direction.map((d, i) => ray.origin[i] + d * 250);
      const at = projectToScreen(v, shape, point);
      nearAll([at.x, at.y], [px, py], 1e-6);
      near(at.distance, 250, 1e-6);
    }
  }
  const behind = cameraPosition(view).map((c, i) => c - basis(view).forward[i] * 5);
  assert.equal(projectToScreen(view, shape, behind), null, 'a point behind the camera is not on the screen');
});
