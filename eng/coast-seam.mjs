// What the edge between a region's water and the open ocean shows (ADR 0101): expressions for the 3D page, which draw a frame and read it back. A region stands in the
// ocean as a pillar: its ground on top, a vertical cliff at its edge, and nothing beyond, so where its water stands at the ocean's level its outline is seen under the
// water, and that is right. What must not be seen is anything that is not there: a floor outside the region, the clear colour, a line in the water's own look.
// The browser check (eng/test-demo-browser.mjs) holds fixtures to it.

// The camera of the drawn frame (grid metres), its rays, and where they meet the plane at the ocean's height.
// `recoloured()` is a frame with another colour behind the opaque scene. The refraction planes set a copy of the page's background as their clear colour before the opaque pass
// sets the background itself, so every colour a target is cleared to at alpha 0 is changed (but a mirror's black), and all are put back.
const FRAME = `const {renderer, camera} = anax3d, gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
  const grab = () => { anax3d.bench(1); const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b); return b; };
  const recoloured = () => {
    const own = renderer.setClearColor, was = new Map();
    renderer.setClearColor = function (colour, alpha) {
      if (alpha === 0 && colour.r + colour.g + colour.b > 0) { if (!was.has(colour)) was.set(colour, [colour.r, colour.g, colour.b]); colour.setRGB(1, 0, 1); }
      return own.call(this, colour, alpha);
    };
    anax3d.bench(1);
    const data = grab();
    delete renderer.setClearColor;
    if (renderer.setClearColor !== own) renderer.setClearColor = own;
    for (const [colour, rgb] of was) colour.setRGB(...rgb);
    return {data, tried: was.size > 0};
  };
  camera.updateMatrixWorld();
  const shift = anax3d.gridToWorld(0, 0, 0), m = camera.matrixWorld.elements, eye = [m[12] - shift.x, m[13] - shift.y, m[14] - shift.z];
  const tanY = Math.tan(camera.fov * Math.PI / 360), tanX = tanY * camera.aspect, unit = v => { const l = Math.hypot(...v); return v.map(c => c / l); };
  const rayOf = (i, j) => { const x = (2 * (i + 0.5) / w - 1) * tanX, y = (2 * (j + 0.5) / h - 1) * tanY; return unit([0, 1, 2].map(k => m[k] * x + m[4 + k] * y - m[8 + k])); };`;

/**
 * The water's own look across the edge: pairs of neighbouring pixels, one on either side of the line between a level region ('x,y' in `level`; `others` are regions too) and the
 * ocean, within `far` metres of the eye. Returns {crossings, line, beside}: the mean difference of the two (levels of 255) and that of their neighbours on each side.
 */
export const lineExpression = ({level, others = [], ocean = 20, far = 400}) => `(async () => { ${FRAME}
  const data = grab(), level = new Set(${JSON.stringify(level)}), others = new Set(${JSON.stringify(others)}), kind = new Int8Array(w * h), lines = [], besides = [];
  for (let j = 0; j < h; j++) for (let i = 0; i < w; i++) {
    const d = rayOf(i, j), s = (${ocean} - eye[2]) / d[2];
    if (!(d[2] < 0) || s > ${far}) continue;
    const cell = [0, 1].map(k => Math.floor((eye[k] + d[k] * s) / 256)).join(',');
    kind[j * w + i] = level.has(cell) ? 2 : others.has(cell) ? 0 : 1;
  }
  const gap = (a, b) => Math.max(...[0, 1, 2].map(c => Math.abs(data[a * 4 + c] - data[b * 4 + c])));
  for (let j = 2; j < h - 2; j++) for (let i = 2; i < w - 2; i++) for (const jump of [1, w]) {
    const p = j * w + i, at = k => kind[p + k * jump];
    if (at(0) + at(1) !== 3 || at(0) * at(1) !== 2 || at(-1) !== at(0) || at(2) !== at(1)) continue;
    lines.push(gap(p, p + jump));
    besides.push((gap(p, p - jump) + gap(p + jump, p + 2 * jump)) / 2);
  }
  const mean = list => list.reduce((s, v) => s + v, 0) / Math.max(list.length, 1);
  return JSON.stringify({crossings: lines.length, line: mean(lines), beside: mean(besides)});
})()`;

