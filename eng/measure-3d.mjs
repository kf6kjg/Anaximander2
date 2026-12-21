// The 3D page's measurement gate.
//
//   node eng/measure-3d.mjs --maps DIR [--gpu] [--reflections off,full] [--passes 3] [--out FILE] [--views a,b] [--seam --shots DIR]
//
// For each of the five views it starts a cold Chrome (a new profile and a new process), opens the 3D page from a read-only `eng/demo.py` server, and drives
// it over the DevTools protocol, with `anax3d.bench` for frame cost. It writes one JSON line per view and pass to `--out` (and a summary line per view
// and tier), and prints a table of medians over the passes. It stops only the processes it started. See docs/map-demo.md ("Measuring the 3D page").
//
//   --maps DIR          the map folder (MapTilePath: 2D tiles and `3d/`); read only; required
//   --gpu               headed Chrome on the machine's real GPU (the default is headless Chrome on SwiftShader, so numbers compare with the spike's)
//   --reflections LIST  comma list of tiers to pin with ?reflections= (default `off`, as SwiftShader comparisons need; also try `full`)
//   --passes N          repeat every view N times (default 1); the table and the summary lines take the median over passes
//   --views LIST        a subset of land-down,pit,pond,coast,horizon (`none` for the seam shots alone)
//   --out FILE          append JSON lines here (default: only the table is printed)
//   --size WxH          window size (default 1600x900)
//   --query STRING      extra page parameters, e.g. refraction=off (also on the seam shots, e.g. aerial=off to leave the haze out)
//   --seam              also take the straight-down seam shots and score them against the 2D tile with eng/fidelity/measure.py (needs Pillow and numpy);
//                       the page draws them with ?water=nosun (no sun specular) and the water shots leave the 2D tile's baked sparkles out of the score
//                       (measure.py compare --sparkles; the owner, 2026-12-17: glint is not compared between 2D and 3D)
//   --shots DIR         where the seam shots go (default: a temporary folder removed afterwards)
//   --chrome PATH       the Chrome binary (default $ANAX_DEMO_CHROME or google-chrome)
import {spawn, spawnSync} from 'node:child_process';
import {mkdir, mkdtemp, readFile, readdir, rm, writeFile, appendFile} from 'node:fs/promises';
import {cpus, loadavg, tmpdir} from 'node:os';
import {dirname, join, resolve} from 'node:path';
import {fileURLToPath} from 'node:url';

if (typeof WebSocket === 'undefined') { // Node before 22 needs the flag
  const again = spawnSync(process.execPath, ['--experimental-websocket', ...process.argv.slice(1)], {stdio: 'inherit', env: {...process.env, NODE_NO_WARNINGS: '1'}});
  process.exit(again.status ?? 1);
}

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const VIEWS = {
  'land-down': 'preset=land-down-1000-1000',
  pit: 'camera=1010,1000,172,-45,95,0,45',
  pond: 'camera=1021,1001,180,5,75,0,45',
  coast: 'camera=1000,1000,60,128,45,270,20',
  horizon: 'camera=1000,1000,128,128,60,270,4',
};
// The seam shots (ADR 0064 and 0067/0068's method): straight down on the land of 1040,1010 at 300 m, and near-orthographic (4 degrees, from 4 km) on the water.
const SEAM_LAND = {preset: 'land-down-1040-1010', region: '1040,1010', mask: 'land'};
const SEAM_WATER = ['1010,1000', '1000,1000', '1001,1000'];
const OCEAN_FILE = /(^|\/)ocean[^/]*\.glb(\?|$)/;
const sleep = ms => new Promise(done => setTimeout(done, ms));
const median = values => { const s = values.filter(Number.isFinite).sort((a, b) => a - b); return s.length ? s[s.length >> 1] : null; };

