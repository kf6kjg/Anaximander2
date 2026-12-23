// How far the edge between a region's water and the open ocean shows (ADR 0098): an expression for the 3D page that draws a frame, finds where the edge runs from the
// camera and the plane at the ocean's height, and reads the water's colour as a function of the distance from it. The browser check (eng/test-demo-browser.mjs)
// holds fixtures to it; it gives the same numbers on real tiles, for a view with no land near the edge.
//
// The pixels of the water within REACH metres of the edge are taken by their distance from it, a metre at a time, the region's side negative. Each is compared
// with the pixel one metre farther along its row or column (whichever gets there sooner), and a metre's change is the mean of those differences, signed, so the
// waves cancel and what follows the edge stays: the line itself, a band beside it, the rim of the ground seen through the water. `step` is the greatest change of
// a channel over a metre and `at` where, `beyond` the same more than NEAR metres from the edge, where only the water's own change is left. A metre's detail is the
// mean difference of neighbouring pixels: ripples and caustics; `detail` is the greatest change of that from two metres to the next two and `detailAt` where.
// `line` is the mean difference between the two pixels on either side of the edge itself and `beside` that of neighbours next to them: a thin or dotted line
// raises the first. All in display levels (of 255). `seamShows` is the bound.

export const REACH = 40, NEAR = 28;

/** The page expression. `level` lists the regions ('x,y') whose water stands at the ocean's height, `others` any more regions; neither are ocean. */
export const seamExpression = ({level, others = [], ocean = 20, far = 400, draw = true}) => `(async () => {
  const {renderer, camera} = anax3d, gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight, REACH = ${REACH}, NEAR = ${NEAR};
  ${draw ? 'anax3d.bench(1);' : ''}
  const data = new Uint8Array(w * h * 4);
  gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, data);
  camera.updateMatrixWorld();
  const shift = anax3d.gridToWorld(0, 0, 0), m = camera.matrixWorld.elements, eye = [m[12] - shift.x, m[13] - shift.y, m[14] - shift.z];
  const tanY = Math.tan(camera.fov * Math.PI / 360), tanX = tanY * camera.aspect;
  const level = new Set(${JSON.stringify(level)}), others = new Set(${JSON.stringify(others)}), key = (x, y) => x + ',' + y;
  const kindOf = (x, y) => level.has(key(x, y)) ? 2 : others.has(key(x, y)) ? 0 : 1;
  const kind = new Int8Array(w * h), from = new Float32Array(w * h).fill(NaN); // 1 the ocean, 2 a region's water at its level, 0 anything else
  for (let j = 0; j < h; j++) for (let i = 0; i < w; i++) {
    const x = (2 * (i + 0.5) / w - 1) * tanX, y = (2 * (j + 0.5) / h - 1) * tanY, d = [0, 1, 2].map(k => m[k] * x + m[4 + k] * y - m[8 + k]);
    if (!(d[2] < 0)) continue;
    const s = (${ocean} - eye[2]) / d[2];
    if (s * Math.hypot(...d) > ${far}) continue;
    const gx = eye[0] + d[0] * s, gy = eye[1] + d[1] * s, cx = Math.floor(gx / 256), cy = Math.floor(gy / 256), own = kindOf(cx, cy);
    kind[j * w + i] = own;
    if (!own) continue;
    let best = Infinity;
    for (let b = -1; b <= 1; b++) for (let a = -1; a <= 1; a++) {
      if (kindOf(cx + a, cy + b) !== 3 - own) continue;
      const west = (cx + a) * 256, south = (cy + b) * 256;
      best = Math.min(best, Math.hypot(Math.max(west - gx, 0, gx - west - 256), Math.max(south - gy, 0, gy - south - 256)));
    }
    if (best < REACH) from[j * w + i] = own === 1 ? best : -best;
  }
  const gap = (a, b) => Math.max(...[0, 1, 2].map(c => Math.abs(data[a * 4 + c] - data[b * 4 + c])));
  const mean = list => list.reduce((s, v) => s + v, 0) / Math.max(list.length, 1);
  const bins = Array.from({length: 2 * REACH}, () => ({n: 0, detail: 0, pairs: 0, change: [0, 0, 0]})), lines = [], besides = [];
  for (let j = 2; j < h - 2; j++) for (let i = 2; i < w - 2; i++) {
    const p = j * w + i;
    if (Number.isNaN(from[p])) continue;
    const bin = bins[Math.floor(from[p]) + REACH];
    bin.n++;
    // The nearest pixel along its row or column that lies a metre farther (within 80 pixels).
    if ((i + j) % 2 === 0) {
      let far = null;
      for (let n = 1; n <= 80 && far === null; n++) for (const [di, dj] of [[1, 0], [-1, 0], [0, 1], [0, -1]]) {
        const x = i + di * n, y = j + dj * n;
        if (x >= 0 && y >= 0 && x < w && y < h && from[y * w + x] >= from[p] + 1) { far = y * w + x; break; }
      }
      if (far !== null && from[far] < from[p] + 2) { bin.pairs++; for (let c = 0; c < 3; c++) bin.change[c] += data[far * 4 + c] - data[p * 4 + c]; }
    }
    bin.detail += (gap(p, p + 1) + gap(p, p + w)) / 2;
    for (const jump of [1, w]) {
      const at = k => kind[p + k * jump];
      if (at(0) + at(1) === 3 && at(-1) === at(0) && at(2) === at(1)) {
        lines.push(gap(p, p + jump));
        besides.push((gap(p, p - jump) + gap(p + jump, p + 2 * jump)) / 2);
      }
    }
  }
  const full = b => b.n >= 150, out = {crossings: lines.length, metres: bins.filter(full).length, step: 0, at: null, beyond: 0, detail: 0, detailAt: null, line: mean(lines), beside: mean(besides)};
  bins.forEach((b, k) => {
    if (b.pairs < 100) return;
    const change = Math.max(...b.change.map(c => Math.abs(c / b.pairs))), at = k - REACH;
    if (Math.abs(at + 0.5) > NEAR) out.beyond = Math.max(out.beyond, change);
    else if (change > out.step) { out.step = change; out.at = at; }
  });
  for (let k = 0; k + 3 < bins.length; k++) {
    if (![0, 1, 2, 3].every(q => full(bins[k + q]))) continue;
    const two = q => (bins[k + q].detail + bins[k + q + 1].detail) / (bins[k + q].n + bins[k + q + 1].n), change = Math.abs(two(0) - two(2));
    if (change > out.detail) { out.detail = change; out.detailAt = k + 2 - REACH; }
  }
  out.profile = bins.map((b, k) => full(b) ? [k - REACH, ...b.change.map(c => Number((c / Math.max(b.pairs, 1)).toFixed(1))), Number((b.detail / b.n).toFixed(1))] : null).filter(Boolean);
  return JSON.stringify(out);
})()`;

/** What of an edge a measure shows, or null: a step in the water's colour, a step in its detail, or a thin line. */
export function seamShows({step, at, beyond, detail, detailAt, line, beside}) {
  if (step > beyond + 6) return `the colour changes by ${step.toFixed(1)} in a metre ${at} m from the edge, by ${beyond.toFixed(1)} at most farther off`;
  if (detail > 2.5) return `the detail changes by ${detail.toFixed(1)} in two metres ${detailAt} m from the edge`;
  if (line > beside * 1.25 + 2) return `a line: neighbours across the edge differ by ${line.toFixed(1)}, beside it by ${beside.toFixed(1)}`;
  return null;
}
