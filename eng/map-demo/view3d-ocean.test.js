import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {COAST_METRES, OCCUPANCY_SIDE, OCEAN_MODES, coastDistance, createOcean, isOceanNode, needsRebuild, occupancyOrigin, occupancyTable, oceanRipple, oceanSkipPlugin,
  OCEAN_BEND_FAR, OCEAN_BEND_NEAR, oceanBendShare, oceanWeight, waveKeep} from './view3d-ocean.js';
import {FAR_RIPPLE, flatten} from './view3d-water.js';
import {OCEAN_VERTEX_SHADER, fragmentShader} from './view3d-water-glsl.js';

// Made by the C# reference (UnitTests.Eep.OceanRingTests): OceanRing.Weight and the ripple strength of the server's ring tiles (OceanMesh.Ring).
const golden = JSON.parse(readFileSync(new URL('./testdata/ocean-golden.json', import.meta.url), 'utf8'));
const set = new Set(golden.regions.map(([x, y]) => `${x},${y}`));
const occupied = (x, y) => set.has(`${x},${y}`);

test('the coast fade\'s weight is OceanRing.Weight: smoothstep from 0 at the coast to 1 at 256 m', () => {
  assert.equal(golden.radius, COAST_METRES);
  assert.ok(golden.weights.length >= 12);
  let worst = 0;
  for (const [metres, weight] of golden.weights) worst = Math.max(worst, Math.abs(oceanWeight(metres) - weight));
  assert.ok(worst <= 1e-9, `worst ${worst}`);
  // The fade at the three distances the page's checks draw: full ripple at the coast, half at 128 m, none at 256 m.
  assert.deepEqual([oceanWeight(0), oceanWeight(128), oceanWeight(256), oceanWeight(500)], [0, 0.5, 1, 1]);
});

test('the per-point ripple strength reproduces the ripple the server shipped at every vertex of its ring tiles (the 3 x 3 neighbours are enough)', () => {
  assert.ok(golden.ring.length >= 300, `${golden.ring.length} ring vertices`);
  let worst = 0, coast = 0, middle = 0, open = 0;
  for (const [x, y, ripple] of golden.ring) {
    // The server's tile ends at a vertex on the tile's edge: a point on a region's edge counts that region (distance 0, ripple 1).
    const got = oceanRipple(x, y, occupied);
    worst = Math.max(worst, Math.abs(got - ripple));
    if (ripple === 1) coast++; else if (ripple > 0 && ripple < 1) middle++; else open++;
  }
  assert.ok(worst <= 1e-7, `worst ${worst}`); // the server's value is a float32
  assert.ok(coast >= 8 && middle >= 100 && open >= 50, JSON.stringify({coast, middle, open}));
  // The far tile's ripple is 0, and so is the page's anywhere two cells or more from a region.
  assert.ok(golden.far.length >= 4);
  for (const [x, y, ripple] of golden.far) assert.equal(oceanRipple(x, y, occupied), ripple);
  assert.equal(coastDistance(1010 * 256, 1010 * 256, occupied), Infinity);
});

test('the distance to the coast is exact across a diagonal, a gap and an island, and only the neighbours can be nearer than 256 m', () => {
  // The region (1000, 1000) spans x 256000..256256: 100 m west of it, and 100 m diagonally off its south-west corner.
  assert.equal(coastDistance(256000 - 100, 256100, occupied), 100);
  assert.ok(Math.abs(coastDistance(256000 - 60, 256000 - 80, occupied) - 100) < 1e-9);
  assert.equal(coastDistance(256100, 256100, occupied), 0, 'inside a region the point is on the coast');
  // Anything the 3 x 3 cells do not reach is 256 m or more from every region, so the fade is already 0 there.
  for (let i = 0; i < 200; i++) {
    const x = 253000 + (i * 7919) % 8000 + 0.5, y = 253000 + (i * 104729) % 8000 + 0.25;
    const near = coastDistance(x, y, occupied);
    const all = Math.min(...golden.regions.map(([rx, ry]) => Math.hypot(Math.max(rx * 256 - x, 0, x - (rx * 256 + 256)), Math.max(ry * 256 - y, 0, y - (ry * 256 + 256)))));
    assert.ok(near >= 256 ? all >= 256 - 1e-9 : Math.abs(near - all) < 1e-9, `${x},${y}: ${near} against ${all}`);
  }
});