export function parseArgs(argv) {
  const out = {maps: null, gpu: false, reflections: ['off'], passes: 1, views: Object.keys(VIEWS), out: null, size: [1600, 900], query: '', seam: false, shots: null,
    chrome: process.env.ANAX_DEMO_CHROME || 'google-chrome'};
  for (let i = 0; i < argv.length; i++) {
    const flag = argv[i], value = () => { if (i + 1 >= argv.length) throw new Error(`${flag} needs a value`); return argv[++i]; };
    switch (flag) {
      case '--maps': out.maps = value(); break;
      case '--gpu': out.gpu = true; break;
      case '--reflections': out.reflections = value().split(',').filter(Boolean); break;
      case '--passes': out.passes = Math.max(1, Math.floor(Number(value()))); break;
      case '--views': out.views = value().split(',').filter(v => v && v !== 'none'); break;
      case '--out': out.out = value(); break;
      case '--size': out.size = value().split('x').map(Number); break;
      case '--query': out.query = value().replace(/^[?&]/, ''); break;
      case '--seam': out.seam = true; break;
      case '--shots': out.shots = value(); break;
      case '--chrome': out.chrome = value(); break;
      default: throw new Error(`unknown option ${flag}`);
    }
  }
  if (!out.maps) throw new Error('--maps DIR is required (the folder with the 2D tiles and 3d/tileset.json)');
  for (const view of out.views) if (!VIEWS[view]) throw new Error(`unknown view ${view} (${Object.keys(VIEWS).join(', ')})`);
  if (out.size.length !== 2 || !out.size.every(n => n > 0)) throw new Error('--size is WIDTHxHEIGHT');
  return out;
}

// The resident memory of a process and everything it started (Linux), in bytes: Chrome's browser, GPU, renderer and utility processes.
async function treeRss(rootPid) {
  const entries = await readdir('/proc').catch(() => []);
  const parent = new Map(), pages = new Map();
  await Promise.all(entries.filter(name => /^\d+$/.test(name)).map(async name => {
    try {
      const stat = await readFile(`/proc/${name}/stat`, 'utf8');
      parent.set(Number(name), Number(stat.slice(stat.lastIndexOf(')') + 2).split(' ')[1]));
      pages.set(Number(name), Number((await readFile(`/proc/${name}/statm`, 'utf8')).split(' ')[1]));
    } catch { /* the process ended */ }
  }));
  if (!parent.size) return null;
  const members = new Set([rootPid]);
  for (let grew = true; grew;) {
    grew = false;
    for (const [pid, ppid] of parent) if (!members.has(pid) && members.has(ppid)) { members.add(pid); grew = true; }
  }
  let total = 0;
  for (const pid of members) total += (pages.get(pid) ?? 0) * 4096;
  return total;
}

const kindOf = url => {
  const path = new URL(url).pathname;
  if (/\.(m?js)$/.test(path)) return 'script';
  if (/\.glb$/.test(path)) return 'tile';
  if (/\.json$/.test(path) || path.startsWith('/api/')) return 'json';
  if (/\.(png|jpe?g|webp)$/.test(path)) return 'image';
  if (/\.(html|css)$/.test(path) || path === '/3d') return 'page';
  return 'other';
};

export async function startServer(maps) {
  const demo = spawn('python3', [join(root, 'eng/demo.py'), '--maps', maps, '--no-database', '--port', '0'], {stdio: ['ignore', 'pipe', 'pipe'], cwd: root});
  const base = await new Promise((done, fail) => {
    const scan = chunk => { const found = String(chunk).match(/http:\/\/127\.0\.0\.1:\d+/); if (found) done(found[0]); };
    demo.stdout.on('data', scan);
    demo.stderr.on('data', scan);
    demo.on('exit', code => fail(new Error(`the demo server exited with ${code}`)));
    setTimeout(() => fail(new Error('the demo server did not start')), 60000);
  });
  return {demo, base};
}

