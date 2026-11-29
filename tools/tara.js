// Yayından önce gizlilik taraması: kişisel/proje bilgisi bulursa çıkış kodu 1 ile durur.
//   node tools/tara.js            (depo kökünden)
// Yasaklı kalıplar tools/tara-yasak.txt dosyasından da okunur (her satır bir düzenli ifade; bu dosya .gitignore'da, depoya girmez).
const fs = require('fs'), path = require('path');
const KOK = path.resolve(__dirname, '..');
const KALIP = [
  /[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}/,        // e-posta
  /C:[\\/]+Users[\\/]+(?!<|%)[A-Za-z]/i,                   // kişisel kullanıcı klasörü
  /\b(api[_-]?key|secret|token|password)\s*[:=]\s*['"][^'"]{6,}/i,
  /\b\d{1,3}\.\d{5,},\s*\d{1,3}\.\d{5,}\b/,                 // enlem, boylam
];
const ek = path.join(__dirname, 'tara-yasak.txt');
if (fs.existsSync(ek)) for (const s of fs.readFileSync(ek, 'utf8').split(/\r?\n/)) if (s.trim() && !s.startsWith('#')) KALIP.push(new RegExp(s.trim(), 'i'));
const ATLA = new Set(['.git', 'bin', 'obj', 'node_modules']);
const METIN = /\.(cs|js|ts|json|md|txt|ps1|cmd|csproj|py|xml|addin|yml|yaml)$/i;
let bulgu = 0;
(function gez(d) {
  for (const a of fs.readdirSync(d, { withFileTypes: true })) {
    const p = path.join(d, a.name);
    if (a.isDirectory()) { if (!ATLA.has(a.name)) gez(p); continue; }
    if (['tara-yasak.txt', 'tara.js', 'LICENSE'].includes(a.name)) continue;   // LICENSE'ta ad bilerek var
    if (!METIN.test(a.name)) { if (fs.statSync(p).size > 1e6) { console.log('BÜYÜK DOSYA', path.relative(KOK, p)); bulgu++; } continue; }
    fs.readFileSync(p, 'utf8').split(/\r?\n/).forEach((s, i) => {
      for (const k of KALIP) if (k.test(s)) { console.log(`${path.relative(KOK, p)}:${i + 1}  ${s.trim().slice(0, 120)}`); bulgu++; break; }
    });
  }
})(KOK);
console.log(bulgu ? `\nTARAMA: ${bulgu} bulgu — yayınlamadan önce düzeltin.` : 'TARAMA TEMİZ');
process.exit(bulgu ? 1 : 0);
