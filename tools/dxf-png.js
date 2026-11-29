// DXF → PNG (basit çizgi çizici; bloklar açılır). Kod yazmadan çizime bakmak için.
// Kullanım: node dxf-png.js <dxf> <png> [--w 1600] [--layers REGEX] [--hide REGEX]
//           [--box x1,y1,x2,y2] [--color LAYERREGEX=#rrggbb ...]
const fs = require("fs"), zlib = require("zlib");
const a = process.argv.slice(2);
const file = a[0], outPng = a[1];
const opt = (k, d) => { const i = a.indexOf("--" + k); return i >= 0 ? a[i + 1] : d; };
const W = +opt("w", 1600);
const lf = opt("layers") ? new RegExp(opt("layers"), "i") : null;
const hf = opt("hide") ? new RegExp(opt("hide"), "i") : null;
const box = opt("box") ? opt("box").split(",").map(Number) : null;
const colors = [];
for (let i = 0; i < a.length; i++) if (a[i] === "--color") { const [r, c] = a[i + 1].split("="); colors.push([new RegExp(r, "i"), c]); }
const dec = s => { const u = Buffer.from(s, "latin1").toString("utf8"); return u.includes("�") ? s : u; };

// --- ayrıştır
const L = fs.readFileSync(file, "latin1").split(/\r?\n/);
const blocks = {}; const ents = [];
let sec = "", cur = null, blk = null, poly = null;
function push(e) {
  if (!e) return;
  if (e.t === "VERTEX") { if (poly) poly.v.push([e.x, e.y, e.bulge || 0]); return; }
  if (e.t === "SEQEND") { poly = null; return; }
  const list = sec === "BLOCKS" ? (blk ? blk.ents : null) : sec === "ENTITIES" ? ents : null;
  if (!list) return;
  if (e.t === "POLYLINE") { e.v = []; poly = e; }
  if (e.t === "LWPOLYLINE" || e.t === "POLYLINE" || e.t === "LINE" || e.t === "CIRCLE" || e.t === "ARC" || e.t === "INSERT") list.push(e);
}
for (let i = 0; i < L.length - 1; i += 2) {
  const g = +L[i].trim(), v = L[i + 1].trim();
  if (g === 0) {
    push(cur); cur = null;
    if (v === "SECTION" || v === "ENDSEC") { sec = v === "ENDSEC" ? "" : sec; continue; }
    if (v === "BLOCK") { blk = { ents: [], bx: 0, by: 0 }; cur = { t: "BLOCKHDR" }; continue; }
    if (v === "ENDBLK") { blk = null; continue; }
    cur = { t: v, v: [] }; continue;
  }
  if (g === 2 && !cur && sec === "") { sec = v; continue; }
  if (!cur) continue;
  if (cur.t === "BLOCKHDR") {
    if (g === 2) { blk.name = dec(v); blocks[blk.name] = blk; }
    if (g === 10) blk.bx = +v; if (g === 20) blk.by = +v; continue;
  }
  switch (g) {
    case 8: cur.l = dec(v); break;
    case 2: cur.b = dec(v); break;
    case 10: if (cur.t === "LWPOLYLINE") cur.v.push([+v, 0, 0]); else cur.x = +v; break;
    case 20: if (cur.t === "LWPOLYLINE") cur.v[cur.v.length - 1][1] = +v; else cur.y = +v; break;
    case 11: cur.x2 = +v; break;
    case 21: cur.y2 = +v; break;
    case 40: cur.r = +v; break;
    case 41: cur.sx = +v; break;
    case 42: if (cur.t === "LWPOLYLINE" && cur.v.length) cur.v[cur.v.length - 1][2] = +v; else cur.bulge = +v; cur.sy = cur.sy; if (cur.t === "INSERT") cur.sy = +v; break;
    case 43: if (cur.t === "INSERT") cur.sz = +v; break;
    case 50: cur.a1 = +v; break;
    case 51: cur.a2 = +v; break;
    case 60: cur.inv = +v; break;
    case 70: cur.flags = +v; break;
    case 230: cur.ez = +v; break;
  }
}
push(cur);
// --block AD: model alanı yerine bir blok tanımını çiz (yerleştirilmemiş bloklar için)
if (opt("block")) { const bn = opt("block"); if (!blocks[bn]) { console.error("blok yok: " + bn); process.exit(1); } ents.length = 0; ents.push({ t: "INSERT", b: bn, x: 0, y: 0, l: "0" }); }

