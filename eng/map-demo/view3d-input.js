// The 3D page's pointer, wheel, touch and key handling (ADR 0059, Controls; the engine is three.js, ADR 0073). The arithmetic is in
// view3d-controls.js; this module turns browser events into those calls. It touches no engine: the page gives it the view, a way to change it
// and the ground under a screen point.
//
//   host.state    the page's shared state: `view`, `busy` (a gesture is running, so the settle step waits), `fitted` (the first view) and `limits`
//   host.canvas   the element that takes pointer and wheel events; host.stage the focusable element around it that takes keys
//   host.changeView(view), host.groundAt(x, y), host.reanchor(), host.scheduleSettle(), host.cameraShape(), host.onGround(view)
//   host.reducedMotion   a `prefers-reduced-motion` MediaQueryList
import {orbit} from './view3d-logic.js';
import {DOUBLE_CLICK_ZOOM, KEY_SLIDE_RATE, KEY_TILT_RATE, KEY_TURN_RATE, TILT_PER_PIXEL, TOUCH_TILT_DEAD_PIXELS, TOUCH_TWIST_DEAD_RADIANS, dragKind, easeOut,
  easedSpeed, grabPan, keyAction, lerpView, northUp, rampSpeed, slideForward, tiltBy, toggleTilt, turnBy, twoFingers, wheelExponent, zoomAbout}
  from './view3d-controls.js';

