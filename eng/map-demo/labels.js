export function regionLabelLines(region) {
  const name = region.name || 'Unknown region';
  const users = Number.isSafeInteger(region.users) && region.users >= 0 ? region.users : '—';
  return [`${name}${region.online === false ? ' (offline)' : ''}`,
    `(${users} - ${region.rating || '—'})`, `${region.x}, ${region.y}`];
}
