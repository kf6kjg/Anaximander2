import assert from 'node:assert/strict';
import test from 'node:test';
import {MultipleContentsPlugin, missingHooks} from './view3d-multicontent.js';

// A stand-in for three's Group and for the renderer's own parse, which leaves one scene per glb in tile.engineData.scene (as 0.5.5 does).
class Group { constructor() { this.children = []; this.matrixAutoUpdate = true; } add(child) { this.children.push(child); } }
class Renderer {
  constructor() { this.parsed = []; }
  registerPlugin() {}
  async parseTile(buffer, tile, extension, url, signal) { this.parsed.push({buffer, extension, url, signal, content: tile.internal?.anaxContent}); tile.engineData.scene = {from: new Uint8Array(buffer)[0]}; }
}
const tileWithContents = () => ({contents: [{uri: 'a.glb'}, {uri: 'b.glb'}, {uri: 'sub/c.glb'}], internal: {hasContent: false}, engineData: {scene: null}});
const make = (options = {}) => { const plugin = new MultipleContentsPlugin({Group, ...options}); const tiles = new Renderer(); plugin.init(tiles); return {plugin, tiles}; };

test('a tile with contents takes the first as its content, keeps the rest, and drops the field the renderer warns about', () => {
  const {plugin} = make();
  const tile = tileWithContents();
  plugin.preprocessNode(tile);
  assert.deepEqual(tile.content, {uri: 'a.glb'});
  assert.deepEqual(tile.internal, {hasContent: true, hasRenderableContent: true, hasUnrenderableContent: false, extraUris: ['b.glb', 'sub/c.glb']});
  assert.equal('contents' in tile, false);
  const plain = {content: {uri: 'x.glb'}, internal: {hasContent: true}};
  plugin.preprocessNode(plain);
  assert.deepEqual(plain, {content: {uri: 'x.glb'}, internal: {hasContent: true}}, 'a tile with one content is left alone');
  const none = {internal: {}, contents: []};
  plugin.preprocessNode(none);
  assert.deepEqual(none, {internal: {}, contents: []}, 'an empty list is not a tile of ours');
});

test('a tile whose internal state is missing fails loudly, not as a silent blank tile', () => {
  assert.throws(() => make().plugin.preprocessNode({contents: [{uri: 'a.glb'}]}), /no longer gives a tile \.internal/);
});

test('the extra contents ride in the main content URL as absolute, encoded addresses', () => {
  const {plugin} = make();
  const tile = tileWithContents();
  plugin.preprocessNode(tile);
  const url = plugin.preprocessURL('http://127.0.0.1:1/3d/a.glb', tile);
  assert.equal(url, 'http://127.0.0.1:1/3d/a.glb?x=' + ['http://127.0.0.1:1/3d/b.glb', 'http://127.0.0.1:1/3d/sub/c.glb'].map(encodeURIComponent).join(','));
  assert.equal(plugin.preprocessURL('http://127.0.0.1:1/3d/tileset.json', null), 'http://127.0.0.1:1/3d/tileset.json');
  assert.equal(plugin.preprocessURL('http://127.0.0.1:1/3d/x.glb', {internal: {}}), 'http://127.0.0.1:1/3d/x.glb');
});

test('fetchData leaves a plain URL to the renderer and fetches every content of a multiple one, in order', async () => {
  const requested = [];
  const fetch = async (url, options) => { requested.push([url, options]); return {ok: true, arrayBuffer: async () => Uint8Array.of(requested.length).buffer}; };
  const {plugin} = make({fetch});
  assert.equal(plugin.fetchData('http://h/3d/tileset.json', {}), null);
  const tile = tileWithContents();
  plugin.preprocessNode(tile);
  const options = {signal: 'S'};
  const result = await plugin.fetchData(plugin.preprocessURL('http://h/3d/a.glb', tile), options);
  assert.deepEqual(requested.map(([url]) => url), ['http://h/3d/a.glb', 'http://h/3d/b.glb', 'http://h/3d/sub/c.glb']);
  assert.ok(requested.every(([, given]) => given === options));
  assert.equal(result.multi.length, 3);
  const failing = make({fetch: async () => ({ok: false, status: 404})}).plugin;
  await assert.rejects(failing.fetchData('http://h/3d/a.glb?x=' + encodeURIComponent('http://h/3d/b.glb'), {}), /error code 404/);
});

test('parseTile leaves a single content to the renderer and parses each content of a multiple one into one group, terrain first', async () => {
  const {plugin, tiles} = make();
  assert.equal(plugin.parseTile(new ArrayBuffer(1), {}, 'glb', 'u', null), null);
  assert.equal(plugin.parseTile(null, {}, 'glb', 'u', null), null);
  const tile = tileWithContents();
  const buffers = [1, 2, 3].map(n => Uint8Array.of(n).buffer);
  await plugin.parseTile({multi: buffers}, tile, 'glb', 'http://h/3d/a.glb?x=b', 'SIGNAL');
  assert.deepEqual(tiles.parsed.map(p => [p.extension, p.url, p.signal]), Array(3).fill(['glb', 'http://h/3d/a.glb', 'SIGNAL']));
  const group = tile.engineData.scene;
  assert.ok(group instanceof Group && group.matrixAutoUpdate === false);
  assert.deepEqual(group.children, [{from: 1}, {from: 2}, {from: 3}]);
  // The page's model hook (ADR 0077) learns which content it is given: the terrain is 0.
  assert.deepEqual(tiles.parsed.map(p => p.content), [0, 1, 2]);
});

test('a tile dropped while it decodes leaves no half-built group', async () => {
  const {plugin, tiles} = make();
  const tile = tileWithContents();
  const signal = {aborted: true};
  await plugin.parseTile({multi: [new ArrayBuffer(1), new ArrayBuffer(1)]}, tile, 'glb', 'http://h/3d/a.glb?x=b', signal);
  assert.equal(tiles.parsed.length, 1, 'it stopped after the first');
  assert.equal(tile.engineData.scene && 'children' in tile.engineData.scene, false, 'no group was assembled');
});

test('the contract: a renderer without what the plugin uses is refused by name', () => {
  assert.deepEqual(missingHooks(new Renderer()), []);
  assert.deepEqual(missingHooks({registerPlugin() {}}), ['TilesRenderer.prototype.parseTile']);
  assert.deepEqual(missingHooks({}), ['TilesRenderer.registerPlugin', 'TilesRenderer.prototype.parseTile']);
  assert.throws(() => new MultipleContentsPlugin({Group}).init({registerPlugin() {}}), /ANAX_MULTIPLE_CONTENTS.*TilesRenderer\.prototype\.parseTile/);
});
