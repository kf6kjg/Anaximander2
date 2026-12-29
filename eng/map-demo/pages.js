// The comparison sliders of the front page and the update pages (ADR 0104): the range input over each pair of pictures moves the cut between them.
// A slider of four pictures has a second input for the cut between those above and those below.
const clamp = value => Math.min(100, Math.max(0, value));

for (const pair of document.querySelectorAll('.pair')) {
  const [across, up] = pair.querySelectorAll('input');
  const move = () => {
    pair.style.setProperty('--cut', `${across.value}%`);
    if (up) pair.style.setProperty('--level', `${100 - up.value}%`);
  };
  for (const input of [across, up]) input?.addEventListener('input', move);
  move(); // a reload can bring back where the slider was
  if (up) bothWays(pair, across, up, move);
}

/** A slider that moves both ways: a drag moves both cuts, and the arrow keys move theirs whichever input has the focus. */
function bothWays(pair, across, up, move) {
  let dragging = false, from = null;
  const follow = event => {
    const box = pair.getBoundingClientRect();
    across.value = clamp((event.clientX - box.left) / box.width * 100);
    up.value = 100 - clamp((event.clientY - box.top) / box.height * 100);
    move();
  };
  pair.addEventListener('pointerdown', event => {
    if (event.button !== 0) return;
    // A finger beside the knob may be about to scroll the page: the cuts wait until it goes sideways. A tap moves them too.
    dragging = true;
    from = event.pointerType === 'mouse' || event.target.classList.contains('knob') ? null : event;
    pair.setPointerCapture(event.pointerId);
    if (event.pointerType === 'mouse') follow(event);
  });
  pair.addEventListener('pointermove', event => {
    if (!dragging) return;
    if (from) {
      const [x, y] = [Math.abs(event.clientX - from.clientX), Math.abs(event.clientY - from.clientY)];
      if (x < 8 || x < y) return;
      from = null;
    }
    follow(event);
  });
  for (const type of ['pointerup', 'pointercancel']) pair.addEventListener(type, () => { dragging = false; });
  pair.addEventListener('click', follow);
  pair.addEventListener('dragstart', event => event.preventDefault());
  pair.addEventListener('keydown', event => {
    const [input, step] = {ArrowLeft: [across, -2], ArrowRight: [across, 2], ArrowUp: [up, 2], ArrowDown: [up, -2]}[event.key] ?? [];
    if (!input) return;
    event.preventDefault();
    input.value = clamp(Number(input.value) + step);
    move();
  });
}
