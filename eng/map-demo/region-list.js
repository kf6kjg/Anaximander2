import {regionLabelLines} from './labels.js';

export function createRegionList(container, onSelect, {classic = false} = {}) {
  const narrow = matchMedia('(max-width:650px)');
  const track = document.createElement('div');
  track.className = 'region-list-track';
  track.setAttribute('role', 'presentation');
  const message = document.createElement('p');
  message.className = 'empty';
  container.append(track, message);

  let regions = [], selected, frame;
  const rows = new Map();
  const step = () => narrow.matches ? 184 : 54;
  const offset = () => narrow.matches ? container.scrollLeft : container.scrollTop;

  function addRow(index) {
    const item = document.createElement('div');
    item.className = 'region-list-row';
    item.setAttribute('role', 'listitem');
    const button = document.createElement('button');
    button.className = 'region';
    button.addEventListener('click', () => onSelect(regions[index]));
    const swatch = classic ? null : document.createElement('img');
    if (swatch) {
      swatch.className = 'region-swatch';
      swatch.alt = '';
      swatch.loading = 'lazy';
      swatch.decoding = 'async';
      button.append(swatch);
    }
    const text = document.createElement('span');
    const name = document.createElement('span'), detail = document.createElement('small');
    text.append(name, detail);
    button.append(text);
    item.append(button);
    return {item, button, swatch, name, detail};
  }

  function render() {
    const span = step();
    const horizontal = narrow.matches;
    const start = Math.max(0, Math.floor(offset() / span) - 3);
    const end = Math.min(regions.length, Math.ceil((offset() +
      (horizontal ? container.clientWidth : container.clientHeight)) / span) + 3);
    track.style.width = horizontal ? `${regions.length * span}px` : '';
    track.style.height = horizontal ? '' : `${regions.length * span}px`;
    for (const [index, row] of rows) {
      if (index < regions.length && ((index >= start && index < end) || row.button === document.activeElement)) continue;
      row.item.remove();
      rows.delete(index);
    }
    for (let index = start; index < end; index++) {
      if (rows.has(index)) continue;
      const row = addRow(index);
      let following = null, nextIndex = Infinity;
      for (const [otherIndex, other] of rows) {
        if (otherIndex > index && otherIndex < nextIndex) {
          following = other.item;
          nextIndex = otherIndex;
        }
      }
      row.item.dataset.index = index;
      track.insertBefore(row.item, following);
      rows.set(index, row);
    }
    for (const [index, row] of rows) {
      const region = regions[index];
      const key = `${region.x},${region.y}`;
      const lines = regionLabelLines(region);
      row.item.style.transform = horizontal ? `translateX(${index * span}px)` : `translateY(${index * span}px)`;
      row.item.setAttribute('aria-posinset', index + 1);
      row.item.setAttribute('aria-setsize', regions.length);
      row.button.dataset.key = key;
      row.button.setAttribute('aria-pressed', String(key === selected));
      row.button.classList.toggle('active', key === selected);
      if (row.swatch) {
        row.swatch.classList.toggle('unrendered', !region.file);
        if (region.file) {
          const url = `/tiles/${encodeURIComponent(region.file)}`;
          if (row.swatch.getAttribute('src') !== url) row.swatch.src = url;
        } else row.swatch.removeAttribute('src');
      }
      const name = classic ? region.name : lines[0];
      if (row.name.textContent !== name) row.name.textContent = name;
      const description = classic ? region.rating || '' : `${region.x}, ${region.y} · ${lines[1]}`;
      if (row.detail.textContent !== description) row.detail.textContent = description;
    }
  }

  function schedule() {
    if (frame) return;
    frame = requestAnimationFrame(() => { frame = null; render(); });
  }

  container.addEventListener('scroll', schedule, {passive: true});
  new ResizeObserver(schedule).observe(container);
  narrow.addEventListener('change', () => {
    container.scrollTo(0, 0);
    render();
  });
  container.addEventListener('keydown', event => {
    const row = event.target.closest('.region-list-row');
    if (!row) return;
    const index = Number(row.dataset.index);
    const previous = narrow.matches ? 'ArrowLeft' : 'ArrowUp';
    const next = narrow.matches ? 'ArrowRight' : 'ArrowDown';
    const destinations = {Home: 0, End: regions.length - 1, [previous]: index - 1, [next]: index + 1};
    if (!(event.key in destinations)) return;
    event.preventDefault();
    const destination = Math.min(regions.length - 1, Math.max(0, destinations[event.key]));
    const axis = narrow.matches ? 'scrollLeft' : 'scrollTop';
    const size = narrow.matches ? container.clientWidth : container.clientHeight;
    const edge = destination * step();
    if (edge < container[axis]) container[axis] = edge;
    if (edge + step() > container[axis] + size) container[axis] = edge + step() - size;
    render();
    rows.get(destination)?.button.focus({preventScroll: true});
  });
  return {
    setRegions(next, empty, reset = false) {
      regions = next;
      if (reset) container.scrollTo(0, 0);
      track.hidden = !next.length;
      message.hidden = !!next.length;
      message.textContent = empty;
      render();
    },
    setSelected(key) { selected = key; render(); },
    refresh: render,
  };
}
