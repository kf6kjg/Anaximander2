// Headless browser acceptance with an owned map launcher, relay and Chrome profile.
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {once} from 'node:events';
import {createHash} from 'node:crypto';
import {mkdir, mkdtemp, readFile, rename, rm, stat, unlink, writeFile} from 'node:fs/promises';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {createInterface} from 'node:readline';
import {setTimeout as delay} from 'node:timers/promises';

const workspace = await mkdtemp(join(tmpdir(), 'anax-demo-browser-'));
const children = new Set();

function child(command, args, observeError) {
  const launched = spawn(command, args, {stdio: ['ignore', 'pipe', observeError ? 'pipe' : 'inherit']});
  if (observeError) {
    launched.stderr.pipe(process.stderr, {end: false});
    createInterface({input: launched.stderr}).on('line', observeError);
  }
  children.add(launched);
  return launched;
}

async function stop(process) {
  if (process.exitCode === null && process.signalCode === null) {
    const exited = once(process, 'exit');
    process.kill('SIGTERM');
    const timeout = setTimeout(() => process.kill('SIGKILL'), 8000);
    try { await exited; } finally { clearTimeout(timeout); }
  }
  children.delete(process);
}

async function ready(process, prefix) {
  let output = '';
  const lines = createInterface({input: process.stdout});
  const timeout = setTimeout(() => lines.close(), 45000);
  try {
    for await (const line of lines) {
      if (line.startsWith(prefix)) return line.slice(prefix.length);
      output += line + '\n';
    }
    throw new Error('Process did not announce its address.\n' + output);
  } finally {
    clearTimeout(timeout);
    lines.close();
    process.stdout.resume();
  }
}

async function until(check, label, ms = 12000) {
  const deadline = Date.now() + ms;
  do {
    const value = await check();
    if (value) return value;
    await delay(125);
  } while (Date.now() < deadline);
  throw new Error('Timed out waiting for ' + label);
}

async function channel(url) {
  const socket = new WebSocket(url);
  const pending = new Map(), events = [];
  let sequence = 0;
  await new Promise((ok, bad) => {
    socket.addEventListener('open', ok, {once: true});
    socket.addEventListener('error', bad, {once: true});
  });
  socket.addEventListener('message', ({data}) => {
    const message = JSON.parse(data);
    const reply = pending.get(message.id);
    if (!reply) { events.push(message); return; }
    pending.delete(message.id);
    if (message.error) reply.reject(new Error(message.error.message));
    else reply.resolve(message.result);
  });
  return {
    events,
    async call(method, params = {}) {
      const id = ++sequence;
      let rejectReply;
      const reply = new Promise((resolve, reject) => {
        pending.set(id, {resolve, reject});
        rejectReply = reject;
      });
      socket.send(JSON.stringify({id, method, params}));
      const timeout = setTimeout(() => rejectReply(new Error('Chrome did not answer ' + method)), 10000);
      try { return await reply; } finally { clearTimeout(timeout); pending.delete(id); }
    },
    close: () => socket.close(),
  };
}

// A tiny, valid 3D Tiles tileset in the renderer's shape (ADR 0058): grid-metre frame, identity root transform, per-tile
// translations, content-addressed .glb names. Two flat-coloured ramps stand in for two regions; the page needs no more.
function ramp(color, height, size = 256) {
  const positions = Buffer.alloc(48), indices = Buffer.alloc(12);
  [[0, 0, 0], [size, 0, 0], [size, height, -size], [0, height, -size]].forEach((p, i) => p.forEach((v, j) => positions.writeFloatLE(v, i * 12 + j * 4)));
  [0, 1, 2, 0, 2, 3].forEach((v, i) => indices.writeUInt16LE(v, i * 2));
  const json = Buffer.from(JSON.stringify({
    asset: {version: '2.0'}, extensionsUsed: ['KHR_materials_unlit'], scene: 0, scenes: [{nodes: [0]}], nodes: [{mesh: 0}],
    meshes: [{primitives: [{attributes: {POSITION: 0}, indices: 1, material: 0}]}],
    materials: [{pbrMetallicRoughness: {baseColorFactor: [...color, 1], metallicFactor: 0, roughnessFactor: 1}, doubleSided: true,
      extensions: {KHR_materials_unlit: {}}}],
    accessors: [{bufferView: 0, componentType: 5126, count: 4, type: 'VEC3', min: [0, 0, -size], max: [size, height, 0]},
      {bufferView: 1, componentType: 5123, count: 6, type: 'SCALAR'}],
    bufferViews: [{buffer: 0, byteOffset: 0, byteLength: 48, target: 34962}, {buffer: 0, byteOffset: 48, byteLength: 12, target: 34963}],
    buffers: [{byteLength: 60}],
  }));
  const padded = Buffer.concat([json, Buffer.alloc((4 - json.length % 4) % 4, 0x20)]);
  const bin = Buffer.concat([positions, indices]);
  const header = Buffer.alloc(12);
  header.write('glTF', 0, 'latin1');
  header.writeUInt32LE(2, 4);
  header.writeUInt32LE(12 + 8 + padded.length + 8 + bin.length, 8);
  const chunk = (type, data) => { const h = Buffer.alloc(8); h.writeUInt32LE(data.length, 0); h.write(type, 4, 'latin1'); return Buffer.concat([h, data]); };
  return Buffer.concat([header, chunk('JSON', padded), chunk('BIN\0', bin)]);
}

