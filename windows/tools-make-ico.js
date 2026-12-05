// Builds windows/jarvis.ico: a glowing cyan arc-reactor ring (RGBA PNG entries, 16-256 px), no dependencies.
// Run: node windows/tools-make-ico.js
const fs = require('fs'), zlib = require('zlib'), path = require('path');
function crc32(b) { let c, t = []; for (let n = 0; n < 256; n++) { c = n; for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1; t[n] = c >>> 0; }
  let crc = -1; for (const x of b) crc = (crc >>> 8) ^ t[(crc ^ x) & 255]; return (crc ^ -1) >>> 0; }
function chunk(type, data) { const l = Buffer.alloc(4); l.writeUInt32BE(data.length); const td = Buffer.concat([Buffer.from(type), data]); const c = Buffer.alloc(4); c.writeUInt32BE(crc32(td)); return Buffer.concat([l, td, c]); }
const CYAN = [70, 216, 255], DEEP = [26, 163, 255], WHITE = [255, 255, 255], BG = [4, 7, 13];
const mix = (a, b, t) => [a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t, a[2] + (b[2] - a[2]) * t];
// layers painted back to front, each [rgb, alpha]; 512-unit space centred on 256,256
function layers(x, y, small) {
  const r = Math.hypot(x - 256, y - 256), a = Math.atan2(y - 256, x - 256), out = [];
  if (!small && r < 246) out.push([BG, 1]);                                        // dark disc behind the big icons
  out.push([DEEP, 0.55 * Math.exp(-(((r - (small ? 190 : 200)) / (small ? 46 : 34)) ** 2))]); // halo
  if (small) {
    if (r > 150 && r < 236) out.push([CYAN, 1]);                                    // one bold ring for the tray
    if (r < 104) out.push([mix(WHITE, CYAN, r / 104), 1]);
    return out;
  }
  if (Math.abs(r - 206) < 13) out.push([CYAN, 1]);                                 // outer ring
  const seg = ((a + Math.PI) / (2 * Math.PI) * 10) % 1;
  if (r > 128 && r < 172 && seg > 0.12 && seg < 0.88) out.push([mix(CYAN, WHITE, 0.15), 0.92]); // segmented coil ring
  if (Math.abs(r - 112) < 5) out.push([CYAN, 0.8]);
  out.push([WHITE, Math.exp(-((r / 70) ** 2))]);                                    // core glow
  if (r < 82) out.push([mix(WHITE, CYAN, (r / 82) ** 1.5), 0.9]);
  return out;
}
function png(size) {
  const S = 4, small = size <= 32, raw = Buffer.alloc((size * 4 + 1) * size);
  for (let y = 0; y < size; y++) { raw[y * (size * 4 + 1)] = 0;
    for (let x = 0; x < size; x++) { let R = 0, G = 0, B = 0, A = 0;
      for (let sy = 0; sy < S; sy++) for (let sx = 0; sx < S; sx++) {
        let pr = 0, pg = 0, pb = 0, pa = 0;                       // premultiplied "over" compositing
        for (const [c, al] of layers((x + (sx + .5) / S) * 512 / size, (y + (sy + .5) / S) * 512 / size, small)) {
          pr = c[0] * al + pr * (1 - al); pg = c[1] * al + pg * (1 - al); pb = c[2] * al + pb * (1 - al); pa = al + pa * (1 - al); }
        R += pr; G += pg; B += pb; A += pa; }
      const o = y * (size * 4 + 1) + 1 + x * 4, n = S * S;
      raw[o + 3] = Math.round(A / n * 255);
      raw[o] = A ? Math.round(R / A) : 0; raw[o + 1] = A ? Math.round(G / A) : 0; raw[o + 2] = A ? Math.round(B / A) : 0; } }
  const ih = Buffer.alloc(13); ih.writeUInt32BE(size, 0); ih.writeUInt32BE(size, 4); ih[8] = 8; ih[9] = 6;
  return Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk('IHDR', ih), chunk('IDAT', zlib.deflateSync(raw)), chunk('IEND', Buffer.alloc(0))]);
}
const sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];
const imgs = sizes.map((s) => png(s));
const head = Buffer.alloc(6); head.writeUInt16LE(0, 0); head.writeUInt16LE(1, 2); head.writeUInt16LE(sizes.length, 4);
let offset = 6 + 16 * sizes.length;
const dir = sizes.map((s, i) => {
  const e = Buffer.alloc(16);
  e[0] = s >= 256 ? 0 : s; e[1] = s >= 256 ? 0 : s; e.writeUInt16LE(1, 4); e.writeUInt16LE(32, 6);
  e.writeUInt32LE(imgs[i].length, 8); e.writeUInt32LE(offset, 12); offset += imgs[i].length; return e;
});
fs.writeFileSync(path.join(__dirname, 'jarvis.ico'), Buffer.concat([head, ...dir, ...imgs]));
if (process.argv[2]) fs.writeFileSync(process.argv[2], png(256));
console.log('jarvis.ico', sizes.join(','));
