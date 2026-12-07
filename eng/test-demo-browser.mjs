// Headless browser acceptance with an owned map launcher, relay and Chrome profile.
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {once} from 'node:events';
import {mkdtemp, readFile, rm} from 'node:fs/promises';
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