test('the waves keep FAR_RIPPLE of their slope at ripple 0 and all of it at ripple 1, as flatten does', () => {
  assert.equal(golden.farRipple, FAR_RIPPLE);
  assert.equal(waveKeep(0), FAR_RIPPLE);
  assert.equal(waveKeep(1), 1);
  assert.equal(waveKeep(Number.NaN), FAR_RIPPLE);
  const w = [0.3, -0.2, 0.93];
  for (const r of [0, 0.25, 0.5, 1]) {
    const k = waveKeep(r), len = Math.hypot(w[0] * k, w[1] * k, w[2]), f = flatten(w, r);
    assert.ok(Math.abs(f[0] - w[0] * k / len) < 1e-12 && Math.abs(f[2] - w[2] / len) < 1e-12);
  }
});

test('the occupancy table marks the look file\'s regions and the square follows the view', () => {
  const regions = new Map([[ '1,1', {x: 1, y: 1}], ['300,2', {x: 300, y: 2}], ['255,255', {x: 255, y: 255}], ['256,256', {x: 256, y: 256}]]);
  const table = occupancyTable(regions, [0, 0]);
  assert.equal(table.length, OCCUPANCY_SIDE * OCCUPANCY_SIDE);
  assert.equal(table[1 * OCCUPANCY_SIDE + 1], 255);
  assert.equal(table[2 * OCCUPANCY_SIDE + 300], 255);
  assert.equal(table[255 * OCCUPANCY_SIDE + 255], 255);
  assert.equal(table.reduce((n, v) => n + (v ? 1 : 0), 0), 4);
  // The square is centred on the view's region; it is rebuilt when the view leaves the middle half, and not before.
  const origin = occupancyOrigin(1000, 1000);
  assert.deepEqual(origin, [1000 - OCCUPANCY_SIDE / 2, 1000 - OCCUPANCY_SIDE / 2]);
  assert.equal(needsRebuild(null, 1000, 1000), true);
  assert.equal(needsRebuild(origin, 1000 + OCCUPANCY_SIDE / 4, 1000), false);
  assert.equal(needsRebuild(origin, 1000 + OCCUPANCY_SIDE / 4 + 1, 1000), true);
  assert.equal(needsRebuild(origin, 1000, 1000 - OCCUPANCY_SIDE / 4 - 1), true);
});

test('the page recognises the server\'s ocean nodes by their marker or their names, and drops their content only', () => {
  const ring = {content: {uri: 'ocean-ring-999-1000-0123456789abcdef.glb'}, extras: {anaximander: {ocean: {kind: 'ring', x: 999, y: 1000, source: 'a'}}}};
  const far = {content: {uri: 'ocean-far-0123456789abcdef.glb'}, extras: {anaximander: {ocean: {kind: 'far', source: 'a'}}}};
  const plain = {content: {uri: 'ocean-0123456789abcdef.glb'}, extras: {anaximander: {ocean: {kind: 'plain'}}}};
  const byName = {content: {uri: '3d/ocean-ring-1-2-0123456789abcdef.glb'}};
  const plainByName = {content: {uri: '3d/ocean-0123456789abcdef.glb'}};
  for (const node of [ring, far, plain, byName, plainByName]) assert.equal(isOceanNode(node), true, JSON.stringify(node));
  // The root's own `ocean` holds only the height; a region's tile, and an odd name, are not ocean nodes.
  assert.equal(isOceanNode({extras: {anaximander: {ocean: {height: 20}, environment: 'e'}}}), false);
  assert.equal(isOceanNode({content: {uri: '1-1000-1000-0123456789abcdef.glb'}}), false);
  assert.equal(isOceanNode({content: {uri: 'ocean-ring-1-2-short.glb'}}), false);
  assert.equal(isOceanNode({content: {uri: 'ocean-0123456789abcde.glb'}}), false);
  assert.equal(isOceanNode(null), false);
  const plugin = oceanSkipPlugin();
  const node = {...ring, internal: {hasContent: true, hasRenderableContent: true, hasUnrenderableContent: false}};
  plugin.preprocessNode(node);
  assert.equal(node.content, undefined);
  assert.deepEqual(node.internal, {hasContent: false, hasRenderableContent: false, hasUnrenderableContent: false});
  const region = {content: {uri: '1-1000-1000-0123456789abcdef.glb'}, internal: {hasContent: true, hasRenderableContent: true, hasUnrenderableContent: false}};
  plugin.preprocessNode(region);
  assert.deepEqual([region.content.uri, region.internal.hasContent], ['1-1000-1000-0123456789abcdef.glb', true]);
  assert.equal(plugin.skipped, 1);
  assert.throws(() => plugin.preprocessNode({...ring}), /no longer gives a tile .internal/);
});

