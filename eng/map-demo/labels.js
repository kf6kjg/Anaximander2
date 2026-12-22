// Presence (user counts and online state) is shown unless a static snapshot turns it off (site.js, ADR 0089): there it would be a frozen picture
// of a grid's presence, wrong the moment it was taken, so a label is the name, the rating and the coordinates.
let presence = true;
export function showPresence(on) { presence = Boolean(on); }

export function regionLabelLines(region) {
  const name = region.name || 'Unknown region';
  if (!presence) return [name, `(${region.rating || '—'})`, `${region.x}, ${region.y}`];
  const users = Number.isSafeInteger(region.users) && region.users >= 0 ? region.users : '—';
  return [`${name}${region.online === false ? ' (offline)' : ''}`,
    `(${users} - ${region.rating || '—'})`, `${region.x}, ${region.y}`];
}
