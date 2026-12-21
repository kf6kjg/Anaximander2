import assert from 'node:assert/strict';
import test from 'node:test';
import {readViewFragment, viewFragment} from './destination.js';
import {fittedView} from './classic-view.js';
import {boxExtent, defaultFit, defaultView, fromFragmentView, loadSummary, occupiedRegions, orbit, regionExtent, pan, rangeForZoom, region, reloadSeconds, toFragmentView, zoomForRange,
  zoomRange, nearFar, viewDepth, depthTolerance, DEPTH_TOLERANCE_GLSL, fragmentKey, hasPose, toHashView, poseRecord, restorePose, POSE_SCHEMA, PITCH_MAX, PITCH_MIN, STRAIGHT_DOWN, RELOAD_MAX_SECONDS, RELOAD_SECONDS} from './view3d-logic.js';

const camera = {heightPx: 800, fovy: Math.PI / 3};
const canvas = {width: 1150, height: 800, heightPx: 800, fovy: Math.PI / 3};
const near = (actual, expected, tolerance = 1e-9) => assert.ok(Math.abs(actual - expected) <= tolerance, `${actual} vs ${expected}`);

test('zoom and range are inverse and 2D zoom is 2^zoom CSS pixels per metre', () => {
  for (const zoom of [-8, -2.5, 0, 1.25, 4]) near(zoomForRange(rangeForZoom(zoom, camera), camera), zoom);
  // Zoom 0 shows 800 m from top to bottom: the visible height at the pivot is 2 * range * tan(fov / 2).
  near(2 * rangeForZoom(0, camera) * Math.tan(camera.fovy / 2), 800, 1e-6);
  assert.equal(zoomForRange(1e-3, camera), 5);
  assert.equal(zoomForRange(1e9, camera), -10);
});

test('a 3D view survives the fragment round trip with the destination, and the farthest view stays valid', () => {
  const target = {x: 3, y: 4, localX: 5, localY: 6, z: 7};
  const view = {x: 256128.5, y: 256300, z: 25, heading: 1, pitch: -1, range: 900};
  const read = readViewFragment(viewFragment(toFragmentView(view, camera), target));
  assert.deepEqual(read.target, target);
  near(read.view.x, 256128.5, 1e-3);
  near(read.view.y, 256300, 1e-3);
  const back = fromFragmentView(read.view, camera);
  assert.ok(Math.abs(back.range - 900) / 900 < 1e-4);
  assert.equal(back.pitch, -Math.PI / 2, 'a view from a 2D viewer looks straight down');
  assert.equal(back.heading, 0, 'and north up');
  assert.ok(readViewFragment(viewFragment(toFragmentView({...view, range: 2e6}, camera), null)));
});