test('the ocean\'s GLSL is the water shader with a plane for its surface: the same terms, its own depth, a discard only where nothing is drawn', () => {
  for (const kind of ['ocean', 'flat']) {
    const text = fragmentShader(kind);
    assert.ok(!text.includes('$' + '{') && !text.includes('`'), 'every placeholder was filled');
    assert.ok(text.includes('#define OCEAN 1') && text.includes('gl_FragDepth ='));
    assert.equal(text.includes('#define FLAT 1'), kind === 'flat');
    // The depth it writes is the prime's formula (the water pass's depth test is against the opaque depth pushed back by the tolerance).
    assert.ok(text.includes('(rn * rf / fragZ - rn) / (rf - rn)') && text.includes('((rf + rn) - 2.0 * rn * rf / fragZ) / (rf - rn) * 0.5 + 0.5'));
    // The ocean is excluded from region cells, the coast fade reads the nine cells around the fragment and the waves flatten with it.
    assert.ok(text.includes(kind === 'flat' ? 'if (occupied(u_camRegion + floor(p.xy / 256.0))) discard;' : 'if (occupied(u_camRegion + floor(p.xy / 256.0))) {'));
    // Only the pixel the line crosses is filled inside a region, behind its water, and only where that stands at the ocean's level (ADR 0098).
    if (kind === 'ocean') assert.ok(text.includes('if (!any(rim)) discard;') && text.includes('if (own.z < -1.5 || abs(own.y - u_oceanHeight) > 0.25) discard;') && text.includes('float back = fragZ + 3.0 * depthTolerance('));
    assert.ok(text.includes('for (int j = -1; j <= 1; j++)') && text.includes(`1.0 - smoothstep(0.0, ${COAST_METRES}.0, coast)`));
    assert.ok(text.includes(`float keep = ${FAR_RIPPLE} + ${1 - FAR_RIPPLE} * ripple;`) && text.includes('vec3 w1 = flatten(r1, keep), w2 = flatten(r2, keep), w3 = flatten(r3, keep);'));
    for (const name of ['u_occ', 'u_occOrigin', 'u_oceanHeight', 'u_oceanMode']) assert.match(text, new RegExp(`uniform [A-Za-z0-9]+ ${name};`), name);
    assert.ok(text.includes('in vec2 vNdc;') && !text.includes('in vec3 vEye;') && !text.includes('u_propTex'), 'a full-screen quad, no property texture');
    assert.ok(text.includes('int look = voidLook;'), 'the ocean is seen under the void look');
    assert.ok(text.includes('float top = u_oceanHeight;'));
  }
  const shaded = fragmentShader('ocean'), flat = fragmentShader('flat');
  // Over the scene: it reads the opaque colour and depth, follows the bent ray through them and drops fragments behind the opaque scene.
  assert.ok(shaded.includes('uniform sampler2D sceneDepth;') && shaded.includes('pathInWater(p, dir, top, scene, seen, sky, exitKind)')
    && shaded.includes('vec4 sampled = airSample ? texture(sceneColor, at) : texture(refrColor, at);'));
  // Its own plane's refraction source; where its pixel is a silhouette over land, nothing behind it in the water.
  assert.ok(shaded.includes('uniform sampler2D refrDepth;') && shaded.includes('bool drawnW = zW < NODEPTH * 0.5 && !front;'));
  assert.ok(shaded.includes('bool front = drawn && sceneZ < fragZ - depthTolerance(fragZ, u_nearFar, u_reversed);') && shaded.includes('if (front && sceneSeen.a > 254.5 / 255.0) discard;'));
  // A silhouette the opaque pass covered in part (the coast's dotted line): the ocean takes the uncovered share, at A's depth.
  assert.ok(shaded.includes('if (front) { gl_FragDepth = sceneRaw; drawn = false; }')
    && shaded.includes('if (bare) fragColor.rgb = clamp(sceneSeen.rgb + (1.0 - sceneSeen.a) * (fragColor.rgb - u_background), 0.0, 1.0);'));
  assert.ok(!flat.includes('if (bare)'), 'the flat ocean is multisampled with the opaque pass');
  // Flat, into the opaque pass: no read of what it is drawing into, no refraction and no surface terms.
  assert.ok(!/sceneColor|sceneDepth|refrColor|refrDepth|pathInWater\(p/.test(flat.slice(flat.indexOf('void main()'))), 'the flat ocean reads nothing it draws into');
  assert.ok(!flat.includes('uniform sampler2D sceneColor') && !flat.includes('uniform sampler2D sceneDepth'));
  assert.ok(flat.includes('float lw = MAX_PATH;'), 'bottomless: the deep colour');
  // The surface and the pane shaders have none of this, and still kill no fragment.
  for (const kind of [false, true]) {
    const text = fragmentShader(kind);
    assert.ok(!text.includes('OCEAN') && !text.includes('u_occ') && !/\bdiscard\b/.test(text) && !text.includes('gl_FragDepth'));
  }
  assert.ok(OCEAN_VERTEX_SHADER.includes('out vec2 vNdc;') && OCEAN_VERTEX_SHADER.includes('in vec3 position;') && !OCEAN_VERTEX_SHADER.includes('projectionMatrix'));
  assert.deepEqual(OCEAN_MODES, {coast: 1});
});

// A stand-in for the engine objects, enough for the controller's bookkeeping.
class V2 { constructor() { this.x = 0; this.y = 0; } set(x, y) { this.x = x; this.y = y; return this; } }
class Mesh { constructor(geometry, material) { this.geometry = geometry; this.material = material; this.layers = {value: 0, set: n => { this.layers.value = n; }}; } removeFromParent() {} }
class DataTexture { constructor(data, w, h) { this.data = data; this.w = w; this.h = h; this.disposed = false; } dispose() { this.disposed = true; } }
const THREE = {Vector2: V2, Mesh, DataTexture, PlaneGeometry: class { dispose() {} }, RedFormat: 1, UnsignedByteType: 2, NearestFilter: 3, NoColorSpace: ''};

test('the ocean controller builds the occupancy square around the view, follows the pass in force and stays off without an ocean height or water values', () => {
  let parsed = null;
  const haze = {parsed: () => parsed, textures: {look: {}}};
  const water = {uniforms: {a: {value: 1}}, layer: 1};
  const made = [];
  const ocean = createOcean({THREE, haze, water, makeMaterial: (kind, uniforms) => { const m = {kind, uniforms, dispose() { this.gone = true; }}; made.push(m); return m; }});
  assert.deepEqual(made.map(m => m.kind), ['ocean', 'flat']);
  assert.ok(made.every(m => m.uniforms.a === water.uniforms.a && m.uniforms.u_occ && m.uniforms.u_oceanHeight), 'the shared uniforms are the pass\'s own');
  ocean.update([256128, 256128], true);
  assert.equal(ocean.drawn, 'none');
  parsed = {ocean: 20, water: true, regions: new Map([['1000,1000', {x: 1000, y: 1000}]])};
  ocean.sync();
  ocean.update([256128, 256128], true);
  assert.deepEqual([ocean.drawn, ocean.on, ocean.height, ocean.mesh.material.kind, ocean.mesh.layers.value], ['water', true, 20, 'ocean', 1]);
  assert.deepEqual(ocean.origin, occupancyOrigin(1000, 1000));
  assert.equal(made[0].uniforms.u_oceanHeight.value, 20);
  assert.equal(made[0].uniforms.u_occ.value.data[(1000 - ocean.origin[1]) * OCCUPANCY_SIDE + (1000 - ocean.origin[0])], 255);
  // With the water pass off the ocean draws flat into the opaque pass; the same square is kept while the view stays near the middle.
  const square = made[0].uniforms.u_occ.value;
  ocean.update([256128 + 100 * 256, 256128], false);
  assert.deepEqual([ocean.drawn, ocean.mesh.material.kind, ocean.mesh.layers.value, made[0].uniforms.u_occ.value === square], ['flat', 'flat', 0, true]);
  // Far from the middle it is rebuilt and the old texture is released.
  ocean.update([256128 + 200 * 256, 256128], false);
  assert.equal(square.disposed, true);
  assert.notEqual(made[0].uniforms.u_occ.value, square);
  // Off, the diagnostic, and a look file without water values or an ocean height.
  ocean.setMode(false);
  ocean.update([256128, 256128], true);
  assert.deepEqual([ocean.drawn, ocean.mesh.visible, ocean.requested], ['none', false, false]);
  ocean.setMode('coast');
  assert.deepEqual([ocean.mode, made[0].uniforms.u_oceanMode.value, ocean.requested], ['coast', 1, true]);
  parsed = {ocean: 20, water: false, regions: new Map()};
  ocean.sync();
  ocean.update([256128, 256128], true);
  assert.equal(ocean.drawn, 'none');
  parsed = {ocean: null, water: true, regions: new Map()};
  ocean.sync();
  ocean.update([256128, 256128], true);
  assert.deepEqual([ocean.drawn, ocean.height], ['none', null]);
  ocean.dispose();
  assert.ok(made.every(m => m.gone));
});

// The ocean bends near land: fully within OCEAN_BEND_NEAR of a region, fading to none by OCEAN_BEND_FAR; its shader marches the scene there
// (the opaque pass's own target, no clipped source unless ?refractionPlanes=1 asks for it).
test('the ocean bends near land and not far out, and its shader marches only where it bends', () => {
  assert.equal(oceanBendShare(0), 1);
  assert.equal(oceanBendShare(OCEAN_BEND_NEAR), 1);
  assert.equal(oceanBendShare(OCEAN_BEND_FAR), 0);
  assert.equal(oceanBendShare(Infinity), 0);
  const mid = oceanBendShare((OCEAN_BEND_NEAR + OCEAN_BEND_FAR) / 2);
  assert.ok(mid > 0.4 && mid < 0.6 && OCEAN_BEND_NEAR < OCEAN_BEND_FAR && OCEAN_BEND_FAR <= COAST_METRES);
  const text = fragmentShader('ocean');
  assert.ok(text.includes(`1.0 - smoothstep(${OCEAN_BEND_NEAR}.0, ${OCEAN_BEND_FAR}.0, coast)`) && text.includes('bool on = u_refract > 0.0 && refrShare > 0.0;'));
  assert.ok(text.includes('uniform sampler2D refrColor;') && !text.includes('u_fieldTop'), 'the ocean reads no structure field');
});

// With refraction off (REFRACT undefined) the water's shaders still compile. The ocean's bent branch named `refrShare`, declared only
// under REFRACT, so `?refraction=off` left the ocean's program unlinked ("useProgram: program not valid") and no ocean was drawn. Each name the REFRACT
// branch declares and the shader names after the switch is declared in its #else branch too.
test('every name the refraction switch declares is declared with refraction off too', () => {
  for (const kind of ['surface', 'pane', 'ocean']) {
    const text = fragmentShader(kind);
    const start = text.indexOf('#ifdef REFRACT'), middle = text.indexOf('#else', start), end = text.indexOf('#endif', middle);
    assert.ok(start >= 0 && middle > start && end > middle, kind);
    const declared = part => new Set([...part.matchAll(/(?:^|[\s;(])(?:const\s+)?(?:float|bool|int|vec[234]|ivec[234])\s+([A-Za-z_]\w*)\s*=/g)].map(m => m[1]));
    const on = declared(text.slice(start, middle)), off = declared(text.slice(middle, end)), after = text.slice(end);
    assert.ok(on.has('on') && off.has('on'), kind);
    for (const name of on) if (new RegExp(`\\b${name}\\b`).test(after)) assert.ok(off.has(name), `${kind}: ${name} is declared only with refraction on`);
  }
});
