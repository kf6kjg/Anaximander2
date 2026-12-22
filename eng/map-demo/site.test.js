import assert from 'node:assert/strict';
import test from 'node:test';
import {regionLabelLines, showPresence} from './labels.js';
import {apiUrl, footerParts, isClassicPath, loadSettings, staticSite, viewerPaths} from './site.js';

// Node has no document, so these are the launcher's names; the static names are checked in the browser (eng/test-demo-static.mjs).
test('a page served by the launcher keeps its routes and relative API addresses', () => {
  assert.equal(staticSite, false);
  assert.equal(apiUrl('map'), 'api/map');
  assert.deepEqual(viewerPaths, {leaflet: '/', classic: '/classic', '3d': '/3d'});
  assert.equal(isClassicPath('/classic'), true);
  assert.equal(isClassicPath('/Anaximander2/classic.html'), false, 'a file name means classic only on a snapshot');
  assert.equal(isClassicPath('/Anaximander2/classic'), false);
});

test('a snapshot page is classic by its file name, with or without the extension a static host may drop', () => {
  for (const path of ['/classic.html', '/Anaximander2/classic.html', '/Anaximander2/classic', '/classic']) {
    assert.equal(isClassicPath(path, true), true, path);
  }
  for (const path of ['/', '/Anaximander2/', '/Anaximander2/index.html', '/Anaximander2/3d.html', '/Anaximander2/3d', '/Anaximander2/neoclassic',
    '/Anaximander2/classic.html/x', '/Anaximander2/classic.htm']) {
    assert.equal(isClassicPath(path, true), false, path);
  }
});

test('the footer names the render only in static mode, from a well-formed build record', () => {
  const build = {rendered: '2026-12-20', renderCommit: 'fdcb3f6bddc5e168b682ca4b85eaea87f5476e4c', repository: 'https://github.com/kf6kjg/Anaximander2'};
  assert.deepEqual(footerParts(build, {static: true, credits: true}), {credits: true,
    render: {rendered: '2026-12-20', commit: 'fdcb3f6', commitUrl: 'https://github.com/kf6kjg/Anaximander2/commit/fdcb3f6bddc5e168b682ca4b85eaea87f5476e4c'}});
  assert.deepEqual(footerParts(build, {credits: false}), {render: null, credits: false}, 'the launcher shows no render line');
  for (const bad of [{renderCommit: 'main'}, {renderCommit: 'FDCB3F6'}, {rendered: 'yesterday'}, {repository: 'http://example.org'},
    {repository: 'javascript:alert(1)'}, {repository: 'https://example.org/"><script>'}]) {
    assert.equal(footerParts({...build, ...bad}, {static: true}).render, null, JSON.stringify(bad));
  }
  assert.equal(footerParts(null, {static: true}).render, null);
});

test('static mode drops a live feed and a grid address whatever the options file says', async t => {
  const original = Object.getOwnPropertyDescriptor(globalThis, 'fetch');
  t.after(() => Object.defineProperty(globalThis, 'fetch', original));
  const answer = {static: true, live: {url: 'ws://127.0.0.1:1/live/v1/subscriber'}, gridAuthority: 'grid.example:8002', credits: true};
  Object.defineProperty(globalThis, 'fetch', {configurable: true, writable: true, value: async url => {
    assert.equal(url, 'api/demo');
    return {ok: true, json: async () => answer};
  }});
  assert.deepEqual(await loadSettings(), {static: true, live: null, gridAuthority: null, credits: true});
  globalThis.fetch = async () => { throw new Error('offline'); };
  assert.deepEqual(await loadSettings(), {gridAuthority: null, live: null, static: false});
});

test('without presence a label is the name, the rating and the coordinates', t => {
  t.after(() => showPresence(true));
  const region = {name: 'Harbor', online: false, users: 3, rating: 'PG', x: 10, y: 20};
  assert.deepEqual(regionLabelLines(region), ['Harbor (offline)', '(3 - PG)', '10, 20']);
  showPresence(false);
  assert.deepEqual(regionLabelLines(region), ['Harbor', '(PG)', '10, 20']);
  assert.deepEqual(regionLabelLines({x: 1, y: 2}), ['Unknown region', '(—)', '1, 2']);
});
