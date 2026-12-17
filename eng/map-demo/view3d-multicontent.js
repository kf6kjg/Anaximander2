// The multiple-contents plugin of the 3D page (ADR 0073, ADR 0060). A tile of the renderer's tileset can carry `contents`, an array of
// glb files drawn together (core 3D Tiles 1.1): its terrain first, then its structures. 3DTilesRendererJS 0.5.5 does not read `contents`
// (TilesRendererBase.preprocessNode warns "Multiple tile contents are not supported" and the tile never loads), so this plugin, about 60
// lines, makes the first content the tile's `content`, fetches the others with it and parses each as a glb into one group.
//
// It uses the following parts of 3DTilesRendererJS; `missingHooks` names any that a library upgrade removed, and the plugin refuses to
// start without them (view3d-multicontent.test.js and the browser check of the two-content tile run against the real library):
//   - the plugin hooks `preprocessNode(tile)`, `preprocessURL(url, tile)`, `fetchData(url, options)` and `parseTile(buffer, tile, extension, url, signal)`;
//   - `tile.internal.hasContent / hasRenderableContent / hasUnrenderableContent`, set by the base preprocessNode before plugins run (and `tile.internal.anaxContent`,
//     the index of the content being parsed, which this plugin sets for the page's model hook: 0 is the terrain, ADR 0077);
//   - the renderer's own `parseTile`, found on its prototype, which leaves the parsed scene in `tile.engineData.scene`.
// `Group` is passed in (three's), so the module has no import and Node can test it.

const QUERY = '?x=';
const NAME = 'ANAX_MULTIPLE_CONTENTS';

/** The parts of the library this plugin needs that `tiles` lacks (an empty list when all are there). */
export function missingHooks(tiles) {
  const missing = [];
  if (typeof tiles?.registerPlugin !== 'function') missing.push('TilesRenderer.registerPlugin');
  if (typeof Object.getPrototypeOf(tiles ?? {})?.parseTile !== 'function') missing.push('TilesRenderer.prototype.parseTile');
  return missing;
}

export class MultipleContentsPlugin {
  constructor({Group, fetch = globalThis.fetch?.bind(globalThis)}) {
    this.name = NAME;
    this.priority = 100; // before the renderer's own hooks, so a tile with `contents` is ours
    this.Group = Group;
    this.fetch = fetch;
    this.tiles = null;
  }

  init(tiles) {
    const missing = missingHooks(tiles);
    if (missing.length) throw new Error(`3DTilesRendererJS no longer has what ${NAME} needs (${missing.join(', ')}). See eng/map-demo/view3d-multicontent.js.`);
    this.tiles = tiles;
  }

  preprocessNode(tile) {
    if (!Array.isArray(tile.contents) || tile.contents.length === 0) return;
    if (!tile.internal) throw new Error(`3DTilesRendererJS no longer gives a tile .internal before plugins run (${NAME}).`);
    tile.content = {uri: tile.contents[0].uri};
    tile.internal.hasContent = tile.internal.hasRenderableContent = true;
    tile.internal.hasUnrenderableContent = false;
    tile.internal.extraUris = tile.contents.slice(1).map(content => content.uri);
    delete tile.contents; // the base class warns about a tile that still has them, after the plugins have run
  }

  // The extra contents travel in the main content's URL (the renderer's download and parse steps pass only that), absolute and encoded.
  preprocessURL(url, tile) {
    const extra = tile?.internal?.extraUris;
    if (!extra?.length) return url;
    return url + QUERY + extra.map(uri => encodeURIComponent(new URL(uri, url).toString())).join(',');
  }

  fetchData(url, options) {
    const at = url.indexOf(QUERY);
    return at < 0 ? null : this.fetchAll(url, at, options); // null: the renderer's default fetch
  }

  async fetchAll(url, at, options) {
    const uris = [url.slice(0, at), ...url.slice(at + QUERY.length).split(',').map(decodeURIComponent)];
    const get = async uri => {
      const response = await this.fetch(uri, options);
      if (!response.ok) throw new Error(`Failed to load model with error code ${response.status}`);
      return response.arrayBuffer();
    };
    return {multi: await Promise.all(uris.map(get))};
  }

  parseTile(content, tile, extension, url, signal) {
    return content?.multi ? this.parseAll(content.multi, tile, url, signal) : null; // null: the renderer's own parse
  }

  async parseAll(buffers, tile, url, signal) {
    const parse = Object.getPrototypeOf(this.tiles).parseTile;
    const clean = url.slice(0, url.indexOf(QUERY));
    const scenes = [];
    for (const [index, buffer] of buffers.entries()) {
      // The renderer's processTileModel hooks see only the scene being parsed: the index of its content tells the page's own hook whether it holds the terrain (0).
      if (tile.internal) tile.internal.anaxContent = index;
      await parse.call(this.tiles, buffer, tile, 'glb', clean, signal);
      if (signal?.aborted) return; // the tile was dropped while it decoded; the renderer's own parse leaves no scene then either
      scenes.push(tile.engineData.scene);
    }
    const group = new this.Group();
    group.matrixAutoUpdate = false; // each scene already holds its tile-transformed matrix
    for (const scene of scenes) group.add(scene);
    tile.engineData.scene = group;
  }
}
