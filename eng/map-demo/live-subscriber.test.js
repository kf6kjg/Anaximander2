import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {decodeOrientation, decodeRelay, encodeOrientation, encodeSubscribe, encodeResync, orientationHeadingTurns} from './live-wire.js';
import {AvatarRole, createSubscriber, DemoActivityKinds, SubscriberModel, viewportSubscription} from './live-subscriber.js';

const vectors = name => JSON.parse(readFileSync(new URL('../../docs/live-map/vectors/' + name + '.json', import.meta.url)));
const sessions = vectors('sessions').subscriber_sessions;
const wire = vectors('wire').vectors;
const bytes = hex => Uint8Array.from(Buffer.from(hex, 'hex'));
const decode = hex => decodeRelay(bytes(hex));
const welcome = wire.find(v => v.id === 'welcome');
const sceneUpdate = wire.find(v => v.id === 'subscriber-update');

for (const session of sessions) test('subscriber session / ' + session.id, () => {
  const model = new SubscriberModel();
  let now = 0;
  for (const {direction, expect, hex, message} of session.steps) {
    now += 200;
    if (direction === 'subscriber-to-relay') {
      if (message.subscribe) model.ownKinds = message.subscribe.kinds || 15;
      const encoded = message.subscribe ? encodeSubscribe(message.subscribe) : encodeResync(message.resync);
      assert.deepEqual(encoded, bytes(hex));
      continue;
    }
    if (expect.result === 'reject') {
      assert.throws(() => model.receive(decode(hex), now), {code: expect.close_code});
      continue;
    }
    const resync = model.receive(decode(hex), now);
    assert.deepEqual(resync.map(u => [u.grid_x, u.grid_y]), expect.resync);
    assert.deepEqual([...model.regions.keys()].sort(), Object.keys(expect.regions).sort());
    for (const [key, expected] of Object.entries(expect.regions)) {
      const r = model.regions.get(key);
      for (const field of ['stream', 'level', 'status', 'epoch']) assert.equal(r[field], expected[field]);
      assert.equal(!!r.discarded, expected.discarded);
      assert.equal(r.seq, BigInt(expected.last_frame_seq));
      assert.equal(r.mode || 'none', expected.mode);
      assert.deepEqual([...r.live.keys()].sort(), Object.keys(expected.live).map(Number).sort());
      for (const [index, entity] of r.live) {
        const exp = expected.live[index];
        assert.equal(entity.kind, exp.kind);
        const divisor = r.layout === 1 ? 256 : 1;
        const {x, y} = entity.samples.at(-1);
        assert.equal(x, (exp.motion[0] + .5) / divisor);
        assert.equal(y, (exp.motion[1] + .5) / divisor);
        assert.equal(!!entity.sprite, !!exp.sprite_reference);
        if (exp.orientation !== undefined) {
          // The viewer holds the heading its newest orientation record gave (1/256 turns, clockwise from north).
          assert.equal(entity.sprite.yaw.value, orientationHeadingTurns(decodeOrientation(exp.orientation)) * 256);
        }
      }
    }
  }
});

test('subscriber wire vectors', () => {
  for (const v of wire.filter(v => v.direction === 'subscriber-to-relay' && v.expect.result === 'accept')) {
    assert.deepEqual(v.message.subscribe ? encodeSubscribe(v.message.subscribe) : encodeResync(v.message.resync), bytes(v.hex));
  }
  const m = new SubscriberModel();
  m.receive(decode(welcome.hex), 0);
  assert.deepEqual(m.receive(decode(sceneUpdate.hex), 0), []);
  assert.deepEqual(m.scene(0)[0].dots, [{kind: 1, avatarRole: AvatarRole.Unknown,
    x: (32768 + .5) / 256, y: (16384 + .5) / 256}]);
  assert.equal(m.scene(0)[1].stale, true);
  const mismatch = wire.find(v => v.id === 'subscriber-level-mismatch');
  assert.equal(m.receive(decode(mismatch.hex), 0).length, 1);
});

test('an avatar role changes the marker without changing its motion and is invalid on a physical object', () => {
  const m = new SubscriberModel();
  m.receive(decode(welcome.hex), 0);
  const update = decode(sceneUpdate.hex);
  const state = update.regions[0].frames[0].states[0];
  state.avatar_role = AvatarRole.Bot;
  assert.deepEqual(m.receive(update, 0), []);
  assert.equal(m.scene(0)[0].dots[0].avatarRole, AvatarRole.Bot);

  const invalid = decode(sceneUpdate.hex);
  invalid.regions[0].stream++;
  const physical = invalid.regions[0].frames[0].states[0];
  physical.kind = 2;
  physical.avatar_role = AvatarRole.Bot;
  assert.equal(m.receive(invalid, 1).length, 1);
});

