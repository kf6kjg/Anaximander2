import assert from 'node:assert/strict';
import test from 'node:test';
import {bindLayerSettings, layerKey} from './layer-settings.js';

// A switch and a window with local storage, enough for the shared behaviour (storage, other tabs, the back/forward cache).
function checkbox(defaultChecked = true) {
  const listeners = {};
  return {checked: defaultChecked, defaultChecked, addEventListener: (type, fn) => { listeners[type] = fn; }, change() { listeners.change(); }};
}
function windowWith(items = {}, {broken = false} = {}) {
  const store = new Map(Object.entries(items));
  const listeners = {};
  const localStorage = {getItem: key => store.has(key) ? store.get(key) : null, setItem: (key, value) => { if (broken) throw new Error('quota'); store.set(key, value); }};
  return {store, listeners, localStorage, addEventListener: (type, fn) => { listeners[type] = fn; }};
}

test('the key is the one every viewer shares', () => {
  assert.equal(layerKey('grid'), 'anaximander.demo.layer.grid');
  assert.equal(layerKey('labels'), 'anaximander.demo.layer.labels');
});

test('a stored state wins over the default, none stored leaves the default, and the first sync reports it', () => {
  const window = windowWith({'anaximander.demo.layer.grid': 'false', 'anaximander.demo.layer.labels': 'true'});
  const [grid, labels, activity] = [checkbox(true), checkbox(false), checkbox(true)];
  let changes = 0;
  bindLayerSettings([{name: 'grid', control: grid}, {name: 'labels', control: labels}, {name: 'activity', control: activity}], () => { changes++; }, window);
  assert.deepEqual([grid.checked, labels.checked, activity.checked], [false, true, true]);
  assert.equal(changes, 1);
});

test('changing a switch stores it; another tab\'s change and a restored page re-read it', () => {
  const window = windowWith();
  const grid = checkbox(true), labels = checkbox(true);
  let changes = 0;
  bindLayerSettings([{name: 'grid', control: grid}, {name: 'labels', control: labels}], () => { changes++; }, window);
  grid.checked = false;
  grid.change();
  assert.equal(window.store.get('anaximander.demo.layer.grid'), 'false');
  assert.equal(changes, 2);
  // Another tab turns the labels off: only that switch is re-read.
  window.store.set('anaximander.demo.layer.labels', 'false');
  window.store.set('anaximander.demo.layer.grid', 'true');
  window.listeners.storage({storageArea: window.localStorage, key: 'anaximander.demo.layer.labels'});
  assert.deepEqual([grid.checked, labels.checked], [false, false]);
  // A change to another key, or to another storage area, is not ours.
  const before = changes;
  window.listeners.storage({storageArea: window.localStorage, key: 'something.else'});
  window.listeners.storage({storageArea: {}, key: 'anaximander.demo.layer.grid'});
  assert.equal(changes, before);
  // Clearing the storage (key null) re-reads every switch; a page restored from the cache does too.
  window.listeners.storage({storageArea: window.localStorage, key: null});
  assert.deepEqual([grid.checked, labels.checked], [true, false]);
  window.store.set('anaximander.demo.layer.labels', 'true');
  window.listeners.pageshow({persisted: false});
  assert.equal(labels.checked, false);
  window.listeners.pageshow({persisted: true});
  assert.equal(labels.checked, true);
});

test('without usable storage the switches still work for the page', () => {
  const window = windowWith({}, {broken: true});
  const grid = checkbox(true);
  let changes = 0;
  bindLayerSettings([{name: 'grid', control: grid}], () => { changes++; }, window);
  grid.checked = false;
  grid.change();
  assert.equal(changes, 2);
  assert.equal(grid.checked, false);
  const none = {get localStorage() { throw new Error('blocked'); }, addEventListener() {}};
  let first = 0;
  bindLayerSettings([{name: 'grid', control: checkbox()}], () => { first++; }, none);
  assert.equal(first, 0, 'with no storage nothing is read, so nothing is reported until a switch changes');
});
