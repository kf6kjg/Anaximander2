import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {ATLAS_SLOTS, CELLS, MAX_COLUMNS, SPLIT_BUDGET, SPLIT_PIECES, WINDOW, apply, decodeLook, horizonColour, lookAt, lookTable, parseLookFile,
  pathPieces, regionWindow, skyTable, toneForward, toneInverse, walkColumns, beyond, boxBounds, clipToSlab, boxTop, voidBox} from './view3d-aerial.js';

// Made by the C# reference (UnitTests.Eep.AerialLookTests); the mirror must reproduce it.
const golden = JSON.parse(readFileSync(new URL('./testdata/aerial-golden.json', import.meta.url), 'utf8'));
const looks = golden.looks.map(decodeLook);

test('the page mirror reproduces the C# reference haze for every golden case', () => {
  assert.ok(golden.cases.length >= 96);
  let worst = 0;
  for (const c of golden.cases) {
    const shown = apply(c.drawn, looks[c.surface], c.pieces.map(([i, length]) => [looks[i], length]), c.dir, c.eye);
    for (let i = 0; i < 3; i++) worst = Math.max(worst, Math.abs(shown[i] - c.shown[i]));
  }
  assert.ok(worst <= 1e-9, `worst difference ${worst}`);
});

test('the tone table round-trips inside its range', () => {
  for (const look of looks) for (let v = 0; v <= 255; v++) {
    const d = v / 255;
    if (d < look.tone[0] || d > look.tone[16]) continue;
    assert.ok(Math.abs(toneForward(look, toneInverse(look, d)) - d) <= 1e-9);
  }
});

const file = {
  format: 'anaximander-aerial', version: 2, void: 0, sky: Array.from({length: 17 * 8 * 3}, (_, i) => i % 256),
  looks: golden.looks.slice(0, 2).map(({name, ...codes}) => codes),
  regions: [
    {x: 1000, y: 1000, floor: 4096, water: 5120, cells: [0, 4096]},
    {x: 1001, y: 1000, floor: 4096, water: 5504, cells: [1, 32, 0, 4064]},
  ],
};

test('a look file decodes, finds the look of each cell and packs the page tables', () => {
  const parsed = parseLookFile(file);
  assert.equal(parsed.looks.length, 2);
  assert.equal(parsed.regions.get('1000,1000').cells, null, 'a uniform region needs no cell map');
  assert.equal(parsed.regions.get('1001,1000').water, 21.5);
  assert.equal(lookAt(parsed, 1001 * 256 + 100, 1000 * 256 + 2), 1, 'south row, west part');
  assert.equal(lookAt(parsed, 1001 * 256 + 130, 1000 * 256 + 2), 0);
  assert.equal(lookAt(parsed, 5, 5), 0, 'outside every listed region: the void look');
  const table = lookTable(parsed);
  assert.equal(table.data.length, 16 * 2 * 4);
  assert.deepEqual([...table.data.slice(44, 61)], parsed.looks[0].tone.map(Math.fround));
  const w = regionWindow(parsed, [1000 - WINDOW / 2, 1000 - WINDOW / 2]);
  const at = (x, y) => [...w.table.slice(((y - 1000 + WINDOW / 2) * WINDOW + x - 1000 + WINDOW / 2) * 4, ((y - 1000 + WINDOW / 2) * WINDOW + x - 1000 + WINDOW / 2) * 4 + 4)];
  assert.deepEqual(at(1000, 1000), [0, 20, -1, 16]);
  assert.deepEqual(at(1001, 1000), [0, 21.5, 0, 16], 'common look, water, atlas slot 0, floor');
  assert.deepEqual(at(1002, 1000), [0, 0, -2, 0], 'no region');
  assert.deepEqual(w.zRange, [16, 21.5 + Math.max(...parsed.looks.map(look => look.reach))], 'lowest floor, highest box top');
  assert.deepEqual(w.rect, [WINDOW / 2, WINDOW / 2, WINDOW / 2 + 1, WINDOW / 2], 'the listed columns, relative to the window');
  assert.deepEqual(regionWindow(parsed, [0, 0]).rect, [1, 1, 0, 0], 'no region in the window: an empty rectangle');
  assert.equal(w.atlas[0], 1);
  assert.equal(w.atlas[32 * 4], 0);
  assert.equal(skyTable(parsed).length, 17 * 8 * 4);
  assert.equal(horizonColour(parsed).length, 3);
});

