import assert from 'node:assert/strict';
import test from 'node:test';
import {FADE_END, FADE_START, GAP, MAX_LABELS, POINTER, createLabels, labelOpacity, layoutLabels} from './view3d-labels.js';

const canvas = {width: 1000, height: 700};
const tag = (key, x, y, distance, extra = {}) => ({key, x, y, depth: distance, distance, width: 120, height: 40, ...extra});

test('a tag is opaque to 1.5 km, fades linearly to 3 km and is gone beyond', () => {
  assert.equal(FADE_START, 1500);
  assert.equal(FADE_END, 3000);
  assert.equal(labelOpacity(0), 1);
  assert.equal(labelOpacity(1500), 1);
  assert.equal(labelOpacity(2250), 0.5);
  assert.ok(Math.abs(labelOpacity(2700) - 0.2) < 1e-12);
  assert.equal(labelOpacity(3000), 0);
  assert.equal(labelOpacity(1e6), 0);
  assert.equal(labelOpacity(Infinity), 0);
  assert.equal(labelOpacity(NaN), 0);
});

test('a tag sits centred over its anchor with its bottom edge a pointer above it', () => {
  const {shown, hidden} = layoutLabels([tag('a', 500, 300, 100)], canvas);
  assert.deepEqual(hidden, []);
  assert.deepEqual(shown, [{key: 'a', left: 440, top: 300 - POINTER - 40, opacity: 1}]);
});

test('tags go nearest first and one that would overlap a placed tag is hidden', () => {
  const tags = [tag('far', 560, 300, 900), tag('near', 500, 300, 400), tag('clear', 800, 300, 600)];
  const {shown, hidden} = layoutLabels(tags, canvas);
  assert.deepEqual(shown.map(s => s.key), ['near', 'clear']);
  assert.deepEqual(hidden, [{key: 'far', reason: 'overlap'}]);
  // Touching is not enough; the gap keeps tags apart: 120 wide centred 120 + GAP apart do not overlap, one pixel closer do.
  const apart = layoutLabels([tag('a', 500, 300, 1), tag('b', 500 + 120 + GAP, 300, 2)], canvas);
  assert.equal(apart.shown.length, 2);
  const close = layoutLabels([tag('a', 500, 300, 1), tag('b', 500 + 120 + GAP - 1, 300, 2)], canvas);
  assert.deepEqual(close.hidden, [{key: 'b', reason: 'overlap'}]);
  // A tag above or below another is judged on its rectangle, not its anchor.
  const stacked = layoutLabels([tag('a', 500, 300, 1), tag('b', 500, 300 + 40 + POINTER, 2)], canvas);
  assert.equal(stacked.shown.length, 2);
  assert.equal(layoutLabels([tag('a', 500, 300, 1), tag('b', 500, 300 + 10, 2)], canvas).shown.length, 1);
});

test('a hidden tag does not hide the ones behind it: only placed tags block', () => {
  const {shown} = layoutLabels([tag('a', 500, 300, 1), tag('b', 540, 300, 2), tag('c', 680, 300, 3)], canvas);
  assert.deepEqual(shown.map(s => s.key), ['a', 'c'], 'b overlaps a, and c clears a (not b)');
});

test('tags behind the camera, beyond 3 km, off the canvas or past the limit are hidden, each for its reason', () => {
  const {shown, hidden} = layoutLabels([
    {...tag('behind', 0, 0, 100), x: null, y: null},
    tag('far', 300, 300, 3000),
    tag('left', -200, 300, 50),
    tag('below', 500, 900, 50),
    tag('partly', 10, 300, 50),
    tag('ok', 700, 300, 70),
  ], canvas);
  assert.deepEqual(shown.map(s => s.key).sort(), ['ok', 'partly']);
  assert.deepEqual(Object.fromEntries(hidden.map(h => [h.key, h.reason])), {behind: 'behind', far: 'far', left: 'off-screen', below: 'off-screen'});
  const many = Array.from({length: MAX_LABELS + 8}, (_, i) => tag(`t${String(i).padStart(2, '0')}`, 5 + (i % 8) * 124, 60 + Math.floor(i / 8) * 50, i + 1));
  const result = layoutLabels(many, {width: 1100, height: 700});
  assert.equal(result.shown.length, MAX_LABELS);
  assert.deepEqual(result.hidden.map(h => h.reason), Array(8).fill('limit'));
});

test('the distance fade is each tag\'s own and the layout is the same whatever order the tags come in', () => {
  const tags = [tag('c', 100, 300, 2700), tag('a', 400, 300, 200), tag('b', 700, 300, 2250)];
  const forward = layoutLabels(tags, canvas), backward = layoutLabels([...tags].reverse(), canvas);
  assert.deepEqual(forward, backward);
  assert.deepEqual(forward.shown.map(s => [s.key, Math.round(s.opacity * 100) / 100]), [['a', 1], ['b', 0.5], ['c', 0.2]]);
});

// A minimal stand-in for the DOM the tags use: elements with class lists, a style, a dataset and a measured box.
function fakeElement() {
  const classes = new Set();
  return {
    hidden: false, style: {}, dataset: {}, textContent: '', children: [],
    classList: {add: c => classes.add(c), remove: c => classes.delete(c), contains: c => classes.has(c),
      toggle: (c, on = !classes.has(c)) => { if (on) classes.add(c); else classes.delete(c); return on; }},
    append(...nodes) { this.children.push(...nodes); },
    remove() {},
    getBoundingClientRect: () => ({width: 120, height: 36}),
  };
}