// A structure content in the renderer's shape (ADR 0060): an unlit mesh coloured per vertex (COLOR_0), here one closed box
// 56 m square and 60 m tall in the middle of the region, so it stands out of either ramp.
function block(color) {
  const corners = [];
  for (const up of [0, 60]) for (const [east, north] of [[100, 100], [156, 100], [156, 156], [100, 156]]) corners.push([east, up, -north]);
  // Counter-clockwise seen from outside in the y-up frame: bottom, top, then the four walls.
  const faces = [[0, 2, 1], [0, 3, 2], [4, 5, 6], [4, 6, 7], [0, 1, 5], [0, 5, 4], [1, 2, 6], [1, 6, 5], [2, 3, 7], [2, 7, 6], [3, 0, 4], [3, 4, 7]];
  const positions = Buffer.alloc(corners.length * 12), colors = Buffer.alloc(corners.length * 4), indices = Buffer.alloc(faces.length * 6);
  corners.forEach((p, i) => { p.forEach((v, j) => positions.writeFloatLE(v, i * 12 + j * 4)); [...color, 1].forEach((v, j) => colors.writeUInt8(Math.round(v * 255), i * 4 + j)); });
  faces.flat().forEach((v, i) => indices.writeUInt16LE(v, i * 2));
  const json = Buffer.from(JSON.stringify({
    asset: {version: '2.0'}, extensionsUsed: ['KHR_materials_unlit'], scene: 0, scenes: [{nodes: [0]}], nodes: [{mesh: 0}],
    meshes: [{primitives: [{attributes: {POSITION: 0, COLOR_0: 1}, indices: 2, material: 0}]}],
    materials: [{pbrMetallicRoughness: {baseColorFactor: [1, 1, 1, 1], metallicFactor: 0, roughnessFactor: 1}, doubleSided: true,
      extensions: {KHR_materials_unlit: {}}}],
    accessors: [{bufferView: 0, componentType: 5126, count: 8, type: 'VEC3', min: [100, 0, -156], max: [156, 60, -100]},
      {bufferView: 1, componentType: 5121, normalized: true, count: 8, type: 'VEC4'},
      {bufferView: 2, componentType: 5123, count: faces.length * 3, type: 'SCALAR'}],
    bufferViews: [{buffer: 0, byteOffset: 0, byteLength: 96, target: 34962}, {buffer: 0, byteOffset: 96, byteLength: 32, target: 34962},
      {buffer: 0, byteOffset: 128, byteLength: indices.length, target: 34963}],
    buffers: [{byteLength: 128 + indices.length}],
  }));
  const padded = Buffer.concat([json, Buffer.alloc((4 - json.length % 4) % 4, 0x20)]);
  const bin = Buffer.concat([positions, colors, indices]);
  const header = Buffer.alloc(12);
  header.write('glTF', 0, 'latin1');
  header.writeUInt32LE(2, 4);
  header.writeUInt32LE(12 + 8 + padded.length + 8 + bin.length, 8);
  const chunk = (type, data) => { const h = Buffer.alloc(8); h.writeUInt32LE(data.length, 0); h.write(type, 4, 'latin1'); return Buffer.concat([h, data]); };
  return Buffer.concat([header, chunk('JSON', padded), chunk('BIN\0', bin)]);
}

async function writeTileset(folder, regions) {
  await mkdir(folder, {recursive: true});
  const tiles = [];
  for (const {x, y, color, height, structure} of regions) {
    const bytes = ramp(color, height);
    const name = `1-${x}-${y}-${createHash('sha256').update(bytes).digest('hex').slice(0, 16)}.glb`;
    await writeFile(join(folder, name), bytes);
    const top = structure ? 60 : height;
    const half = top / 2 || 0.5;
    // Terrain first, then the structures, as separate contents of one node (3D Tiles 1.1 `contents`, ADR 0060).
    const contents = [{uri: name}];
    if (structure) {
      const shell = block(structure);
      const shellName = `1-${x}-${y}-structure-${createHash('sha256').update(shell).digest('hex').slice(0, 16)}.glb`;
      await writeFile(join(folder, shellName), shell);
      contents.push({uri: shellName});
    }
    tiles.push({names: contents.map(content => content.uri), transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, x * 256, y * 256, 0, 1], geometricError: 0,
      boundingVolume: {box: [128, 128, half, 128, 0, 0, 0, 128, 0, 0, 0, half]}, ...(contents.length > 1 ? {contents} : {content: contents[0]})});
  }
  const west = Math.min(...regions.map(r => r.x)) * 256, east = (Math.max(...regions.map(r => r.x)) + 1) * 256;
  const south = Math.min(...regions.map(r => r.y)) * 256, north = (Math.max(...regions.map(r => r.y)) + 1) * 256;
  const index = {asset: {version: '1.1'}, geometricError: 1024, root: {
    transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1], geometricError: 512, refine: 'REPLACE',
    boundingVolume: {box: [(west + east) / 2, (south + north) / 2, 30, (east - west) / 2, 0, 0, 0, (north - south) / 2, 0, 0, 0, 30]},
    children: tiles.map(({names, ...tile}) => tile)}};
  // Atomically, as the renderer does: a viewer sees the old index or the new one.
  await writeFile(join(folder, 'tileset.json.tmp'), JSON.stringify(index));
  await rename(join(folder, 'tileset.json.tmp'), join(folder, 'tileset.json'));
  return tiles.map(tile => tile.names);
}

// A two-level tileset: a coarse parent (zoom 2, 512 m square, geometricError 256) over two region tiles (zoom 1, error 0), the shape of
// the renderer's quadtree (ADR 0058). A view of the pair needs the leaves, and the parent is what shows until they arrive.
async function writeParentTileset(folder, {parent, leaves}) {
  await mkdir(folder, {recursive: true});
  const save = async (bytes, zoom, x, y) => {
    const name = `${zoom}-${x}-${y}-${createHash('sha256').update(bytes).digest('hex').slice(0, 16)}.glb`;
    await writeFile(join(folder, name), bytes);
    return name;
  };
  const translation = (x, y) => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, x, y, 0, 1];
  const parentName = await save(ramp(parent, 10, 512), 2, 1000, 1000);
  const leafNames = [];
  const children = [];
  for (const [index, color] of leaves.entries()) {
    const name = await save(ramp(color, 20), 1, 1000 + index, 1000);
    leafNames.push(name);
    children.push({transform: translation(index * 256, 0), geometricError: 0, content: {uri: name},
      boundingVolume: {box: [128, 128, 10, 128, 0, 0, 0, 128, 0, 0, 0, 10]}});
  }
  const index = {asset: {version: '1.1'}, geometricError: 1024, root: {
    transform: translation(0, 0), geometricError: 512, refine: 'REPLACE',
    boundingVolume: {box: [1000 * 256 + 256, 1000 * 256 + 128, 10, 256, 0, 0, 0, 128, 0, 0, 0, 10]},
    children: [{transform: translation(1000 * 256, 1000 * 256), geometricError: 256, content: {uri: parentName},
      boundingVolume: {box: [256, 128, 10, 256, 0, 0, 0, 128, 0, 0, 0, 10]}, children}]}};
  await writeFile(join(folder, 'tileset.json.tmp'), JSON.stringify(index));
  await rename(join(folder, 'tileset.json.tmp'), join(folder, 'tileset.json'));
  return {parentName, leafNames};
}

