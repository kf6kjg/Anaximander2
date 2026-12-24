// The static snapshot in headless Chrome (ADR 0089): the three viewers served as plain files under a subpath, by a server that sets no headers.
//
//   node --experimental-websocket eng/test-demo-static.mjs              export an owned fixture, serve its parent with `python3 -m http.server`
//                                                                       at /Anaximander2/, and check it (part of `mise run test:demo:browser`)
//   node --experimental-websocket eng/test-demo-static.mjs --site URL  check an already exported and served snapshot at URL (ending in /)
//
// What is checked: all three viewers load under the subpath, the links between them keep the location, static mode turns off what needs a server
// (polls, Refresh, live activity, the viewer hand-off, user counts and online state, the tileset index re-read), the footer names the render, the
// credits page is linked, and over the whole visit no request failed, none left the subpath, none was a WebSocket or `api/regions`, and the console
// reported no error (a Content-Security-Policy violation is one). The check is retried on a fresh Chrome only for the machine's failures.
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {once} from 'node:events';
import {readFile, rm} from 'node:fs/promises';
import {join} from 'node:path';
import {createInterface} from 'node:readline';
import {setTimeout as delay} from 'node:timers/promises';
import {WaitTimeout, classify, createWorkspace, guardWorkspace, keepTemp, signOf} from './browser-check-infra.mjs';

const siteArgument = process.argv.indexOf('--site');
const givenSite = siteArgument > 0 ? process.argv[siteArgument + 1] : null;
const workspace = await createWorkspace('anax-demo-static');
const children = new Set();
const guard = guardWorkspace(workspace, {onSignal: () => stopAll()});
process.on('exit', () => { for (const launched of children) { try { launched.kill('SIGKILL'); } catch { /* gone */ } } });
const stopAll = async () => { for (const launched of [...children].reverse()) await stop(launched); };

function child(command, args, observeError) {
  const launched = spawn(command, args, {stdio: ['ignore', 'pipe', observeError ? 'pipe' : 'inherit']});
  if (observeError) createInterface({input: launched.stderr}).on('line', observeError);
  children.add(launched);
  return launched;
}
async function stop(launched) {
  if (launched.exitCode === null && launched.signalCode === null) {
    const exited = once(launched, 'exit');
    launched.kill('SIGTERM');
    const timeout = setTimeout(() => launched.kill('SIGKILL'), 8000);
    try { await exited; } finally { clearTimeout(timeout); }
  }
  children.delete(launched);
}
async function lineOf(launched, pattern, ms = 60000) {
  const lines = createInterface({input: launched.stdout});
  const timeout = setTimeout(() => lines.close(), ms);
  let output = '';
  try {
    for await (const line of lines) {
      const match = line.match(pattern);
      if (match) return match;
      output += line + '\n';
    }
    throw new Error('Process did not announce its address.\n' + output);
  } finally { clearTimeout(timeout); lines.close(); launched.stdout.resume(); }
}
async function until(check, label, ms = 15000) {
  const deadline = Date.now() + ms;
  do {
    const value = await check();
    if (value) return value;
    await delay(150);
  } while (Date.now() < deadline);
  throw new WaitTimeout(label, ms);
}