test('labels switched off and on again show at once, without a camera move', () => {
  const saved = globalThis.document, made = [];
  globalThis.document = {createElement: () => { const element = fakeElement(); made.push(element); return element; }};
  try {
    const labels = createLabels({container: fakeElement(), size: () => canvas});
    labels.setRegions([{region: {x: 1000, y: 1000, name: 'Test Region A', online: true}, anchor: [0, 0, 0]}]);
    const tag = made.find(element => element.dataset.key === '1000,1000');
    const project = () => ({x: 500, y: 350, depth: 100, distance: 100});
    labels.update(project);
    assert.ok(tag.classList.contains('shown'));
    labels.setRequested(false);
    assert.ok(!tag.classList.contains('shown'));
    labels.setRequested(true);
    labels.update(project); // the same camera: nothing moved
    assert.ok(!tag.hidden);
    assert.ok(tag.classList.contains('shown'));
  } finally {
    globalThis.document = saved;
  }
});

test('an occluded tag is hidden for that reason and blocks no other tag', () => {
  // `near` stands in front of `behind` on the screen but terrain hides it, so `behind`, which would have overlapped it, shows.
  const {shown, hidden} = layoutLabels([tag('near', 500, 300, 400, {occluded: true}), tag('behind', 540, 300, 900)], canvas);
  assert.deepEqual(shown.map(s => s.key), ['behind']);
  assert.deepEqual(hidden, [{key: 'near', reason: 'occluded'}]);
  // Without the terrain the nearer one wins, as before.
  assert.deepEqual(layoutLabels([tag('near', 500, 300, 400), tag('behind', 540, 300, 900)], canvas).hidden, [{key: 'behind', reason: 'overlap'}]);
  // The other reasons come first: a tag behind the camera, beyond the fade or off the canvas is not reported as occluded.
  const out = layoutLabels([{...tag('b', 0, 0, 100, {occluded: true}), x: null, y: null}, tag('f', 300, 300, 3200, {occluded: true}), tag('o', -300, 300, 50, {occluded: true}),
    tag('t', 700, 300, 70, {occluded: true})], canvas);
  assert.deepEqual(Object.fromEntries(out.hidden.map(h => [h.key, h.reason])), {b: 'behind', f: 'far', o: 'off-screen', t: 'occluded'});
});

test('terrain verdicts hide a tag, are asked only for tags that could show and only while the labels are on, and a hidden tag fades to nothing', () => {
  const saved = globalThis.document, made = [];
  globalThis.document = {createElement: () => { const element = fakeElement(); made.push(element); return element; }};
  try {
    let time = 0;
    const labels = createLabels({container: fakeElement(), size: () => canvas, now: () => time});
    labels.setRegions([{region: {x: 1000, y: 1000, name: 'Near', online: true}, anchor: [1, 0, 0]}, {region: {x: 1001, y: 1000, name: 'Far', online: true}, anchor: [2, 0, 0]},
      {region: {x: 1002, y: 1000, name: 'Behind', online: true}, anchor: [3, 0, 0]}]);
    const element = key => made.find(e => e.dataset.key === key);
    const project = anchor => anchor[0] === 3 ? null : {x: 200 + anchor[0] * 300, y: 350, depth: 100, distance: 100 * anchor[0]};
    const asked = [];
    let blocked = false;
    const sight = anchor => { asked.push(anchor[0]); return blocked && anchor[0] === 1 ? -20 : 10; };
    labels.update(project, {sight, stamp: () => 'a'});
    assert.deepEqual(asked.sort(), [1, 2], 'the tag behind the camera is not tested');
    assert.ok(element('1000,1000').classList.contains('shown'));
    assert.equal(element('1000,1000').style.opacity, '1.000');
    // The view moves and terrain now stands in front of the near tag: it goes (its opacity to 0, which view3d.css fades) and the others stay.
    blocked = true; time = 500; asked.length = 0;
    labels.update(project, {sight, stamp: () => 'b'});
    assert.equal(element('1000,1000').dataset.hidden, 'occluded');
    assert.ok(!element('1000,1000').classList.contains('shown'));
    assert.equal(element('1000,1000').style.opacity, '0');
    assert.equal(element('1001,1000').dataset.hidden, undefined);
    assert.ok(element('1001,1000').classList.contains('shown'));
    assert.deepEqual(labels.state.hidden.find(h => h.key === '1000,1000'), {key: '1000,1000', reason: 'occluded'});
    // The same stamp: no new test.
    labels.update(project, {sight, stamp: () => 'b'});
    assert.equal(asked.length, 2);
    // The camera moved again at once: the verdicts wait out the interval, and the page is asked to draw again.
    time = 520;
    labels.update(project, {sight, stamp: () => 'c'});
    assert.equal(asked.length, 2);
    assert.equal(labels.pending, true);
    time = 700;
    labels.update(project, {sight, stamp: () => 'c'});
    assert.equal(asked.length, 4);
    assert.equal(labels.pending, false);
    // No sight function (the page has no tiles yet): nothing is hidden.
    labels.update(project, {});
    assert.ok(element('1000,1000').classList.contains('shown'));
    assert.equal(element('1000,1000').dataset.hidden, undefined);
    // Labels off: nothing is asked, nothing computed.
    labels.setRequested(false);
    asked.length = 0;
    let stamps = 0;
    labels.update(project, {sight, stamp: () => { stamps++; return 'b'; }});
    assert.deepEqual([asked.length, stamps, labels.pending], [0, 0, false]);
  } finally {
    globalThis.document = saved;
  }
});