// --- düzleştir: her şeyi [layer, x1,y1,x2,y2] segmentlerine çevir
const segs = [];
function arcPts(cx, cy, r, a1, a2) {
  if (a2 < a1) a2 += 360; const n = Math.max(4, Math.ceil((a2 - a1) / 10)); const p = [];
  for (let i = 0; i <= n; i++) { const t = (a1 + (a2 - a1) * i / n) * Math.PI / 180; p.push([cx + r * Math.cos(t), cy + r * Math.sin(t)]); }
  return p;
}
function bulgePts(p, q, b) {
  if (!b) return [p, q];
  const th = 4 * Math.atan(b), dx = q[0] - p[0], dy = q[1] - p[1], c = Math.hypot(dx, dy);
  if (c < 1e-9) return [p, q];
  const r = c / (2 * Math.sin(th / 2)), mx = (p[0] + q[0]) / 2, my = (p[1] + q[1]) / 2;
  const h = r * Math.cos(th / 2), nx = -dy / c, ny = dx / c;
  const cx = mx + nx * h, cy = my + ny * h;
  const s = Math.atan2(p[1] - cy, p[0] - cx); const n = 8; const out = [];
  for (let i = 0; i <= n; i++) { const t = s + th * i / n; out.push([cx + Math.abs(r) * Math.cos(t) * Math.sign(r) * Math.sign(r), cy + Math.abs(r) * Math.sin(t)]); }
  // basit yaklaşım: yay yerine kiriş noktaları (çizim kontrolü için yeterli)
  return [p, q];
}
function emit(e, T, layer, depth) {
  if (e.inv === 1) return; // görünmez (dinamik blok durumu)
  const lay = (e.l === "0" || !e.l) && layer ? layer : (e.l || "0");
  const tp = (x, y) => T(x, y);
  const S = pts => { for (let i = 0; i < pts.length - 1; i++) { const p = tp(...pts[i]), q = tp(...pts[i + 1]); segs.push([lay, p[0], p[1], q[0], q[1]]); } };
  const mirror = e.ez !== undefined && e.ez < 0;
  if (e.t === "LINE") S([[e.x, e.y], [e.x2, e.y2]]);
  else if (e.t === "LWPOLYLINE" || e.t === "POLYLINE") {
    const v = e.v.map(p => [mirror ? -p[0] : p[0], p[1]]); if ((e.flags & 1) && v.length) v.push(v[0]); S(v);
  } else if (e.t === "CIRCLE") S(arcPts(mirror ? -e.x : e.x, e.y, e.r, 0, 360));
  else if (e.t === "ARC") { let a1 = e.a1, a2 = e.a2, cx = e.x; if (mirror) { cx = -cx; [a1, a2] = [180 - a2, 180 - a1]; } S(arcPts(cx, e.y, e.r, a1, a2)); }
  else if (e.t === "INSERT" && depth < 8) {
    const b = blocks[e.b]; if (!b) return;
    const sx = e.sx ?? 1, sy = e.sy ?? 1, rot = (e.a1 || 0) * Math.PI / 180, cs = Math.cos(rot), sn = Math.sin(rot);
    let ix = e.x, iy = e.y; if (mirror) ix = -ix;
    const T2 = (x, y) => { const lx = (x - b.bx) * sx, ly = (y - b.by) * sy; return T(ix + (mirror ? -1 : 1) * (lx * cs - ly * sn), iy + lx * sn + ly * cs); /* önce döndür, sonra aynala */ };
    for (const c of b.ents) emit(c, T2, lay, depth + 1);
  }
}
const I = (x, y) => [x, y];
for (const e of ents) emit(e, I, null, 0);
const vis = segs.filter(s => (!lf || lf.test(s[0])) && (!hf || !hf.test(s[0])));
if (opt("dump")) fs.writeFileSync(opt("dump"), JSON.stringify(vis.map(s => [s[0], ...s.slice(1).map(v => +v.toFixed(2))])));

