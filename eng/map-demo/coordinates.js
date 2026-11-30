// Leaflet CRS.Simple uses meters: north = +Y, east = +X; 256 m per region.
// Leaflet zoom 0 is Anax zoom 1; increasing Anax zoom covers more regions.
export function anaxTile({x, y, z}) {
  const span = 2 ** -z;
  return {z: 1 - z, x: x * span, y: (-y - 1) * span};
}

export function gridPosition({lat, lng}) {
  const x = Math.floor(lng / 256), y = Math.floor(lat / 256);
  return {x, y, localX: Math.floor(lng - x * 256), localY: Math.floor(lat - y * 256)};
}

export function tileKey({z, x, y}) { return `${z}/${x}/${y}`; }

// Fill a missing pyramid level from a containing ancestor, or available children.
// Each result gives the destination rectangle in the requested tile (north up).
export function tilePlan(request, tiles, index) {
  const span = 2 ** (request.z - 1);
  const exact = index.get(tileKey(request));
  if (exact) return [{tile: exact, x: 0, y: 0, size: 256}];
  for (let z = request.z + 1; z <= 8; z++) {
    const parentSpan = 2 ** (z - 1);
    const parent = index.get(tileKey({z, x: Math.floor(request.x / parentSpan) * parentSpan,
      y: Math.floor(request.y / parentSpan) * parentSpan}));
    if (parent) return [{tile: parent, x: (parent.x - request.x) * 256 / span,
      y: (request.y + span - parent.y - parentSpan) * 256 / span, size: parentSpan * 256 / span}];
  }
  const selected = [];
  for (const tile of tiles.filter(t => t.z < request.z && t.x >= request.x && t.x < request.x + span &&
      t.y >= request.y && t.y < request.y + span).sort((a, b) => b.z - a.z)) {
    if (selected.some(p => tile.x >= p.tile.x && tile.x < p.tile.x + 2 ** (p.tile.z - 1) &&
        tile.y >= p.tile.y && tile.y < p.tile.y + 2 ** (p.tile.z - 1))) continue;
    const childSpan = 2 ** (tile.z - 1);
    selected.push({tile, x: (tile.x - request.x) * 256 / span,
      y: (request.y + span - tile.y - childSpan) * 256 / span, size: childSpan * 256 / span});
  }
  return selected;
}