test('more parcel-split regions than the atlas holds fall back to their most common look', () => {
  const many = {...file, regions: Array.from({length: ATLAS_SLOTS + 3}, (_, i) => ({x: i % 30, y: Math.floor(i / 30), floor: 0, water: 0, cells: [1, 1, 0, CELLS * CELLS - 1]}))};
  const w = regionWindow(parseLookFile(many), [0, 0]);
  assert.equal(w.dropped, 3);
});

test('anything outside schema 2 is refused', () => {
  const bad = [
    {...file, version: 1}, {...file, extra: 1}, {...file, cap: 256},
    {...file, regions: [{x: 0, y: 0, water: 0, cells: [0, 4096]}]}, {...file, sky: file.sky.slice(1)},
    {...file, looks: [{...file.looks[0], ext: [1.5, 2, 3]}]},
    {...file, looks: [{...file.looks[0], uuid: 'x'}]},
    {...file, regions: [{x: 0, y: 0, floor: 0, water: 0, cells: [0, 4095]}]},
    {...file, regions: [{x: 0, y: 0, floor: 0, water: 0, cells: [7, 4096]}]},
  ];
  for (const f of bad) assert.throws(() => parseLookFile(f));
});

// The column walk and the fog boxes (owner 2026-12-15): a fog region (1000, 1000) and a split region (1001, 1000), both with
// ground at 10 m and water at 20 m, and the void around them. Look 1 is the golden "fog" look: its box reaches 20 + 256 m.
const walkFile = () => parseLookFile({...file, looks: [codes('default'), codes('fog')], regions: [
  {x: 1000, y: 1000, floor: 10 * 256, water: 20 * 256, cells: [1, 4096]},
  {x: 1001, y: 1000, floor: 10 * 256, water: 20 * 256, cells: [1, 2048, 0, 2048]},
]});
function codes(name) { const {name: _, ...look} = golden.looks.find(look => look.name === name); return look; }
const unit = v => { const n = Math.hypot(...v); return v.map(c => c / n); };
const sum = pieces => pieces.reduce((t, [, l]) => t + l, 0);

test('the column walk gives each column the exact stretch of the ray inside it, bounded', () => {
  const seen = [];
  const cam = [1000 * 256 + 100, 1000 * 256 + 50, 300], dir = unit([1, 0.25, -0.1]);
  walkColumns(cam, dir, 2000, (cx, cy, s0, s1) => { seen.push([cx, cy, s0, s1]); });
  assert.deepEqual(seen[0].slice(0, 3), [1000, 1000, 0]);
  for (let i = 1; i < seen.length; i++) {
    assert.equal(seen[i][2], seen[i - 1][3], 'contiguous');
    const [cx, cy, s0, s1] = seen[i], mid = (s0 + s1) / 2;
    assert.equal(Math.floor((cam[0] + dir[0] * mid) / 256), cx);
    assert.equal(Math.floor((cam[1] + dir[1] * mid) / 256), cy);
  }
  assert.equal(seen.at(-1)[3], 2000);
  let count = 0;
  const reached = walkColumns(cam, unit([1, 1, 0]), Infinity, () => { count++; });
  assert.equal(count, MAX_COLUMNS);
  assert.ok(Number.isFinite(reached) && reached > 256 * MAX_COLUMNS / 2);
});