// --- kapsama
let [x1, y1, x2, y2] = box || [1e18, 1e18, -1e18, -1e18];
if (!box) { const xs = [], ys = []; for (const s of vis) { xs.push(s[1], s[3]); ys.push(s[2], s[4]); }
  xs.sort((p, q) => p - q); ys.sort((p, q) => p - q); const q = arr => [arr[Math.floor(arr.length * 0.002)], arr[Math.ceil(arr.length * 0.998) - 1]];
  [x1, x2] = q(xs); [y1, y2] = q(ys); const mx = (x2 - x1) * 0.02, my = (y2 - y1) * 0.02; x1 -= mx; x2 += mx; y1 -= my; y2 += my; }
const sc = W / (x2 - x1), H = Math.max(50, Math.round((y2 - y1) * sc));
const img = Buffer.alloc(W * H * 3, 255);
const palette = ["#000000", "#c0392b", "#2471a3", "#1e8449", "#9a7d0a", "#7d3c98", "#ca6f1e", "#117a65", "#566573"];
const lc = {}; let k = 0;
function colOf(l) { for (const [r, c] of colors) if (r.test(l)) return c; return lc[l] || (lc[l] = palette[k++ % palette.length]); }
const hex = c => [parseInt(c.slice(1, 3), 16), parseInt(c.slice(3, 5), 16), parseInt(c.slice(5, 7), 16)];
function line(ax, ay, bx, by, rgb) {
  const n = Math.ceil(Math.max(Math.abs(bx - ax), Math.abs(by - ay))) + 1;
  for (let i = 0; i <= n; i++) { const x = Math.round(ax + (bx - ax) * i / n), y = Math.round(ay + (by - ay) * i / n);
    if (x >= 0 && y >= 0 && x < W && y < H) { const o = (y * W + x) * 3; img[o] = rgb[0]; img[o + 1] = rgb[1]; img[o + 2] = rgb[2]; } }
}
for (const s of vis) { const rgb = hex(colOf(s[0])); line((s[1] - x1) * sc, H - (s[2] - y1) * sc, (s[3] - x1) * sc, H - (s[4] - y1) * sc, rgb); }
// --- PNG yaz
const raw = Buffer.alloc((W * 3 + 1) * H); for (let y = 0; y < H; y++) { raw[y * (W * 3 + 1)] = 0; img.copy(raw, y * (W * 3 + 1) + 1, y * W * 3, (y + 1) * W * 3); }
const crcT = []; for (let n = 0; n < 256; n++) { let c = n; for (let j = 0; j < 8; j++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1; crcT[n] = c >>> 0; }
const crc = b => { let c = 0xffffffff; for (const x of b) c = crcT[(c ^ x) & 255] ^ (c >>> 8); return (c ^ 0xffffffff) >>> 0; };
const chunk = (t, d) => { const len = Buffer.alloc(4); len.writeUInt32BE(d.length); const td = Buffer.concat([Buffer.from(t), d]); const c = Buffer.alloc(4); c.writeUInt32BE(crc(td)); return Buffer.concat([len, td, c]); };
const ihdr = Buffer.alloc(13); ihdr.writeUInt32BE(W, 0); ihdr.writeUInt32BE(H, 4); ihdr[8] = 8; ihdr[9] = 2;
fs.writeFileSync(outPng, Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk("IHDR", ihdr), chunk("IDAT", zlib.deflateSync(raw)), chunk("IEND", Buffer.alloc(0))]));
console.log(JSON.stringify({ png: outPng, W, H, box: [x1, y1, x2, y2].map(v => +v.toFixed(2)), segs: vis.length, layers: Object.fromEntries(Object.entries(lc)) }));
