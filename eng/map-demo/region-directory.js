// The region directory the demo viewers share (docs/map-demo.md): the catalog of `/api/map`, the search index over it, the rule that turns what
// was typed into a region, and the polling of `/api/regions` that keeps names, user counts, ratings and online state current. Leaflet, Classic
// and the 3D page use it; none of them owns the data model. No engine and no markup, so Node can test the search and the lookup.
import {apiUrl} from './site.js';

export const regionKey = ({x, y}) => `${x},${y}`;
export const regionBounds = ({x, y}) => ({west: x * 256, south: y * 256, east: (x + 1) * 256, north: (y + 1) * 256});

/** The catalog the server describes (`/api/map`): tiles, regions with their names and states, the ocean image and the warnings. */
export async function fetchCatalog() {
  const response = await fetch(apiUrl('map'), {cache: 'no-store'});
  if (!response.ok) throw new Error(`Map catalog returned HTTP ${response.status}`);
  return response.json();
}

/**
 * The directory over one catalog. `classic` is the Classic World Map's search (names only, sorted, a query is required); the other viewers search
 * names and coordinates together and list everything for an empty query.
 *
 * `setCatalog(data)` takes the catalog object as the page holds it: the polls below replace `data.regions` and `data.metadataWarning` on that same
 * object, and `reindex()` (called by the page after a poll or a catalog change) rebuilds the search index from it.
 */
export function createRegionDirectory({classic = false} = {}) {
  let data = null, index = new Map(), searchIndex = [], generation = 0, pollingSample = false;

  function reindex() {
    index = new Map((data?.regions ?? []).map(region => [regionKey(region), region]));
    if (classic) {
      searchIndex = (data?.regions ?? []).filter(region => region.name).map(region => ({region, term: region.name.toLowerCase()}));
      searchIndex.sort((a, b) => a.term.localeCompare(b.term));
    } else {
      searchIndex = (data?.regions ?? []).map(region => ({region,
        term: `${region.name || ''}${regionKey(region)}`.replace(/\s/g, '').toLowerCase()}));
    }
  }

  /** The regions whose search term holds `query`. Classic: the (already trimmed, lower-case) query, and none for an empty one. Else: any text; whitespace and case are ignored, and an empty query lists every region. */
  function matching(query) {
    if (classic) return query ? searchIndex.filter(entry => entry.term.includes(query)).map(entry => entry.region) : [];
    const text = String(query).replace(/\s/g, '').toLowerCase();
    return text ? searchIndex.filter(entry => entry.term.includes(text)).map(entry => entry.region) : data?.regions ?? [];
  }

  return {
    get data() { return data; },
    get regions() { return data?.regions ?? []; },
    setCatalog(next) { data = next; reindex(); },
    reindex,
    has: key => index.has(key),
    get: key => index.get(key),
    matching,
    /**
     * What Enter does in the search box (every viewer but Classic): `X, Y` (two numbers split by a comma or spaces) is the region at those
     * coordinates; anything else is the region with exactly that name, else the first region matching it. Returns the region (or undefined) and a
     * `message` for the search status line, empty when a region was found.
     */
    lookup(text) {
      const query = text.trim().toLowerCase();
      const match = text.match(/^\s*(\d+)\s*[,\s]\s*(\d+)\s*$/);
      const region = match ? index.get(`${Number(match[1])},${Number(match[2])}`) :
        (data?.regions ?? []).find(item => item.name?.toLowerCase() === query) || (query && matching(text)[0]) || undefined;
      return {region, message: region ? '' : match ? 'No region at these coordinates.' : 'No region matches.'};
    },
    /** A new catalog is being loaded: polls that began before it no longer apply. */
    beginLoad() { generation++; },
    /**
     * The 15 s poll of `/api/regions` (a map folder with details from the database): replaces the catalog's regions and warning, or, when the
     * request fails, marks every region's state unknown. Returns true when the catalog changed (the page then calls `reindex()` and redraws).
     */
    async pollMetadata() {
      if (!data || data.sample || document.hidden) return false;
      const started = generation;
      try {
        const response = await fetch(apiUrl('regions'), {cache: 'no-store'});
        if (!response.ok) throw new Error();
        const details = await response.json();
        if (started !== generation) return false;
        data.regions = details.regions;
        data.metadataWarning = details.metadataWarning;
      } catch {
        if (started !== generation) return false;
        for (const region of data.regions) { region.online = null; region.users = null; }
        data.metadataWarning = 'Region details unavailable. Refresh to retry.';
      }
      return true;
    },
    /** The 2 s poll of the synthetic sample's changes since its last revision. Returns true when some region's state changed (the index is unaffected). */
    async pollSample() {
      if (!data?.sample || document.hidden || pollingSample) return false;
      const started = generation;
      pollingSample = true;
      try {
        const response = await fetch(`${apiUrl('regions')}?since=${data.sampleRevision}`, {cache: 'no-store'});
        if (!response.ok) return false;
        const {sampleRevision, regionChanges} = await response.json();
        if (started !== generation) return false;
        data.sampleRevision = sampleRevision;
        if (!regionChanges.length) return false;
        for (const {x, y, online, users} of regionChanges) {
          const region = index.get(regionKey({x, y}));
          if (region) Object.assign(region, {online, users});
        }
        return true;
      } catch { return false; /* The next poll can recover all changes since the last revision. */ }
      finally { pollingSample = false; }
    },
  };
}