export function bindControls(host) {
  const {canvas, stage, state, changeView, groundAt, reanchor, scheduleSettle, cameraShape, onGround, reducedMotion} = host;
  const $ = id => document.getElementById(id);
  let animation = 0;
  const cancelAnimation = () => { cancelAnimationFrame(animation); animation = 0; };
  // Animate the view: `frame(t)` gives the view at t from 0 to 1. Any input cancels it. Reduced motion jumps to the end.
  function animate(milliseconds, frame) {
    cancelAnimation();
    if (reducedMotion.matches) { changeView(frame(1)); scheduleSettle(); return; }
    const started = performance.now();
    const step = now => {
      const t = Math.min(1, (now - started) / milliseconds);
      changeView(frame(t));
      if (t < 1) animation = requestAnimationFrame(step); else { animation = 0; scheduleSettle(); }
    };
    animation = requestAnimationFrame(step);
  }
  const zoomLevels = levels => {
    const start = state.view, target = [start.x, start.y, start.z];
    animate(250, t => zoomAbout(start, target, 0.5 ** (levels * easeOut(t)), state.limits));
  };

  // Google Maps' controls (ADR 0059, Controls). Mouse: drag pans by grabbing the ground; right-drag, middle-drag or Ctrl-drag turns and tilts; the
  // wheel zooms toward the cursor; a double click zooms in toward the point. Touch: one finger pans; two fingers pinch to zoom, twist to turn
  // and drag together up or down to tilt. Pressing or releasing Ctrl (or Cmd) during a left-drag switches between panning and turning at the
  // next move, as holding it from the start would. Keys (map focused): arrows pan, Shift+arrows turn and tilt, + and - zoom, Home returns.
  const pointers = new Map();
  let gesture = null, wheel = null;
  const at = event => { const box = canvas.getBoundingClientRect(); return {x: event.clientX - box.left, y: event.clientY - box.top}; };
  const finish = () => { gesture = null; state.busy = false; scheduleSettle(); };
  const startPan = (x, y, button = 0) => { gesture = {kind: 'pan', grab: groundAt(x, y), button}; };
  const startRotate = button => { reanchor(); gesture = {kind: 'rotate', button}; };
  canvas.addEventListener('contextmenu', event => event.preventDefault());
  canvas.addEventListener('pointerdown', event => {
    if (!state.view || (event.pointerType === 'mouse' && event.button > 2)) return;
    stage.focus({preventScroll: true});
    cancelAnimation();
    canvas.setPointerCapture(event.pointerId);
    pointers.set(event.pointerId, {...at(event), type: event.pointerType});
    state.busy = true;
    if (pointers.size === 1) {
      const point = pointers.get(event.pointerId);
      // The button is kept: a move event does not say which button is down, and the modifiers are read again on every move.
      const button = event.pointerType === 'mouse' ? event.button : 0;
      if (dragKind(event) === 'rotate') startRotate(button); else startPan(point.x, point.y, button);
    } else if (pointers.size === 2) {
      const [a, b] = [...pointers.values()];
      const middle = {x: (a.x + b.x) / 2, y: (a.y + b.y) / 2};
      reanchor();
      gesture = {kind: 'touch', last: [{x: a.x, y: a.y}, {x: b.x, y: b.y}], target: groundAt(middle.x, middle.y), lockY: middle.y,
        tilt: 0, tilting: false, twist: 0, twisting: false};
    }
  });
  const release = event => {
    if (!pointers.delete(event.pointerId)) return;
    if (pointers.size === 0) finish();
    else if (pointers.size === 1 && gesture?.kind === 'touch') { const [rest] = pointers.values(); startPan(rest.x, rest.y); }
  };
  canvas.addEventListener('pointerup', release);
  canvas.addEventListener('pointercancel', release);
  canvas.addEventListener('pointermove', event => {
    const last = pointers.get(event.pointerId);
    if (!last || !state.view || !gesture) return;
    const now = at(event), dx = now.x - last.x, dy = now.y - last.y;
    last.x = now.x;
    last.y = now.y;
    if (last.type === 'mouse' && (gesture.kind === 'pan' || gesture.kind === 'rotate')) {
      const kind = dragKind({pointerType: 'mouse', button: gesture.button, ctrlKey: event.ctrlKey, metaKey: event.metaKey});
      // A pan taken over grabs the ground under the cursor now, so the view does not jump.
      if (kind !== gesture.kind) { if (kind === 'rotate') startRotate(gesture.button); else startPan(now.x, now.y, gesture.button); }
    }
    if (gesture.kind === 'pan') {
      if (gesture.grab) changeView(grabPan(state.view, cameraShape(), gesture.grab, now.x, now.y));
    } else if (gesture.kind === 'rotate') {
      changeView({...state.view, ...orbit(state.view, dx, dy)});
    } else if (gesture.kind === 'touch' && pointers.size >= 2) {
      const [a, b] = [...pointers.values()];
      const change = twoFingers(gesture.last, [{x: a.x, y: a.y}, {x: b.x, y: b.y}]);
      gesture.last = [{x: a.x, y: a.y}, {x: b.x, y: b.y}];
      let next = gesture.target && change.scale > 0 ? zoomAbout(state.view, gesture.target, 1 / change.scale, state.limits) : state.view;
      // Turning and tilting wait for a deliberate move, so a plain pinch does not wobble the view.
      gesture.twist += change.twist;
      const turn = gesture.twisting ? change.twist : Math.abs(gesture.twist) > TOUCH_TWIST_DEAD_RADIANS ?
        gesture.twist - Math.sign(gesture.twist) * TOUCH_TWIST_DEAD_RADIANS : 0;
      if (turn !== 0) gesture.twisting = true;
      gesture.tilt += change.dy;
      const lift = gesture.tilting ? change.dy : Math.abs(gesture.tilt) > TOUCH_TILT_DEAD_PIXELS ?
        gesture.tilt - Math.sign(gesture.tilt) * TOUCH_TILT_DEAD_PIXELS : 0;
      if (lift !== 0) gesture.tilting = true;
      if (turn !== 0) next = turnBy(next, -turn);
      if (lift !== 0) next = tiltBy(next, -lift * TILT_PER_PIXEL); // (tilting clamps the pitch, so a pinch alone leaves straight down alone)
      // The point first under the middle of the fingers stays under it (the height of the middle is held), so the view also pans.
      if (gesture.target) next = grabPan(next, cameraShape(), gesture.target, change.midpoint.x, gesture.lockY);
      changeView(next);
    }
  });
  canvas.addEventListener('wheel', event => {
    event.preventDefault();
    if (!state.view) return;
    cancelAnimation();
    const point = at(event), now = performance.now(), view = state.view;
    // Every wheel event of one burst zooms about the same ground point: the depth buffer is not redrawn between them.
    if (!wheel || now - wheel.time > 300 || Math.hypot(point.x - wheel.x, point.y - wheel.y) > 3) {
      wheel = {...point, target: groundAt(point.x, point.y) ?? [view.x, view.y, view.z]};
    }
    wheel.time = now;
    changeView(zoomAbout(state.view, wheel.target, Math.exp(wheelExponent(event)), state.limits));
    scheduleSettle();
  }, {passive: false});
  canvas.addEventListener('dblclick', event => {
    if (!state.view || event.ctrlKey || event.metaKey || event.button !== 0) return;
    const point = at(event), start = state.view, target = groundAt(point.x, point.y) ?? [start.x, start.y, start.z];
    animate(250, t => zoomAbout(start, target, DOUBLE_CLICK_ZOOM ** easeOut(t), state.limits));
  });

  // Held arrow keys (ADR 0059, Controls): each key down is one direction on its axis; a frame loop ramps each axis's speed toward the sum of
  // the held directions, so motion eases in on press and out on release. Reduced motion skips the ramps, not the motion.
  const held = new Map(); // key -> {axis, direction}
  let motion = null;      // {turn, slide, tilt, time, frame} while moving
  const target = axis => Math.max(-1, Math.min(1, [...held.values()].reduce((sum, hold) => sum + (hold.axis === axis ? hold.direction : 0), 0)));
  const moveHeld = now => {
    const seconds = Math.min(0.1, (now - motion.time) / 1000);
    motion.time = now;
    for (const axis of ['turn', 'slide', 'tilt']) {
      motion[axis] = reducedMotion.matches ? target(axis) : rampSpeed(motion[axis], target(axis), seconds);
    }
    let next = state.view;
    if (motion.turn) next = turnBy(next, easedSpeed(motion.turn) * KEY_TURN_RATE * seconds);
    if (motion.slide) next = slideForward(next, easedSpeed(motion.slide) * KEY_SLIDE_RATE * state.view.range * seconds);
    if (motion.tilt) next = tiltBy(next, easedSpeed(motion.tilt) * KEY_TILT_RATE * seconds);
    if (next !== state.view) changeView(next);
    if (motion.turn === 0 && motion.slide === 0 && motion.tilt === 0 && held.size === 0) { motion = null; state.busy = false; scheduleSettle(); return; }
    motion.frame = requestAnimationFrame(moveHeld);
  };
  const releaseAll = () => held.clear();
  stage.addEventListener('keyup', event => { held.delete(event.key); });
  stage.addEventListener('blur', releaseAll);
  stage.addEventListener('keydown', event => {
    if (event.key === 'Control' || event.key === 'Meta' || event.key === 'Alt') { releaseAll(); return; }
    const action = state.view && keyAction(event);
    if (!action) return;
    event.preventDefault();
    cancelAnimation();
    if (action.type === 'hold') {
      held.set(event.key, action);
      if (!motion) {
        if (action.axis !== 'slide') reanchor(); // turn and tilt about what is in the middle of the screen, as a drag does
        state.busy = true;
        motion = {turn: 0, slide: 0, tilt: 0, time: performance.now()};
        motion.frame = requestAnimationFrame(moveHeld);
      }
      return;
    }
    const view = state.view;
    if (action.type === 'zoom') changeView(zoomAbout(view, [view.x, view.y, view.z], action.factor, state.limits));
    else if (action.type === 'home' && state.fitted) changeView(onGround(state.fitted));
    scheduleSettle();
  });
  // The on-screen controls, for a pointer without the gestures and for assistive technology.
  $('compass').addEventListener('click', () => { const start = state.view; if (start) animate(250, t => lerpView(start, northUp(start), easeOut(t))); });
  $('tilt-toggle').addEventListener('click', () => { const start = state.view; if (start) animate(250, t => lerpView(start, toggleTilt(start), easeOut(t))); });
  $('zoom-in').addEventListener('click', () => { if (state.view) zoomLevels(1); });
  $('zoom-out').addEventListener('click', () => { if (state.view) zoomLevels(-1); });
  return {animate, cancelAnimation};
}
