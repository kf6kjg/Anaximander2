import {AvatarRole} from './live-subscriber.js';

function mark(ctx, x, y, {kind, avatarRole}) {
  ctx.beginPath();
  ctx.strokeStyle = '#172720';
  ctx.lineWidth = 1.5;
  if (kind === 2) {
    ctx.fillStyle = '#ffc16b';
    ctx.rect(x - 3.5, y - 3.5, 7, 7);
  } else if (kind === 3) {
    ctx.fillStyle = '#75dbff';
    ctx.moveTo(x, y - 5);
    ctx.lineTo(x + 5, y);
    ctx.lineTo(x, y + 5);
    ctx.lineTo(x - 5, y);
    ctx.closePath();
  } else if (avatarRole === AvatarRole.Bot) {
    ctx.fillStyle = '#f5a4b1';
    ctx.moveTo(x, y - 6);
    ctx.lineTo(x + 5, y + 4);
    ctx.lineTo(x - 5, y + 4);
    ctx.closePath();
  } else {
    ctx.fillStyle = avatarRole === AvatarRole.Person ? '#96eb6b' : '#bbc8c3';
    ctx.arc(x, y, 4.5, 0, Math.PI * 2);
  }
  ctx.fill();
  ctx.stroke();
}

function clearCanvas(canvas) {
  const width = canvas.clientWidth, height = canvas.clientHeight;
  const ratio = Math.min(2, window.devicePixelRatio || 1);
  const pixelsWide = Math.round(width * ratio), pixelsHigh = Math.round(height * ratio);
  if (canvas.width !== pixelsWide) canvas.width = pixelsWide;
  if (canvas.height !== pixelsHigh) canvas.height = pixelsHigh;
  const ctx = canvas.getContext('2d');
  ctx.setTransform(ratio, 0, 0, ratio, 0, 0);
  ctx.clearRect(0, 0, width, height);
  return {ctx, width, height};
}

export function paintClassicPeople(canvas, project, regions, regionIndex) {
  const {ctx} = clearCanvas(canvas);
  for (const region of regions) {
    if (regionIndex.get(`${region.x},${region.y}`)?.online === false) continue;
    for (const dot of region.dots) {
      const point = project(region.x * 256 + dot.x, region.y * 256 + dot.y);
      mark(ctx, point.x, point.y, {kind: 1, avatarRole: AvatarRole.Person});
    }
  }
}

export function paintActivity(canvas, project, regions, sprites, serverSprites, now) {
  const {ctx, width, height} = clearCanvas(canvas);
  serverSprites?.begin();
  for (const region of regions) {
    const wx = region.x * 256, wy = region.y * 256;
    const northwest = project(wx, wy + 256), southeast = project(wx + 256, wy);
    if (southeast.x < 0 || southeast.y < 0 || northwest.x > width || northwest.y > height) continue;
    const scale = (southeast.x - northwest.x) / 256;
    ctx.globalAlpha = region.stale ? .45 : 1;
    for (const dot of region.dots) {
      const point = project(wx + dot.x, wy + dot.y);
      const candidate = dot.sprite;
      const sprite = candidate && point.x >= 0 && point.x <= width && point.y >= 0 && point.y <= height &&
        Math.min(candidate.width, candidate.length) * scale >= 6
        ? serverSprites?.get(candidate.reference) : sprites?.[dot.kind];
      if (sprite && Number.isFinite(dot.heading) && Math.min(sprite.width, sprite.length) * scale >= 6) {
        const w = sprite.width * scale, h = sprite.length * scale;
        ctx.save();
        ctx.translate(point.x, point.y);
        ctx.rotate(dot.heading);
        // ADR 0057: the ground shadow first, in the sprite's own pixels, as dark as the tile's cast shadows.
        const shadow = sprite.shadow?.(dot.heading);
        if (shadow) {
          const px = w / sprite.columns, py = h / sprite.rows, alpha = ctx.globalAlpha;
          ctx.globalAlpha = alpha * shadow.alpha;
          ctx.drawImage(shadow.canvas, -w * sprite.pivotX - shadow.margin * px, -h * sprite.pivotY - shadow.margin * py,
            shadow.canvas.width * px, shadow.canvas.height * py);
          ctx.globalAlpha = alpha;
        }
        ctx.drawImage(sprite.image, -w * (sprite.pivotX ?? .5), -h * (sprite.pivotY ?? .5), w, h);
        ctx.restore();
        continue;
      }
      mark(ctx, point.x, point.y, dot);
    }
    for (const cell of region.cells) {
      const count = cell.counts.reduce((sum, next) => sum + next, 0);
      if (!count) continue;
      const start = project(wx + cell.x, wy + cell.y + cell.size);
      const end = project(wx + cell.x + cell.size, wy + cell.y);
      ctx.fillStyle = '#b1eb71';
      ctx.globalAlpha = Math.min(.75, .24 + Math.log2(count) * .13) * (region.stale ? .45 : 1);
      ctx.fillRect(start.x, start.y, Math.max(1, end.x - start.x), Math.max(1, end.y - start.y));
    }
    ctx.globalAlpha = 1;
    const state = region.stale ? 'Stale' : region.level === 6 ? 'Paused' :
      region.level === 5 ? 'Density' : region.level > 0 ? 'Reduced' : '';
    const size = southeast.x - northwest.x;
    if (!state || size < 9) continue;
    ctx.strokeStyle = '#f0c783';
    ctx.setLineDash([3, 3]);
    ctx.strokeRect(northwest.x, northwest.y, size, southeast.y - northwest.y);
    ctx.setLineDash([]);
    if (size < 50) continue;
    ctx.font = 'bold 11px system-ui';
    ctx.fillStyle = '#13292be6';
    ctx.fillRect(northwest.x + 3, northwest.y + 3, ctx.measureText(state).width + 10, 16);
    ctx.fillStyle = '#fff6da';
    ctx.fillText(state, northwest.x + 8, northwest.y + 15);
  }
  serverSprites?.end(now);
}

export function activitySummary(regions) {
  const groups = {stale: 0, paused: 0, density: 0, reduced: 0};
  for (const region of regions) {
    if (region.stale) groups.stale++;
    else if (region.level === 6) groups.paused++;
    else if (region.level === 5) groups.density++;
    else if (region.level > 0) groups.reduced++;
  }
  const counts = Object.entries(groups).filter(([, count]) => count).map(([label, count]) => `${count} ${label}`);
  return counts.join(' · ');
}
