import assert from 'node:assert/strict';
import test from 'node:test';
import {createRegionDirectory, fetchCatalog, regionBounds, regionKey} from './region-directory.js';

const catalog = () => ({sample: false, tiles: [], regions: [
  {x: 1000, y: 1000, name: 'Alpha Isle', online: true, users: 2, rating: 'G'},
  {x: 1001, y: 1000, name: 'beta reef', online: false, users: 0, rating: 'M'},
  {x: 1002, y: 1001, name: null, online: null, users: null, rating: null},
]});
const make = (options, data = catalog()) => {
  const directory = createRegionDirectory(options);
  directory.setCatalog(data);
  return {directory, data};
};
const keys = regions => regions.map(regionKey);
// Replace a global for one test (Node 20's `fetch` is a lazy accessor, which `t.mock.method` refuses).
function stub(t, name, value) {
  const original = Object.getOwnPropertyDescriptor(globalThis, name);
  Object.defineProperty(globalThis, name, {value, configurable: true, writable: true});
  t.after(() => original ? Object.defineProperty(globalThis, name, original) : delete globalThis[name]);
}

test('a region has the key "x,y" and the bounds of its 256 m square', () => {
  assert.equal(regionKey({x: 3, y: 4}), '3,4');
  assert.deepEqual(regionBounds({x: 3, y: 4}), {west: 768, south: 1024, east: 1024, north: 1280});
});

test('the search ignores case and whitespace and matches names and X, Y; an empty query lists every region', () => {
  const {directory, data} = make();
  assert.deepEqual(keys(directory.matching('')), keys(data.regions));
  assert.deepEqual(keys(directory.matching('   ')), keys(data.regions));
  assert.deepEqual(keys(directory.matching('ALPHA')), ['1000,1000']);
  assert.deepEqual(keys(directory.matching('beta  reef')), ['1001,1000']);
  assert.deepEqual(keys(directory.matching('1001, 1000')), ['1001,1000']);
  assert.deepEqual(keys(directory.matching('1002,1001')), ['1002,1001']);
  assert.deepEqual(keys(directory.matching('100')), keys(data.regions), 'a part of every coordinate');
  assert.deepEqual(directory.matching('nothing'), []);
});

test('Enter picks `X, Y`, else the exact name, else the first match, and says why when nothing is found', () => {
  const {directory} = make();
  assert.equal(directory.lookup('1001, 1000').region.name, 'beta reef');
  assert.equal(directory.lookup('1001 1000').region.name, 'beta reef');
  assert.equal(directory.lookup(' 1000,1000 ').region.name, 'Alpha Isle');
  assert.deepEqual(directory.lookup('5, 5'), {region: undefined, message: 'No region at these coordinates.'});
  assert.equal(directory.lookup('BETA REEF').region.name, 'beta reef');
  assert.equal(directory.lookup('isle').region.name, 'Alpha Isle', 'the first region whose name or coordinates hold the text');
  assert.equal(directory.lookup('reef').message, '');
  assert.deepEqual(directory.lookup('zzz'), {region: undefined, message: 'No region matches.'});
  assert.deepEqual(directory.lookup('   '), {region: undefined, message: 'No region matches.'});
  // An exact name beats an earlier partial match.
  const {directory: other} = make({}, {regions: [{x: 1, y: 1, name: 'Bay North'}, {x: 2, y: 1, name: 'Bay'}]});
  assert.equal(other.lookup('bay').region.x, 2);
});

test('Classic searches names only, sorted, and lists nothing for an empty query', () => {
  const {directory} = make({classic: true}, {regions: [{x: 2, y: 2, name: 'Zed'}, {x: 1, y: 1, name: 'alpha'}, {x: 3, y: 3, name: ''}, {x: 4, y: 4}]});
  assert.deepEqual(directory.matching(''), []);
  assert.deepEqual(directory.matching('a').map(r => r.name), ['alpha']);
  assert.deepEqual(directory.matching('e').map(r => r.name), ['Zed']);
  assert.equal(directory.get('2,2').name, 'Zed');
  assert.ok(directory.has('4,4') && !directory.has('9,9'));
});

test('the metadata poll replaces the catalog\'s regions, or marks every state unknown when it fails, and an older load is ignored', async t => {
  const {directory, data} = make();
  const calls = [];
  globalThis.document = {hidden: false};
  t.after(() => { delete globalThis.document; });
  let next = async () => ({ok: true, json: async () => ({regions: [{x: 7, y: 7, name: 'Seven'}], metadataWarning: 'w'})});
  stub(t, 'fetch', url => { calls.push(url); return next(); });
  assert.equal(await directory.pollMetadata(), true);
  assert.deepEqual(keys(data.regions), ['7,7']);
  assert.equal(data.metadataWarning, 'w');
  assert.equal(directory.get('7,7'), undefined, 'the index follows reindex(), which the page calls');
  directory.reindex();
  assert.equal(directory.get('7,7').name, 'Seven');
  next = async () => { throw new Error('offline'); };
  assert.equal(await directory.pollMetadata(), true);
  assert.deepEqual([data.regions[0].online, data.regions[0].users], [null, null]);
  assert.match(data.metadataWarning, /unavailable/);
  // A load begun while the request was out wins over it.
  next = async () => { directory.beginLoad(); return {ok: true, json: async () => ({regions: [], metadataWarning: null})}; };
  assert.equal(await directory.pollMetadata(), false);
  assert.deepEqual(keys(data.regions), ['7,7']);
  // A sample map is polled by revision instead.
  data.sample = true;
  assert.equal(await directory.pollMetadata(), false);
  assert.equal(calls.length, 3);
  // A hidden page does not poll.
  data.sample = false;
  globalThis.document = {hidden: true};
  assert.equal(await directory.pollMetadata(), false);
  assert.equal(calls.length, 3);
});

test('the sample poll applies the changes since its revision to the regions in place', async t => {
  const {directory, data} = make({}, {sample: true, sampleRevision: 4, regions: [{x: 1, y: 1, name: 'A', online: true, users: 1}]});
  globalThis.document = {hidden: false};
  t.after(() => { delete globalThis.document; });
  const urls = [];
  const answer = {sampleRevision: 6, regionChanges: [{x: 1, y: 1, online: false, users: 0}, {x: 9, y: 9, online: true, users: 5}]};
  stub(t, 'fetch', async url => { urls.push(url); return {ok: true, json: async () => answer}; });
  assert.equal(await directory.pollSample(), true);
  assert.deepEqual(urls, ['api/regions?since=4']); // relative to the page (ADR 0089)
  assert.equal(data.sampleRevision, 6);
  assert.deepEqual([data.regions[0].online, data.regions[0].users], [false, 0]);
  answer.regionChanges = [];
  assert.equal(await directory.pollSample(), false);
});

test('the catalog fetch names the HTTP status when the server refuses', async t => {
  stub(t, 'fetch', async () => ({ok: false, status: 503}));
  await assert.rejects(fetchCatalog(), /Map catalog returned HTTP 503/);
});