async function check3d() {
  // The engine is fetched, not committed (ADR 0059): say what to run rather than fail on 404s.
  try { await stat('eng/map-demo/vendor/cesium/Cesium.js'); } catch {
    throw new Error('CesiumJS is not in eng/map-demo/vendor/cesium. Run python3 eng/vendor-cesium.py (mise run test:demo:browser does it first).');
  }
  const root = join(workspace, 'maps3d');
  await mkdir(root, {recursive: true});
  const server = child('python3', ['-c', `
import sys
from pathlib import Path
sys.path.insert(0, 'eng')
from demo import MapSource, listen, sample_tile
root = Path(sys.argv[1])
for x in (1000, 1001):
    (root / f'map-1-{x}-1000-objects.png').write_bytes(sample_tile(1, x, 1000))
with listen(MapSource(root), 0, None) as server:
    print(f'Map demo: http://127.0.0.1:{server.server_port}', flush=True)
    server.serve_forever()
`, root]);
  const base = await ready(server, 'Map demo: ');
  const green = [0.2, 0.8, 0.3], orange = [0.95, 0.45, 0.05], blue = [0.1, 0.25, 0.95], magenta = [0.9, 0.1, 0.9], yellow = [0.95, 0.9, 0.1];
  const folder = join(root, '3d');
  // Region (1001, 1000) has two contents: its terrain and a structure block (ADR 0060).
  const names = await writeTileset(folder, [{x: 1000, y: 1000, color: green, height: 20},
    {x: 1001, y: 1000, color: orange, height: 40, structure: magenta}]);
  // A separate Chrome with software WebGL: the 2D checks run with the GPU off.
  const profile = join(workspace, 'chrome3d');
  const gl = child(process.env.ANAX_DEMO_CHROME || 'google-chrome', ['--headless', '--no-first-run', '--disable-background-networking',
    '--disable-component-update', '--disable-default-apps', '--enable-unsafe-swiftshader', '--use-angle=swiftshader',
    '--remote-debugging-port=0', '--user-data-dir=' + profile, 'about:blank']);
  let page;
  try {
    const port = await until(async () => {
      try { return (await readFile(join(profile, 'DevToolsActivePort'), 'utf8')).split('\n')[0]; }
      catch (error) { if (error.code !== 'ENOENT') throw error; }
    }, 'Chrome with WebGL');
    const targets = await fetch(`http://127.0.0.1:${port}/json/list`).then(response => response.json());
    page = await channel(targets.find(target => target.type === 'page').webSocketDebuggerUrl);
    await page.call('Runtime.enable');
    await page.call('Network.enable');
    await page.call('Log.enable');
    await page.call('Emulation.setDeviceMetricsOverride', {width: 1150, height: 800, deviceScaleFactor: 1, mobile: false});
    const evaluate = async expression => {
      const result = await page.call('Runtime.evaluate', {expression, returnByValue: true, awaitPromise: true});
      if (result.exceptionDetails) throw new Error(JSON.stringify(result.exceptionDetails));
      return result.result.value;
    };
    const field = name => evaluate(`document.body?.dataset.${name}`);
    const goto = async (url, ready) => {
      await page.call('Page.navigate', {url});
      await until(async () => await evaluate('location.href') === new URL(url).href && await evaluate(ready), url, 90000);
    };
    const responses = () => page.events.filter(event => event.method === 'Network.responseReceived').map(event => event.params.response);
    const pixels = async () => {
      const shot = await page.call('Page.captureScreenshot', {format: 'png'});
      return evaluate(`(async () => {
        const bitmap = await createImageBitmap(new Blob([Uint8Array.from(atob('${shot.data}'), c => c.charCodeAt(0))], {type: 'image/png'}));
        const canvas = new OffscreenCanvas(bitmap.width, bitmap.height);
        const context = canvas.getContext('2d');
        context.drawImage(bitmap, 0, 0);
        const {data} = context.getImageData(0, 0, bitmap.width, bitmap.height);
        let green = 0, orange = 0, blue = 0, magenta = 0, yellow = 0;
        for (let i = 0; i < data.length; i += 4) {
          const [r, g, b] = [data[i], data[i + 1], data[i + 2]];
          if (g > r + 60 && g > b + 60) green++;
          if (r > g + 60 && g > b + 25) orange++;
          if (b > r + 80 && b > g + 50) blue++;
          if (r > g + 100 && b > g + 100) magenta++;
          if (r > 180 && g > 180 && b < r - 80) yellow++;
        }
        return {green, orange, blue, magenta, yellow};
      })()`);
    };

    // A position in Leaflet opens the same position in 3D and the other way round.
    await goto(base + '/#x=256300&y=256128&zoom=-0.25&destination=1000,1000,44,55,66', "String(document.querySelector('#map-subtitle')?.textContent).includes('regions')");
    const toThree = await evaluate(`document.querySelector('#viewer-links a[href^="/3d"]').href`);
    assert.match(toThree, /\/3d#x=256300\.0000&y=256128\.0000&zoom=-0\.250000&destination=1000%2C1000%2C44%2C55%2C66$/);
    await evaluate(`document.querySelector('#viewer-links a[href^="/3d"]').click()`);
    await until(async () => await evaluate("location.pathname === '/3d'") && await field('ready') === 'true', '3D page', 90000);
    const view = JSON.parse(await evaluate('JSON.stringify(anax3d.getView())'));
    assert.ok(Math.abs(view.x - 256300) < 1e-6 && Math.abs(view.y - 256128) < 1e-6, JSON.stringify(view));
    const toLeaflet = new URL(await evaluate("document.querySelector('#viewer-links a:not([aria-current])').href"));
    assert.equal(toLeaflet.pathname, '/');
    const back = new URLSearchParams(toLeaflet.hash.slice(1));
    assert.ok(Math.abs(Number(back.get('x')) - 256300) < 1e-3 && Math.abs(Number(back.get('y')) - 256128) < 1e-3);
    assert.ok(Math.abs(Number(back.get('zoom')) + 0.25) < 1e-3, back.get('zoom'));
    assert.equal(back.get('destination'), '1000,1000,44,55,66');

    // The tileset loads and its tiles render: both regions' colours are on screen and nothing failed.
    await until(async () => Number(await field('tilesLoaded')) >= 2, 'both region tiles', 90000);
    await until(async () => { const seen = await pixels(); return seen.green > 500 && seen.orange > 500 && seen.magenta > 500 && seen; },
      'both regions and the structure content drawn', 60000);
    assert.equal(await field('tilesFailed'), '0');
    // The first load's indicator is gone once the view's tiles are in (it is shown while they are outstanding, below).
    await until(() => evaluate("document.getElementById('load-progress').hidden"), 'the load indicator to clear after the first load');
    assert.equal(await field('allTilesLoaded'), 'true');
    const index = responses().find(response => response.url.endsWith('/3d/tileset.json'));
    assert.equal(index.status, 200);
    assert.equal(index.headers['Cache-Control'] ?? index.headers['cache-control'], 'no-cache');
    const tile = responses().find(response => response.url.endsWith('.glb'));
    assert.equal(tile.mimeType, 'model/gltf-binary');
    assert.equal(tile.headers['Cache-Control'] ?? tile.headers['cache-control'], 'public, max-age=31536000, immutable');
    assert.deepEqual(responses().filter(response => response.status >= 400).map(response => response.url), []);

    // Orbit, pan and zoom move the view.
    const before = JSON.parse(await evaluate('JSON.stringify(anax3d.getView())'));
    const mouse = (type, x, y, button = 'left', buttons = 1) =>
      page.call('Input.dispatchMouseEvent', {type, x, y, button, buttons, clickCount: 1});
    const drag = async (from, to, button, buttons) => {
      await mouse('mouseMoved', ...from, 'none', 0);
      await mouse('mousePressed', ...from, button, buttons);
      for (let step = 1; step <= 8; step++) await mouse('mouseMoved', from[0] + (to[0] - from[0]) * step / 8, from[1] + (to[1] - from[1]) * step / 8, button, buttons);
      await mouse('mouseReleased', ...to, button, 0);
    };
    await drag([575, 400], [675, 440], 'left', 1);
    const orbited = JSON.parse(await evaluate('JSON.stringify(anax3d.getView())'));
    assert.ok(orbited.heading !== before.heading && orbited.pitch < before.pitch, JSON.stringify([before, orbited]));
    assert.equal(orbited.x, before.x);
    await drag([575, 400], [515, 400], 'right', 2);
    const panned = JSON.parse(await evaluate('JSON.stringify(anax3d.getView())'));
    assert.ok(Math.hypot(panned.x - orbited.x, panned.y - orbited.y) > 10, JSON.stringify([orbited, panned]));
    await page.call('Input.dispatchMouseEvent', {type: 'mouseWheel', x: 575, y: 400, deltaX: 0, deltaY: -300});
    const zoomed = JSON.parse(await evaluate('JSON.stringify(anax3d.getView())'));
    assert.ok(zoomed.range < panned.range, JSON.stringify([panned, zoomed]));
    await until(async () => (await pixels()).green > 0, 'tiles still drawn after orbit');
    const movedLink = new URLSearchParams(new URL(await evaluate("document.querySelector('#viewer-links a:not([aria-current])').href")).hash.slice(1));
    assert.ok(Math.abs(Number(movedLink.get('x')) - zoomed.x) < 1e-3);
    assert.ok(Number(movedLink.get('zoom')) > Number(back.get('zoom')));
    assert.equal(await evaluate("document.getElementById('extension-panel').hidden && document.getElementById('extension-panel').childElementCount"), 0);
    assert.equal(await evaluate('typeof anax3d.gridToWorld + typeof anax3d.setView'), 'functionfunction');

    // A long-lived page reloads the index and rebuilds the tileset, so it never meets a file that retention removed.
    const rebuilt = base + '/3d?reload=1#x=256256&y=256128&zoom=-0.25';
    await goto(rebuilt, "document.body?.dataset.ready === 'true'");
    await until(async () => { const seen = await pixels(); return seen.orange > 500 && seen.magenta > 500; }, 'the orange region and its structure before the change', 60000);
    assert.equal(await field('tilesetReloads'), '0');
    const [, [orangeName, magentaName]] = names;
    assert.match(magentaName, /^1-1001-1000-structure-[0-9a-f]{16}\.glb$/);
    // Both contents of the node change: a new terrain and a new structure, and the superseded files go.
    const next = await writeTileset(folder, [{x: 1000, y: 1000, color: green, height: 20}, {x: 1001, y: 1000, color: blue, height: 40, structure: yellow}]);
    await unlink(join(folder, orangeName));      // retention has ended for the superseded tiles
    await unlink(join(folder, magentaName));
    assert.ok(!next.flat().includes(orangeName) && !next.flat().includes(magentaName));
    await until(async () => Number(await field('tilesetReloads')) >= 1, 'the page to reload the index', 30000);
    let last;
    await until(async () => {
      const seen = last = await pixels();
      return seen.blue > 500 && seen.yellow > 500 && seen.orange * 20 < seen.blue && seen.magenta * 20 < seen.yellow && seen;
    }, 'the new contents drawn and the old ones gone', 60000).catch(error => { throw new Error(`${error.message}: ${JSON.stringify(last)}`); });
    assert.equal(await field('tilesFailed'), '0');
    const failures = responses().filter(response => response.status >= 400).map(response => response.status + ' ' + response.url);
    assert.deepEqual(failures, []);
    const revalidated = responses().filter(response => response.url.endsWith('/3d/tileset.json'));
    assert.ok(revalidated.length >= 3, 'the index was fetched again');
    assert.equal(await field('tilesetRevision'), '2', 'polls of an unchanged index rebuild nothing');
    assert.equal(page.events.filter(event => event.method === 'Runtime.exceptionThrown').length, 0);
    const logged = page.events.filter(event => event.method === 'Log.entryAdded' && ['error', 'warning'].includes(event.params.entry.level));
    assert.deepEqual(logged.map(event => event.params.entry.text), []);

    // Progressive loading and the load indicator (ADR 0059): the page places its view before the tileset has any tile, so a coarse parent
    // draws while its leaves are still in flight, the indicator shows the work outstanding, and both clear once the leaves arrive.
    const {parentName, leafNames} = await writeParentTileset(folder, {parent: yellow, leaves: [green, blue]});
    await page.call('Fetch.enable', {patterns: [{urlPattern: '*/3d/1-*', requestStage: 'Request'}]});
    const paused = () => page.events.filter(event => event.method === 'Fetch.requestPaused');
    const bar = expression => evaluate(`(() => { const bar = document.getElementById('load-progress'); return ${expression}; })()`);
    await goto(base + '/3d?reload=600#x=256256&y=256128&zoom=-0.25', "document.body?.dataset.ready === 'true'");
    await until(async () => paused().length >= 2, 'both leaf requests to be held');
    await until(async () => (await pixels()).yellow > 500, 'the parent drawn while its leaves are in flight', 60000);
    const coarse = await pixels();
    // (A few stray edge pixels of the parent's ramp can pass for a leaf's colour; a leaf drawn would be tens of thousands.)
    assert.ok(coarse.green < 500 && coarse.blue < 500 && coarse.yellow > 20 * (coarse.green + coarse.blue), 'no leaf is drawn before its content arrived: ' + JSON.stringify(coarse));
    assert.ok(responses().some(response => response.url.includes('/3d/' + parentName)), 'the parent was fetched');
    assert.notEqual(await field('initialTilesLoaded'), 'true', 'the parent drew before the first view had all its tiles');
    assert.equal(await field('ready'), 'true', 'the page was ready (view placed, tileset added) without waiting for the leaves');
    assert.equal(await bar('bar.hidden'), false, 'the indicator is showing while tiles are outstanding');
    assert.equal(await bar("bar.getAttribute('role') + '|' + bar.getAttribute('aria-label')"), 'progressbar|3D map loading');
    assert.match(await bar("bar.getAttribute('aria-valuetext')"), /^Loading 3D tiles: \d+ done, \d+ requested/);
    assert.ok(Number(await bar("bar.getAttribute('aria-valuenow')")) < 100);
    assert.match(await bar("document.getElementById('load-text').textContent"), /Loading 3D tiles/);
    assert.equal(await field('tilesBusy'), 'true');
    assert.ok(Number(await field('tilesPending')) >= 2);
    assert.equal(await evaluate("document.getElementById('load-status').textContent"), 'Loading 3D tiles');
    // Let the leaves through: they replace the parent, the indicator clears and says so once.
    for (const event of paused()) await page.call('Fetch.continueRequest', {requestId: event.params.requestId});
    await page.call('Fetch.disable');
    await until(async () => { const seen = last = await pixels(); return seen.green > 500 && seen.blue > 500 && seen.yellow * 20 < seen.green && seen; },
      'the leaves drawn in place of the parent', 60000).catch(error => { throw new Error(`${error.message}: ${JSON.stringify(last)}`); });
    await until(() => bar('bar.hidden'), 'the load indicator to clear');
    assert.equal(await field('tilesBusy'), 'false');
    assert.equal(await field('allTilesLoaded'), 'true');
    assert.equal(await field('initialTilesLoaded'), 'true');
    assert.equal(await evaluate("document.getElementById('load-status').textContent"), '3D tiles loaded');
    assert.equal(await field('tilesFailed'), '0');
    assert.ok(leafNames.every(name => responses().some(response => response.url.includes('/3d/' + name))));
    assert.equal(page.events.filter(event => event.method === 'Runtime.exceptionThrown').length, 0);

    // Camera presets: a named preset and a custom camera put the camera exactly at the recorded eye with the viewer's 60 degree
    // vertical field of view; a bad name changes nothing and says so.
    const cameraState = `(() => {
      const {Cesium, widget, gridToWorld} = anax3d, camera = widget.camera;
      const spec = anax3dPresets.find(document.body.dataset.preset) ?? {region: [1001, 1000], eye: [128, 128, 300]};
      const want = gridToWorld(spec.region[0] * 256 + spec.eye[0], spec.region[1] * 256 + spec.eye[1], spec.eye[2]);
      return {eyeError: Cesium.Cartesian3.distance(camera.positionWC, want), fovy: camera.frustum.fovy * 180 / Math.PI,
        preset: document.body.dataset.preset};
    })()`;
    await goto(base + '/3d?camera=1001,1000,128,128,300,0,90', "document.body?.dataset.preset === 'custom'");
    const custom = await evaluate(cameraState);
    assert.ok(custom.eyeError < 0.01 && Math.abs(custom.fovy - 60) < 1e-6, JSON.stringify(custom));
    await until(async () => (await pixels()).blue > 500, 'the blue region seen from straight above');
    await goto(base + '/3d?preset=water-p30', "document.body?.dataset.preset === 'water-p30'");
    const named = await evaluate(cameraState);
    assert.ok(named.eyeError < 0.01 && Math.abs(named.fovy - 60) < 1e-6, JSON.stringify(named));
    const heading = await evaluate('anax3d.getView().heading');
    assert.ok(Math.abs(heading - Math.PI / 2) < 1e-9, 'water-p30 looks east');
    // A different canvas shape keeps the vertical field of view.
    await page.call('Emulation.setDeviceMetricsOverride', {width: 900, height: 900, deviceScaleFactor: 1, mobile: false});
    await until(async () => { await evaluate('anax3d.widget.resize(); anax3d.scene.requestRender()'); return Math.abs((await evaluate(cameraState)).fovy - 60) < 1e-6; }, 'the field of view to hold at a square canvas');
    await page.call('Emulation.setDeviceMetricsOverride', {width: 1150, height: 800, deviceScaleFactor: 1, mobile: false});
    await goto(base + '/3d?preset=nowhere', "document.body?.dataset.preset === 'invalid'");
    console.log('The 3D page placed its camera from a named preset and from a custom camera, at the recorded eye and the 60 degree vertical field of view, and refused an unknown preset.');
    console.log('The 3D page loaded a tileset with a two-content node (terrain and structures), drew its region tiles in software WebGL, orbited, ' +
      'panned and zoomed, linked positions both ways with the 2D viewers, rebuilt its tileset after the index changed and both superseded ' +
      'contents were removed, and drew a coarse parent before its held-back leaves, with a load indicator that showed and then cleared, ' +
      'with no failed request.');
  } finally {
    page?.close();
    await stop(gl);
  }
}

if (process.argv.includes('--only-3d')) {
  // Development shortcut: just the 3D page checks, without the 2D suite.
  try { await check3d(); } finally {
    for (const process of [...children].reverse()) await stop(process);
    await rm(workspace, {recursive: true, force: true, maxRetries: 5});
  }
  process.exit(0);
}

const chrome = child(process.env.ANAX_DEMO_CHROME || 'google-chrome', [
  '--headless', '--disable-gpu', '--no-first-run', '--disable-background-networking',
  '--disable-component-update', '--disable-default-apps', '--remote-debugging-port=0',
  '--user-data-dir=' + join(workspace, 'chrome'), 'about:blank',
]);
let tab, browser;
try {
  const port = await until(async () => {
    try { return (await readFile(join(workspace, 'chrome', 'DevToolsActivePort'), 'utf8')).split('\n')[0]; }
    catch (error) { if (error.code !== 'ENOENT') throw error; }
  }, 'Chrome');
  const devtools = 'http://127.0.0.1:' + port;
  const list = () => fetch(devtools + '/json/list').then(response => response.json());
  const version = await fetch(devtools + '/json/version').then(response => response.json());
  browser = await channel(version.webSocketDebuggerUrl);
  const first = (await list()).find(target => target.type === 'page');
  tab = await channel(first.webSocketDebuggerUrl);
  await tab.call('Runtime.enable');
  await tab.call('Network.enable');

  async function js(expression, session = tab) {
    const result = await session.call('Runtime.evaluate', {expression, returnByValue: true, awaitPromise: true});
    if (result.exceptionDetails) throw new Error(JSON.stringify(result.exceptionDetails));
    return result.result.value;
  }
  const find = selector => 'document.querySelector(' + JSON.stringify(selector) + ')';
  const read = (selector, prop = 'textContent', session = tab) => js(find(selector) + '?.' + prop, session);
  const click = selector => js(find(selector) + '.click()');
  const live = () => until(async () => await read('#live-status') === 'Live', 'live subscriber');
  const navigate = async url => {
    await tab.call('Page.navigate', {url});
    const expected = new URL(url).href;
    await until(async () => await js('location.href') === expected &&
      String(await read('#map-subtitle')).includes('regions'), url);
  };
  const switchLink = '#viewer-links a:not([aria-current])';
  const camera = (selector, session) => read(selector, 'href', session).then(href => new URL(href).hash);
  async function checkRapidLeafletZoomOut() {
    const peak = await js(`(() => {
      const prototype = L.GridLayer.prototype;
      const tileRange = prototype._pxBoundsToTileRange;
      let peak = 0;
      // Fail before queuing tiles if the viewer regresses to shrinking its canvases.
      prototype._pxBoundsToTileRange = function(bounds) {
        const range = tileRange.call(this, bounds);
        const count = (range.max.x - range.min.x + 1) * (range.max.y - range.min.y + 1);
        peak = Math.max(peak, count);
        if (count > 128) throw Error('Excessive Leaflet tile allocation: ' + count);
        return range;
      };
      try {
        const map = document.querySelector('#map');
        const rect = map.getBoundingClientRect();
        for (let i = 0; i < 80; i++) map.dispatchEvent(new WheelEvent('wheel', {
          bubbles: true, cancelable: true, deltaY: 40,
          clientX: rect.left + rect.width / 2, clientY: rect.top + rect.height / 2,
        }));
      } finally {
        prototype._pxBoundsToTileRange = tileRange;
      }
      return peak;
    })()`);
    assert.ok(peak > 0 && peak <= 36, `Peak tile range during zoom-out: ${peak}`);
    const zoom = async () => Number(new URLSearchParams((await camera(switchLink)).slice(1)).get('zoom'));
    assert.equal(await zoom(), -10);
    assert.ok(await js("document.querySelectorAll('#map .leaflet-tile').length < 128"));
    await click('#fit');
    assert.ok(await zoom() > -10);
    return peak;
  }
  const status = () => js(`(() => {
    const canvas = ${find('#activity')};
    if (canvas.hidden) return null;
    const {data} = canvas.getContext('2d').getImageData(0, 0, canvas.width, canvas.height);
    let people = 0, bots = 0, hash = 0, activity = 0;
    for (let i = 0; i < data.length; i += 4) {
      if (data[i + 3]) activity++;
      if (data[i] === 150 && data[i + 1] === 235 && data[i + 2] === 107 && data[i + 3] === 255) {
        people++; hash += i;
      }
      if (data[i] === 245 && data[i + 1] === 164 && data[i + 2] === 177 && data[i + 3] === 255) bots++;
    }
    return {people, bots, hash, activity};
  })()`);

  if (process.argv.includes('--sprites')) {
    let renderStarts;
    const demo = child('python3', ['eng/demo.py', '--sample', '--live', '--sprites', '--port', '0'], line => {
      const match = /^ANAX_SPRITE_RENDER_STARTS=(\d+)$/.exec(line);
      if (match) renderStarts = Number(match[1]);
    });
    const base = await ready(demo, 'Map demo: ');
    const settings = await fetch(base + '/api/demo').then(response => response.json());
    assert.equal(new URL(settings.live.sprites).pathname, '/live/v1/sprites');
    assert.deepEqual(Object.keys(settings.live).sort(), ['focus', 'sprites', 'synthetic', 'url']);
    const resolution = (deviceScaleFactor) => tab.call('Emulation.setDeviceMetricsOverride',
      {width: 1150, height: 850, deviceScaleFactor, mobile: false});
    await resolution(1);
    await navigate(base);
    await js(`(() => {
      const draw = CanvasRenderingContext2D.prototype.drawImage;
      window.renderedSprites = [];
      CanvasRenderingContext2D.prototype.drawImage = function(image, x, y, w, h) {
        if (this.canvas.id === 'activity' && typeof OffscreenCanvas === 'function' && image instanceof OffscreenCanvas) {
          window.spriteShadows = (window.spriteShadows || 0) + 1;
          window.shadowAlpha = this.globalAlpha;
        }
        if (this.canvas.id === 'activity' && image instanceof ImageBitmap) {
          const {a, b} = this.getTransform();
          const point = {width: image.width, height: image.height, x, y, w, h, yaw: Math.atan2(b, a)};
          if (JSON.stringify(point) !== JSON.stringify(window.renderedSprites.at(-1))) window.renderedSprites.push(point);
          if (window.renderedSprites.length > 500) window.renderedSprites.shift();
        }
        return draw.apply(this, arguments);
      };
    })()`);
    await live();
    await click('#show-live');
    const sprite = () => js('window.renderedSprites.find(p => p.width === 8 && p.height === 12)');
    const truck = await until(sprite, 'server-rendered truck in the Leaflet canvas', 80000);
    assert.ok(Math.abs(-truck.x / truck.w - .40625) < .001);
    assert.ok(Math.abs(-truck.y / truck.h - 7 / 12) < .001);
    await until(() => js('window.spriteShadows > 0'), 'a ground shadow under the server sprite');
    const shadowAlpha = await js('window.shadowAlpha');
    assert.ok(shadowAlpha > 0 && shadowAlpha < 1, `the ground shadow darkens without blacking out (${shadowAlpha})`);
    await until(() => js(`window.renderedSprites.some(p => p.width === 8 && p.height === 12 &&
      Math.abs(p.yaw - ${truck.yaw}) > .15)`), 'server sprite rotates independently of its raster', 25000);
    await resolution(2);
    await click('#zoom-in');
    await until(() => js(`window.renderedSprites.some(p => p.width === 8 && p.height === 12 && p.w > ${truck.w})`),
      'zoom magnifies the same sprite pixels');
    const requests = tab.events.filter(event => event.method === 'Network.responseReceived' &&
      event.params.response.url.startsWith(settings.live.sprites + '/'));
    const readySprite = requests.find(event => event.params.response.status === 200)?.params.response;
    assert.equal(readySprite?.mimeType, 'image/png');
    assert.equal(await fetch(readySprite.url).then(response => response.headers.get('Cache-Control')), 'no-store');
    await navigate(base + '/classic');
    await live();
    assert.equal(await read('#activity-label'), 'People');
    await stop(demo);
    await assert.rejects(fetch(readySprite.url));
    assert.ok(renderStarts > 0, 'Anax reported actual render starts on shutdown');
    console.log(`Leaflet drew an Anax-rendered 8 × 12 px truck with its off-center pivot and ground shadow, changed yaw, and reused its source dimensions at higher zoom and display density. Anax started ${renderStarts} sprite renders during the run.`);
  }

  const demo = child('python3', ['eng/demo.py', '--sample', '--live', '--port', '0']);
  const base = await ready(demo, 'Map demo: ');
  const {live: source} = await fetch(base + '/api/demo').then(response => response.json());
  assert.equal(source.synthetic, true);
  await tab.call('Emulation.setDeviceMetricsOverride', {width: 1150, height: 850, deviceScaleFactor: 1, mobile: false});
  await navigate(base);
  const liveZoomTiles = await checkRapidLeafletZoomOut();
  await js(`(() => {
    const context = CanvasRenderingContext2D.prototype;
    const drawImage = context.drawImage;
    window.syntheticSprites = {};
    context.drawImage = function(image, ...args) {
      if (this.canvas.id === 'activity' && image.width <= 64) {
        const id = image.width + 'x' + image.height;
        (window.syntheticSprites[id] ??= new Set()).add(Math.round(this.getTransform().b * 100));
      }
      return drawImage.call(this, image, ...args);
    };
  })()`);
  await live();
  await click('#show-live');
  await until(() => js("syntheticSprites['10x10']?.size > 1 && syntheticSprites['8x16']?.size > 1"),
    'native-density crate and truck rotating');
  const regionListBefore = await read('#regions');
  await until(async () => await read('#regions') !== regionListBefore, 'synthetic region status or count change');
  await click('.region[data-key="1000,1001"]');
  await js(`const altitude = ${find('#local-z')}; altitude.value = 375; altitude.dispatchEvent(new Event('input'));`);
  const saved = await camera(switchLink);
  assert.match(saved, /destination=1000%2C1001%2C128%2C128%2C375/);
  assert.match(await read('#handoff-status'), /sample/i);

  const layerControls = ['#grid-toggle', '#labels-toggle', '#activity-toggle'];
  const layers = session => Promise.all(layerControls.map(selector => read(selector, 'checked', session)));
  assert.deepEqual(await layers(tab), [true, true, true]);
  for (const selector of layerControls) await click(selector);

  // An ordinary viewer link opens at the same location in an independent tab.
  const other = await browser.call('Target.createTarget', {url: await read(switchLink, 'href')});
  const opened = await until(async () => (await list()).find(target => target.id === other.targetId), 'second viewer tab');
  const second = await channel(opened.webSocketDebuggerUrl);
  try {
    await second.call('Emulation.setDeviceMetricsOverride', {width: 1150, height: 850, deviceScaleFactor: 1, mobile: false});
    await until(async () => await read('#local-z', 'value', second) === '375', 'destination in new tab');
    assert.equal(saved, await camera(switchLink, second));
    assert.equal(await js('typeof window.L', second), 'undefined');
    assert.equal(await read('#activity-toggle', 'checked', second), false);
    assert.equal(await js(`['.layers', '#show-live', '#fit', '.live-legend', '.map-footer'].every(selector =>
      !document.querySelector(selector).getClientRects().length)`, second), true);
    await click('#grid-toggle');
    await click('#labels-toggle');
    await js(find('#activity-toggle') + '.click()', second);
    await until(() => read('#activity-toggle', 'checked'), 'activity setting to sync to Leaflet');
    await until(() => js('document.hidden'), 'the original tab to become hidden');
  } finally {
    second.close();
    await browser.call('Target.closeTarget', {targetId: other.targetId});
  }
  await until(async () => !await js('document.hidden'), 'the original tab to resume');
  await live();

  await click(switchLink);
  await until(() => js("location.pathname === '/classic'"), 'Classic route');
  await live();
  assert.equal(saved, await camera(switchLink));
  assert.equal(await read('#local-z', 'value'), '375');
  assert.equal(await read('#activity-label'), 'People');
  await until(async () => (await status())?.people, 'Classic people markers');
  assert.equal((await status()).bots, 0);
  await js(find(switchLink) + '.focus()');
  await tab.call('Input.dispatchKeyEvent', {type: 'keyDown', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13});
  await tab.call('Input.dispatchKeyEvent', {type: 'keyUp', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13});
  await until(async () => await js("location.pathname === '/'") &&
    await read('#local-z', 'value') === '375', 'keyboard navigation back to Leaflet');
  assert.equal(saved, await camera(switchLink));
  assert.doesNotMatch(await read('.live-legend'), /emitters/i);
  const firstDot = await until(async () => { const sample = await status(); return sample?.people && sample.bots && sample; },
    'separate person and bot markers', 18000);
  await until(async () => { const sample = await status(); return sample.people && sample.hash !== firstDot.hash; }, 'avatar movement', 18000);
  await until(async () => { const sample = await status(); return sample.bots && !sample.people; }, 'person opt-out', 18000);

  await tab.call('Emulation.setDeviceMetricsOverride', {width: 390, height: 844, deviceScaleFactor: 2, mobile: true});
  assert.equal(await js('document.documentElement.scrollWidth <= innerWidth'), true);
  assert.equal(await js(`${find(switchLink)}.getBoundingClientRect().width > 0`), true);
  await click('#close-selection');
  await navigate(base);
  await navigate(base + '/classic#x=256384&y=256384&zoom=-4');
  await live();
  assert.equal((await status()).activity, 0);
  assert.equal(await read('#live-quality'), '');
  await navigate(base + '/#x=256384&y=256384&zoom=-4');
  await live();
  await until(async () => /density/.test(await read('#live-quality')), 'overview aggregation');
  assert.ok((await status()).activity);

  // A second launcher takes an explicit endpoint from a separately started relay.
  const plain = child('python3', ['eng/demo.py', '--sample', '--relay-url', source.url, '--port', '0']);
  const external = await ready(plain, 'Map demo: ');
  for (const pathname of ['/', '/classic']) {
    await navigate(external + pathname);
    await live();
    assert.equal(await read('#live-source'), 'Configured relay');
  }
  await stop(demo);
  await until(async () => ['Connecting', 'Disconnected'].includes(await read('#live-status')), 'relay outage');
  const relay = new URL(source.url);
  await assert.rejects(fetch('http://' + relay.host + '/health/live'));
  await click(switchLink);
  await until(() => js("location.pathname === '/'"), 'Leaflet navigation during outage');
  await until(async () => String(await read('#map-subtitle')).includes('regions'), 'raster after outage');

  const scaled = child('python3', ['eng/demo.py', '--sample-regions', '10000', '--port', '0']);
  const scaledUrl = await ready(scaled, 'Map demo: ');
  const mapResponse = await fetch(scaledUrl + '/api/map');
  const largeJson = await mapResponse.text();
  const largeCatalog = JSON.parse(largeJson);
  assert.equal(largeCatalog.regions.length, 10000);
  assert.equal(largeCatalog.regions.at(-1).name, 'Pelican 100-100');
  console.log(`10,000-region catalog is ${(Buffer.byteLength(largeJson) / 1e6).toFixed(2)} MB uncompressed.`);
  for (const pathname of ['/', '/classic']) {
    const mobile = pathname === '/classic';
    await tab.call('Emulation.setDeviceMetricsOverride',
      {width: mobile ? 390 : 1150, height: 844, deviceScaleFactor: 2, mobile});
    const scrollOffset = mobile ? 'scrollLeft' : 'scrollTop';
    const scrollExtent = mobile ? 'scrollWidth' : 'scrollHeight';
    await navigate(scaledUrl + pathname);
    assert.equal(await read('#region-count'), mobile ? '0' : '10,000');
    const searchMs = await js(`(() => {
      const start = performance.now();
      const input = document.querySelector('#search');
      input.value = 'Pelican 100-100';
      input.dispatchEvent(new Event('input'));
      document.querySelector('#search-form').requestSubmit();
      return performance.now() - start;
    })()`);
    assert.match(await read('#selection-title'), /Pelican 100-100/);
    await js(`(() => {
      const input = document.querySelector('#search');
      input.value = ${mobile ? "'Pelican'" : "''"};
      input.dispatchEvent(new Event('input'));
      if (${mobile}) document.querySelector('#search-form').requestSubmit();
      const list = document.querySelector('#regions');
      list.${scrollOffset} = list.${scrollExtent};
    })()`);
    const lastRow = '.region-list-row[aria-posinset="10000"]';
    await until(() => js(find(lastRow) + " !== null"),
      'scroll to region 10,000');
    const rowCount = await js("document.querySelectorAll('.region').length");
    assert.ok(rowCount < 32, rowCount);
    const offset = await read('#regions', scrollOffset);
    await delay(2500);
    assert.equal(await read('#regions', scrollOffset), offset);
    assert.ok(await js(find(lastRow) + " !== null"));
    console.log(`${pathname} search and selection took ${searchMs.toFixed(1)} ms with ${rowCount} mounted rows.`);
  }

  const named = child('python3', ['-c', `
import sys
from pathlib import Path
from types import SimpleNamespace
sys.path.insert(0, 'eng')
from demo import MapSource, listen, sample_tile
root = Path(sys.argv[1])
name = 'Map Lab Matériaux 🎨'
(root / 'map-1-0-0-objects.png').write_bytes(sample_tile(1, 1000, 1000))
metadata = SimpleNamespace(read=lambda: dict(regions=[
    dict(x=0, y=0, name=name, online=True, users=2, rating='Mature'),
    dict(x=1, y=0, name='Offline Region', online=False, users=0, rating='PG'),
    dict(x=2, y=0, name='Unknown Status Region', online=None, users=None, rating='PG'),
]))
with listen(MapSource(root, metadata=metadata), 0, {'gridAuthority': '127.0.0.1:8002', 'live': None}) as server:
    print(f'Map demo: http://127.0.0.1:{server.server_port}', flush=True)
    server.serve_forever()
`, workspace]);
  const grid = await ready(named, 'Map demo: ');
  const hop = 'hop://127.0.0.1:8002/Map%20Lab%20Mat%C3%A9riaux%20%F0%9F%8E%A8/3/254/450';
  await navigate(grid + '/');
  const staticZoomTiles = await checkRapidLeafletZoomOut();
  await click('#grid-toggle');
  await click('#labels-toggle');
  const hatch = '.offline-region-hatch';
  await until(async () => await read(hatch, 'naturalWidth') === 1, 'offline-region hatching');
  assert.equal(await js(`document.querySelectorAll('${hatch}').length`), 1);
  assert.match(await js(`getComputedStyle(${find(hatch)}).backgroundImage`), /repeating-linear-gradient/);
  assert.equal(await js(`getComputedStyle(${find(hatch)}).pointerEvents`), 'none');
  await click('.region[data-key="0,0"]');
  await js(`[3, 254, 450].forEach((value, i) => {
    const input = document.querySelector('#local-' + 'xyz'[i]);
    input.value = value;
    input.dispatchEvent(new Event('input'));
  });`);
  assert.equal(await read('#open-viewer', 'href'), hop);
  await click(switchLink);
  await until(async () => await read('#open-viewer', 'href') === hop, 'identical Firestorm location on Classic');
  // Capture the browser clipboard call without replacing the user's clipboard.
  await js(`Object.defineProperty(navigator, 'clipboard', {value: {
    async writeText(text) { window.copiedLocation = text; },
  }});`);
  await click('#copy-location');
  assert.equal(await js('window.copiedLocation'), hop);
  assert.equal(await read('#handoff-status'), 'Location link copied.');
  await js(`document.querySelector('#search').value = 'Offline Region';
    document.querySelector('#search-form').requestSubmit()`);
  assert.equal(await read('#open-viewer', 'href'), '');
  assert.match(await read('#handoff-status'), /offline/i);
  assert.equal(tab.events.filter(event => event.method === 'Runtime.exceptionThrown').length, 0);
  await check3d();
  console.log(`Rapid Leaflet zoom-out covered at most ${liveZoomTiles} tiles with live activity and ${staticZoomTiles} tiles on the static map.`);
  console.log(`Both 2D viewers passed navigation, shared layer settings, sprite heading, live motion, region updates, opt-out, density, tab resume, external-endpoint and teleport-link checks in ${version.Browser}.`);
} finally {
  tab?.close();
  if (browser) {
    try { await browser.call('Browser.close'); } catch { /* It may close the socket before replying. */ }
    browser.close();
  }
  for (const process of [...children].reverse()) await stop(process);
  await rm(workspace, {recursive: true, force: true, maxRetries: 5});
}
