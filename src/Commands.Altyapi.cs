using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    internal static partial class Commands
    {
        /// create_altyapi: JSON dosyasından rögar, drenaj bacası ve künkleri
        /// DirectShape (Generic Models) olarak kurar. Her rögar / künk tek eleman; Comments "ALTYAPI:<ad>".
        /// Parçalar: halka (silindir/boru kesiti), koni (eksantrik olabilir), taban (kare, yuvarlak iç), kutu (döndürülmüş, içi boş), boru.
        /// dryRun varsayılan true. replace:true önce eski ALTYAPI: elemanlarını siler.
        private static object CreateAltyapi(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            bool dryRun = Bool(args, "dryRun", true), replace = Bool(args, "replace", false);
            string file = Str(args, "file");
            if (file == null || !File.Exists(file)) throw new FileNotFoundException("Model dosyası yok: " + file);
            var root = JsonDocument.Parse(File.ReadAllText(file)).RootElement;
            var parts = root.GetProperty("parca").EnumerateArray().ToList();
            var groups = parts.GroupBy(p => GrupAdi(p)).ToList();

            var old = new FilteredElementCollector(doc).OfClass(typeof(DirectShape))
                .Where(e => (e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "").StartsWith("ALTYAPI:")).ToList();
            var oldNames = new HashSet<string>(old.Select(e => e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS).AsString().Substring(8)));
            var todo = replace ? groups : groups.Where(g => !oldNames.Contains(g.Key)).ToList();
            if (dryRun)
                return new { dryRun = true, parts = parts.Count, elements = groups.Count, existing = old.Count, toCreate = todo.Count,
                             names = todo.Select(g => g.Key), note = "Uygulamak için dryRun:false (replace:true eskileri siler)." };

            var catId = new ElementId(BuiltInCategory.OST_GenericModel);
            var MAT = new Dictionary<string, (string name, byte r, byte g, byte b)>
            {
                ["beton_rogar"] = ("Claude Rögar Beton", 150, 150, 144), ["beton"] = ("Claude Rögar Kapak Betonu", 196, 192, 180),
                ["dokum"] = ("Claude Döküm", 35, 35, 35), ["koruge_pis"] = ("Claude Koruge Pis Su", 120, 72, 40),
                ["koruge_yagmur"] = ("Claude Koruge Yağmur", 35, 140, 75), ["pe_pis"] = ("Claude PE Basınç Pis Su", 90, 50, 25),
                ["pe_temiz"] = ("Claude PE Temiz Su", 40, 95, 205), ["dren"] = ("Claude Drenaj Borusu", 225, 175, 40),
                ["pompa"] = ("Claude Pompa", 55, 75, 105),
            };
            var created = new List<object>(); var errors = new List<string>(); var newMats = new List<string>();
            var catcher = new FailureCatcher();
            using (var t = new Transaction(doc, "Claude: altyapı (rögar + künk)"))
            {
                var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                t.Start();
                var mats = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().ToList();
                var matId = new Dictionary<string, ElementId>();
                foreach (var kv in MAT)
                {
                    var m = mats.FirstOrDefault(x => x.Name == kv.Value.name);
                    if (m == null) { m = doc.GetElement(Material.Create(doc, kv.Value.name)) as Material; newMats.Add(kv.Value.name); }
                    var cc = m.Color; if (cc == null || !cc.IsValid || cc.Red != kv.Value.r || cc.Green != kv.Value.g || cc.Blue != kv.Value.b) { m.Color = new Color(kv.Value.r, kv.Value.g, kv.Value.b); if (!newMats.Contains(kv.Value.name)) newMats.Add(kv.Value.name); }
                    matId[kv.Key] = m.Id;
                }
                // Önce bütün gövdeler üretilir; biri bile bozuksa eskiler silinmez.
                var govde = new Dictionary<string, List<GeometryObject>>();
                foreach (var g in todo)
                    try
                    {
                        govde[g.Key] = g.Select(p => (GeometryObject)ParcaSolid(p, new SolidOptions(matId[p.GetProperty("mat").GetString()], ElementId.InvalidElementId))).ToList();
                    }
                    catch (Exception ex) { errors.Add(g.Key + ": " + ex.Message); Log.Write("create_altyapi " + g.Key + ": " + ex); }
                if (replace && errors.Count > 0)
                {
                    t.RollBack();
                    return new { ok = false, message = "Bazı parçalar üretilemedi; eskiler SİLİNMEDİ, model değişmedi.", errors = errors.Take(20) };
                }
                if (replace && old.Count > 0) doc.Delete(old.Select(e => e.Id).ToList());
                foreach (var g in todo)
                {
                    if (!govde.TryGetValue(g.Key, out var solids)) continue;
                    try
                    {
                        var ds = DirectShape.CreateElement(doc, catId);
                        ds.ApplicationId = "ClaudeRevit"; ds.ApplicationDataId = "ALTYAPI:" + g.Key;
                        ds.SetShape(solids);
                        ds.SetName(g.Key);
                        ds.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set("ALTYAPI:" + g.Key);
                        created.Add(new { name = g.Key, id = ds.Id.Value, parts = g.Count() });
                    }
                    catch (Exception ex) { errors.Add(g.Key + ": " + ex.Message); Log.Write("create_altyapi " + g.Key + ": " + ex); }
                }
                if (t.Commit() != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10) };
            }
            return new { created = created.Count, deletedOld = replace ? old.Count : 0, elements = created, newMaterials = newMats,
                         errorCount = errors.Count, errors = errors.Take(10), warnings = catcher.Warnings.Distinct().Take(5),
                         note = newMats.Count > 0 ? "Yeni/rengi değişen malzemelere set_material_appearance çalıştır." : null, undo = "Ctrl+Z" };
        }

        private static string GrupAdi(JsonElement p)
        {
            string ad = p.GetProperty("ad").GetString(), t = p.GetProperty("t").GetString();
            return t == "boru" ? "künk " + ad : (ad == "DR" ? "drenaj bacası DR" : "rögar " + ad);
        }

        private static double Pm(JsonElement p, string k) => FromMm(p.GetProperty(k).GetDouble());

        private static CurveLoop Daire(XYZ c, double r, XYZ nx, XYZ ny, bool ters)
        {
            var a1 = Arc.Create(c, r, 0, Math.PI, nx, ny);
            var a2 = Arc.Create(c, r, Math.PI, 2 * Math.PI, nx, ny);
            var loop = new CurveLoop(); loop.Append(a1); loop.Append(a2);
            if (ters) loop.Flip();
            return loop;
        }

        private static CurveLoop Kare(XYZ c, double hx, double hy, double donRad, bool ters)
        {
            double ca = Math.Cos(donRad), sa = Math.Sin(donRad);
            XYZ P(double u, double v) => new XYZ(c.X + u * ca - v * sa, c.Y + u * sa + v * ca, c.Z);
            var pts = new[] { P(-hx, -hy), P(hx, -hy), P(hx, hy), P(-hx, hy) };
            var loop = new CurveLoop();
            for (int i = 0; i < 4; i++) loop.Append(Line.CreateBound(pts[i], pts[(i + 1) % 4]));
            if (ters) loop.Flip();
            return loop;
        }

        private static Solid ParcaSolid(JsonElement p, SolidOptions so)
        {
            string t = p.GetProperty("t").GetString();
            if (t == "boru")
            {
                var a = p.GetProperty("p0").EnumerateArray().Select(v => FromMm(v.GetDouble())).ToArray();
                var b = p.GetProperty("p1").EnumerateArray().Select(v => FromMm(v.GetDouble())).ToArray();
                var pa = new XYZ(a[0], a[1], a[2]); var pb = new XYZ(b[0], b[1], b[2]);
                var dir = (pb - pa).Normalize(); double L = pa.DistanceTo(pb);
                var nx = (Math.Abs(dir.Z) < 0.9 ? XYZ.BasisZ : XYZ.BasisX).CrossProduct(dir).Normalize(); var ny = dir.CrossProduct(nx);
                var loops = new List<CurveLoop> { Daire(pa, Pm(p, "ro"), nx, ny, false) };
                if (p.GetProperty("ri").GetDouble() > 0) loops.Add(Daire(pa, Pm(p, "ri"), nx, ny, true));
                return GeometryCreationUtilities.CreateExtrusionGeometry(loops, dir, L, so);
            }
            double x = Pm(p, "x"), y = Pm(p, "y"), z0 = Pm(p, "z0"), z1 = Pm(p, "z1");
            if (t == "halka")
            {
                var c = new XYZ(x, y, z0);
                var loops = new List<CurveLoop> { Daire(c, Pm(p, "ro"), XYZ.BasisX, XYZ.BasisY, false) };
                if (p.GetProperty("ri").GetDouble() > 0) loops.Add(Daire(c, Pm(p, "ri"), XYZ.BasisX, XYZ.BasisY, true));
                return GeometryCreationUtilities.CreateExtrusionGeometry(loops, XYZ.BasisZ, z1 - z0, so);
            }
            if (t == "koni")
            {
                double dx = p.TryGetProperty("dx", out var e1) ? FromMm(e1.GetDouble()) : 0, dy = p.TryGetProperty("dy", out var e2) ? FromMm(e2.GetDouble()) : 0;
                var c0 = new XYZ(x, y, z0); var c1 = new XYZ(x + dx, y + dy, z1);
                var dis = GeometryCreationUtilities.CreateLoftGeometry(new List<CurveLoop> {
                    Daire(c0, Pm(p, "ro0"), XYZ.BasisX, XYZ.BasisY, false), Daire(c1, Pm(p, "ro1"), XYZ.BasisX, XYZ.BasisY, false) }, so);
                double e = FromMm(1);   // iç gövde uçlardan taşsın (temiz boolean)
                double k = e / (z1 - z0);
                var i0 = new XYZ(x - dx * k, y - dy * k, z0 - e); var i1 = new XYZ(x + dx * (1 + k), y + dy * (1 + k), z1 + e);
                double ri0 = Pm(p, "ri0"), ri1 = Pm(p, "ri1"), dr = (ri1 - ri0) * k;
                var ic = GeometryCreationUtilities.CreateLoftGeometry(new List<CurveLoop> {
                    Daire(i0, ri0 - dr, XYZ.BasisX, XYZ.BasisY, false), Daire(i1, ri1 + dr, XYZ.BasisX, XYZ.BasisY, false) }, so);
                return BooleanOperationsUtils.ExecuteBooleanOperation(dis, ic, BooleanOperationsType.Difference);
            }
            if (t == "taban")
            {
                double k = Pm(p, "kare") / 2, plak = Pm(p, "plak");
                var kutu = GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { Kare(new XYZ(x, y, z0), k, k, 0, false) }, XYZ.BasisZ, z1 - z0, so);
                var delik = GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { Daire(new XYZ(x, y, z0 + plak), Pm(p, "ri"), XYZ.BasisX, XYZ.BasisY, false) },
                    XYZ.BasisZ, z1 - z0 - plak + FromMm(1), so);
                return BooleanOperationsUtils.ExecuteBooleanOperation(kutu, delik, BooleanOperationsType.Difference);
            }
            if (t == "kutu")
            {
                double don = p.GetProperty("don").GetDouble() * Math.PI / 180, hx = Pm(p, "w") / 2, hy = Pm(p, "d") / 2;
                double wi = Pm(p, "wi") / 2, di = Pm(p, "di") / 2;
                if (wi <= 0)
                    return GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { Kare(new XYZ(x, y, z0), hx, hy, don, false) }, XYZ.BasisZ, z1 - z0, so);
                double tp = p.TryGetProperty("taban_plak", out var tpv) ? FromMm(tpv.GetDouble()) : FromMm(150);
                var dis = GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { Kare(new XYZ(x, y, z0), hx, hy, don, false) }, XYZ.BasisZ, z1 - z0, so);
                var ic = GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { Kare(new XYZ(x, y, z0 + tp), wi, di, don, false) }, XYZ.BasisZ, z1 - z0 - tp + FromMm(1), so);
                return BooleanOperationsUtils.ExecuteBooleanOperation(dis, ic, BooleanOperationsType.Difference);
            }
            throw new InvalidOperationException("bilinmeyen parça türü: " + t);
        }
    }
}