const orientationBytes = records => Uint8Array.from(records.flatMap(([index, code]) =>
  [index & 255, index >> 8, code & 255, (code >> 8) & 255, code >> 16]));
const heading = (...q) => orientationHeadingTurns(decodeOrientation(encodeOrientation(...q)));

test('orientation codes decode to the rotation and its map heading', () => {
  const s = Math.SQRT1_2;
  assert.equal(encodeOrientation(0, 0, 0, 1), 3 | (63 << 2) | (63 << 9) | (63 << 16), 'identity');
  assert.equal(heading(0, 0, 0, 1), 0);
  // A quarter turn counterclockwise from above is three quarters clockwise; a quarter turn clockwise is a quarter.
  assert.ok(Math.abs(heading(0, 0, s, s) - .75) < .003);
  assert.ok(Math.abs(heading(0, 0, -s, s) - .25) < .003);
  assert.ok(Math.abs(heading(0, 0, 1, 0) - .5) < .003, 'a half turn about up');
  // The negated quaternion is the same rotation and the same code.
  assert.equal(encodeOrientation(0, 0, -s, -s), encodeOrientation(0, 0, s, s));
  // Pitch and roll do not turn the heading: nose up 30 degrees, rolled 40 degrees, turned 90 degrees clockwise.
  const rad = d => d * Math.PI / 180, [y, p, r] = [rad(-90) / 2, rad(30) / 2, rad(40) / 2];
  const q = [Math.sin(r) * Math.cos(p) * Math.cos(y) - Math.cos(r) * Math.sin(p) * Math.sin(y),
    Math.cos(r) * Math.sin(p) * Math.cos(y) + Math.sin(r) * Math.cos(p) * Math.sin(y),
    Math.cos(r) * Math.cos(p) * Math.sin(y) - Math.sin(r) * Math.sin(p) * Math.cos(y),
    Math.cos(r) * Math.cos(p) * Math.cos(y) + Math.sin(r) * Math.sin(p) * Math.sin(y)];
  assert.ok(Math.abs(heading(...q) - .25) < .003);
  // Non-finite and zero rotations are the identity.
  assert.equal(encodeOrientation(NaN, 0, 0, 1), encodeOrientation(0, 0, 0, 1));
  assert.equal(encodeOrientation(0, 0, 0, 0), encodeOrientation(0, 0, 0, 1));
});

test('sprite metadata skips producer-only private fields and the reserved yaw field', () => {
  const wrap = (field, body) => [field * 8 + 2, body.length, ...body];
  const token = '0123456789abcdef';
  const state = [8, 1, 16, 1, 24, 3, ...wrap(8, Buffer.from(token)), 72, 77,
    ...wrap(10, [120]), ...wrap(11, [121]), 96, 100, 104, 100];
  const bytes = wrap(3, wrap(7, wrap(5, state)));
  assert.equal(decodeRelay(Uint8Array.from(bytes)).regions[0].frames[0].states[0].root_yaw, undefined);
  const m = new SubscriberModel();
  m.receive(decode(welcome.hex), 0);
  const message = decode(sceneUpdate.hex);
  const frame = message.regions[0].frames[0];
  Object.assign(frame.states[0], {kind: 3, sprite_reference: token, footprint_width_cm: 800, footprint_height_cm: 1200});
  const index = frame.states[0].index;
  frame.orientation = orientationBytes([[index, encodeOrientation(0, 0, 0, 1)]]);
  // A sprite without its orientation record is a violation of the region.
  const bare = structuredClone(message);
  bare.regions[0].frames[0].orientation = undefined;
  const strict = new SubscriberModel();
  strict.receive(decode(welcome.hex), 0);
  assert.equal(strict.receive(bare, 0).length, 1);
  // Moving south while facing north must not turn the sprite around.
  new DataView(frame.motion.buffer, frame.motion.byteOffset).setInt8(9, -8);
  assert.deepEqual(m.receive(message, 0), []);
  assert.equal(m.scene(0)[0].dots[0].heading, 0);
  assert.deepEqual(m.scene(0)[0].dots[0].sprite, {reference: token, width: 8, length: 12});

  const [region] = message.regions;
  const update = (t, frames, status = 0) => m.receive({gone: [], regions: [{...region, frames, status}]}, t);
  const turned = orientationBytes([[index, encodeOrientation(0, 0, -Math.SQRT1_2, Math.SQRT1_2)]]);
  assert.deepEqual(update(1000, [{...frame, kind: 0, frame_seq: 2n, t_ms: 1000n, states: [], motion: undefined, orientation: turned}]), []);
  assert.ok(Math.abs(m.scene(3000)[0].dots[0].heading - Math.PI / 2) < .02);
  assert.deepEqual(update(3000, [], 1), []);
  assert.equal(m.scene(3000)[0].dots[0].sprite, undefined);
});