// The fixture: two named regions with presence a snapshot must not publish, an ocean ring tile, a hidden manifest, a lookup folder, a small 3D
// tileset of two flat-coloured ramps (the shape of ADR 0058) and a credits list, exported with the export's own code.
const FIXTURE = `
import json, struct, sys
from pathlib import Path
from unittest.mock import Mock
sys.path.insert(0, 'eng')
import demo, demo_export
root, out = Path(sys.argv[1]), Path(sys.argv[2])
root.mkdir(parents=True)
out.parent.mkdir(parents=True)
for x in (1000, 1001):
    (root / f'map-1-{x}-1000-objects.png').write_bytes(demo.sample_tile(1, x, 1000))
(root / 'map-1-999-1000-objects.png').write_bytes(demo.sample_tile(1, 1002, 1000))
(root / 'ocean.png').write_bytes(demo.sample_tile(1, 1003, 1003))
(root / demo.RING_MANIFEST).write_text('anaximander-ocean-ring 2\\n999,1000 1 2 3\\n')
(root / 'by_uuid').mkdir()
(root / 'by_uuid' / '5d8a2c10-0000-4000-8000-0000000c0009').write_text('1000,1000')
def ramp(color, height, size=256):
    positions = struct.pack('<12f', 0, 0, 0, size, 0, 0, size, height, -size, 0, height, -size)
    indices = struct.pack('<6H', 0, 1, 2, 0, 2, 3)
    doc = {'asset': {'version': '2.0'}, 'extensionsUsed': ['KHR_materials_unlit'], 'scene': 0, 'scenes': [{'nodes': [0]}], 'nodes': [{'mesh': 0}],
           'meshes': [{'primitives': [{'attributes': {'POSITION': 0}, 'indices': 1, 'material': 0}]}],
           'materials': [{'pbrMetallicRoughness': {'baseColorFactor': [*color, 1], 'metallicFactor': 0, 'roughnessFactor': 1}, 'doubleSided': True,
                          'extensions': {'KHR_materials_unlit': {}}}],
           'accessors': [{'bufferView': 0, 'componentType': 5126, 'count': 4, 'type': 'VEC3', 'min': [0, 0, -size], 'max': [size, height, 0]},
                         {'bufferView': 1, 'componentType': 5123, 'count': 6, 'type': 'SCALAR'}],
           'bufferViews': [{'buffer': 0, 'byteOffset': 0, 'byteLength': 48, 'target': 34962}, {'buffer': 0, 'byteOffset': 48, 'byteLength': 12, 'target': 34963}],
           'buffers': [{'byteLength': 60}]}
    text = json.dumps(doc).encode()
    text += b' ' * (-len(text) % 4)
    body = positions + indices
    chunk = lambda kind, data: struct.pack('<I', len(data)) + kind + data
    return b'glTF' + struct.pack('<II', 2, 12 + 8 + len(text) + 8 + len(body)) + chunk(b'JSON', text) + chunk(b'BIN\\0', body)
import hashlib
(root / '3d').mkdir()
children = []
for x, color, height in ((1000, (0.2, 0.8, 0.3), 20), (1001, (0.95, 0.45, 0.05), 40)):
    data = ramp(color, height)
    name = f'1-{x}-1000-{hashlib.sha256(data).hexdigest()[:16]}.glb'
    (root / '3d' / name).write_bytes(data)
    children.append({'transform': [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, x * 256, 1000 * 256, 0, 1], 'geometricError': 0, 'content': {'uri': name},
                     'boundingVolume': {'box': [128, 128, height / 2, 128, 0, 0, 0, 128, 0, 0, 0, height / 2]}})
# Region 1001 carries the renderer's own structure with KTX2 pictures (ADR 0096), which the page reads with a worker and WebAssembly under the snapshot's policy.
block = Path('eng/map-demo/testdata/ktx2-structure.glb').read_bytes()
name = f'1-1001-1000-structure-{hashlib.sha256(block).hexdigest()[:16]}.glb'
(root / '3d' / name).write_bytes(block)
children[1]['contents'] = [children[1].pop('content'), {'uri': name}]
(root / '3d' / '1-1000-1000-fedcba9876543210.glb').write_bytes(b'superseded')
west, east, south, north = 1000 * 256, 1002 * 256, 1000 * 256, 1001 * 256
(root / '3d/tileset.json').write_text(json.dumps({'asset': {'version': '1.1'}, 'geometricError': 1024, 'root': {
    'transform': [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1], 'geometricError': 512, 'refine': 'REPLACE',
    'boundingVolume': {'box': [(west + east) / 2, (south + north) / 2, 30, (east - west) / 2, 0, 0, 0, (north - south) / 2, 0, 0, 0, 30]},
    'children': children}}))
metadata = Mock()
metadata.read.return_value = {'regions': [dict(x=1000, y=1000, name='Harbor', online=True, users=3, rating='General'),
                                          dict(x=1001, y=1000, name='Reef', online=False, users=0, rating='Mature')]}
credits = [{'title': 'Test rock', 'author': 'A. Author', 'authorUrl': 'https://example.org/a', 'sourceUrl': 'https://example.org/rock',
            'licence': 'CC BY 4.0', 'licenceUrl': 'https://creativecommons.org/licenses/by/4.0/'}]
demo_export.export_site(out, demo.MapSource(root, metadata=metadata), render_commit='3a0c3d6', rendered='2026-12-20', credits=credits,
                        allow_modified=True)  # a test fixture, from whatever state this checkout is in; never published
`;