/** A cold Chrome (new profile, new process) with one page target: `call`, `evaluate` and the page's problems and network record. */
export async function launchBrowser(options) {
  const profile = await mkdtemp(join(tmpdir(), 'anax-measure-'));
  const flags = ['--no-first-run', '--disable-background-networking', '--disable-component-update', '--disable-default-apps', '--remote-debugging-port=0',
    '--user-data-dir=' + profile, `--window-size=${options.size[0]},${options.size[1]}`, '--disable-features=CalculateNativeWinOcclusion'];
  if (options.gpu) flags.push('--ignore-gpu-blocklist', '--enable-gpu-rasterization');
  else flags.push('--headless', '--enable-unsafe-swiftshader', '--use-angle=swiftshader');
  const chrome = spawn(options.chrome, [...flags, 'about:blank'], {stdio: 'ignore'});
  let port = null;
  for (let i = 0; i < 300 && !port; i++) {
    try { port = (await readFile(join(profile, 'DevToolsActivePort'), 'utf8')).split('\n')[0]; } catch { await sleep(100); }
  }
  if (!port) { chrome.kill(); throw new Error('Chrome did not start'); }
  const targets = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
  const socket = new WebSocket(targets.find(target => target.type === 'page').webSocketDebuggerUrl);
  await new Promise((done, fail) => { socket.addEventListener('open', done, {once: true}); socket.addEventListener('error', fail, {once: true}); });
  const pending = new Map();
  const record = {requests: new Map(), problems: [], warnings: 0, failed: [], aborted: 0, oceanFetched: [], bytes: {}, total: 0};
  let counter = 0;
  socket.addEventListener('message', event => {
    const message = JSON.parse(event.data);
    if (pending.has(message.id)) { const reply = pending.get(message.id); pending.delete(message.id); if (message.error) reply.fail(new Error(message.error.message)); else reply.done(message.result); return; }
    const p = message.params;
    switch (message.method) {
      case 'Network.requestWillBeSent':
        record.requests.set(p.requestId, {url: p.request.url, status: null});
        if (OCEAN_FILE.test(new URL(p.request.url).pathname)) record.oceanFetched.push(p.request.url);
        break;
      case 'Network.responseReceived': {
        const request = record.requests.get(p.requestId);
        if (request) { request.status = p.response.status; if (p.response.status >= 400) record.failed.push(`${p.response.status} ${request.url}`); }
        break;
      }
      case 'Network.loadingFinished': {
        const request = record.requests.get(p.requestId);
        if (request) { const kind = kindOf(request.url); record.bytes[kind] = (record.bytes[kind] ?? 0) + p.encodedDataLength; record.total += p.encodedDataLength; }
        break;
      }
      case 'Network.loadingFailed':
        if (p.canceled) record.aborted++; else record.failed.push(`${p.errorText} ${record.requests.get(p.requestId)?.url ?? ''}`);
        break;
      case 'Runtime.exceptionThrown': record.problems.push('exception: ' + (p.exceptionDetails.exception?.description ?? p.exceptionDetails.text)); break;
      case 'Runtime.consoleAPICalled':
        if (p.type === 'error') record.problems.push('console.error: ' + p.args.map(a => a.value ?? a.description ?? '').join(' ').slice(0, 300));
        else if (p.type === 'warning') record.warnings++;
        break;
      case 'Log.entryAdded':
        if (p.entry.level === 'error') record.problems.push(`log: ${p.entry.text} ${p.entry.url ?? ''}`.slice(0, 300));
        break;
      default:
    }
  });
  const call = (method, params = {}) => new Promise((done, fail) => { const id = ++counter; pending.set(id, {done, fail}); socket.send(JSON.stringify({id, method, params})); });
  const evaluate = async expression => {
    const reply = await call('Runtime.evaluate', {expression, returnByValue: true, awaitPromise: true});
    if (reply.exceptionDetails) throw new Error(JSON.stringify(reply.exceptionDetails).slice(0, 400));
    return reply.result?.value;
  };
  await call('Page.enable'); await call('Runtime.enable'); await call('Network.enable'); await call('Log.enable');
  await call('Emulation.setDeviceMetricsOverride', {width: options.size[0], height: options.size[1], deviceScaleFactor: 1, mobile: false});
  const version = (await call('Browser.getVersion')).product;
  return {
    call, evaluate, record, version, pid: chrome.pid,
    async close() {
      try { socket.close(); } catch { /* closed */ }
      const exited = new Promise(done => chrome.once('exit', done));
      chrome.kill('SIGTERM');
      await Promise.race([exited, sleep(8000)]);
      if (chrome.exitCode === null) chrome.kill('SIGKILL');
      await rm(profile, {recursive: true, force: true, maxRetries: 10, retryDelay: 300});
    },
  };
}

