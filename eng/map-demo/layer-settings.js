// The map layer switches the demo pages share (docs/map-demo.md, "Layer switches"): each is a checkbox whose state is kept in local storage under
// `anaximander.demo.layer.<name>`, so a switch changed in one viewer shows in the others served from the same address, and in this viewer's other tabs.
// No engine and no markup knowledge beyond the checkbox; Leaflet, Classic and the 3D page use it.

/** The storage key of a layer's switch. */
export const layerKey = name => `anaximander.demo.layer.${name}`;

/**
 * Bind `layers` ([{name, control}], `control` a checkbox) to storage. A stored 'true' or 'false' wins over the checkbox's own default; with nothing
 * stored the default (`defaultChecked`) stands. `onChange` runs after a switch changes here, after another tab's change and after a page restored from
 * the back/forward cache, and once for the first sync. Without storage (blocked or unavailable) the switches still work for this page.
 * Returns `{sync(key?)}`, which re-reads the stored state (all layers, or the one under `key`) and calls `onChange`.
 */
export function bindLayerSettings(layers, onChange, host = globalThis.window) {
  let storage;
  try { storage = host.localStorage; } catch { /* Controls still work without storage. */ }
  const entries = layers.map(({name, control}) => ({key: layerKey(name), control}));

  function sync(key = null) {
    if (!storage) return;
    for (const {key: savedKey, control} of entries) {
      if (key !== null && key !== savedKey) continue;
      try {
        const saved = storage.getItem(savedKey);
        control.checked = saved === 'true' || (saved !== 'false' && control.defaultChecked);
      } catch { /* Keep the current setting if storage cannot be read. */ }
    }
    onChange();
  }

  for (const {key, control} of entries) {
    control.addEventListener('change', () => {
      try { storage?.setItem(key, String(control.checked)); } catch { /* Keep the current page usable. */ }
      onChange();
    });
  }
  host.addEventListener('storage', event => {
    if (event.storageArea === storage && (event.key === null || entries.some(entry => entry.key === event.key))) {
      sync(event.key);
    }
  });
  host.addEventListener('pageshow', event => { if (event.persisted) sync(); });
  sync();
  return {sync};
}