test('a fog box is hazed over exactly the length inside it, from the ground to the water plus the reach', () => {
  const parsed = walkFile();
  // The 2D identity case: straight down from 256 m above the water (the ground at 10 m is under it, so the water plane is what is seen).
  // The box top, water + reach = 276 m, is at the eye, so the whole 256 m counts.
  const down = pathPieces(parsed, [1000 * 256 + 128, 1000 * 256 + 128, 276], [0, 0, -1], 266);
  assert.equal(down.water, true);
  assert.deepEqual(down.pieces, [[1, 256]]);
  // From above the box: only the part below its top counts.
  const high = pathPieces(parsed, [1000 * 256 + 128, 1000 * 256 + 128, 500], [0, 0, -1], 490);
  assert.equal(high.pieces.length, 1);
  assert.ok(Math.abs(high.pieces[0][1] - 256) < 1e-9, JSON.stringify(high.pieces));
  // Below the floor (a drawn point under the lowest terrain) nothing counts past the floor.
  const deep = pathPieces(parsed, [1000 * 256 + 128, 1000 * 256 + 128, 15], unit([1, 0, -1]), 30);
  assert.ok(deep.pieces.length === 1 && Math.abs(deep.pieces[0][1] - 5 * Math.SQRT2) < 1e-9, JSON.stringify(deep));
  // Sky seen through the box from outside (nothing drawn): the whole crossing, about 256 m across the column, and nothing over the void.
  const across = pathPieces(parsed, [999 * 256 + 10, 1000 * 256 + 128, 100], [1, 0, 0], Infinity);
  assert.equal(across.pieces.length, 1 + SPLIT_PIECES, 'the fog region whole, then the split region in cell samples');
  assert.ok(Math.abs(across.pieces[0][1] - 256) < 1e-9);
  assert.ok(Math.abs(sum(across.pieces) - 512) < 1e-9, 'exactly the two crossings, then nothing over the void');
  // Clear sky over the void: no piece at all.
  assert.deepEqual(pathPieces(parsed, [999 * 256 + 10, 1000 * 256 + 128, 100], [-1, 0, 0], Infinity).pieces, []);
  // Rising above every box: no piece once past the top.
  const up = pathPieces(parsed, [1000 * 256 + 128, 1000 * 256 + 128, 100], [0, 0, 1], Infinity);
  assert.deepEqual(up.pieces, [[1, 176]]);
});

test('water only inside a listed column; the void has none', () => {
  const parsed = walkFile();
  const overVoid = [999 * 256 + 128, 1000 * 256 + 128, 300], down = unit([0.05, 0, -1]);
  const drawn = pathPieces(parsed, overVoid, down, 290);
  assert.equal(drawn.water, false);
  assert.deepEqual(drawn.pieces, [], 'no box over the void');
  const overFog = [1000 * 256 + 128, 1000 * 256 + 128, 120], path = pathPieces(parsed, overFog, [0, 0, -1], 110);
  assert.equal(path.water, true);
  assert.equal(path.dist, 100);
  assert.deepEqual(path.pieces, [[1, 100]]);
  const slant = unit([1, 0, -0.2]), start = [999 * 256 + 200, 1000 * 256 + 128, 40];
  const hit = pathPieces(parsed, start, slant, 5000);
  assert.equal(hit.water, true);
  assert.ok(start[0] + slant[0] * hit.dist >= 1000 * 256, 'the plane hit is inside the listed column');
  // Translucent water writes no depth, so a sightline where only the water was drawn (seen, no depth) still ends at a listed
  // column's water plane; with nothing drawn at all (a tile not loaded yet) it stays the sky.
  const waterOnly = pathPieces(parsed, overFog, [0, 0, -1], Infinity, true);
  assert.equal(waterOnly.water, true);
  assert.equal(waterOnly.dist, 100);
  assert.deepEqual(waterOnly.pieces, [[1, 100]]);
  assert.equal(pathPieces(parsed, overFog, [0, 0, -1], Infinity).water, false, 'nothing drawn: the sky');
  assert.equal(pathPieces(parsed, overVoid, down, Infinity, true).water, false, 'over the void there is no plane');
});