const memoryProbe = `(() => {
  const info = anax3d.renderer.info.memory, seen = new Set(); let textureBytes = 0, geometryBytes = 0;
  const addTexture = t => {
    if (!t || !t.isTexture || seen.has(t)) return; seen.add(t);
    const image = t.image; if (!image) return;
    const data = image.data?.byteLength;
    textureBytes += data ?? (image.width || 0) * (image.height || 0) * 4 * (t.generateMipmaps ? 4 / 3 : 1);
  };
  const geometries = new Set();
  anax3d.scene.traverse(o => {
    if (o.geometry && !geometries.has(o.geometry)) {
      geometries.add(o.geometry);
      for (const a of Object.values(o.geometry.attributes)) geometryBytes += a.array?.byteLength ?? 0;
      geometryBytes += o.geometry.index?.array?.byteLength ?? 0;
    }
    for (const m of [].concat(o.material ?? [])) {
      for (const v of Object.values(m)) addTexture(v);
      for (const u of Object.values(m.uniforms ?? {})) addTexture(u.value);
    }
  });
  return JSON.stringify({glTextures: info.textures, glGeometries: info.geometries, sceneTextureMB: textureBytes / 1048576, sceneGeometryMB: geometryBytes / 1048576});
})()`;

const pageProbe = `JSON.stringify({ready: document.body?.dataset.ready ?? '', preset: document.body?.dataset.preset ?? '', all: document.body?.dataset.allTilesLoaded ?? '',
  frames: window.anax3d?.stats.frames ?? 0, loaded: window.anax3d?.stats.loaded ?? 0, failed: window.anax3d?.stats.failed ?? 0})`;

/**
 * Waits for the tiles of the view the page was asked for. `settle` is the time from navigation to the last tile arriving, declared once the page has said
 * all tiles are loaded and nothing has arrived for `quiet` ms; `firstDraw` is the first frame the page drew.
 */
export async function waitSettled(browser, started, {quiet = 1500, limit = 180000} = {}) {
  let firstDraw = null, last = null, lastChange = null;
  const state = {};
  while (performance.now() - started < limit) {
    const now = performance.now();
    Object.assign(state, JSON.parse(await browser.evaluate(pageProbe)));
    if (firstDraw === null && state.frames > 0) firstDraw = now - started;
    const key = `${state.loaded}/${state.failed}/${state.all}/${state.preset}`;
    if (key !== last) { last = key; lastChange = now; }
    const placed = state.preset !== '' && state.preset !== 'invalid';
    if (state.ready === 'true' && placed && state.all === 'true' && now - lastChange >= quiet) return {settle: lastChange - started, firstDraw, ...state};
    await sleep(40);
  }
  throw new Error('the page did not settle: ' + JSON.stringify(state));
}

