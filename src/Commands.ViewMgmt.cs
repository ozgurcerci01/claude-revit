using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    /// <summary>Görünüş yönetimi: görünüş açma, kesit oluşturma.</summary>
    internal static partial class Commands
    {
        private static View FindView(Document doc, string arg) =>
            new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                .FirstOrDefault(v => !v.IsTemplate && (Same(v.Name, arg) || v.Id.Value.ToString() == arg))
            ?? throw new ArgumentException("Görünüş bulunamadı: " + arg);

        /// <summary>Verilen görünüşü Revit'te aktif yapar.</summary>
        private static object OpenView(UIApplication app, JsonElement args)
        {
            var uidoc = app.ActiveUIDocument ?? throw new InvalidOperationException("Revit'te açık bir proje yok.");
            var v = FindView(uidoc.Document, Str(args, "view") ?? throw new ArgumentException("'view' gerekli (ad veya id)."));
            if (!v.CanBePrinted && !(v is View3D)) throw new ArgumentException("Bu görünüş açılamaz: " + v.Name);
            string how;
            try { uidoc.ActiveView = v; how = "açıldı"; }
            catch { uidoc.RequestViewChange(v); how = "istendi (Revit birazdan geçecek)"; }
            return new { view = v.Name, id = v.Id.Value, viewType = v.ViewType.ToString(), status = how };
        }

        /// <summary>
        /// p1→p2 (plan, mm) çizgisinde düşey kesit oluşturur. Bakış yönü çizginin soluna (flip:true ile sağına).
        /// Yükseklik zMinMm..zMaxMm, derinlik depthMm (varsayılan 1000). Ad "Claude - ...". Detay: Fine.
        /// </summary>
        private static object CreateSection(UIApplication app, JsonElement args)
        {
            var uidoc = app.ActiveUIDocument ?? throw new InvalidOperationException("Revit'te açık bir proje yok.");
            var doc = uidoc.Document;
            var a = Pt2(args, "p1"); var b = Pt2(args, "p2");
            double zMin = Num(args, "zMinMm", -1000), zMax = Num(args, "zMaxMm", 11000);
            double depth = Num(args, "depthMm", 1000), near = Num(args, "nearMm", 0);
            bool flip = Bool(args, "flip", false), open = Bool(args, "open", true);
            string name = "Claude - " + (Str(args, "name") ?? "Kesit");
            string detail = Str(args, "detailLevel") ?? "Fine";

            var p1 = new XYZ(FromMm(a[0]), FromMm(a[1]), 0); var p2 = new XYZ(FromMm(b[0]), FromMm(b[1]), 0);
            if (p1.DistanceTo(p2) < FromMm(10)) throw new ArgumentException("p1 ve p2 çok yakın.");
            var dir = (p2 - p1).Normalize(); if (flip) dir = dir.Negate();
            var up = XYZ.BasisZ;
            var tf = Transform.Identity;
            tf.Origin = (p1 + p2) / 2; tf.BasisX = dir; tf.BasisY = up; tf.BasisZ = dir.CrossProduct(up);
            double half = p1.DistanceTo(p2) / 2;
            var box = new BoundingBoxXYZ
            {
                Transform = tf,
                Min = new XYZ(-half, FromMm(zMin), -FromMm(depth)),
                Max = new XYZ(half, FromMm(zMax), FromMm(near))
            };

            var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                .Where(t => t.ViewFamily == ViewFamily.Section)
                .OrderByDescending(t => t.Name.IndexOf("Building", StringComparison.OrdinalIgnoreCase) >= 0).FirstOrDefault()
                ?? throw new InvalidOperationException("Kesit görünüş tipi yok.");

            ViewSection vs;
            using (var t = new Transaction(doc, "Claude: kesit " + name))
            {
                t.Start();
                vs = ViewSection.CreateSection(doc, vft.Id, box);
                string n = name; int i = 2;
                var names = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Select(v => v.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                while (names.Contains(n)) n = name + " " + i++;
                vs.Name = n;
                if (Enum.TryParse<ViewDetailLevel>(detail, true, out var dl)) vs.DetailLevel = dl;
                t.Commit();
            }
            string status = "oluşturuldu";
            if (open)
            {
                try { uidoc.ActiveView = vs; status = "oluşturuldu ve açıldı"; }
                catch { uidoc.RequestViewChange(vs); status = "oluşturuldu, açılması istendi"; }
            }
            var vd = vs.ViewDirection;
            return new { view = vs.Name, id = vs.Id.Value, status, lookingTowards = new[] { R(-vd.X), R(-vd.Y), R(-vd.Z) }, undo = "Görünüşü silmek için Project Browser'da sağ tık → Delete." };
        }

        private const string Prefix = "Claude - ";

        private static string UniqueViewName(Document doc, string name)
        {
            var names = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Select(v => v.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string n = name; int i = 2;
            while (names.Contains(n)) n = name + " " + i++;
            return n;
        }

        private static string Activate(UIDocument uidoc, View v)
        {
            try { uidoc.ActiveView = v; return "açıldı"; }
            catch { uidoc.RequestViewChange(v); return "açılması istendi"; }
        }

        /// <summary>
        /// Verilen kotta yatay kesen kat planı (Fine). cutMm = mutlak kot. Kat otomatik (kotun altındaki en yakın).
        /// Üst sınır kesit + aboveMm, alt sınır / görüş derinliği kesit − belowMm.
        /// </summary>
        private static object CreatePlan(UIApplication app, JsonElement args)
        {
            var uidoc = app.ActiveUIDocument ?? throw new InvalidOperationException("Revit'te açık bir proje yok.");
            var doc = uidoc.Document;
            double cut = Num(args, "cutMm", double.NaN);
            if (double.IsNaN(cut)) throw new ArgumentException("'cutMm' gerekli (mutlak kot, mm).");
            double above = Num(args, "aboveMm", 1000), below = Num(args, "belowMm", 1000);
            string name = Prefix + (Str(args, "name") ?? ("Plan +" + Math.Round(cut)));
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();
            var lvl = Str(args, "level") != null ? ResolveLevel(doc, Str(args, "level"))
                    : levels.LastOrDefault(l => l.Elevation <= FromMm(cut)) ?? levels.First();
            var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                .FirstOrDefault(t => t.ViewFamily == ViewFamily.FloorPlan) ?? throw new InvalidOperationException("Kat planı görünüş tipi yok.");
            ViewPlan vp;
            using (var t = new Transaction(doc, "Claude: plan " + name))
            {
                t.Start();
                vp = ViewPlan.Create(doc, vft.Id, lvl.Id);
                vp.Name = UniqueViewName(doc, name);
                vp.DetailLevel = ParseDetail(Str(args, "detailLevel"));
                if (vp.ViewTemplateId != ElementId.InvalidElementId) vp.ViewTemplateId = ElementId.InvalidElementId;
                double c = FromMm(cut) - lvl.Elevation;
                var vr = vp.GetViewRange();
                foreach (var pl in new[] { PlanViewPlane.TopClipPlane, PlanViewPlane.CutPlane, PlanViewPlane.BottomClipPlane, PlanViewPlane.ViewDepthPlane })
                    vr.SetLevelId(pl, lvl.Id);
                vr.SetOffset(PlanViewPlane.TopClipPlane, c + FromMm(above));
                vr.SetOffset(PlanViewPlane.CutPlane, c);
                vr.SetOffset(PlanViewPlane.BottomClipPlane, c - FromMm(below));
                vr.SetOffset(PlanViewPlane.ViewDepthPlane, c - FromMm(below));
                vp.SetViewRange(vr);
                vp.CropBoxActive = false;
                t.Commit();
            }
            string status = Bool(args, "open", true) ? Activate(uidoc, vp) : "oluşturuldu";
            return new { view = vp.Name, id = vp.Id.Value, level = lvl.Name, cutMm = cut, status };
        }

        /// <summary>"güneyden", "kuzeydoğu", "ust" → bakış yönü (proje kuzeyi +y). Yön: bakılan taraftan merkeze, 35° yukarıdan.</summary>
        private static double[] FromDir(string w)
        {
            string k = (w ?? "").ToLowerInvariant().Replace("ı", "i").Replace("ğ", "g").Replace("ü", "u").Replace("ş", "s").Replace("ö", "o").Replace("ç", "c")
                .Replace("dan", "").Replace("den", "").Replace("tan", "").Replace("ten", "").Replace(" ", "").Replace("-", "");
            if (k == "ust" || k == "yukari" || k == "top" || k == "plan") return new[] { 0.0, 0.0001, -1 };
            double x = 0, y = 0;
            if (k.Contains("kuzey") || k.StartsWith("n")) y += 1; if (k.Contains("guney") || k.StartsWith("s")) y -= 1;
            if (k.Contains("dogu") || k.EndsWith("e")) x += 1; if (k.Contains("bati") || k.EndsWith("w")) x -= 1;
            if (x == 0 && y == 0) throw new ArgumentException("from anlaşılmadı: " + w + " (ör. güney, kuzeydoğu, batı, üst)");
            double l = Math.Sqrt(x * x + y * y); return new[] { -x / l, -y / l, -0.7 };
        }

        /// <summary>Elemanın görünen katı geometrisinin kutusu (ışık kaynağı küresi hariç); yoksa bbox.</summary>
        private static BoundingBoxXYZ SolidBox(Element e)
        {
            if (e == null) return null;
            XYZ a = null, b = null; var doc = e.Document;
            void add(Solid so, Transform tr)
            {
                if (so == null || so.Volume <= 0) return;
                var gs = doc.GetElement(so.GraphicsStyleId) as GraphicsStyle;
                if (gs?.GraphicsStyleCategory?.BuiltInCategory == BuiltInCategory.OST_LightingFixtureSource) return;
                var bb = so.GetBoundingBox(); var t = tr.Multiply(bb.Transform);
                foreach (var cx in new[] { bb.Min.X, bb.Max.X }) foreach (var cy in new[] { bb.Min.Y, bb.Max.Y }) foreach (var cz in new[] { bb.Min.Z, bb.Max.Z })
                { var q = t.OfPoint(new XYZ(cx, cy, cz)); a = a == null ? q : new XYZ(Math.Min(a.X, q.X), Math.Min(a.Y, q.Y), Math.Min(a.Z, q.Z)); b = b == null ? q : new XYZ(Math.Max(b.X, q.X), Math.Max(b.Y, q.Y), Math.Max(b.Z, q.Z)); }
            }
            try
            {
                foreach (var go in e.get_Geometry(new Options()) ?? Enumerable.Empty<GeometryObject>())
                {
                    if (go is Solid so) add(so, Transform.Identity);
                    else if (go is GeometryInstance gi) foreach (var g2 in gi.GetSymbolGeometry().OfType<Solid>()) add(g2, gi.Transform);
                }
            }
            catch { }
            return a == null ? e.get_BoundingBox(null) : new BoundingBoxXYZ { Min = a, Max = b };
        }

        /// <summary>views:[{...},...] = tek çağrıda birçok geçici görüntü (ortak ayarlar dışarıda, her birine özel olan içeride). Ekranda açılmaz, resimden sonra silinir.</summary>
        private static object Create3DViews(UIApplication app, JsonElement args)
        {
            var list = args.GetProperty("views").EnumerateArray().ToList();
            if (list.Count == 0 || list.Count > 24) throw new ArgumentException("views: 1–24 görüntü.");
            string dir = Str(args, "outDir"); var res = new List<object>(); int k = 0;
            foreach (var it in list)
            {
                k++;
                var o = new System.Text.Json.Nodes.JsonObject { ["open"] = false, ["deleteAfter"] = true, ["select"] = false, ["widthPx"] = 800 };
                foreach (var p in args.EnumerateObject()) if (p.Name != "views" && p.Name != "outDir") o[p.Name] = System.Text.Json.Nodes.JsonNode.Parse(p.Value.GetRawText());
                foreach (var p in it.EnumerateObject()) o[p.Name] = System.Text.Json.Nodes.JsonNode.Parse(p.Value.GetRawText());
                string nm = o["name"]?.ToString() ?? k.ToString("00"); o["name"] = nm;
                if (o["outFile"] == null)
                {
                    if (dir == null) throw new ArgumentException("outDir (mutlak klasör) ya da her görüntüde outFile ver.");
                    o["outFile"] = Path.Combine(dir, string.Join("_", nm.Split(Path.GetInvalidFileNameChars())) + ".png");
                }
                try { using (var d = JsonDocument.Parse(o.ToJsonString())) res.Add(Create3DView(app, d.RootElement)); }
                catch (Exception ex) { res.Add(new { view = nm, error = ex.Message }); }
            }
            return new { count = res.Count, views = res };
        }

        /// <summary>Işın testi için kesit kutusu olmayan izometrik bir 3D görünüş (perspektifte ReferenceIntersector çalışmaz).</summary>
        private static View3D RayView(Document doc) => new FilteredElementCollector(doc).OfClass(typeof(View3D)).Cast<View3D>()
            .Where(x => !x.IsTemplate && !x.IsPerspective && !x.IsSectionBoxActive)
            .OrderBy(x => x.Name.StartsWith("{") ? 0 : 1).FirstOrDefault();   // önce Revit'in kendi {3D} görünüşü

        /// <summary>lookAt: elemanın yüzüne karşıdan bakan göz noktası. En boş yönü ışınla seçer, duvarın içine girmez.</summary>
        private static void LookAt(Document doc, View3D rv, Element el, double dist, double sideDeg, double? eyeZ, out XYZ eye, out XYZ target)
        {
            var bb = SolidBox(el) ?? throw new ArgumentException("lookAt: elemanın geometrisi yok: " + el.Id);
            target = (bb.Min + bb.Max) / 2;
            var f = XYZ.Zero;
            if (el is FamilyInstance fi) f = new XYZ(fi.FacingOrientation.X, fi.FacingOrientation.Y, 0);
            else if (el is Wall w) f = new XYZ(w.Orientation.X, w.Orientation.Y, 0);
            bool facing = f.GetLength() > 1e-6; f = facing ? f.Normalize() : -XYZ.BasisY;
            double tz = target.Z;
            var lv = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().Where(l => l.Elevation <= tz - FromMm(100)).OrderByDescending(l => l.Elevation).FirstOrDefault();
            double z = eyeZ ?? (lv != null ? lv.Elevation + FromMm(1600) : tz);
            XYZ best = null; double bestScore = -1; double half = Math.Max(bb.Max.X - bb.Min.X, bb.Max.Y - bb.Min.Y) / 2;
            foreach (var a in new[] { sideDeg, -sideDeg, 0, 35, -35, 60, -60, 180 - sideDeg, 180 + sideDeg, 90, -90 })
            {
                double r = a * Math.PI / 180; var d = new XYZ(f.X * Math.Cos(r) - f.Y * Math.Sin(r), f.X * Math.Sin(r) + f.Y * Math.Cos(r), 0);
                var ideal = new XYZ(target.X + d.X * dist, target.Y + d.Y * dist, z); double len = ideal.DistanceTo(target); var dir = (ideal - target) / len;
                double free = len;
                if (rv != null)
                {
                    var hit = new ReferenceIntersector(rv) { TargetType = FindReferenceTarget.Element }.Find(target, dir)
                        .Where(q => q.GetReference().ElementId != el.Id && q.Proximity > Math.Min(half, FromMm(150)) && !SeeThrough(doc.GetElement(q.GetReference()))).OrderBy(q => q.Proximity).FirstOrDefault();
                    if (hit != null) free = Math.Min(len, hit.Proximity - FromMm(250));
                }
                double score = free / len - (Math.Abs(a) > 90 ? 0.6 : Math.Abs(a) / 400);
                if (free > FromMm(300) && score > bestScore) { bestScore = score; best = target + dir * free; }
                if (free >= len - 1e-6 && Math.Abs(a) <= Math.Abs(sideDeg)) break;
            }
            eye = best ?? target + f * FromMm(600);
        }

        private static bool SeeThrough(Element e)
        {
            if (e?.Category == null) return true;
            var b = e.Category.BuiltInCategory;
            return b == BuiltInCategory.OST_Rooms || b == BuiltInCategory.OST_SectionBox || b == BuiltInCategory.OST_Levels || b == BuiltInCategory.OST_Grids || b == BuiltInCategory.OST_LightingFixtures
                || b == BuiltInCategory.OST_StairsRailing || b == BuiltInCategory.OST_RailingTopRail || b == BuiltInCategory.OST_Lines
                || e.Name.IndexOf("Cam", StringComparison.Ordinal) >= 0 || e.Name.IndexOf("Glass", StringComparison.OrdinalIgnoreCase) >= 0 || e.Name.IndexOf("Glaz", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Göz noktasından hedefe ışın: arada kalan ve görüntüyü kapatan elemanları (döşeme, duvar) bulur.</summary>
        private static List<Element> Blockers(Document doc, View3D rv, XYZ eye, XYZ target, ICollection<long> keep)
        {
            double len = eye.DistanceTo(target); var dir = (target - eye) / len;
            return new ReferenceIntersector(rv) { TargetType = FindReferenceTarget.Element }.Find(eye, dir)
                .Where(q => q.Proximity < len - FromMm(300)).Select(q => doc.GetElement(q.GetReference()))
                .Where(e => e != null && !keep.Contains(e.Id.Value) && Kapatici(e) && !SeeThrough(e) && !Icinde(e, target)).GroupBy(e => e.Id.Value).Select(g => g.First()).ToList();
        }

        /// <summary>Yalnız yapı kabuğu gizlenir; merdiven, mobilya, tesisat gibi bakılan şeyler asla.</summary>
        private static bool Kapatici(Element e)
        {
            var b = e.Category?.BuiltInCategory;
            return b == BuiltInCategory.OST_Walls || b == BuiltInCategory.OST_Floors || b == BuiltInCategory.OST_Ceilings || b == BuiltInCategory.OST_Roofs || b == BuiltInCategory.OST_StructuralFraming
                || b == BuiltInCategory.OST_StructuralColumns || b == BuiltInCategory.OST_Columns || b == BuiltInCategory.OST_CurtainWallPanels || b == BuiltInCategory.OST_Toposolid;
        }

        /// <summary>Hedef nokta elemanın kutusunda (15 cm payla) mı: öyleyse bakılan şey odur, gizlenmez. Döşeme gibi çok geniş elemanlarda yalnız kalınlığa bakılır.</summary>
        private static bool Icinde(Element e, XYZ p)
        {
            var bb = e.get_BoundingBox(null); if (bb == null) return false; double k = FromMm(150);
            return p.X > bb.Min.X - k && p.X < bb.Max.X + k && p.Y > bb.Min.Y - k && p.Y < bb.Max.Y + k && p.Z > bb.Min.Z - k && p.Z < bb.Max.Z + k;
        }

        /// <summary>Göz noktası bir elemanın içinde ya da yüzüne yapışık mı (altı yönde 20 cm).</summary>
        private static string GozSikisik(Document doc, View3D rv, XYZ eye)
        {
            var ri = new ReferenceIntersector(rv) { TargetType = FindReferenceTarget.Element };
            foreach (var d in new[] { XYZ.BasisZ, -XYZ.BasisZ, XYZ.BasisX, -XYZ.BasisX, XYZ.BasisY, -XYZ.BasisY })
            {
                var h = ri.Find(eye, d).Where(q => q.Proximity < FromMm(200)).OrderBy(q => q.Proximity).Select(q => doc.GetElement(q.GetReference())).FirstOrDefault(e => e != null && Kapatici(e));
                if (h != null) return h.Category.Name + " " + h.Id.Value + " " + h.Name;
            }
            return null;
        }

        /// <summary>3D görünüş (izometrik ya da göz hizası perspektif). Kutu: room / elementIds / minMm-maxMm (+level ile kat yüksekliği).
        /// highlightIds turuncu, diğerleri soluk; hideCategories; outFile ile PNG; replace ile aynı adlı eski Claude görünüşünü siler.</summary>
        private static object Create3DView(UIApplication app, JsonElement args)
        {
            var uidoc = app.ActiveUIDocument ?? throw new InvalidOperationException("Revit'te açık bir proje yok.");
            var doc = uidoc.Document;
            bool has(string k) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(k, out var e) && e.ValueKind != JsonValueKind.Null;
            XYZ mn = null, mx = null; Level lvl = null; Autodesk.Revit.DB.Architecture.Room room = null;
            double m = FromMm(Num(args, "marginMm", has("room") ? 300 : 500));
            void grow(BoundingBoxXYZ bb) { if (bb == null) return;
                mn = mn == null ? bb.Min : new XYZ(Math.Min(mn.X, bb.Min.X), Math.Min(mn.Y, bb.Min.Y), Math.Min(mn.Z, bb.Min.Z));
                mx = mx == null ? bb.Max : new XYZ(Math.Max(mx.X, bb.Max.X), Math.Max(mx.Y, bb.Max.Y), Math.Max(mx.Z, bb.Max.Z)); }

            // Kat: kutunun z'si = kat kotu .. üst kat kotu
            string lvArg = Str(args, "level");
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();
            if (lvArg != null) lvl = levels.FirstOrDefault(l => Same(l.Name, lvArg) || l.Id.Value.ToString() == lvArg) ?? throw new ArgumentException("Kat bulunamadı: " + lvArg);

            // Oda: numara ("101"), ad ("Salon 101") ya da id; birden fazlası virgülle
            string roomArg = Str(args, "room");
            var rooms = new List<Autodesk.Revit.DB.Architecture.Room>();
            if (roomArg != null)
            {
                var all = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType()
                    .Cast<Autodesk.Revit.DB.Architecture.Room>().Where(r => r.Area > 0).ToList();
                foreach (var part in roomArg.Split(',').Select(s => s.Trim()).Where(s => s != ""))
                {
                    var hit = all.Where(r => (lvl == null || r.LevelId == lvl.Id) &&
                        (r.Number == part || Same(r.Name, part) || Same(r.Name.Replace(" " + r.Number, ""), part) || r.Id.Value.ToString() == part)).ToList();
                    if (hit.Count == 0) throw new ArgumentException("Oda bulunamadı: " + part);
                    if (hit.Count > 1) throw new ArgumentException("'" + part + "' birden fazla oda: " + string.Join(", ", hit.Select(r => r.Number + " " + doc.GetElement(r.LevelId)?.Name)) + ". Numara ya da level ver.");
                    rooms.Add(hit[0]);
                }
                foreach (var r in rooms) grow(r.get_BoundingBox(null));
                room = rooms[0]; lvl = lvl ?? doc.GetElement(room.LevelId) as Level;
            }
            var ids = LongList(args, "elementIds");
            foreach (var id in ids) grow(doc.GetElement(new ElementId(id))?.get_BoundingBox(null));
            if (ids.Count > 0 && mn == null && rooms.Count == 0) throw new ArgumentException("elementIds: eleman bulunamadı.");
            if (has("minMm"))
            {
                var a = Pt3(args, "minMm"); var b = Pt3(args, "maxMm");
                mn = new XYZ(FromMm(a[0]), FromMm(a[1]), FromMm(a[2])); mx = new XYZ(FromMm(b[0]), FromMm(b[1]), FromMm(b[2]));
            }
            if (mn != null && lvl != null && !has("minMm"))
            {   // kat yüksekliği: kattan üst kata (oda tavanı alçaksa bile üst döşemeyi gör)
                var up = levels.FirstOrDefault(l => l.Elevation > lvl.Elevation + 0.1);
                double z0 = lvl.Elevation, z1 = up != null ? up.Elevation : Math.Max(mx.Z, z0 + FromMm(4000));
                mn = new XYZ(mn.X, mn.Y, z0); mx = new XYZ(mx.X, mx.Y, Math.Max(z1, mx.Z));
            }
            if (mn != null && (ids.Count > 0 || rooms.Count > 0) && !has("minMm"))
            { mn -= new XYZ(m, m, FromMm(Num(args, "marginBelowMm", 300))); mx += new XYZ(m, m, FromMm(Num(args, "marginAboveMm", 300))); }

            // Vurgulanan elemanlar kutunun içinde kalsın
            var hl = LongList(args, "highlightIds"); if (hl.Count == 0 && Bool(args, "highlight", false)) hl = ids;
            if (mn != null && !has("minMm"))
                foreach (var id in hl)
                {
                    var bb = SolidBox(doc.GetElement(new ElementId(id))); if (bb == null) continue;
                    var pad = FromMm(50);
                    mn = new XYZ(Math.Min(mn.X, bb.Min.X - pad), Math.Min(mn.Y, bb.Min.Y - pad), Math.Min(mn.Z, bb.Min.Z - pad));
                    mx = new XYZ(Math.Max(mx.X, bb.Max.X + pad), Math.Max(mx.Y, bb.Max.Y + pad), Math.Max(mx.Z, bb.Max.Z + pad));
                }

            // Kamera
            bool look = has("lookAt");
            bool persp = Bool(args, "perspective", look || has("eyeMm") || Bool(args, "eye", false));
            XYZ eye = null, target = null; Element lookEl = null;
            if (look)
            {
                lookEl = doc.GetElement(new ElementId((long)Num(args, "lookAt", 0))) ?? throw new ArgumentException("lookAt: eleman bulunamadı.");
                double? ez = has("eyeHeightMm") && lvl != null ? lvl.Elevation + FromMm(Num(args, "eyeHeightMm", 1600)) : (double?)null;
                LookAt(doc, RayView(doc), lookEl, FromMm(Num(args, "distanceMm", 3500)), Num(args, "sideDeg", 15), ez, out eye, out target);
            }
            if (persp && !(look && !has("eyeMm") && !has("targetMm")))
            {
                double eyeH = FromMm(Num(args, "eyeHeightMm", 1600));
                double baseZ = lvl != null ? lvl.Elevation : (mn != null ? mn.Z : 0);
                if (has("eyeMm")) { var e = Pt3(args, "eyeMm"); eye = new XYZ(FromMm(e[0]), FromMm(e[1]), e.Length > 2 && e[2] != 0 ? FromMm(e[2]) : baseZ + eyeH); }
                if (has("targetMm")) { var tg = Pt3(args, "targetMm"); target = new XYZ(FromMm(tg[0]), FromMm(tg[1]), tg.Length > 2 && tg[2] != 0 ? FromMm(tg[2]) : baseZ + eyeH); }
                XYZ c = mn != null ? (mn + mx) / 2 : XYZ.Zero;
                if (target == null) target = new XYZ(c.X, c.Y, baseZ + eyeH);
                if (eye == null)
                {   // oda içinde, hedefin en uzak köşesine yakın (köşeden 400 içeride), göz hizasında
                    BoundingBoxXYZ rb = room?.get_BoundingBox(null);
                    XYZ a = rb != null ? rb.Min : mn, b = rb != null ? rb.Max : mx;
                    double ins = FromMm(400); XYZ best = null; double bd = -1;
                    foreach (var px in new[] { a.X + ins, b.X - ins }) foreach (var py in new[] { a.Y + ins, b.Y - ins })
                    { var p = new XYZ(px, py, baseZ + eyeH); if (room != null && !room.IsPointInRoom(new XYZ(px, py, baseZ + FromMm(500)))) continue;
                      double d = p.DistanceTo(target); if (d > bd) { bd = d; best = p; } }
                    eye = best ?? new XYZ(a.X + ins, a.Y + ins, baseZ + eyeH);
                }
            }

            // Yön verilmediyse vurgulanan elemanların yüzüne karşıdan bak (biraz yandan, 35° yukarıdan)
            double[] autoDir = null;
            if (!persp && !has("direction") && !has("from") && hl.Count > 0)
            {
                var f = XYZ.Zero;
                foreach (var id in hl) if (doc.GetElement(new ElementId(id)) is FamilyInstance fi) f += new XYZ(fi.FacingOrientation.X, fi.FacingOrientation.Y, 0);
                if (f.GetLength() > 1e-6) { f = f.Normalize(); var sd = new XYZ(-f.Y, f.X, 0); var d = -(f) + sd * 0.45; autoDir = new[] { d.X, d.Y, -0.7 }; }
            }
            var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                .FirstOrDefault(t => t.ViewFamily == ViewFamily.ThreeDimensional) ?? throw new InvalidOperationException("3D görünüş tipi yok.");
            string name = Prefix + (Str(args, "name") ?? (room != null ? room.Name : "3D"));
            var hideCats = StrList(args, "hideCategories");
            var notes = new List<string>(); int faded = 0; var gizlenen = new List<string>();
            var oldViews = new List<ElementId>();
            View3D v;
            bool gecici = Bool(args, "deleteAfter", false) && Str(args, "outFile") != null && !Bool(args, "open", false);
            using var grup = gecici ? new TransactionGroup(doc, "Claude: geçici 3D") : null; grup?.Start();
            using (var t = new Transaction(doc, "Claude: 3D " + name))
            {
                t.Start();
                oldViews = gecici || !Bool(args, "replace", true) ? new List<ElementId>() : new FilteredElementCollector(doc).OfClass(typeof(View3D)).Cast<View3D>()
                    .Where(x => !x.IsTemplate && x.Name.StartsWith(Prefix) && x.Name == name).Select(x => x.Id).ToList();
                foreach (var o in oldViews.ToList()) if (uidoc.ActiveView?.Id != o) { try { doc.Delete(o); } catch { } oldViews.Remove(o); }
                v = persp ? View3D.CreatePerspective(doc, vft.Id) : View3D.CreateIsometric(doc, vft.Id);
                v.Name = UniqueViewName(doc, name);
                v.DetailLevel = ParseDetail(Str(args, "detailLevel"));
                if (v.ViewTemplateId != ElementId.InvalidElementId) v.ViewTemplateId = ElementId.InvalidElementId;
                if (mn != null) { v.SetSectionBox(new BoundingBoxXYZ { Min = mn, Max = mx }); v.IsSectionBoxActive = true; }
                if (persp)
                {
                    var fwd = (target - eye).Normalize();
                    var side = fwd.CrossProduct(XYZ.BasisZ); if (side.GetLength() < 1e-6) side = XYZ.BasisX;
                    var up = side.Normalize().CrossProduct(fwd).Normalize();
                    v.SetOrientation(new ViewOrientation3D(eye, up, fwd));
                    try { v.get_Parameter(BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING)?.Set(0); } catch { }
                }
                else if (has("direction") || has("from") || autoDir != null)
                {
                    double[] d = has("from") ? FromDir(Str(args, "from")) : has("direction") ? Pt3(args, "direction") : autoDir; var fwd = new XYZ(d[0], d[1], d[2]).Normalize();
                    var side = fwd.CrossProduct(XYZ.BasisZ); if (side.GetLength() < 1e-6) side = XYZ.BasisX;
                    var up = side.Normalize().CrossProduct(fwd).Normalize();
                    var center = mn != null ? (mn + mx) / 2 : XYZ.Zero;
                    v.SetOrientation(new ViewOrientation3D(center - fwd * 100, up, fwd));
                }
                if (!persp && mn != null)
                {   // kırpma çerçevesini kesit kutusuna oturt: resim ve ekran kutuya sığar
                    doc.Regenerate();
                    var cb = v.CropBox; var inv = cb.Transform.Inverse;
                    double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue, z0 = double.MaxValue, z1 = double.MinValue;
                    foreach (var cx in new[] { mn.X, mx.X }) foreach (var cy in new[] { mn.Y, mx.Y }) foreach (var cz in new[] { mn.Z, mx.Z })
                    { var q = inv.OfPoint(new XYZ(cx, cy, cz)); x0 = Math.Min(x0, q.X); y0 = Math.Min(y0, q.Y); x1 = Math.Max(x1, q.X); y1 = Math.Max(y1, q.Y); z0 = Math.Min(z0, q.Z); z1 = Math.Max(z1, q.Z); }
                    double pd = FromMm(200);
                    cb.Min = new XYZ(x0 - pd, y0 - pd, cb.Min.Z); cb.Max = new XYZ(x1 + pd, y1 + pd, cb.Max.Z);
                    try { v.CropBox = cb; v.CropBoxActive = true; v.CropBoxVisible = false; } catch (Exception ex) { notes.Add("kırpma: " + ex.Message); }
                }
                if (persp && eye != null && Bool(args, "clearView", true))
                {   // göz ile hedef arasında duvar/döşeme varsa yalnız bu görünüşte gizle
                    var rv = RayView(doc);
                    if (rv != null)
                    {
                        var keep = new HashSet<long>(hl); if (lookEl != null) { keep.Add(lookEl.Id.Value); if (lookEl is FamilyInstance lf && lf.Host != null) keep.Add(lf.Host.Id.Value); }
                        var bl = Blockers(doc, rv, eye, target, keep).Where(e => e.CanBeHidden(v)).ToList();
                        var sik = GozSikisik(doc, rv, eye); if (sik != null) notes.Add("UYARI: göz noktası bir elemanın içinde/yapışığında: " + sik + " → eyeMm'i kaydır");
                        if (bl.Count > 0) { v.HideElements(bl.Select(e => e.Id).ToList()); gizlenen = bl.Select(e => e.Category.Name + " " + e.Id.Value + " " + e.Name).ToList(); }
                    }
                    else notes.Add("önü kapalı mı denetlenemedi (kesit kutusuz 3D görünüş yok)");
                }
                string vs = Str(args, "displayStyle") ?? "ShadingWithEdges";
                if (Enum.TryParse<DisplayStyle>(vs, true, out var ds)) v.DisplayStyle = ds;
                foreach (var cn in hideCats)
                {
                    try { var cat = ResolveCategory(doc, cn); if (v.CanCategoryBeHidden(cat.Id)) v.SetCategoryHidden(cat.Id, true); }
                    catch (Exception ex) { notes.Add("gizlenemedi " + cn + ": " + ex.Message); }
                }
                if (Bool(args, "hideAnnotations", true))
                    foreach (var bic in new[] { BuiltInCategory.OST_Levels, BuiltInCategory.OST_Grids, BuiltInCategory.OST_SectionBox, BuiltInCategory.OST_LightingFixtureSource })
                        try { var c = Category.GetCategory(doc, bic); if (c != null && v.CanCategoryBeHidden(c.Id)) v.SetCategoryHidden(c.Id, true); } catch { }
                if (Bool(args, "ghostWalls", room != null))
                {   // duvarlar cam gibi: içerisi görünür, duvar yeri belli
                    var gw = new OverrideGraphicSettings().SetSurfaceTransparency((int)Num(args, "wallTransparency", 75));
                    foreach (var bic in new[] { BuiltInCategory.OST_Walls, BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns, BuiltInCategory.OST_CurtainWallPanels })
                        try { var c = Category.GetCategory(doc, bic); if (c != null) v.SetCategoryOverrides(c.Id, gw); } catch { }
                }
                if (hl.Count > 0)
                {
                    var solid = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
                        .FirstOrDefault(f => f.GetFillPattern().IsSolidFill);
                    var orange = new Color(255, 110, 0);
                    var hot = new OverrideGraphicSettings().SetProjectionLineColor(orange).SetSurfaceForegroundPatternColor(orange)
                        .SetCutForegroundPatternColor(orange).SetProjectionLineWeight(6);
                    if (solid != null) hot.SetSurfaceForegroundPatternId(solid.Id).SetCutForegroundPatternId(solid.Id);
                    var hs = new HashSet<long>(hl);
                    foreach (var id in hl) { var e = doc.GetElement(new ElementId(id)); if (e != null) v.SetElementOverrides(e.Id, hot); }
                    if (Bool(args, "fadeOthers", true))
                    {
                        doc.Regenerate();
                        var dim = new OverrideGraphicSettings().SetHalftone(true).SetSurfaceTransparency((int)Num(args, "fadeTransparency", 0));
                        var coll = new FilteredElementCollector(doc, v.Id).WhereElementIsNotElementType();
                        if (mn != null) coll = coll.WherePasses(new BoundingBoxIntersectsFilter(new Outline(mn, mx)));
                        foreach (var e in coll) { if (hs.Contains(e.Id.Value) || e.Category == null || e.Category.CategoryType != CategoryType.Model) continue;
                            if (Bool(args, "ghostWalls", room != null) && (e.Category.BuiltInCategory == BuiltInCategory.OST_Walls || e.Category.BuiltInCategory == BuiltInCategory.OST_StructuralColumns)) continue;
                            try { v.SetElementOverrides(e.Id, dim); faded++; } catch { } }
                    }
                }
                t.Commit();
            }
            string img = null;
            string outFile = Str(args, "outFile");
            if (outFile != null)
            {
                if (!Path.IsPathRooted(outFile)) throw new ArgumentException("outFile mutlak yol olmalı.");
                Directory.CreateDirectory(Path.GetDirectoryName(outFile));
                string baseName = Path.Combine(Path.GetDirectoryName(outFile), Path.GetFileNameWithoutExtension(outFile) + "_tmp");
                var opt = new ImageExportOptions
                {
                    FilePath = baseName, FitDirection = FitDirectionType.Horizontal, PixelSize = (int)Num(args, "widthPx", 1600),
                    HLRandWFViewsFileType = ImageFileType.PNG, ShadowViewsFileType = ImageFileType.PNG,
                    ImageResolution = ImageResolution.DPI_150, ZoomType = ZoomFitType.FitToPage, ExportRange = ExportRange.SetOfViews
                };
                opt.SetViewsAndSheets(new List<ElementId> { v.Id });
                var before = DateTime.Now.AddSeconds(-2);
                doc.ExportImage(opt);
                var made = Directory.GetFiles(Path.GetDirectoryName(outFile), Path.GetFileNameWithoutExtension(outFile) + "_tmp*.png")
                    .Where(f => File.GetLastWriteTime(f) >= before).OrderByDescending(File.GetLastWriteTime).FirstOrDefault();
                if (made != null) { if (File.Exists(outFile)) File.Delete(outFile); File.Move(made, outFile); img = outFile; }
                else notes.Add("resim dosyası bulunamadı");
            }
            string status = "oluşturuldu";
            if (Bool(args, "open", !Bool(args, "deleteAfter", false)))
            {
                status = Activate(uidoc, v);
                var uv = uidoc.GetOpenUIViews().FirstOrDefault(u => u.ViewId == v.Id);
                if (!persp) uv?.ZoomToFit();
                if (hl.Count > 0 && Bool(args, "select", true)) try { uidoc.Selection.SetElementIds(hl.Select(i => new ElementId(i)).ToList()); } catch { }
            }
            if (oldViews.Count > 0 && uidoc.ActiveView?.Id == v.Id)
                using (var t = new Transaction(doc, "Claude: eski 3D sil")) { t.Start(); foreach (var o in oldViews) { try { doc.Delete(o); } catch { } } try { v.Name = name; } catch { } t.Commit(); }
            string vName = v.Name; long vId = v.Id.Value;
            if (gecici) { grup.RollBack(); status = img != null ? "resim alındı, model değişmedi" : "resim alınamadı"; }
            else if (Bool(args, "deleteAfter", false) && img != null)
            {
                if (uidoc.ActiveView?.Id == v.Id) notes.Add("görünüş açık olduğu için silinmedi");
                else
                {
                    foreach (var u in uidoc.GetOpenUIViews()) if (u.ViewId == v.Id) try { u.Close(); } catch { }
                    using (var t = new Transaction(doc, "Claude: 3D sil")) { t.Start(); doc.Delete(v.Id); t.Commit(); status = "resim alındı, görünüş silindi"; }
                }
            }
            return new
            {
                view = vName, id = vId, status, perspective = persp, hidden = gizlenen,
                rooms = rooms.Select(r => r.Number + " " + r.Name).ToList(),
                boxMm = mn == null ? null : new[] { ToMm(mn.X), ToMm(mn.Y), ToMm(mn.Z), ToMm(mx.X), ToMm(mx.Y), ToMm(mx.Z) },
                eyeMm = eye == null ? null : new[] { ToMm(eye.X), ToMm(eye.Y), ToMm(eye.Z) },
                highlighted = hl.Count, faded, image = img, notes
            };
        }

        /// <summary>Görünüş ayarları: detailLevel, scale, displayStyle, discipline. Paftadaki/kullanıcının görünüşü için force:true gerekir.</summary>
        private static object SetViewProps(UIApplication app, JsonElement args)
        {
            var uidoc = app.ActiveUIDocument ?? throw new InvalidOperationException("Revit'te açık bir proje yok.");
            var doc = uidoc.Document;
            var v = Str(args, "view") != null ? FindView(doc, Str(args, "view")) : doc.ActiveView;
            bool own = v.Name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);
            if (!own && !Bool(args, "force", false))
                throw new ArgumentException("'" + v.Name + "' kullanıcının görünüşü. Değiştirmek için kullanıcıya sor ve force:true ver; ya da create_plan/create_section/create_3d_view ile kendi görünüşünü oluştur.");
            var changed = new List<string>();
            using (var t = new Transaction(doc, "Claude: görünüş ayarı " + v.Name))
            {
                t.Start();
                if (Str(args, "detailLevel") != null) { v.DetailLevel = ParseDetail(Str(args, "detailLevel")); changed.Add("detailLevel"); }
                if (Num(args, "scale", 0) > 0) { v.Scale = (int)Num(args, "scale", 100); changed.Add("scale"); }
                if (Str(args, "displayStyle") != null && Enum.TryParse<DisplayStyle>(Str(args, "displayStyle"), true, out var ds)) { v.DisplayStyle = ds; changed.Add("displayStyle"); }
                if (Str(args, "discipline") != null && Enum.TryParse<ViewDiscipline>(Str(args, "discipline"), true, out var dc)) { v.Discipline = dc; changed.Add("discipline"); }
                t.Commit();
            }
            return new { view = v.Name, changed };
        }

        /// <summary>
        /// Geçici gizle/yalıt (kaydedilmez, Revit'teki HH/HI gibi). mode: hide | isolate | reset.
        /// ids, categories ve/veya links:true (tüm linkler, CAD dahil).
        /// </summary>
        private static object TempView(UIApplication app, JsonElement args)
        {
            var uidoc = app.ActiveUIDocument ?? throw new InvalidOperationException("Revit'te açık bir proje yok.");
            var doc = uidoc.Document;
            var v = Str(args, "view") != null ? FindView(doc, Str(args, "view")) : doc.ActiveView;
            string mode = (Str(args, "mode") ?? "hide").ToLowerInvariant();
            if (mode != "hide" && mode != "isolate" && mode != "reset") throw new ArgumentException("mode: hide | isolate | reset ('" + mode + "' tanınmadı).");
            var ids = LongList(args, "ids").Select(i => new ElementId(i)).ToList();
            if (Bool(args, "links", false))
            {
                ids.AddRange(new FilteredElementCollector(doc, v.Id).OfClass(typeof(RevitLinkInstance)).Select(e => e.Id));
                ids.AddRange(new FilteredElementCollector(doc, v.Id).OfClass(typeof(ImportInstance)).Select(e => e.Id));
            }
            var cats = StrList(args, "categories").Select(c => ResolveCategory(doc, c).Id).ToList();
            using (var t = new Transaction(doc, "Claude: geçici görünüm"))
            {
                t.Start();
                if (mode == "reset") v.DisableTemporaryViewMode(TemporaryViewMode.TemporaryHideIsolate);
                else if (mode == "isolate")
                {
                    if (ids.Count > 0) v.IsolateElementsTemporary(ids);
                    if (cats.Count > 0) v.IsolateCategoriesTemporary(cats);
                }
                else
                {
                    if (ids.Count > 0) v.HideElementsTemporary(ids);
                    if (cats.Count > 0) v.HideCategoriesTemporary(cats);
                }
                t.Commit();
            }
            return new { view = v.Name, mode, elements = ids.Count, categories = cats.Count, note = "Geçici: kaydedilmez. Kaldırmak için mode:'reset' (Revit'te HR)." };
        }

        /// <summary>Adı "Claude - " ile başlayan görünüşleri siler (aktifse önce başka görünüşe geçer).</summary>
        private static object DeleteClaudeViews(UIApplication app, JsonElement args)
        {
            var uidoc = app.ActiveUIDocument ?? throw new InvalidOperationException("Revit'te açık bir proje yok.");
            var doc = uidoc.Document;
            string only = Str(args, "name"); var vids = new HashSet<long>(LongList(args, "ids"));
            if (only == null && vids.Count == 0 && !Bool(args, "all", false))
                throw new ArgumentException("'name' ya da 'ids' ver; bütün \"Claude - \" görünüşlerini silmek için all:true. Mevcutlar: " + string.Join(", ",
                    new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate && v.Name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)).Select(v => v.Id.Value + " " + v.Name).Take(40)));
            var views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                .Where(v => !v.IsTemplate && v.Name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && (only == null && vids.Count == 0 || only != null && Same(v.Name, only) || vids.Contains(v.Id.Value)))
                .ToList();
            if (views.Any(v => v.Id == doc.ActiveView.Id))
            {
                var other = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<View>()
                    .FirstOrDefault(v => !v.IsTemplate && !v.Name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase));
                if (other == null) throw new InvalidOperationException("Aktif görünüş silinecek; geçilecek başka görünüş yok.");
                uidoc.RequestViewChange(other);
                return new { deleted = 0, note = "Aktif görünüş Claude görünüşüydü; '" + other.Name + "' açılıyor. Komutu tekrar çalıştır." };
            }
            var names = views.Select(v => v.Name).ToList();
            using (var t = new Transaction(doc, "Claude: görünüşleri sil"))
            {
                t.Start();
                if (views.Count > 0) doc.Delete(views.Select(v => v.Id).ToList());
                t.Commit();
            }
            return new { deleted = names.Count, names };
        }

        /// <summary>Görünüşleri listeler: ad, tür, Claude'un mu, paftada mı, detay.</summary>
        private static object ListViews(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            string type = Str(args, "type");
            var list = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                .Where(v => !v.IsTemplate && v.ViewType != ViewType.ProjectBrowser && v.ViewType != ViewType.SystemBrowser && v.ViewType != ViewType.Internal && v.ViewType != ViewType.Undefined)
                .Where(v => type == null || v.ViewType.ToString().IndexOf(type, StringComparison.OrdinalIgnoreCase) >= 0)
                .Select(v => new
                {
                    id = v.Id.Value, name = v.Name, type = v.ViewType.ToString(),
                    claude = v.Name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase),
                    onSheet = v.get_Parameter(BuiltInParameter.VIEWPORT_SHEET_NUMBER)?.AsString(),
                    detail = v.ViewType == ViewType.Schedule || v.ViewType == ViewType.DrawingSheet ? null : v.DetailLevel.ToString(),
                    active = v.Id == doc.ActiveView.Id
                })
                .OrderBy(v => v.type).ThenBy(v => v.name).ToList();
            return new { count = list.Count, views = list };
        }

        private static ViewDetailLevel ParseDetail(string s) =>
            s != null && Enum.TryParse<ViewDetailLevel>(s, true, out var d) ? d : ViewDetailLevel.Fine;

        private static double[] Pt3(JsonElement a, string key)
        {
            if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(key, out var e) || e.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("'" + key + "' gerekli: [x, y, z]");
            var v = e.EnumerateArray().Select(x => x.GetDouble()).ToArray();
            if (v.Length < 3) throw new ArgumentException("'" + key + "': [x, y, z]");
            return v;
        }

        private static double[] Pt2(JsonElement a, string key)
        {
            if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(key, out var e) || e.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("'" + key + "' gerekli: [x, y] mm");
            var v = e.EnumerateArray().Select(x => x.GetDouble()).ToArray();
            if (v.Length < 2) throw new ArgumentException("'" + key + "': [x, y] mm");
            return v;
        }
    }
}
