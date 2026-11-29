using System;
using System.Collections.Generic;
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

        /// <summary>Kesit kutulu izometrik 3D görünüş. Kutu: elementIds (+marginMm) veya minMm/maxMm. direction = bakış yönü [dx,dy,dz].</summary>
        private static object Create3DView(UIApplication app, JsonElement args)
        {
            var uidoc = app.ActiveUIDocument ?? throw new InvalidOperationException("Revit'te açık bir proje yok.");
            var doc = uidoc.Document;
            string name = Prefix + (Str(args, "name") ?? "3D");
            XYZ mn = null, mx = null;
            var ids = LongList(args, "elementIds");
            double m = FromMm(Num(args, "marginMm", 500));
            if (ids.Count > 0)
            {
                foreach (var id in ids)
                {
                    var bb = doc.GetElement(new ElementId(id))?.get_BoundingBox(null); if (bb == null) continue;
                    mn = mn == null ? bb.Min : new XYZ(Math.Min(mn.X, bb.Min.X), Math.Min(mn.Y, bb.Min.Y), Math.Min(mn.Z, bb.Min.Z));
                    mx = mx == null ? bb.Max : new XYZ(Math.Max(mx.X, bb.Max.X), Math.Max(mx.Y, bb.Max.Y), Math.Max(mx.Z, bb.Max.Z));
                }
                if (mn == null) throw new ArgumentException("elementIds: eleman bulunamadı.");
                mn -= new XYZ(m, m, m); mx += new XYZ(m, m, m);
            }
            else if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("minMm", out _))
            {
                var a = Pt3(args, "minMm"); var b = Pt3(args, "maxMm");
                mn = new XYZ(FromMm(a[0]), FromMm(a[1]), FromMm(a[2])); mx = new XYZ(FromMm(b[0]), FromMm(b[1]), FromMm(b[2]));
            }
            var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                .FirstOrDefault(t => t.ViewFamily == ViewFamily.ThreeDimensional) ?? throw new InvalidOperationException("3D görünüş tipi yok.");
            View3D v;
            using (var t = new Transaction(doc, "Claude: 3D " + name))
            {
                t.Start();
                v = View3D.CreateIsometric(doc, vft.Id);
                v.Name = UniqueViewName(doc, name);
                v.DetailLevel = ParseDetail(Str(args, "detailLevel"));
                if (mn != null) { v.SetSectionBox(new BoundingBoxXYZ { Min = mn, Max = mx }); v.IsSectionBoxActive = true; }
                if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("direction", out _))
                {
                    var d = Pt3(args, "direction"); var fwd = new XYZ(d[0], d[1], d[2]).Normalize();
                    var side = fwd.CrossProduct(XYZ.BasisZ); if (side.GetLength() < 1e-6) side = XYZ.BasisX;
                    var up = side.Normalize().CrossProduct(fwd).Normalize();
                    var center = mn != null ? (mn + mx) / 2 : XYZ.Zero;
                    v.SetOrientation(new ViewOrientation3D(center - fwd * 100, up, fwd));
                }
                string vs = Str(args, "displayStyle");
                if (vs != null && Enum.TryParse<DisplayStyle>(vs, true, out var ds)) v.DisplayStyle = ds;
                t.Commit();
            }
            string status = "oluşturuldu";
            if (Bool(args, "open", true))
            {
                status = Activate(uidoc, v);
                uidoc.GetOpenUIViews().FirstOrDefault(u => u.ViewId == v.Id)?.ZoomToFit();
            }
            return new { view = v.Name, id = v.Id.Value, status };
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
            string only = Str(args, "name");
            var views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                .Where(v => !v.IsTemplate && v.Name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && (only == null || Same(v.Name, only)))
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