async function measureView(options, base, view, tier, pass) {
  const browser = await launchBrowser(options);
  try {
    await sleep(1500);
    const rssBlank = await treeRss(browser.pid);
    const query = new URLSearchParams(VIEWS[view]);
    query.set('reflections', tier);
    const url = `${base}/3d?${query}${options.query ? '&' + options.query : ''}`;
    const started = performance.now();
    await browser.call('Page.navigate', {url});
    const settled = await waitSettled(browser, started);
    // The caustic patterns are traced in the background after the normal map loads; a tier is measured once they are in place.
    for (let i = 0; i < 600; i++) {
      if (await browser.evaluate("!anax3d.water.on || anax3d.caustics.requested === 'off' || anax3d.caustics.layer")) break;
      await sleep(100);
    }
    await sleep(700);
    const rss = await treeRss(browser.pid);
    const memory = JSON.parse(await browser.evaluate(memoryProbe));
    const gl = await browser.evaluate(`(() => { const c = document.createElement('canvas').getContext('webgl2'); const e = c?.getExtension('WEBGL_debug_renderer_info');
      return e ? c.getParameter(e.UNMASKED_RENDERER_WEBGL) : 'unknown'; })()`);
    // Frame cost: 12 frames each (after two that are not counted), with the haze and sky pass and without; each frame ends in a pixel read.
    const state = JSON.parse(await browser.evaluate(`JSON.stringify({haze: anax3d.aerial.on, water: anax3d.water.on, tier: anax3d.reflections.tier, ocean: anax3d.ocean.drawn,
      mirrors: anax3d.stats.mirrorPlanes ?? 0, refraction: anax3d.refraction.on, caustics: anax3d.caustics.tier, causticBuildMs: anax3d.caustics.buildMs})`));
    const withHaze = JSON.parse(await browser.evaluate('JSON.stringify(anax3d.bench(12))'));
    await browser.evaluate('anax3d.setAerial(false)');
    const noHaze = JSON.parse(await browser.evaluate('JSON.stringify(anax3d.bench(12))'));
    await browser.evaluate('anax3d.setAerial(true)');
    const mb = bytes => bytes / 1048576;
    const r = browser.record;
    return {
      kind: 'run', view, pass, tier, gpu: options.gpu, renderer: gl, chrome: browser.version, size: options.size, load: loadavg().map(v => Number(v.toFixed(2))), cores: cpus().length,
      settleS: settled.settle / 1000, firstDrawS: settled.firstDraw / 1000, frameHazeMs: withHaze.median, frameHazeMin: withHaze.min, frameHazeMax: withHaze.max,
      frameNoHazeMs: noHaze.median, frameNoHazeMin: noHaze.min, frameNoHazeMax: noHaze.max,
      bytesMB: Object.fromEntries(Object.entries(r.bytes).map(([k, v]) => [k, Number(mb(v).toFixed(3))])), bytesTotalMB: Number(mb(r.total).toFixed(3)),
      rssGB: rss === null ? null : Number((rss / 1073741824).toFixed(3)), rssBlankGB: rssBlank === null ? null : Number((rssBlank / 1073741824).toFixed(3)),
      ...memory, tilesLoaded: settled.loaded, tilesFailed: settled.failed, requestsFailed: r.failed.length, failedDetail: r.failed.slice(0, 5), aborted: r.aborted,
      consoleErrors: r.problems.length, errorDetail: r.problems.slice(0, 5), consoleWarnings: r.warnings, oceanGlbFetched: r.oceanFetched.length, state,
    };
  } finally {
    await browser.close();
  }
}