/**
 * What stands under the water, by its length along each pixel's ray, against the reference (waterRay of view3d-water-ray.js) in a world that holds the regions' ground,
 * their cliffs and nothing else. `regions` [{x, y, bed, slope, water}]: the ground's height at the west edge and its climb a metre to the east; `wave` the one normal of the
 * fixture's map. Returns {ground, cliff, nothing} how many pixels were compared by what the reference meets, `ties` left out beside a change, `worst` the greatest difference
 * (levels of 255, of 64 m), and `invented` how many show something where there is nothing, `lost` nothing where there is something.
 */
export const groundExpression = ({regions, wave, ocean = 20, look}) => `(async () => { ${FRAME}
  const [water, aerial, {waterRay, clearLength}, wall, oceans] = await Promise.all(['water', 'aerial', 'water-ray', 'wall', 'ocean'].map(name => import('/view3d-' + name + '.js')));
  const parsed = aerial.parseLookFile(await (await fetch('/3d/${look}')).json()), values = parsed.looks[parsed.void].water, bottom = wall.wallBottom({...parsed, ocean: ${ocean}}); // (the ocean's height is the index's, not the look file's)
  const regions = ${JSON.stringify(regions)}, wave = ${JSON.stringify(wave)}, at = (x, y) => regions.find(r => r.x === x && r.y === y) ?? null, haze = anax3d.aerial.requested;
  anax3d.setAerial(false);
  anax3d.setWater('terms');
  const data = grab();
  anax3d.setWater(true);
  anax3d.setAerial(haze);
  const forward = unit([-m[8], -m[9], -m[10]]), dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2], height = (r, x) => r.bed + r.slope * (x - r.x * 256);
  const meets = d => {
    let t = Infinity, what = 'nothing';
    const take = (s, name) => { if (s > 1e-9 && s < t) { t = s; what = name; } };
    for (const r of regions) {
      const lo = [r.x * 256, r.y * 256], within = (q, k) => q[k] >= lo[k] - 1e-6 && q[k] <= lo[k] + 256 + 1e-6, climb = d[2] - r.slope * d[0];
      if (climb < 0) { const s = (height(r, eye[0]) - eye[2]) / climb, q = eye.map((c, k) => c + d[k] * s); if (within(q, 0) && within(q, 1)) take(s, 'ground'); }
      for (const k of [0, 1]) {
        if (d[k] === 0) continue;
        const s = (lo[k] + (d[k] > 0 ? 0 : 256) - eye[k]) / d[k], q = eye.map((c, i) => c + d[i] * s);
        if (within(q, 1 - k) && q[2] <= height(r, q[0]) && q[2] >= bottom) take(s, 'cliff');
      }
    }
    return {t, what};
  };
  const texel = ray => { const z = dot(ray, forward), right = [m[0], m[1], m[2]], up = [m[4], m[5], m[6]]; return [0.5 + 0.5 * dot(ray, right) / (z * tanX), 0.5 + 0.5 * dot(ray, up) / (z * tanY)]; };
  const sceneAlong = ray => { const [u, v] = texel(ray); return !(dot(ray, forward) > 0) || u < 0 || v < 0 || u > 1 || v > 1 ? NaN : meets(ray).t * dot(ray, forward); };
  const occupied = (x, y) => at(x, y) !== null, waterIn = (x, y) => at(x, y)?.water ?? ${ocean};
  const follow = (view, lift = 0) => {
    const distance = (${ocean} - eye[2]) / view[2], p = eye.map((c, k) => c + view[k] * distance), own = at(Math.floor(p[0] / 256), Math.floor(p[1] / 256));
    if (!(view[2] < 0) || distance > 600 || (own && own.water !== ${ocean}) || meets(view).t < distance) return null;
    const flat = own ? wave : water.flatten(wave, oceans.oceanRipple(p[0], p[1], occupied)), normal = water.refractionNormal(flat, flat, flat, values);
    const r = waterRay({view, distance, forward, eye, normal, pane: false, top: ${ocean}, sceneZ: sceneAlong(view), fade: ray => water.edgeFade(...texel(ray))},
      {sceneAlong, waterIn, regionAt: occupied, exitNormal: () => normal, bed: own && {x0: own.x * 256, y0: own.y * 256, size: 256, heightAt: x => height(own, x) + lift}, ocean: ${ocean}, land: own ? 0 : oceans.coastDistance(p[0], p[1], occupied), bottom, clear: clearLength(values.thick)});
    return {what: r.ends === 'scene' ? meets(r.behind.sample).what : r.ends === 'bed' ? 'ground' : 'nothing', path: Math.min(r.path / 64, 1) * 255};
  };
  const out = {ground: 0, cliff: 0, nothing: 0, ties: 0, invented: 0, lost: 0, worst: 0, worstAt: null};
  for (let j = 3; j < h; j += 7) for (let i = 3; i < w; i += 7) {
    const r = follow(rayOf(i, j));
    if (!r) continue;
    // Beside a change of what is met, or where the length changes fast, either side may be drawn; so it may where a hand's height of the bed decides, which the
    // tile's depth codes hold to 0.2 m at these depths.
    const round = [[1.5, 0], [-1.5, 0], [0, 1.5], [0, -1.5]].map(([a, b]) => follow(rayOf(i + a, j + b))).concat([-0.2, 0.2].map(lift => follow(rayOf(i, j), lift)));
    if (round.some(o => !o || o.what !== r.what || Math.abs(o.path - r.path) > 2)) { out.ties++; continue; }
    const drawn = data[(j * w + i) * 4], apart = Math.abs(drawn - r.path);
    out[r.what]++;
    if (r.what === 'nothing' && drawn < 250) out.invented++;
    if (r.path < 250 && drawn === 255) out.lost++;
    if (apart > out.worst) { out.worst = apart; out.worstAt = {i, j, drawn, ...r}; }
  }
  return JSON.stringify(out);
})()`;