async function chromeSession(dir, context) {
  const profile = join(dir, 'chrome');
  const chrome = child(process.env.ANAX_DEMO_CHROME || 'google-chrome', ['--headless', '--no-first-run', '--disable-background-networking',
    '--disable-component-update', '--disable-default-apps', '--enable-unsafe-swiftshader', '--use-angle=swiftshader', '--disable-gpu-watchdog',
    '--disable-background-timer-throttling', '--disable-renderer-backgrounding', '--disable-backgrounding-occluded-windows',
    '--remote-debugging-port=0', '--user-data-dir=' + profile, 'about:blank'],
  line => { if (signOf(line) && context.distress.length < 50) context.distress.push(line); });
  context.chrome = chrome;
  const port = await until(async () => {
    try { return (await readFile(join(profile, 'DevToolsActivePort'), 'utf8')).split('\n')[0]; }
    catch (error) { if (error.code !== 'ENOENT') throw error; }
  }, 'Chrome', 45000);
  const targets = await fetch(`http://127.0.0.1:${port}/json/list`).then(response => response.json());
  const socket = new WebSocket(targets.find(target => target.type === 'page').webSocketDebuggerUrl);
  await new Promise((ok, bad) => { socket.addEventListener('open', ok, {once: true}); socket.addEventListener('error', bad, {once: true}); });
  const pending = new Map(), events = [];
  let sequence = 0;
  socket.addEventListener('message', ({data}) => {
    const message = JSON.parse(data);
    const reply = pending.get(message.id);
    if (!reply) { events.push(message); return; }
    pending.delete(message.id);
    if (message.error) reply.reject(new Error(message.error.message)); else reply.resolve(message.result);
  });
  socket.addEventListener('close', () => { for (const reply of pending.values()) reply.reject(new Error('Chrome connection closed')); pending.clear(); });
  const call = (method, params = {}, ms = 60000) => new Promise((resolve, reject) => {
    const id = ++sequence;
    const timer = setTimeout(() => { pending.delete(id); reject(new Error('Chrome did not answer ' + method)); }, ms);
    pending.set(id, {resolve: value => { clearTimeout(timer); resolve(value); }, reject: error => { clearTimeout(timer); reject(error); }});
    socket.send(JSON.stringify({id, method, params}));
  });
  context.page = {events, close: () => socket.close()};
  for (const domain of ['Runtime', 'Network', 'Log', 'Page']) await call(`${domain}.enable`);
  await call('Emulation.setDeviceMetricsOverride', {width: 1150, height: 800, deviceScaleFactor: 1, mobile: false});
  const evaluate = async expression => {
    const result = await call('Runtime.evaluate', {expression, returnByValue: true, awaitPromise: true});
    if (result.exceptionDetails) throw new Error(JSON.stringify(result.exceptionDetails));
    return result.result.value;
  };
  return {call, evaluate, events};
}