// The seam shots: the canvas fills the window above the page's panels, the overlays are pinned off, the sun's specular is off (`?water=nosun`) and the water shots are
// scored with the tile's baked sparkles left out (the owner: glint is not compared between 2D and 3D), so the check is of the base colour, and a preset spec is applied through `anax3dPresets`.
async function seamShots(options, base, folder) {
  const browser = await launchBrowser(options);
  const taken = [];
  try {
    await browser.call('Page.navigate', {url: `${base}/3d?bounds=off&labels=off&reflections=off&water=nosun${options.query ? '&' + options.query : ''}`});
    const started = performance.now();
    for (let i = 0; i < 600 && await browser.evaluate("document.body?.dataset.ready") !== 'true'; i++) await sleep(100);
    const [w, h] = options.size;
    await browser.evaluate(`(() => { const s = document.createElement('style');
      s.textContent = '#stage{position:fixed!important;left:0;top:0;width:${w}px!important;height:${h}px!important;z-index:100000}'; document.head.append(s); anax3d.resize(); })()`);
    const shoot = async (name, spec) => {
      await browser.evaluate(`document.body.dataset.preset = ''; anax3dPresets.apply(${JSON.stringify(spec)})`);
      await waitSettled(browser, started, {quiet: 2500});
      await sleep(500);
      await browser.evaluate('anax3d.bench(2)');
      const image = await browser.call('Page.captureScreenshot', {format: 'png'});
      const path = join(folder, name + '.png');
      await writeFile(path, Buffer.from(image.data, 'base64'));
      taken.push({name, path});
    };
    await shoot(SEAM_LAND.preset, SEAM_LAND.preset);
    await shoot('water-down-1010-1000', 'water-down-1010-1000'); // ADR 0067's water shot: 60 degrees, from 140 m
    for (const region of SEAM_WATER) {
      const [x, y] = region.split(',').map(Number);
      await shoot(`nd-${x}-${y}`, {name: `nd-${x}-${y}`, region: [x, y], eye: [128, 128, 4000], heading: 0, pitchDown: 90, fov: 4, target: [128, 128, 40]});
    }
    return {taken, problems: browser.record.problems, failed: browser.record.failed};
  } finally {
    await browser.close();
  }
}

function score(options, args) {
  const run = spawnSync('python3', [join(root, 'eng/fidelity/measure.py'), 'compare', '--maps', options.maps, ...args], {encoding: 'utf8', cwd: root});
  if (run.status !== 0) return {error: (run.stderr || run.stdout || 'measure.py failed').trim().split('\n').slice(-3).join(' | ')};
  const result = JSON.parse(run.stdout);
  return {regionMeanDE: result.region_mean_de, cellMedianDE: result.cell_de?.median ?? null, cells: result.cells,
    ...(result.sparkles ? {sparkleLeftOut: result.sparkles.left_out_fraction} : {})};
}

async function seam(options, base) {
  const temporary = options.shots === null;
  const folder = options.shots ?? await mkdtemp(join(tmpdir(), 'anax-seam-'));
  await mkdir(folder, {recursive: true});
  try {
    const {taken, problems, failed} = await seamShots(options, base, folder);
    const rows = [];
    for (const {name, path} of taken) {
      if (name === 'water-down-1010-1000') {
        rows.push({kind: 'seam', name, mask: 'water', ...score(options, ['--preset', name, '--image', path, '--mask', 'water', '--sparkles'])});
      } else if (name === SEAM_LAND.preset) {
        rows.push({kind: 'seam', name, mask: 'land', ...score(options, ['--preset', SEAM_LAND.preset, '--image', path, '--mask', 'land'])});
      } else {
        const [, x, y] = name.split('-');
        const camera = JSON.stringify({region: [Number(x), Number(y)], eye: [128, 128, 4000], fov: 4});
        // The sparkle mask is for the water shots only: the land seam is scored as before.
        for (const mask of ['water', 'land']) rows.push({kind: 'seam', name, mask, ...score(options, ['--preset', 'water-down-1010-1000', '--camera', camera, '--image', path, '--mask', mask, ...(mask === 'water' ? ['--sparkles'] : [])])});
      }
    }
    rows.push({kind: 'seam-problems', consoleErrors: problems.length, requestsFailed: failed.length, errorDetail: problems.slice(0, 3)});
    return rows;
  } finally {
    if (temporary) await rm(folder, {recursive: true, force: true});
  }
}

const f = (value, places = 0) => value === null || value === undefined ? 'n/a' : Number(value).toFixed(places);