test('public protobuf bounds, unknown groups, merged submessages and fixed-width integers', () => {
  assert.throws(() => decodeRelay(new Uint8Array(1048577)), {code: 1009});
  for (const hex of ['00', '0f', '0801', '0a04', '4b54', '4801ff', '0a0218ff', '0a06188080808010',
    '48ffffffffffffffffff02']) assert.throws(() => decode(hex), {code: 1007});
  const {welcome} = decode('4b50014c0a051d400000000a03208020');
  assert.equal(welcome.max_tiles, 64);
  assert.equal(welcome.max_regions, 4096);
});

test('exclusive viewport edges, unsigned coordinates and coarsening respect the welcome', () => {
  const view = {west: 256, south: -32, east: 512, north: 256, zoom: .2};
  assert.deepEqual(viewportSubscription(view, 64), {zoom: 1, tile_x_min: 1, tile_x_max: 1, tile_y_min: 0, tile_y_max: 0});
  const large = {...view, west: 0, east: 4096, north: 4096};
  assert.equal(viewportSubscription(large, 4).zoom, 4);
  const extreme = viewportSubscription({...large, east: 2 ** 40, north: 2 ** 40}, 1);
  assert.equal(extreme.zoom, 8);
  assert.equal(extreme.tile_x_min, extreme.tile_x_max);
  assert.equal(extreme.tile_y_min, extreme.tile_y_max);
});

test('Classic fixes avatar dots between whole-meter snapshots and applies removals immediately', () => {
  const model = new SubscriberModel();
  model.receive(decode(welcome.hex), 0);
  const message = decode(sceneUpdate.hex);
  model.receive(message, 0);
  const [region] = message.regions;
  const snapshot = region.frames[0];
  const seen = now => Array.from(model.classicPeople(now)[0].dots);
  assert.deepEqual(seen(0), [{x: 128, y: 64}]);

  const motion = snapshot.motion.slice();
  new DataView(motion.buffer).setUint16(2, 400 * 128, true);
  const send = (frame, time) => model.receive({gone: [], regions: [{...region, frames: [frame]}]}, time);
  const delta = {...snapshot, kind: 0, frame_seq: 2n, t_ms: 200n, states: [], motion};
  assert.deepEqual(send(delta, 200), []);
  assert.deepEqual(seen(59_999), [{x: 128, y: 64}]);
  assert.deepEqual(seen(60_000), [{x: 200, y: 64}]);

  const {index} = snapshot.states[0];
  assert.deepEqual(send({...delta, frame_seq: 3n, t_ms: 400n, motion: undefined, states: [{index, op: 4}]}, 60_001), []);
  assert.deepEqual(seen(60_001), []);
});

test('motion interpolates one span behind, holds after the newest record and freezes stale', () => {
  const m = new SubscriberModel();
  const steps = sessions[0].steps;
  m.receive(decode(steps[0].hex), 0);
  m.receive(decode(steps[2].hex), 0);
  m.receive(decode(steps[3].hex), 200);
  const initial = (25600 + .5) / 256;
  assert.equal(m.scene(300)[0].dots[0].x, initial + .5);
  assert.equal(m.scene(1000)[0].dots[0].x, initial + 1);
  const stale = decode(steps[3].hex);
  stale.regions[0].status = 1;
  stale.regions[0].frames = [];
  m.receive(stale, 300);
  assert.equal(m.scene(4000)[0].dots[0].x, initial + .5);
});