async function checkSite(site, {fixture, credits}, dir, context) {
  const {call, evaluate, events} = await chromeSession(dir, context);
  const base = new URL(site);
  const text = selector => evaluate(`document.querySelector(${JSON.stringify(selector)})?.textContent ?? null`);
  const hidden = selector => evaluate(`(() => { const e = document.querySelector(${JSON.stringify(selector)}); return !e || e.hidden || e.offsetParent === null; })()`);
  const href = selector => evaluate(`document.querySelector(${JSON.stringify(selector)})?.href ?? null`);
  const go = async (url, ready, label, ms = 60000) => {
    await call('Page.navigate', {url});
    await until(async () => { try { return await evaluate(ready); } catch { return false; } }, label, ms);
  };
  const leafletReady = "String(document.querySelector('#map-subtitle')?.textContent).includes('regions') && document.querySelector('#site-footer')?.hidden === false";
  const threeReady = "document.body?.dataset.ready === 'true' && document.querySelector('#site-footer')?.hidden === false";
  const pose = async selector => {
    const params = new URLSearchParams(new URL(await href(selector)).hash.slice(1));
    return {x: Number(params.get('x')), y: Number(params.get('y'))};
  };
  const near = (a, b, label) => assert.ok(Math.abs(a.x - b.x) <= 1 && Math.abs(a.y - b.y) <= 1, `${label}: ${JSON.stringify(a)} vs ${JSON.stringify(b)}`);
  const checkFooter = async () => {
    assert.match(await text('#site-footer'), credits ? /^Rendered \d{4}-\d{2}-\d{2} from commit [0-9a-f]{7} · Credits$/ : /^Rendered \d{4}-\d{2}-\d{2} from commit [0-9a-f]{7}$/);
    assert.match(await href('#site-footer a'), /^https:\/\/github\.com\/[^/]+\/[^/]+\/commit\/[0-9a-f]{7,40}$/);
    if (credits) assert.equal(await href('#site-footer a[href="credits.html"]'), new URL('credits.html', base).href);
    const policy = await evaluate(`document.querySelector('meta[http-equiv="Content-Security-Policy"]')?.content`);
    assert.match(policy, /connect-src 'self';/);
    assert.doesNotMatch(policy, /frame-ancestors/);
  };
  const noPresence = async () => {
    const texts = await evaluate("[...document.querySelectorAll('.region small, .region-tag, #selection-detail')].map(e => e.textContent)");
    for (const value of texts) assert.doesNotMatch(value, /\((?:\d+|—) - |\(offline\)/, `presence shown: ${value}`);
  };

  // Leaflet, at the subpath's index.
  await go(base.href, leafletReady, 'the Leaflet viewer under the subpath');
  assert.equal(await evaluate('location.pathname'), base.pathname);
  for (const selector of ['#refresh', '#live-controls']) assert.ok(await hidden(selector), `${selector} is hidden in static mode`);
  assert.equal(await text('#source-badge'), 'SNAPSHOT');
  await checkFooter();
  const first = await evaluate("document.querySelector('.region[data-key]')?.dataset.key");
  assert.ok(first, 'a region is listed');
  await evaluate(`document.querySelector('.region[data-key="${fixture ? '1000,1000' : first}"]').click()`);
  await until(() => evaluate("!document.querySelector('#selection').hidden"), 'the selection card');
  for (const selector of ['#open-viewer', '#copy-location']) assert.ok(await hidden(selector), `${selector} is hidden in static mode`);
  if (fixture) {
    assert.equal(await text('#selection-title'), 'Harbor');
    assert.equal(await text('#selection-detail'), '1000, 1000 · (General)');
  }
  await noPresence();
  await delay(300);
  const fromLeaflet = await pose('#viewer-links a[href^="3d.html"]');
  assert.ok(Number.isFinite(fromLeaflet.x), 'the 3D link carries the view');

  // The 3D page, by Leaflet's link: same location.
  await evaluate(`document.querySelector('#viewer-links a[href^="3d.html"]').click()`);
  await until(async () => { try { return await evaluate(`location.pathname === ${JSON.stringify(base.pathname + '3d.html')} && ${threeReady}`); } catch { return false; } },
    'the 3D page under the subpath', 180000);
  near(await pose('#viewer-links a[href^="classic.html"]'), fromLeaflet, 'the 3D page kept the location');
  assert.ok(await hidden('#refresh'), 'Refresh is hidden on the 3D page');
  await checkFooter();
  if (fixture) {
    await evaluate("anax3d.setView({x: 1001 * 256, y: 1000 * 256 + 128, z: 10, heading: 0, pitch: -Math.PI / 2, range: 900})");
    await until(async () => (await evaluate("document.querySelectorAll('.region-tag.shown').length")) === 2, 'both region tags');
    assert.deepEqual(await evaluate("[...document.querySelectorAll('.region-tag.shown')].map(tag => tag.textContent).sort()"),
      ['Harbor1000, 1000 · (General)', 'Reef1001, 1000 · (Mature)']);
    // The KTX2 pictures (ADR 0096): the worker and its transcoder come from the snapshot itself, and the page's own policy, which allows no WebAssembly, stands.
    const pictures = await until(async () => { const s = await evaluate('anax3d.stats'); return s.picturesPending === 0 && s.picturesCompressed > 0 && s; }, 'the KTX2 pictures', 60000);
    assert.deepEqual([typeof pictures.pictureFormat, pictures.failed, await text('#notice')], ['string', 0, '']);
    const fetched = events.filter(event => event.method === 'Network.requestWillBeSent').map(event => new URL(event.params.request.url).pathname);
    assert.ok(fetched.includes(base.pathname + 'view3d-basis-worker.js'), 'the texture worker is the snapshot\'s own file');
    assert.doesNotMatch(await evaluate(`document.querySelector('meta[http-equiv="Content-Security-Policy"]').content`), /wasm|unsafe-eval/);
    assert.equal(await evaluate(`(async () => { try { await WebAssembly.compile(Uint8Array.of(0, 97, 115, 109, 1, 0, 0, 0)); return 'allowed'; } catch { return 'refused'; } })()`), 'refused', 'WebAssembly on the page itself');
  }
  await noPresence();
  const fromThree = await pose('#viewer-links a[href^="classic.html"]');

  // Classic, by the 3D page's link.
  await evaluate(`document.querySelector('#viewer-links a[href^="classic.html"]').click()`);
  await until(async () => { try { return await evaluate(`location.pathname === ${JSON.stringify(base.pathname + 'classic.html')} && document.body.classList.contains('classic-demo') && ${leafletReady}`); } catch { return false; } },
    'the Classic World Map under the subpath', 60000);
  near(await pose('#viewer-links a[href^="./"]'), fromThree, 'Classic kept the location');
  assert.ok(await hidden('#live-controls'), 'no People switch');
  await checkFooter();
  const fromClassic = await pose('#viewer-links a[href^="./"]');

  // Back to Leaflet by Classic's link: the subpath's index, same location.
  await evaluate(`document.querySelector('#viewer-links a[href^="./"]').click()`);
  await until(async () => { try { return await evaluate(`location.pathname === ${JSON.stringify(base.pathname)} && location.hash.includes('x=') && ${leafletReady}`); } catch { return false; } },
    'Leaflet again', 60000);
  near(await pose('#viewer-links a[href^="3d.html"]'), fromClassic, 'Leaflet kept the location');

  // Nothing is polled: wait past the 2 s sample poll, and read the 3D page with a one-second index reload asked for (static mode reads it once).
  const before = events.length;
  await go(new URL('3d.html?reload=1', base).href, threeReady, 'the 3D page with ?reload=1', 180000);
  await delay(5000);
  const indexReads = events.slice(before).filter(event => event.method === 'Network.requestWillBeSent' && event.params.request.url.endsWith('/3d/tileset.json'));
  assert.equal(indexReads.length, 1, 'the snapshot reads its tileset index once');

  if (credits) {
    await go(new URL('credits.html', base).href, "document.querySelectorAll('.credit-list li').length > 0", 'the credits page');
    const links = await evaluate("[...document.querySelectorAll('.credit-list a')].map(a => [a.href, a.rel])");
    assert.ok(links.length >= 3 && links.every(([url, rel]) => url.startsWith('https:') && rel === 'noopener noreferrer'), JSON.stringify(links));
  }

  // Over the whole visit.
  const requests = events.filter(event => event.method === 'Network.requestWillBeSent').map(event => event.params.request.url);
  const failed = events.filter(event => event.method === 'Network.loadingFailed' && !event.params.canceled).map(event => event.params.errorText);
  const statuses = events.filter(event => event.method === 'Network.responseReceived' && event.params.response.status >= 400)
    .map(event => `${event.params.response.status} ${event.params.response.url}`);
  const sockets = events.filter(event => event.method === 'Network.webSocketCreated').map(event => event.params.url);
  const outside = requests.filter(url => !url.startsWith(base.href) && !/^(?:data|blob):/.test(url));
  const errors = events.filter(event => (event.method === 'Log.entryAdded' && event.params.entry.level === 'error') ||
    (event.method === 'Runtime.consoleAPICalled' && event.params.type === 'error') || event.method === 'Runtime.exceptionThrown')
    .map(event => event.params.entry?.text ?? JSON.stringify(event.params).slice(0, 300));
  assert.deepEqual(statuses, [], 'no request failed');
  assert.deepEqual(failed, [], 'no request failed to load');
  assert.deepEqual(sockets, [], 'no WebSocket');
  assert.deepEqual(requests.filter(url => url.includes('api/regions')), [], 'no api/regions request (no label or sample poll)');
  assert.deepEqual(outside, [], 'every request stays under the subpath');
  assert.deepEqual(errors, [], 'no console error, CSP violations included');
  for (const name of ['api/demo.json', 'api/map.json', 'build.json', '3d/tileset.json']) {
    assert.ok(requests.some(url => url.startsWith(new URL(name, base).href)), `${name} was read under the subpath`);
  }
  return {requests: requests.length};
}

async function attempt(dir, context, site, options) {
  try { return await checkSite(site, options, dir, context); } finally {
    context.page?.close();
    if (context.chrome) await stop(context.chrome);
  }
}

let server = null;
try {
  let site = givenSite, options = {fixture: false, credits: process.argv.includes('--credits')};
  if (!site) {
    const exported = join(workspace, 'site', 'Anaximander2');
    const fixture = child('python3', ['-c', FIXTURE, join(workspace, 'maps'), exported]);
    const [code] = await once(fixture, 'exit');
    assert.equal(code, 0, 'the fixture export');
    // A plain static server that sets no headers (its request log is dropped).
    server = child('python3', ['-u', '-m', 'http.server', '0', '--bind', '127.0.0.1', '--directory', join(workspace, 'site')], () => {});
    const match = await lineOf(server, /port (\d+)/);
    site = `http://127.0.0.1:${match[1]}/Anaximander2/`;
    options = {fixture: true, credits: true};
  }
  const maxRetries = Math.max(0, Number(process.env.ANAX_DEMO_BROWSER_RETRIES ?? 2));
  for (let number = 1; ; number++) {
    const dir = join(workspace, 'attempt' + number);
    const context = {distress: [], page: null, chrome: null};
    try {
      const result = await attempt(dir, context, site, options);
      console.log(`Static snapshot at ${site}: Leaflet, 3D and Classic loaded under the subpath, the links kept the location, static mode held, ` +
        `${result.requests} requests with no failure, no WebSocket, no api/regions and no console error${number > 1 ? ` (after ${number - 1} infrastructure retr${number === 2 ? 'y' : 'ies'})` : ''}.`);
      break;
    } catch (error) {
      const verdict = classify(error, {distress: context.distress, pageErrors: []});
      if (!verdict.infrastructure || number > maxRetries) throw error;
      console.log(`[static] INFRASTRUCTURE RETRY ${number} of ${maxRetries} (${verdict.cause}: ${verdict.detail}); repeating on a fresh Chrome.`);
      if (!keepTemp()) await rm(dir, {recursive: true, force: true, maxRetries: 5});
    }
  }
} finally {
  await stopAll();
  await guard.release();
}