/** How many pixels show the colour the scene is cleared to: those that change with it. In a view all of water none may. */
export const clearExpression = `(async () => { ${FRAME}
  const haze = anax3d.aerial.requested;
  anax3d.setAerial(false);
  const as = grab();
  const {data: other, tried} = recoloured();
  anax3d.setAerial(haze);
  let changed = 0;
  for (let k = 0; k < as.length; k += 4) if ([0, 1, 2].some(c => Math.abs(as[k + c] - other[k + c]) > 1)) changed++;
  return JSON.stringify({changed, tried, pixels: w * h});
})()`;

/**
 * A pit in the ocean (ADR 0101 amended): the pixels whose view ray comes first to the ocean's side over a region that lies below it, from the higher of the pit's water and its ground
 * up to the ocean, or to water, ground or a cliff. `regions` as groundExpression's. Returns {side, other} how many of each are in view, `bare` how many of them
 * show the colour the scene is cleared to (where the page draws nothing, as the sky is seen; land's outline against the sky aside), `sideBare` those among the side's, and `off` the greatest distance
 * between where a side stands and where the page drew something, as a percentage of the way there, over `probes` pixels of it.
 * `smoothed`: the sides are drawn in the multisampled opaque pass (the water pass is off).
 */
export const pitExpression = ({regions, ocean = 20, probes = 40, smoothed = false}) => `(async () => { ${FRAME}
  const regions = ${JSON.stringify(regions)}, at = (x, y) => regions.find(r => r.x === x && r.y === y) ?? null, height = (r, x) => r.bed + r.slope * (x - r.x * 256);
  const meets = d => {
    let t = Infinity, what = 'nothing';
    const take = (s, name) => { if (s > 1e-9 && s < t) { t = s; what = name; } }, onward = s => eye.map((c, k) => c + d[k] * s), cellOf = q => [0, 1].map(k => Math.floor(q[k] / 256));
    for (const r of regions) {
      const lo = [r.x * 256, r.y * 256], within = (q, k) => q[k] >= lo[k] && q[k] <= lo[k] + 256, climb = d[2] - r.slope * d[0];
      if (climb < 0) { const s = (height(r, eye[0]) - eye[2]) / climb, q = onward(s); if (within(q, 0) && within(q, 1)) take(s, 'other'); }
      if (d[2] < 0) { const s = (r.water - eye[2]) / d[2], q = onward(s); if (within(q, 0) && within(q, 1)) take(s, 'other'); }
      for (const k of [0, 1]) {
        if (d[k] === 0) continue;
        const east = d[k] > 0, s = (lo[k] + (east ? 256 : 0) - eye[k]) / d[k], q = onward(s), next = [r.x, r.y];
        next[k] += east ? 1 : -1;
        if (within(q, 1 - k) && !at(...next) && q[2] <= ${ocean} && q[2] >= Math.max(r.water, height(r, q[0]))) take(s, 'side');
      }
    }
    if (d[2] < 0) { const s = (${ocean} - eye[2]) / d[2]; if (s > 0 && !at(...cellOf(onward(s)))) take(s, 'other'); }
    return {t, what};
  };
  const haze = anax3d.aerial.requested;
  anax3d.setAerial(false);
  const as = grab();
  const {data: other} = recoloured();
  anax3d.setAerial(haze);
  const out = {side: 0, other: 0, bare: 0, sideBare: 0, off: 0, probed: 0}, sides = [];
  for (let j = 0; j < h; j++) for (let i = 0; i < w; i++) {
    const d = rayOf(i, j), {t, what} = meets(d);
    if (what === 'nothing') continue;
    out[what]++;
    const p = (j * w + i) * 4;
    if ([0, 1, 2].some(c => Math.abs(as[p + c] - other[p + c]) > 1)) {
      // (The outline of land against the sky is smoothed into it, as it should be; so is a side's where it is drawn with the land.)
      if ((what === 'side' && !${smoothed}) || ![-1, 0, 1].some(a => [-1, 0, 1].some(b => meets(rayOf(i + a, j + b)).what === 'nothing'))) { out.bare++; if (what === 'side') out.sideBare++; }
    }
    // Probed away from the side's own edges, over which a pixel's middle may lie on either.
    if (what === 'side' && [[2, 0], [-2, 0], [0, 2], [0, -2]].every(([a, b]) => meets(rayOf(i + a, j + b)).what === 'side')) sides.push({i, j, t, d});
  }
  const css = renderer.domElement.clientWidth / w;
  for (let k = 0; k < Math.min(${probes}, sides.length); k++) {
    const {i, j, t, d} = sides[Math.floor((k + 0.5) * sides.length / Math.min(${probes}, sides.length))], seen = anax3d.pick((i + 0.5) * css, (h - j - 0.5) * css);
    out.probed++;
    out.off = Math.max(out.off, seen ? Math.hypot(...seen.map((c, n) => c - eye[n] - d[n] * t)) / t * 100 : Infinity);
  }
  if (out.off === Infinity) out.off = 'nothing drawn';
  return JSON.stringify(out);
})()`;

/** What is wrong with an edge by those measures, or null. `line` null where the pillar's own edge lies on the line (straight down). */
export function edgeFault({line, ground, clear}) {
  if (ground.invented) return `${ground.invented} pixels show something where there is nothing`;
  if (ground.lost) return `${ground.lost} pixels show nothing where something stands`;
  if (ground.worst > 3) return `the ground or the cliff is ${ground.worst.toFixed(1)} levels off its place`;
  if (!clear.tried || clear.changed) return `${clear.changed} pixels show the clear colour`;
  if (line && line.line > line.beside * 1.25 + 2) return `a line: neighbours across the edge differ by ${line.line.toFixed(1)}, beside it by ${line.beside.toFixed(1)}`;
  return null;
}