test('boxes stack in order with no cap, and region edges move continuously with the camera', () => {
  const parsed = walkFile();
  const dir = unit([1, 0.1, -0.02]);
  const at = x => pathPieces(parsed, [998 * 256 + x, 1000 * 256 + 20, 60], dir, 2400);
  const a = at(40), b = at(43);
  const fog = p => p.pieces.filter(([look]) => look === 1).reduce((t, [, l]) => t + l, 0);
  assert.ok(Math.abs(fog(a) - fog(b)) < 6, `${fog(a)} ${fog(b)}`);
  assert.ok(sum(a.pieces) > 256, 'no cap: the whole crossing counts');
  const values = parsed.looks;
  const shown = apply([0.2, 0.5, 0.2], values[0], a.pieces.map(([i, l]) => [values[i], l]), dir, [0, 0, -1]);
  assert.ok(shown.every(c => c > 0.8), 'a dense fog crossing is near white: ' + shown);
  // A split column is cut into at most SPLIT_PIECES cell samples, SPLIT_BUDGET over the sightline.
  const split = pathPieces(parsed, [1001 * 256 + 10, 1000 * 256 + 2, 30], unit([0.05, 1, -0.01]), 600);
  assert.ok(split.pieces.length <= SPLIT_PIECES);
  assert.ok(split.pieces.some(([look]) => look === 0) && split.pieces.some(([look]) => look === 1));
  assert.ok(SPLIT_PIECES <= SPLIT_BUDGET);
});

test('the early exit stops a walk only where no box is left to cross, so the pieces are unchanged', () => {
  const parsed = walkFile(), bounds = boxBounds(parsed.regions.values());
  assert.deepEqual(bounds.rect, [1000, 1000, 1001, 1000]);
  assert.deepEqual(bounds.z, [10, 20 + 256]);
  // Every ray from a spread of eyes and directions: once beyond() says so at a column, no later column holds any piece of any box.
  let random = 12345;
  const next = () => (random = (random * 1103515245 + 12345) % 2147483648) / 2147483648;
  let exits = 0;
  for (let i = 0; i < 4000; i++) {
    const cam = [997 * 256 + next() * 6 * 256, 997 * 256 + next() * 6 * 256, next() * 600 - 50];
    const dir = unit([next() * 2 - 1, next() * 2 - 1, next() * 2 - 1]);
    let stopped = false;
    walkColumns(cam, dir, Infinity, (cx, cy, s0, s1) => {
      if (!stopped && beyond(bounds, cam, dir, cx, cy, s0)) { stopped = true; exits++; }
      const r = parsed.regions.get(`${cx},${cy}`);
      if (stopped && r) assert.equal(clipToSlab(cam, dir, s0, s1, r.floor, Math.max(boxTop(parsed, r, 0), boxTop(parsed, r, 1))), null,
        `a box after the exit: ${cam} ${dir} at ${cx},${cy}`);
      return true;
    });
  }
  assert.ok(exits > 3000, 'most rays leave early: ' + exits);
  // A ray heading away from every region stops at once; one above every box top and climbing stops too.
  assert.equal(beyond(bounds, [995 * 256, 1000 * 256, 50], [-1, 0, 0], 995, 1000, 0), true);
  assert.equal(beyond(bounds, [1000 * 256 + 5, 1000 * 256 + 5, 300], unit([1, 0, 0.1]), 1000, 1000, 0), true);
  assert.equal(beyond(bounds, [995 * 256, 1000 * 256, 50], [1, 0, 0], 995, 1000, 0), false);
  assert.equal(beyond(boxBounds([]), [0, 0, 0], [1, 0, 0], 0, 0, 0), true, 'no region: nothing to cross');
});