function summarise(runs) {
  const groups = new Map();
  for (const run of runs) { const key = `${run.tier}|${run.view}`; groups.set(key, [...(groups.get(key) ?? []), run]); }
  const fields = ['settleS', 'firstDrawS', 'frameHazeMs', 'frameHazeMin', 'frameHazeMax', 'frameNoHazeMs', 'frameNoHazeMin', 'frameNoHazeMax', 'bytesTotalMB', 'rssGB', 'rssBlankGB',
    'glTextures', 'glGeometries', 'sceneTextureMB', 'sceneGeometryMB', 'tilesLoaded', 'tilesFailed', 'requestsFailed', 'consoleErrors', 'oceanGlbFetched'];
  return [...groups.values()].map(list => ({kind: 'summary', view: list[0].view, tier: list[0].tier, passes: list.length, load: list.map(r => r.load[0]),
    ...Object.fromEntries(fields.map(field => [field, median(list.map(r => r[field]))])),
    bytesMB: Object.fromEntries(Object.keys(list[0].bytesMB).map(kind => [kind, median(list.map(r => r.bytesMB[kind] ?? 0))]))}));
}

function printTable(summary) {
  console.log('\n| tier | view | frame haze / none (ms) | min-max haze | settle (s) | first draw (s) | RSS (GB) | tiles | bytes (MB) | GL tex / geo | failed | errors | ocean glb |');
  console.log('| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |');
  for (const s of summary) {
    console.log(`| ${s.tier} | ${s.view} | ${f(s.frameHazeMs)} / ${f(s.frameNoHazeMs)} | ${f(s.frameHazeMin)}-${f(s.frameHazeMax)} | ${f(s.settleS, 1)} | ${f(s.firstDrawS, 1)} | ` +
      `${f(s.rssGB, 2)} | ${f(s.tilesLoaded)} | ${f(s.bytesTotalMB, 1)} | ${f(s.glTextures)} / ${f(s.glGeometries)} | ${f(s.requestsFailed)} | ${f(s.consoleErrors)} | ${f(s.oceanGlbFetched)} |`);
  }
}

async function main() {
  if (process.argv.includes('--help') || process.argv.includes('-h')) { console.log((await readFile(fileURLToPath(import.meta.url), 'utf8')).split('\n').filter(l => l.startsWith('//')).map(l => l.slice(3)).join('\n')); return; }
  const options = parseArgs(process.argv.slice(2));
  options.maps = resolve(options.maps);
  const {demo, base} = await startServer(options.maps);
  const stop = () => demo.kill();
  process.on('SIGINT', () => { stop(); process.exit(130); });
  const emit = async row => { if (options.out) await appendFile(options.out, JSON.stringify(row) + '\n'); };
  if (options.out) await mkdir(dirname(resolve(options.out)), {recursive: true});
  const runs = [];
  try {
    console.log(`measure-3d: ${options.gpu ? 'headed Chrome on the GPU' : 'headless Chrome on SwiftShader'}, ${options.size.join('x')}, tiers ${options.reflections.join(',')}, ${options.passes} pass(es), load ${loadavg().map(v => v.toFixed(2)).join(' ')}`);
    for (const tier of options.reflections) for (let pass = 1; pass <= options.passes; pass++) for (const view of options.views) {
      const row = await measureView(options, base, view, tier, pass);
      runs.push(row);
      await emit(row);
      console.log(`${tier} pass ${pass} ${view}: frame ${f(row.frameHazeMs)} / ${f(row.frameNoHazeMs)} ms, settle ${f(row.settleS, 1)} s, RSS ${f(row.rssGB, 2)} GB, ` +
        `${row.tilesLoaded} tiles, ${row.requestsFailed} failed, ${row.consoleErrors} errors`);
    }
    const summary = summarise(runs);
    for (const row of summary) await emit(row);
    printTable(summary);
    if (options.seam) {
      console.log('\nSeam check (page straight down against the 2D tile, CIEDE2000 region mean):');
      for (let pass = 1; pass <= options.passes; pass++) {
        for (const row of await seam(options, base)) {
          await emit({...row, pass});
          console.log(JSON.stringify({...row, pass}));
        }
      }
    }
  } finally {
    stop();
  }
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) await main();
