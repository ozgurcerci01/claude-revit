// DXF özeti: katman başına varlık sayısı ve türleri, kapsama kutusu, birim, örnek yazılar.
// Kullanım: node dxf-summary.js <dosya.dxf> [katmanFiltresi]
const fs = require("fs");
const file = process.argv[2], filt = process.argv[3] ? new RegExp(process.argv[3], "i") : null;
const L = fs.readFileSync(file, "latin1").split(/\r?\n/);
const dec = s => { const u = Buffer.from(s, "latin1").toString("utf8"); return u.includes("�") ? s : u; };
const lay = {}; let sec = "", ent = null, insunits = null;
const texts = {};
function flush() {
  if (!ent || sec !== "ENTITIES") return;
  const n = ent.layer || "0"; if (filt && !filt.test(n)) return;
  const o = lay[n] || (lay[n] = { n: 0, types: {}, minx: 1e18, miny: 1e18, maxx: -1e18, maxy: -1e18 });
  o.n++; o.types[ent.type] = (o.types[ent.type] || 0) + 1;
  for (const [x, y] of ent.pts) { if (x < o.minx) o.minx = x; if (y < o.miny) o.miny = y; if (x > o.maxx) o.maxx = x; if (y > o.maxy) o.maxy = y; }
  if (ent.text) { const t = texts[n] || (texts[n] = new Map()); t.set(ent.text, (t.get(ent.text) || 0) + 1); }
}
let lastX = null;
for (let i = 0; i < L.length - 1; i += 2) {
  const g = L[i].trim(), v = L[i + 1].trim();
  if (g === "0") { flush(); ent = null; if (v === "SECTION") sec = ""; else if (v === "ENDSEC") sec = ""; else ent = { type: v, pts: [] }; continue; }
  if (g === "2" && !ent && sec === "") { sec = v; continue; }
  if (g === "9" && v === "$INSUNITS") insunits = L[i + 3].trim();
  if (!ent) continue;
  if (g === "8") ent.layer = dec(v);
  else if (g === "10") lastX = +v;
  else if (g === "20" && lastX !== null) { ent.pts.push([lastX, +v]); lastX = null; }
  else if ((g === "1") && (ent.type === "TEXT" || ent.type === "MTEXT")) ent.text = dec(v).replace(/\\P/g, " | ").slice(0, 80);
}
flush();
console.log("INSUNITS:", insunits, "(4=mm, 6=m)");
for (const [n, o] of Object.entries(lay).sort((a, b) => b[1].n - a[1].n)) {
  const ty = Object.entries(o.types).map(([t, k]) => t + ":" + k).join(" ");
  console.log(`${o.n}\t${n}\t[${ty}]\tx ${o.minx.toFixed(0)}..${o.maxx.toFixed(0)} y ${o.miny.toFixed(0)}..${o.maxy.toFixed(0)}`);
  if (texts[n]) console.log("\t\tyazı: " + [...texts[n].entries()].sort((a, b) => b[1] - a[1]).slice(0, 8).map(([t, k]) => `${t}${k > 1 ? " ×" + k : ""}`).join("  ‖  "));
}
