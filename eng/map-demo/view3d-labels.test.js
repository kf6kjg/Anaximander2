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
