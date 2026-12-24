// Lossless PNG recompression. Flat UI compresses about 15 % better with unfiltered rows at level 9
// than with the row filters Chromium picks, which keeps the large screenshots below the size limit.
import { crc32, deflateSync, inflateSync } from 'node:zlib';

function paeth(a, b, c) {
  const p = a + b - c, pa = Math.abs(p - a), pb = Math.abs(p - b), pc = Math.abs(p - c);
  return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
}

export function recompress(png) {
  // 8 bit RGB or RGBA without interlacing, as screenshots are.
  const bpp = { 2: 3, 6: 4 }[png[25]];
  if (!bpp || png[24] !== 8 || png[28] !== 0) { throw new Error('unexpected PNG format'); }
  const stride = png.readUInt32BE(16) * bpp;
  const height = png.readUInt32BE(20);

  const before = [], after = [], data = [];
  for (let at = 8, chunk; at < png.length; at += chunk.length) {
    chunk = png.subarray(at, at + 12 + png.readUInt32BE(at));
    if (chunk.toString('latin1', 4, 8) === 'IDAT') { data.push(chunk.subarray(8, -4)); }
    else { (data.length ? after : before).push(chunk); }
  }

  // Undo the row filters in place; each row starts with its filter type.
  const raw = inflateSync(Buffer.concat(data));
  for (let y = 0; y < height; y++) {
    const row = y * (stride + 1);
    const filter = raw[row];
    for (let x = 1; x <= stride && filter; x++) {
      const i = row + x;
      const a = x > bpp ? raw[i - bpp] : 0;                        // left
      const b = y ? raw[i - stride - 1] : 0;                       // above
      const c = y && x > bpp ? raw[i - stride - 1 - bpp] : 0;      // above left
      raw[i] += filter === 1 ? a : filter === 2 ? b : filter === 3 ? (a + b) >> 1 : paeth(a, b, c);
    }
    raw[row] = 0;
  }

  const body = Buffer.concat([Buffer.from('IDAT'), deflateSync(raw, { level: 9 })]);
  const idat = Buffer.alloc(body.length + 8);
  idat.writeUInt32BE(body.length - 4);
  body.copy(idat, 4);
  idat.writeUInt32BE(crc32(body), body.length + 4);
  return Buffer.concat([png.subarray(0, 8), ...before, idat, ...after]);
}
