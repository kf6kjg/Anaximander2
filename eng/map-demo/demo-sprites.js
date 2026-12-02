// The synthetic object's artwork is drawn once in map pixels. The car and
// crate hold their north-facing pose in the bitmap and rotate in the overlay.
function makeSprite(pixelsPerMeter, width, length, draw) {
  const image = document.createElement('canvas');
  image.width = Math.max(1, Math.round(width * pixelsPerMeter));
  image.height = Math.max(1, Math.round(length * pixelsPerMeter));
  const ctx = image.getContext('2d');
  ctx.scale(image.width / width, image.height / length);
  draw(ctx);
  return {image, width, length};
}

export function makeDemoSprites(tilePixels) {
  const density = tilePixels / 256;
  const crate = makeSprite(density, 10, 10, ctx => {
    ctx.fillStyle = '#4c2d1d';
    ctx.fillRect(0, 0, 10, 10);
    ctx.fillStyle = '#cb8a46';
    ctx.fillRect(1, 1, 8, 8);
    ctx.fillStyle = '#9b5d35';
    for (const x of [3, 6]) ctx.fillRect(x, 1, 1, 8);
    ctx.strokeStyle = '#f5c082';
    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.moveTo(1.5, 1.5);
    ctx.lineTo(8.5, 8.5);
    ctx.stroke();
  });
  const vehicle = makeSprite(density, 8, 16, ctx => {
    ctx.fillStyle = '#192329';
    for (const y of [3, 11]) {
      ctx.fillRect(0, y, 2, 3);
      ctx.fillRect(6, y, 2, 3);
    }
    ctx.fillStyle = '#35647e';
    ctx.fillRect(1, 0, 6, 16);
    ctx.fillStyle = '#7dbbd6';
    ctx.fillRect(2, 2, 4, 12);
    ctx.fillStyle = '#233d49';
    ctx.fillRect(2, 4, 4, 3);
    ctx.fillRect(2, 11, 4, 2);
    ctx.fillStyle = '#fff0a8';
    ctx.fillRect(1, 1, 1, 1);
    ctx.fillRect(6, 1, 1, 1);
    ctx.fillStyle = '#e47362';
    ctx.fillRect(1, 14, 1, 1);
    ctx.fillRect(6, 14, 1, 1);
  });
  return {2: crate, 3: vehicle};
}