test('visibility disconnects and resets all streams, subscribing anew when visible', t => {
  const doc = new EventTarget(), sockets = [];
  class Socket {
    static OPEN = 1;
    readyState = 1;
    extensions = '';
    sent = [];
    constructor(url, protocol) { this.protocol = protocol; sockets.push(this); }
    send(data) { this.sent.push(data); }
    close(code) { this.code = code; this.readyState = 3; }
    receive(hex) { this.onmessage({data: bytes(hex).buffer}); }
  }
  let now = 0;
  const timers = new Map();
  let id = 0;
  t.mock.method(globalThis, 'setTimeout', (fn, delay) => {
    timers.set(++id, {fn, at: now + delay});
    return id;
  });
  t.mock.method(globalThis, 'clearTimeout', key => timers.delete(key));
  const oldPerformance = Object.getOwnPropertyDescriptor(globalThis, 'performance');
  Object.defineProperty(globalThis, 'performance', {value: {now: () => now}, configurable: true});
  t.after(() => Object.defineProperty(globalThis, 'performance', oldPerformance));
  function advance(time) {
    now = time;
    for (const [key, {fn, at}] of timers) {
      if (at <= now) { timers.delete(key); fn(); }
    }
  }
  const oldSocket = Object.getOwnPropertyDescriptor(globalThis, 'WebSocket');
  Object.defineProperty(globalThis, 'WebSocket', {value: Socket, configurable: true});
  globalThis.document = doc;
  t.after(() => {
    if (oldSocket) Object.defineProperty(globalThis, 'WebSocket', oldSocket);
    else delete globalThis.WebSocket;
    delete globalThis.document;
  });
  const statuses = [], s = createSubscriber({url: 'ws://example.invalid', kinds: DemoActivityKinds,
    onStatus: v => statuses.push(v)});
  const view = {west: 256, east: 512, north: 256, south: 0, zoom: 0};
  s.setViewport(view);
  const ws = sockets[0];
  ws.onopen();
  ws.receive(welcome.hex);
  s.setViewport(view);
  assert.equal(ws.sent.length, 1);
  assert.deepEqual(ws.sent[0], encodeSubscribe({zoom: 1, tile_x_min: 1, tile_x_max: 1, kinds: 7}));
  ws.receive(sceneUpdate.hex);
  assert.equal(s.scene().length, 2);
  doc.hidden = true;
  doc.dispatchEvent(new Event('visibilitychange'));
  assert.deepEqual(s.scene(), []);
  ws.receive(sceneUpdate.hex);
  assert.deepEqual(s.scene(), []);
  doc.hidden = false;
  doc.dispatchEvent(new Event('visibilitychange'));
  sockets[1].onopen();
  sockets[1].receive(welcome.hex);
  const next = sockets[1];
  assert.deepEqual(next.sent, ws.sent);
  s.setViewport({...view, west: 512, east: 768});
  s.setViewport({...view, west: 768, east: 1024});
  advance(249);
  assert.equal(next.sent.length, 1);
  advance(250);
  assert.deepEqual(next.sent[1], encodeSubscribe({zoom: 1, tile_x_min: 3, tile_x_max: 3, kinds: 7}));
  const mismatch = wire.find(v => v.id === 'subscriber-level-mismatch').hex;
  next.receive(mismatch);
  next.receive(mismatch.replace('1803', '1804'));
  assert.equal(next.sent.length, 3);
  advance(1249);
  assert.equal(next.sent.length, 3);
  advance(1250);
  assert.equal(next.sent.length, 4);
  assert.deepEqual(next.sent[3], next.sent[2]);
  assert.deepEqual(statuses, ['Connecting', 'Live', 'Hidden', 'Connecting', 'Live']);
  const afterDrop = sockets.length;
  next.onclose();
  assert.deepEqual(s.scene(), []);
  advance(2749);
  advance(2750);
  assert.equal(sockets.length, afterDrop + 1);
  s.close();
  advance(50000);
  assert.equal(sockets.length, afterDrop + 1);
});

test('aggregate counts are planar by kind with rows running north from the southwest', () => {
  const m = new SubscriberModel();
  m.receive(decode(welcome.hex), 0);
  const update = decode(sceneUpdate.hex);
  update.regions.length = 1;
  const u = update.regions[0], f = u.frames[0];
  u.level = 5;
  u.params.aggregate_cell_m = 64;
  f.kind = 2;
  f.motion = undefined;
  f.states = [];
  f.aggregate = new Uint8Array(64);
  [4, 12, 33, 255].forEach((count, k) => { f.aggregate[k * 16 + 9] = count; });
  assert.deepEqual(m.receive(update, 0), []);
  const region = m.scene(0)[0];
  assert.deepEqual(region.dots, []);
  assert.deepEqual(region.cells, [{x: 64, y: 128, size: 64, counts: [4, 12, 33, 255]}]);
  m.ownKinds = 1;
  u.stream++;
  assert.equal(m.receive(update, 0).length, 1);
  assert.deepEqual(m.scene(0), []);
});

test('relay decoder bounds region lists and preserves frame overflow for region resync', () => {
  const repeated = new Uint8Array([0x1a, 0, 0x1a, 0]);
  assert.throws(() => decodeRelay(repeated, 1), {code: 1008});
  const frames = Array.from({length: 100}, () => [0x3a, 0]).flat();
  const region = decodeRelay(Uint8Array.of(0x1a, 0xc8, 1, ...frames)).regions[0];
  assert.equal(region.frames.length, 11);
  const model = new SubscriberModel();
  model.receive({welcome: {max_regions: 1}, gone: [], regions: []}, 0);
  region.stream = 1;
  region.params = {frame_interval_ms: 100, frames_per_message: 1, layout: 1,
    kinds: 15, aggregate_cell_m: 0, paused: 0};
  assert.deepEqual(model.receive({regions: [region], gone: []}, 1), [region]);
});