test('the 3D page\'s address follows its camera: the pose survives the fragment round trip, and the links to the 2D viewers carry none', () => {
  const target = {x: 1, y: 0, localX: 128, localY: 128, z: 128};
  const view = {x: 258625.27123, y: 256058.30519, z: 21.4372, heading: 4.1234567, pitch: -0.6543219, range: 187.25};
  const fragment = viewFragment(toHashView(view, canvas), target);
  assert.match(fragment, /^#x=258625\.2712&y=256058\.3052&zoom=-?\d+\.\d{6}&z=21\.44&heading=236\.257&pitch=-37\.490&destination=1%2C0%2C128%2C128%2C128$/);
  const read = readViewFragment(fragment);
  assert.ok(hasPose(read.view));
  assert.deepEqual(read.target, target);
  const back = fromFragmentView(read.view, canvas);
  near(back.x, view.x, 1e-4);
  near(back.y, view.y, 1e-4);
  near(back.z, view.z, 0.005);
  near(back.heading, view.heading, 1e-5);
  near(back.pitch, view.pitch, 1e-5);
  assert.ok(Math.abs(back.range / view.range - 1) < 1e-5);
  // The same view written again is the same address (the page replaces its history entry only when the fragment changes).
  assert.equal(viewFragment(toHashView(back, canvas), target), fragment);
  // The stored pose's links (ADR 0073 amended) compare the 2D part alone, and the links to the 2D viewers carry no pose.
  assert.equal(fragmentKey(read.view), fragmentKey(toFragmentView(view, canvas)));
  assert.ok(!/heading|pitch|&z=/.test(viewFragment(toFragmentView(view, canvas), target)));
  assert.equal(hasPose(readViewFragment(viewFragment(toFragmentView(view, canvas), target)).view), false, 'a 2D link starts straight down');
  // A pose is all three keys in range, or none: the 2D part still stands.
  for (const bad of ['&z=5&heading=10', '&z=5&heading=10&pitch=12', '&z=NaN&heading=10&pitch=-30', '&z=5e7&heading=10&pitch=-30', '&z=5&heading=x&pitch=-30']) {
    const r = readViewFragment(`#x=1000&y=2000&zoom=0${bad}`);
    assert.deepEqual([r.view.x, hasPose(r.view)], [1000, false], bad);
  }
  // The heading wraps; a pitch past the tilt limit is kept within it.
  const wrapped = readViewFragment('#x=1000&y=2000&zoom=0&z=5&heading=-90&pitch=-0.5').view;
  near(wrapped.heading, 1.5 * Math.PI);
  assert.equal(fromFragmentView(wrapped, canvas).pitch, PITCH_MAX);
  assert.equal(fromFragmentView(readViewFragment('#x=1000&y=2000&zoom=0&z=5&heading=0&pitch=-90').view, canvas).pitch, STRAIGHT_DOWN);
});

test('orbit turns the heading with a rightward drag and keeps the pitch within its limits', () => {
  const turned = orbit({heading: 0.1, pitch: -0.5}, 20, 10, 0.01);
  near(turned.heading, 0.3);
  near(orbit({heading: 0.1, pitch: -0.5}, -20, 0, 0.01).heading, 2 * Math.PI - 0.1);
  near(turned.pitch, -0.6);
  assert.equal(orbit({heading: 0, pitch: -1}, 0, -1e6).pitch, PITCH_MAX);
  assert.equal(orbit({heading: 0, pitch: -1}, 0, 1e6).pitch, PITCH_MIN);
});

test('pan moves the pivot opposite the drag along the heading, and stretches vertical drags at a low pitch', () => {
  const top = {x: 0, y: 0, z: 25, heading: 0, pitch: -Math.PI / 2, range: 400};
  const step = 2 * 400 * Math.tan(camera.fovy / 2) / 800;
  const east = pan(top, 10, 0, camera);
  near(east.x, -10 * step);
  near(east.y, 0, 1e-9);
  const north = pan(top, 0, 10, camera);
  near(north.y, 10 * step, 1e-6);
  const turned = pan({...top, heading: Math.PI / 2}, 0, 10, camera); // looking east: a downward drag moves the pivot east
  near(turned.x, 10 * step, 1e-6);
  const low = pan({...top, pitch: -Math.PI / 6}, 0, 10, camera);
  near(low.y, 10 * step * 2, 1e-6);
});

test('wheel zoom is proportional and bounded', () => {
  assert.ok(zoomRange(100, 100) > 100 && zoomRange(100, -100) < 100);
  near(zoomRange(zoomRange(100, 80), -80), 100, 1e-9);
  assert.equal(zoomRange(10, -1e6), 8);
  assert.equal(zoomRange(1e6, 1e6), 2e6);
});

test('the first view frames the region tiles, not the mostly empty ancestors', () => {
  const index = {root: {children: [{content: {uri: '8-896-896-0123456789abcdef.glb'}, children: [
    {content: {uri: '1-1000-1000-0123456789abcdef.glb'}}, {content: {uri: '1-1001-1000-0123456789abcdef.glb'}},
    {content: {uri: '1-1000-1000-nothex.glb'}}, {},
    // A node with structures (ADR 0060): terrain first, the structure content second, which is not a region tile name.
    {contents: [{uri: '1-1001-1001-0123456789abcdef.glb'}, {uri: '1-1001-1001-structure-0123456789abcdef.glb'}]},
    {contents: [{uri: '1-1002-1001-structure-0123456789abcdef.glb'}]}]}]}};
  assert.deepEqual(occupiedRegions(index), [{x: 1000, y: 1000}, {x: 1001, y: 1000}, {x: 1001, y: 1001}]);
  assert.deepEqual(occupiedRegions({}), []);
  const extent = regionExtent(occupiedRegions(index));
  assert.deepEqual(extent, {west: 1000 * 256, east: 1002 * 256, south: 1000 * 256, north: 1002 * 256});
  const view = defaultView(extent, canvas);
  assert.deepEqual([view.x, view.y], [1001 * 256, 1001 * 256]);
  assert.ok(view.range * 2 * Math.tan(canvas.fovy / 2) >= 512, 'the whole extent is in view');
});


test('the first view is the 2D viewers\' first view: the same centre and zoom, straight down and north up', () => {
  for (const extent of [{west: 256000, south: 256000, east: 256512, north: 256256}, {west: 0, south: 0, east: 256, north: 256},
      {west: 100000, south: 90000, east: 130000, north: 99000}, {west: 0, south: 0, east: 1e7, north: 1e7}]) {
    for (const [width, height] of [[1150, 800], [900, 900], [390, 700]]) {
      const ours = defaultFit(extent, {width, height}), theirs = fittedView(extent, width, height, 0);
      near(ours.x, theirs.x); near(ours.y, theirs.y);
      near(ours.zoom, Math.max(-10, theirs.zoom), 1e-9);
    }
  }
  const view = defaultView({west: 256000, south: 256000, east: 256512, north: 256256}, canvas);
  assert.equal(view.pitch, STRAIGHT_DOWN);
  assert.equal(view.heading, 0);
  assert.ok(defaultFit({west: 0, south: 0, east: 16, north: 16}, canvas).zoom <= 0, 'a tiny grid is not magnified beyond one pixel per metre, as in 2D');
  assert.deepEqual(boxExtent([256500, 256200, 40, 600, 0, 0, 0, 300, 0, 0, 0, 40]), {west: 255900, east: 257100, south: 255900, north: 256500});
  assert.deepEqual(boxExtent([128, 128, 25, 1, 0, 0, 0, 1, 0, 0, 0, 25]), {west: 0, east: 256, south: 0, north: 256});
});

test('a 2D zoom puts the ground at the same metres per pixel in 3D, and the way back finds the same zoom, for any canvas and tilt', () => {
  for (const shape of [{heightPx: 800, fovy: Math.PI / 3}, {heightPx: 500, fovy: 0.76}, {heightPx: 1400, fovy: Math.PI / 3}]) {
    for (const zoom of [-8, -3.25, -0.25, 0, 2.5, 4]) {
      const view = fromFragmentView({x: 1, y: 2, zoom}, shape);
      // Straight down, the eye height over the ground is the range, and the ground's scale at the centre follows from the field of view.
      const metresPerPixel = 2 * view.range * Math.tan(shape.fovy / 2) / shape.heightPx;
      near(1 / metresPerPixel, 2 ** zoom, 2 ** zoom * 1e-9);
      const back = toFragmentView(view, shape);
      near(back.zoom, zoom, 1e-9);
      assert.equal(back.x, 1); assert.equal(back.y, 2);
      // Tilted, the distance to the ground at the centre of the screen stands for the eye height.
      near(toFragmentView({...view, pitch: -0.6, heading: 2}, shape).zoom, zoom, 1e-9);
    }
  }
  // A canvas of another height needs another distance for the same zoom: the scale is per CSS pixel.
  assert.ok(Math.abs(rangeForZoom(0, {heightPx: 1600, fovy: 1}) / rangeForZoom(0, {heightPx: 800, fovy: 1}) - 2) < 1e-9);
});

test('the load indicator counts what is finished against what has been asked for', () => {
  assert.deepEqual(loadSummary({pending: 0, processing: 0, done: 12}), {busy: false, percent: 100, text: 'All tiles loaded'});
  assert.deepEqual(loadSummary({pending: 3, processing: 1, done: 4}), {busy: true, percent: 50, text: 'Loading 3D tiles: 4 done, 3 requested, 1 decoding'});
  assert.equal(loadSummary({pending: 2, processing: 0, done: 0}).percent, 0);
  assert.equal(loadSummary({pending: 0, processing: 6, done: 0}).text, 'Loading 3D tiles: 0 done, 6 decoding');
  // Never a full bar while something is open, and a closer view that asks for more lowers it again.
  assert.equal(loadSummary({pending: 1, processing: 0, done: 5000}).percent, 99);
  assert.ok(loadSummary({pending: 21, processing: 0, done: 9}).percent < loadSummary({pending: 1, processing: 0, done: 9}).percent);
  assert.equal(loadSummary({pending: -1, processing: 0, done: 1}).busy, false);
});

test('region coordinates and the reload interval', () => {
  assert.deepEqual(region({x: 256128, y: 256300}), {x: 1000, y: 1001, localX: 128, localY: 44});
  assert.equal(reloadSeconds(''), RELOAD_SECONDS);
  assert.equal(reloadSeconds('?reload=2'), 2);
  assert.equal(reloadSeconds('?reload=0'), RELOAD_SECONDS);
  assert.equal(reloadSeconds('?reload=junk'), RELOAD_SECONDS);
  assert.equal(reloadSeconds('?reload=99999'), RELOAD_MAX_SECONDS);
  assert.ok(RELOAD_MAX_SECONDS * 6 <= 3600, 'at most a sixth of the smallest retention (1 hour)');
});

test('the clip planes follow the distance and the depth value decodes back to it in both depth modes', () => {
  assert.deepEqual(nearFar(8), [0.3, 150000]);
  assert.deepEqual(nearFar(20000), [40, 800000]);
  assert.deepEqual(nearFar(1e6), [100, 4e7]);
  for (const range of [8, 275, 5000, 60000]) {
    const [n, f] = nearFar(range);
    for (const z of [n * 1.01, range, f * 0.9]) {
      const standard = (f + n) / (f - n) / 2 + 0.5 - f * n / (f - n) / z; // the depth-buffer value of a point z in front: 0.5 + 0.5 ndc
      const reversed = f * n / (f - n) / z - n / (f - n);
      near(viewDepth(standard, n, f) / z, 1, 1e-9);
      near(viewDepth(reversed, n, f, true) / z, 1, 1e-9);
    }
  }
  near(viewDepth(0, 1, 100), 1);
  near(viewDepth(1, 1, 100), 100);
  near(viewDepth(1, 1, 100, true), 1);
  near(viewDepth(0, 1, 100, true), 100);
});

test('a stored camera pose comes back on a reload and a 2D round trip that did not move, and only then', () => {
  const view = {x: 256256.5, y: 256128.25, z: 31, heading: 1.2, pitch: -0.6, range: 420};
  const fragment = {x: 256256.5, y: 256128.25, zoom: -0.25};
  const record = poseRecord(fragmentKey(fragment), view, canvas);
  assert.equal(record.schema, POSE_SCHEMA);
  // Reload, or a history step: the page is entered with the fragment it was entered with the first time.
  for (const navigation of ['reload', 'back_forward']) assert.deepEqual(restorePose(JSON.stringify(record), fragment, {navigation}), view);
  // The same URL typed or pasted into the tab is a plain navigation: fresh.
  assert.equal(restorePose(record, fragment), null);
  assert.equal(restorePose(record, fragment, {navigation: 'navigate'}), null);
  // A round trip through a 2D viewer that did not move: the fragment is the one this pose's own links carry.
  const own = readViewFragment(viewFragment(toFragmentView(view, canvas))).view;
  assert.deepEqual(restorePose(record, own), view);
  // Entered without a fragment, and reloaded without one; a link without a fragment is fresh.
  const bare = poseRecord('', view, canvas);
  assert.deepEqual(restorePose(bare, null, {navigation: 'reload'}), view);
  assert.equal(restorePose(bare, null), null);
  // A different fragment (a pasted link, or a 2D viewer moved) is a fresh visit even on a reload.
  for (const navigation of ['reload', 'navigate']) {
    assert.equal(restorePose(record, {...fragment, x: fragment.x + 1}, {navigation}), null);
    assert.equal(restorePose(record, {...fragment, zoom: -0.2}, {navigation}), null);
    assert.equal(restorePose(record, null, {navigation}), null);
    assert.equal(restorePose(bare, fragment, {navigation}), null);
  }
  // Nothing stored: fresh.
  assert.equal(restorePose(null, fragment, {navigation: 'reload'}), null);
  assert.equal(restorePose(undefined, fragment, {navigation: 'reload'}), null);
});

test('a preset or custom camera wins over a stored pose', () => {
  const view = {x: 10, y: 20, z: 5, heading: 0, pitch: -0.5, range: 100};
  const record = poseRecord('', view, canvas);
  assert.deepEqual(restorePose(record, null, {navigation: 'reload'}), view);
  assert.equal(restorePose(record, null, {navigation: 'reload', preset: true}), null);
});

test('malformed, old-schema and out-of-range stored poses are ignored or clamped', () => {
  const view = {x: 10, y: 20, z: 5, heading: 0, pitch: -0.5, range: 100};
  const good = poseRecord('', view, canvas);
  for (const bad of ['', 'not json', '[]', '{}', 'null', '7', JSON.stringify({...good, schema: 0}), JSON.stringify({...good, schema: 2}),
    {...good, arrival: 5}, {...good, link: undefined}, {...good, pose: null}, {...good, pose: {...good.pose, x: 'a'}},
    {...good, pose: {...good.pose, y: NaN}}, {...good, pose: {...good.pose, heading: Infinity}}, {...good, pose: {...good.pose, range: 0}},
    {...good, pose: {...good.pose, range: -5}}, {...good, pose: {...good.pose, x: 1e12}}, {...good, pose: {...good.pose, z: 1e9}}, {...good, pose: {x: 1}}]) {
    assert.equal(restorePose(bad, null, {navigation: 'reload'}), null, JSON.stringify(bad));
  }
  // Values that are plausible but outside the page's limits are brought inside them.
  const wild = restorePose({...good, pose: {...good.pose, pitch: 0.5, range: 1e9, heading: -Math.PI / 2}}, null, {navigation: 'reload', limits: {rangeMin: 8, rangeMax: 5000}});
  assert.equal(wild.pitch, PITCH_MAX);
  assert.equal(wild.range, 5000);
  near(wild.heading, 1.5 * Math.PI);
  assert.equal(restorePose({...good, pose: {...good.pose, pitch: -3, range: 1}}, null, {navigation: 'reload'}).pitch, STRAIGHT_DOWN);
  assert.equal(restorePose({...good, pose: {...good.pose, range: 1}}, null, {navigation: 'reload'}).range, 8);
});

test('the water\'s depth tolerance survives the 24-bit buffer\'s quantisation far out', () => {
  assert.equal(depthTolerance(10, 0.3, 150000, true), 0.02);
  assert.equal(depthTolerance(1000, 0.3, 150000, true), 0.2);
  // A pivot 500 m away (near 1 m) and water 30 km out: one 24-bit step there is about 54 m; the push is at least two.
  const z = 30000, step = z * z * (150000 - 1) / (150000 * 1 * 2 ** 24);
  assert.ok(step > 50 && depthTolerance(z, 1, 150000, false) >= 2 * step - 1e-9);
  assert.equal(depthTolerance(10, 0.3, 150000, false), Math.max(0.02, 2 * 100 * (150000 - 0.3) / (150000 * 0.3 * 2 ** 24)));
  assert.ok(DEPTH_TOLERANCE_GLSL.includes('16777216.0') && DEPTH_TOLERANCE_GLSL.includes('max(0.02, 2.0e-4 * z)'));
});

// The directory's flight, the bounds' and labels' window, the tops from the index and the poll interval.
test('flying to a region frames it as Leaflet and Classic fit a region at zoom 1, keeping the heading and pitch', async () => {
  const {regionFlight, nearestRegions} = await import('./view3d-logic.js');
  const view = {x: 5, y: 6, z: 70, heading: 1.25, pitch: -0.6, range: 900};
  for (const [width, height] of [[1150, 800], [830, 800], [400, 600], [2000, 1200]]) {
    const shape = {width, height, heightPx: height, fovy: Math.PI / 3};
    const flight = regionFlight(view, {x: 1001, y: 999}, shape);
    assert.deepEqual([flight.x, flight.y, flight.heading, flight.pitch, flight.z], [1001 * 256 + 128, 999 * 256 + 128, 1.25, -0.6, 70]);
    // The 2D zoom it stands for is what Classic's fit gives the region (Leaflet's `fitBounds` with maxZoom 1, the padding the viewers share).
    const classic = fittedView({west: 1001 * 256, south: 999 * 256, east: 1002 * 256, north: 1000 * 256}, width, height, 1);
    near(zoomForRange(flight.range, shape), classic.zoom, 1e-9);
    assert.ok(zoomForRange(flight.range, shape) <= 1 + 1e-9, 'never closer than two pixels a metre');
  }
  assert.equal(regionFlight(view, {x: 1, y: 1}, canvas, 12).z, 12, 'the pivot height is the caller\'s');
  // The default fit is unchanged by the optional ceiling.
  assert.deepEqual(defaultFit({west: 0, south: 0, east: 16, north: 16}, canvas), defaultFit({west: 0, south: 0, east: 16, north: 16}, canvas, 0));
  assert.ok(defaultFit({west: 0, south: 0, east: 16, north: 16}, canvas, 1).zoom > 0);
  // The nearest regions to a point, nearest first, ties by x then y.
  const grid = [];
  for (let x = 10; x < 14; x++) for (let y = 20; y < 23; y++) grid.push({x, y});
  const near3 = nearestRegions(grid, [11 * 256 + 128, 21 * 256 + 128], 3);
  assert.deepEqual(near3[0], {x: 11, y: 21});
  assert.equal(near3.length, 3);
  assert.equal(nearestRegions(grid, [0, 0], 100).length, grid.length);
  assert.deepEqual(nearestRegions(grid, [10 * 256 + 128, 20 * 256 + 128], 2).map(r => `${r.x},${r.y}`), ['10,20', '10,21']);
});

test('the tops of the region leaves come from the index\'s bounding boxes, structures included', async () => {
  const {regionTops, regionsPollSeconds, REGIONS_POLL_SECONDS} = await import('./view3d-logic.js');
  const leaf = (uri, box, transform) => ({content: {uri}, boundingVolume: {box}, ...(transform ? {transform} : {})});
  const index = {root: {children: [
    leaf('1-1000-1000-0123456789abcdef.glb', [128, 128, 30, 128, 0, 0, 0, 128, 0, 0, 0, 20]),
    leaf('1-1001-1000-0123456789abcdef.glb', [128, 128, 5, 128, 0, 0, 0, 128, 0, 0, 0, 5], [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 100, 1]),
    {contents: [{uri: '1-1001-1001-0123456789abcdef.glb'}, {uri: '1-1001-1001-structure-0123456789abcdef.glb'}], boundingVolume: {box: [128, 128, 60, 128, 0, 0, 0, 128, 0, 0, 0, 60]}},
    leaf('8-896-896-0123456789abcdef.glb', [1, 2, 3, 4, 0, 0, 0, 4, 0, 0, 0, 4]),
    leaf('1-1002-1000-0123456789abcdef.glb', [128, 128, NaN, 128, 0, 0, 0, 128, 0, 0, 0, 5])]}};
  const tops = regionTops(index);
  assert.deepEqual([...tops], [['1000,1000', 50], ['1001,1000', 110], ['1001,1001', 120]]);
  assert.equal(regionTops({}).size, 0);
  assert.equal(regionsPollSeconds(''), REGIONS_POLL_SECONDS);
  assert.equal(regionsPollSeconds('?regions=2'), 2);
  assert.equal(regionsPollSeconds('?regions=0'), REGIONS_POLL_SECONDS);
  assert.equal(regionsPollSeconds('?regions=9999'), 600);
  assert.equal(regionsPollSeconds('?regions=junk'), REGIONS_POLL_SECONDS);
});
