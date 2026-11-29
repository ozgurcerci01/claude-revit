// DXF segmentleri (dxf-png.js --dump) + modeldeki IFC betonarme (ifc_members/ifc_solids) üst üste PNG.
// Kullanım: node overlay-png.js <segs.json> <out.png> <dxfAksA_x> <dxfAks1_y> <dxfBirim→mm çarpanı> [--w 2000] [--box x1,y1,x2,y2 (model mm)]
const fs = require("fs"), zlib = require("zlib"), path = require("path");
const a = process.argv.slice(2);
const opt = (k, d) => { const i = a.indexOf("--" + k); return i >= 0 ? a[i + 1] : d; };
const [segFile, out, ox, oy, k] = [a[0], a[1], +a[2], +a[3], +a[4]];
const W = +opt("w", 2000);
const dir = path.join(process.env.LOCALAPPDATA, "ClaudeRevit");
const T = (x, y) => [(x - ox) * k, (y - oy) * k];
const lines = []; // [x1,y1,x2,y2,rgb]
const col = { dxf: [60, 60, 60], ax: [200, 200, 200], wall: [210, 40, 40], colm: [30, 90, 220] };
for (const s of JSON.parse(fs.readFileSync(segFile))) {
  const p = T(s[1], s[2]), q = T(s[3], s[4]);
  lines.push([...p, ...q, /AXIS/i.test(s[0]) ? col.ax : col.dxf]);
}
const rect = (cx, cy, dx, dy, c) => { const x1 = cx - dx / 2, x2 = cx + dx / 2, y1 = cy - dy / 2, y2 = cy + dy / 2;
  lines.push([x1, y1, x2, y1, c], [x2, y1, x2, y2, c], [x2, y2, x1, y2, c], [x1, y2, x1, y1, c]); };
// model BA kolonları: 850 x yönünde, 600 y yönünde (columnRotationDeg -90 ile oluşturuldu)
for (const m of JSON.parse(fs.readFileSync(path.join(dir, "ifc_members.json"))).filter(o => o.name === "BA KOLON")) {
  const [w, h] = m.prof.split("*").map(Number); // 600*850
  const yAlongY = Math.abs(m.Y[1]) > 0.5; // profil yüksekliği (Y) y doğrultusunda mı
  rect(m.p1[0], m.p1[1], yAlongY ? h : w, yAlongY ? w : h, col.colm);
}
// model perdeleri: eksen + kalınlık
for (const s of JSON.parse(fs.readFileSync(path.join(dir, "ifc_solids.json"))).filter(o => o.kind === "wall")) {
  const [x1, y1] = s.p1, [x2, y2] = s.p2, L = Math.hypot(x2 - x1, y2 - y1), nx = -(y2 - y1) / L * s.thickness / 2, ny = (x2 - x1) / L * s.thickness / 2;
  lines.push([x1 + nx, y1 + ny, x2 + nx, y2 + ny, col.wall], [x1 - nx, y1 - ny, x2 - nx, y2 - ny, col.wall], [x1 + nx, y1 + ny, x1 - nx, y1 - ny, col.wall], [x2 + nx, y2 + ny, x2 - nx, y2 - ny, col.wall]);
}
// --walls dosya.json: [{seg:[x1,y1,x2,y2] (model mm), t}] → yeşil (100) / mor (200) / turuncu (diğer) eksen + kalınlık
if (opt("walls")) for (const w of JSON.parse(fs.readFileSync(opt("walls")))) {
  const [ax, ay, bx, by] = w.seg, L = Math.hypot(bx - ax, by - ay), nx = -(by - ay) / L * w.t / 2, ny = (bx - ax) / L * w.t / 2;
  const c = w.t <= 110 ? [20, 160, 60] : w.t <= 210 ? [150, 50, 200] : [240, 140, 0];
  lines.push([ax + nx, ay + ny, bx + nx, by + ny, c], [ax - nx, ay - ny, bx - nx, by - ny, c], [ax + nx, ay + ny, ax - nx, ay - ny, c], [bx + nx, by + ny, bx - nx, by - ny, c]);
}
let [x1, y1, x2, y2] = opt("box") ? opt("box").split(",").map(Number) : [-2000, -2000, 68650, 38000];
const sc = W / (x2 - x1), H = Math.round((y2 - y1) * sc);
const img = Buffer.alloc(W * H * 3, 255);
function line(ax, ay, bx, by, rgb, th) {
  const n = Math.ceil(Math.max(Math.abs(bx - ax), Math.abs(by - ay))) + 1;
  for (let i = 0; i <= n; i++) { const x0 = Math.round(ax + (bx - ax) * i / n), y0 = Math.round(ay + (by - ay) * i / n);
    for (let dx = 0; dx < th; dx++) for (let dy = 0; dy < th; dy++) { const x = x0 + dx, y = y0 + dy;
      if (x >= 0 && y >= 0 && x < W && y < H) { const o = (y * W + x) * 3; img[o] = rgb[0]; img[o + 1] = rgb[1]; img[o + 2] = rgb[2]; } } }
}
for (const l of lines.filter(l => l[4] === col.ax)) line((l[0] - x1) * sc, H - (l[1] - y1) * sc, (l[2] - x1) * sc, H - (l[3] - y1) * sc, l[4], 1);
for (const l of lines.filter(l => l[4] === col.dxf)) line((l[0] - x1) * sc, H - (l[1] - y1) * sc, (l[2] - x1) * sc, H - (l[3] - y1) * sc, l[4], 1);
for (const l of lines.filter(l => l[4] !== col.ax && l[4] !== col.dxf)) line((l[0] - x1) * sc, H - (l[1] - y1) * sc, (l[2] - x1) * sc, H - (l[3] - y1) * sc, l[4], 2);
const raw = Buffer.alloc((W * 3 + 1) * H); for (let y = 0; y < H; y++) img.copy(raw, y * (W * 3 + 1) + 1, y * W * 3, (y + 1) * W * 3);
const crcT = []; for (let n = 0; n < 256; n++) { let c = n; for (let j = 0; j < 8; j++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1; crcT[n] = c >>> 0; }
const crc = b => { let c = 0xffffffff; for (const x of b) c = crcT[(c ^ x) & 255] ^ (c >>> 8); return (c ^ 0xffffffff) >>> 0; };
const chunk = (t, d) => { const len = Buffer.alloc(4); len.writeUInt32BE(d.length); const td = Buffer.concat([Buffer.from(t), d]); const c = Buffer.alloc(4); c.writeUInt32BE(crc(td)); return Buffer.concat([len, td, c]); };
const ihdr = Buffer.alloc(13); ihdr.writeUInt32BE(W, 0); ihdr.writeUInt32BE(H, 4); ihdr[8] = 8; ihdr[9] = 2;
fs.writeFileSync(out, Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk("IHDR", ihdr), chunk("IDAT", zlib.deflateSync(raw)), chunk("IEND", Buffer.alloc(0))]));
console.log(out, W, H);