// ADR 0070: the ocean gives the void a fog box with the grid default's look and a water plane at the ocean's height.
const oceanFile = (ocean = 20) => parseLookFile({...file, looks: [codes('default'), codes('fog')], regions: [
  {x: 1000, y: 1000, floor: 10 * 256, water: 20 * 256, cells: [1, 4096]},
]}, {ocean});

test('an ocean height is checked, and only an ocean gives the void a box', () => {
  assert.equal(oceanFile().ocean, 20);
  assert.equal(parseLookFile(file).ocean, null);
  for (const bad of [NaN, Infinity, 5000, -5000, '20']) assert.throws(() => parseLookFile(file, {ocean: bad}), /bad ocean height/, String(bad));
  const parsed = oceanFile();
  const box = voidBox(parsed);
  assert.deepEqual([box.floor, box.water, box.common], [20, 20, parsed.void]);
  assert.equal(box.top, 20 + parsed.looks[parsed.void].reach);
  assert.equal(voidBox(parseLookFile(file)), null);
  assert.deepEqual(boxBounds([], box).rect, [-Infinity, -Infinity, Infinity, Infinity]);
  assert.deepEqual(boxBounds([], null).rect, [Infinity, Infinity, -Infinity, -Infinity]);
});

test('the region window marks the void as an ocean column (-3) or as nothing (-2)', () => {
  const origin = [995, 995], at = (w, x, y) => [...w.table.slice((y * WINDOW + x) * 4, (y * WINDOW + x) * 4 + 4)];
  const dry = regionWindow(parseLookFile(file), origin);
  assert.deepEqual(at(dry, 0, 0), [0, 0, -2, 0]);
  assert.deepEqual(dry.rect, [5, 5, 6, 5]);
  const wet = regionWindow(oceanFile(), origin);
  assert.deepEqual(at(wet, 0, 0), [0, 20, -3, 20]);
  assert.deepEqual(at(wet, 5, 5), [1, 20, -1, 10], 'the listed region keeps its own texel');
  assert.ok(wet.rect[0] <= -1e8 && wet.rect[2] >= 1e8);
  assert.deepEqual(wet.voidColumn, [-3, 20, 20]);
});

test('with an ocean the void ends a sightline at its plane and hazes the sky above it', () => {
  const parsed = oceanFile(), reach = parsed.looks[parsed.void].reach;
  // Over the void and looking down at something drawn below the ocean's height: the plane ends it, and the void's box counts above it.
  const over = [990 * 256 + 100, 1000 * 256 + 100, 120], down = unit([0.2, 0, -1]);
  const hit = pathPieces(parsed, over, down, 400);
  assert.equal(hit.water, true);
  assert.ok(Math.abs(hit.dist - 100 / -down[2]) < 1e-9);
  assert.equal(hit.pieces.length, 1);
  assert.equal(hit.pieces[0][0], parsed.void);
  assert.ok(hit.pieces[0][1] > 0 && hit.pieces[0][1] <= hit.dist + 1e-9);
  // Without an ocean the same ray crosses no box and meets no plane.
  const dry = pathPieces(parseLookFile(file), over, down, 400);
  assert.equal(dry.water, false);
  assert.deepEqual(dry.pieces, []);
  // A level sightline over the void to the horizon is a stack of pieces and then one more for the rest, the void taken to run on past the
  // walk's bound: the far ocean and the sky above it meet.
  const level = pathPieces(parsed, [980 * 256, 1000 * 256, 20 + reach / 2], [-1, 0, 0], Infinity);
  assert.equal(level.water, false);
  assert.ok(level.pieces.length >= 1 && level.pieces.every(([look, length]) => look === parsed.void && length > 0));
  assert.equal(level.pieces.at(-1)[1], Infinity, 'and the tail runs to the horizon');
  // Rising above the box top the sightline ends at once.
  assert.deepEqual(pathPieces(parsed, [990 * 256, 1000 * 256, 20 + reach + 50], unit([1, 0, 0.1]), Infinity).pieces, []);
});
