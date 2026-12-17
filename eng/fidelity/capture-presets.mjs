// Takes one 3D-page screenshot per camera preset of a map folder, for the fidelity measurements (docs/fidelity-capture.md).
// Drives the three.js page (ADR 0073) through `window.anax3d`. Read-only: it starts `eng/demo.py --maps DIR --no-database --port 0` and a separate headless Chrome with software WebGL (SwiftShader), makes
// the 3D canvas fill the window, applies each preset through window.anax3dPresets, waits until the tile loading settles and saves
// OUT/<preset>.png at the window size (default 1600x900, the size the Firestorm shots use). It stops only the two processes it started.
//
//   node --experimental-websocket eng/fidelity/capture-presets.mjs --maps DIR --out DIR [--size 1600x900] [--only name,name] [--query aerial=off]
//
// `--query` is appended to the page's address (`aerial=off` leaves the aerial pass out, ADR 0064).
import {spawn} from 'node:child_process';
import {mkdir, mkdtemp, readFile, rm, writeFile} from 'node:fs/promises';
import {tmpdir} from 'node:os';
import {join} from 'node:path';

const args = new Map();
for (let i = 2; i < process.argv.length; i += 2) args.set(process.argv[i].replace(/^--/, ''), process.argv[i + 1]);
const maps = args.get('maps'), out = args.get('out');
if (!maps || !out) throw new Error('usage: capture-presets.mjs --maps DIR --out DIR [--size 1600x900] [--only name,name]');
const [width, height] = (args.get('size') ?? '1600x900').split('x').map(Number);
const only = args.has('only') ? new Set(args.get('only').split(',')) : null;
// The region bounds and labels are the viewer's own overlays, not part of the render being measured: pinned off unless `--query` says otherwise.
const query = '?' + new URLSearchParams({bounds: 'off', labels: 'off', ...Object.fromEntries(new URLSearchParams(args.get('query') ?? ''))});
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
await mkdir(out, {recursive: true});

const demo = spawn('python3', ['eng/demo.py', '--maps', maps, '--no-database', '--port', '0'], {stdio: ['ignore', 'pipe', 'pipe']});
const profile = await mkdtemp(join(tmpdir(), 'anax-capture-'));
let chrome = null, socket = null;
try {
  const base = await new Promise((resolve, reject) => {
    const scan = chunk => { const found = String(chunk).match(/http:\/\/127\.0\.0\.1:\d+/); if (found) resolve(found[0]); };
    demo.stdout.on('data', scan);
    demo.stderr.on('data', scan);
    demo.on('exit', code => reject(new Error(`the demo server exited with ${code}`)));
    setTimeout(() => reject(new Error('the demo server did not start')), 60000);
  });
  chrome = spawn(process.env.ANAX_DEMO_CHROME || 'google-chrome', ['--headless', '--no-first-run', '--disable-background-networking',
    '--disable-component-update', '--disable-default-apps', '--enable-unsafe-swiftshader', '--use-angle=swiftshader',
    '--remote-debugging-port=0', '--user-data-dir=' + profile, 'about:blank'], {stdio: 'ignore'});
  let port = null;
  for (let i = 0; i < 200 && !port; i++) {
    try { port = (await readFile(join(profile, 'DevToolsActivePort'), 'utf8')).split('\n')[0]; } catch { await sleep(100); }
  }
  if (!port) throw new Error('Chrome did not start');
  const targets = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
  socket = new WebSocket(targets.find(target => target.type === 'page').webSocketDebuggerUrl);
  await new Promise(resolve => socket.addEventListener('open', resolve, {once: true}));
  let counter = 0;
  const pending = new Map(), problems = [];
  socket.addEventListener('message', event => {
    const message = JSON.parse(event.data);
    if (pending.has(message.id)) { pending.get(message.id)(message); pending.delete(message.id); }
    if (message.method === 'Runtime.exceptionThrown') problems.push(message.params.exceptionDetails.text);
    if (message.method === 'Network.loadingFailed') problems.push('failed ' + message.params.errorText);
  });
  const call = (method, params = {}) => new Promise(resolve => { const id = ++counter; pending.set(id, resolve); socket.send(JSON.stringify({id, method, params})); });
  const evaluate = async expression => {
    const reply = await call('Runtime.evaluate', {expression, returnByValue: true, awaitPromise: true});
    if (reply.result?.exceptionDetails) throw new Error(JSON.stringify(reply.result.exceptionDetails));
    return reply.result?.result?.value;
  };
  await call('Page.enable'); await call('Runtime.enable'); await call('Network.enable');
  await call('Emulation.setDeviceMetricsOverride', {width, height, deviceScaleFactor: 1, mobile: false});
  await call('Page.navigate', {url: base + '/3d' + query});
  for (let i = 0; i < 360 && await evaluate("document.body?.dataset.ready") !== 'true'; i++) await sleep(500);
  if (await evaluate("document.body?.dataset.ready") !== 'true') throw new Error('the 3D page did not show a tileset');
  // The canvas fills the window and sits above the page's own panels, so the screenshot is the 3D view only.
  await evaluate(`(() => { const style = document.createElement('style');
    style.textContent = '#stage{position:fixed!important;left:0;top:0;width:${width}px!important;height:${height}px!important;z-index:100000}';
    document.head.append(style); anax3d.resize(); })()`);
  await sleep(500);
  const names = JSON.parse(await evaluate('JSON.stringify(anax3dPresets.names())')).filter(name => !only || only.has(name));
  const settle = async () => {
    let last = '', same = 0;
    for (let i = 0; i < 240 && same < 6; i++) {
      await sleep(500);
      await evaluate('anax3d.requestRender()');
      const now = await evaluate('JSON.stringify([anax3d.stats.loaded, anax3d.stats.failed, anax3d.stats.queued, anax3d.stats.downloading, anax3d.stats.parsing, document.body.dataset.tilesBusy])');
      same = now === last ? same + 1 : 0;
      last = now;
    }
    await sleep(1500);
  };
  const shots = [];
  for (const name of names) {
    if (!await evaluate(`anax3dPresets.apply(${JSON.stringify(name)})`)) throw new Error(`preset ${name} was not applied`);
    await settle();
    const image = await call('Page.captureScreenshot', {format: 'png'});
    await writeFile(join(out, `${name}.png`), Buffer.from(image.result.data, 'base64'));
    const state = JSON.parse(await evaluate(`JSON.stringify({fovy: anax3d.fovy * 180 / Math.PI,
      width: anax3d.renderer.domElement.width, height: anax3d.renderer.domElement.height, loaded: anax3d.stats.loaded, failed: anax3d.stats.failed,
      aerial: anax3d.aerial})`));
    shots.push({name, ...state});
    console.log(`${name}.png ${state.width}x${state.height} fovy=${state.fovy.toFixed(3)} tiles=${state.loaded} failed=${state.failed} ` +
      `aerial=${state.aerial?.on ? state.aerial.file : 'off'}`);
  }
  await writeFile(join(out, 'capture.json'), JSON.stringify({size: [width, height], problems, shots}, null, 1) + '\n');
  console.log('page problems:', problems.length ? problems.join(' | ') : 'none');
} finally {
  socket?.close();
  if (chrome) {
    const exited = new Promise(resolve => chrome.once('exit', resolve));
    chrome.kill();
    await Promise.race([exited, sleep(10000)]);
  }
  demo.kill();
  await rm(profile, {recursive: true, force: true, maxRetries: 10, retryDelay: 300});
}
