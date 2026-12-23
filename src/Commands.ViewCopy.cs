using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    internal static partial class Commands
    {
        /// copy_3d_views: kullanıcının 3D görünüşlerinin KOPYASINI çıkarır (asıllara dokunmaz).
        /// Kopyada: section box x/y = minMm/maxMm (arsa), z kaynağın kutusundan (yoksa zMinMm..zMaxMm), displayStyle (Realistic = kenarsız),
        /// shadows:true → geçici şablonla yalnız Graphic Display Options aktarılır (gölge). Ad = kaynak + suffix. dryRun varsayılan true.
        private static object Copy3DViews(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            bool dryRun = Bool(args, "dryRun", true), shadows = Bool(args, "shadows", true);
            string suffix = Str(args, "suffix") ?? " (arsa)";
            string style = Str(args, "displayStyle") ?? "Realistic";
            double[] mn = args.GetProperty("minMm").EnumerateArray().Select(v => v.GetDouble()).ToArray();
            double[] mx = args.GetProperty("maxMm").EnumerateArray().Select(v => v.GetDouble()).ToArray();
            double zLo = Num(args, "zMinMm", -8000), zHi = Num(args, "zMaxMm", 12000);
            long shadowFrom = (long)Num(args, "shadowFromView", 0);
            var ids = args.GetProperty("views").EnumerateArray().Select(v => new ElementId(v.GetInt64())).ToList();
            var src = ids.Select(i => doc.GetElement(i) as View3D).Where(v => v != null && !v.IsTemplate).ToList();
            var names = new HashSet<string>(new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Select(v => v.Name));

            (double z0, double z1, bool had) ZRange(View3D v)
            {
                if (!v.IsSectionBoxActive) return (FromMm(zLo), FromMm(zHi), false);
                var b = v.GetSectionBox(); var t = b.Transform;
                var zs = new[] { b.Min, b.Max }.SelectMany(a => new[] { b.Min, b.Max }.Select(c => t.OfPoint(new XYZ(a.X, c.Y, a.Z))))
                    .Concat(new[] { t.OfPoint(b.Min), t.OfPoint(b.Max) }).Select(p => p.Z).ToList();
                return (zs.Min(), zs.Max(), true);
            }
            var plan = src.Select(v => { var z = ZRange(v); return new { id = v.Id.Value, name = v.Name, copy = v.Name + suffix, exists = names.Contains(v.Name + suffix),
                                         hadBox = z.had, zMm = new[] { ToMm(z.z0), ToMm(z.z1) } }; }).ToList();
            if (dryRun) return new { dryRun = true, views = plan, note = "Uygulamak için dryRun:false. Var olan kopyalar atlanır." };

            if (!Enum.TryParse(style, true, out DisplayStyle ds)) ds = DisplayStyle.Realistic;
            var made = new List<object>(); var errors = new List<string>(); string shadowNote = null;
            using (var t = new Transaction(doc, "Claude: 3D görünüş kopyaları (arsa)"))
            {
                t.Start();
                var copies = new List<View3D>();
                foreach (var v in src)
                {
                    try
                    {
                        if (names.Contains(v.Name + suffix)) continue;
                        var z = ZRange(v);
                        var nv = doc.GetElement(v.Duplicate(ViewDuplicateOption.Duplicate)) as View3D;
                        nv.Name = v.Name + suffix;
                        var bb = new BoundingBoxXYZ { Min = new XYZ(FromMm(mn[0]), FromMm(mn[1]), z.z0), Max = new XYZ(FromMm(mx[0]), FromMm(mx[1]), z.z1) };
                        nv.IsSectionBoxActive = true; nv.SetSectionBox(bb);
                        nv.DisplayStyle = ds;
                        copies.Add(nv);
                        made.Add(new { id = nv.Id.Value, name = nv.Name, zMm = new[] { ToMm(z.z0), ToMm(z.z1) } });
                    }
                    catch (Exception ex) { errors.Add(v.Name + ": " + ex.Message); }
                }
                if (shadows && copies.Count > 0)
                {
                    try
                    {
                        // gölge: kaynak görünüşten (kullanıcı gölgeyi açtıysa) ya da ilk kopyadan geçici şablon; yalnız grafik seçenekleri kontrol edilir
                        var from = shadowFrom > 0 ? doc.GetElement(new ElementId(shadowFrom)) as View : copies[0];
                        var tpl = from.CreateViewTemplate();
                        var p = tpl.get_Parameter(BuiltInParameter.GRAPHIC_DISPLAY_OPTIONS_SHADOWS);
                        bool set = false;
                        if (p != null && !p.IsReadOnly) { try { set = p.Set(1); } catch { } }
                        var keep = new HashSet<long> { (long)BuiltInParameter.GRAPHIC_DISPLAY_OPTIONS, (long)BuiltInParameter.GRAPHIC_DISPLAY_OPTIONS_SHADOWS };
                        var non = tpl.GetTemplateParameterIds().Where(i => !keep.Contains(i.Value)).ToList();
                        tpl.SetNonControlledTemplateParameterIds(non);
                        foreach (var c in copies) { c.ApplyViewTemplateParameters(tpl); c.DisplayStyle = ds; }
                        doc.Delete(tpl.Id);
                        shadowNote = set ? "gölge parametresi şablonda açıldı ve kopyalara aktarıldı" :
                            (shadowFrom > 0 ? "gölge ayarı " + from.Name + " görünüşünden aktarıldı" :
                             "gölge parametresi API'den açılamadı (" + (p == null ? "yok" : "salt okunur") + "): bir kopyada gölgeyi elle aç, sonra shadowFromView ile yeniden çalıştır");
                    }
                    catch (Exception ex) { shadowNote = "gölge aktarılamadı: " + ex.Message; }
                }
                t.Commit();
            }
            return new { created = made.Count, views = made, errors, shadows = shadowNote, undo = "Ctrl+Z" };
        }

        /// apply_view_graphics: from görünüşünün Graphic Display Options'ını (gölge, ışık, arka plan) hedef görünüşlere aktarır.
        private static object ApplyViewGraphics(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var from = doc.GetElement(new ElementId((long)Num(args, "from", 0))) as View ?? throw new ArgumentException("from görünüşü yok");
            var targets = args.GetProperty("views").EnumerateArray().Select(v => doc.GetElement(new ElementId(v.GetInt64())) as View).Where(v => v != null).ToList();
            foreach (var v in targets) GuardView(v, args);
            using (var t = new Transaction(doc, "Claude: görünüş grafik ayarı aktar"))
            {
                t.Start();
                var tpl = from.CreateViewTemplate();
                var keep = new HashSet<long> { (long)BuiltInParameter.GRAPHIC_DISPLAY_OPTIONS };
                tpl.SetNonControlledTemplateParameterIds(tpl.GetTemplateParameterIds().Where(i => !keep.Contains(i.Value)).ToList());
                foreach (var v in targets) { var st = v.DisplayStyle; v.ApplyViewTemplateParameters(tpl); v.DisplayStyle = st; }
                doc.Delete(tpl.Id);
                t.Commit();
            }
            return new { applied = targets.Count, from = from.Name };
        }

        /// set_section_box: 3D görünüşün kesit kutusunu ayarlar. minMm/maxMm [x,y,z] (null öğe = mevcut değer kalsın), dünya koordinatı.
        private static object SetSectionBox(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var v = doc.GetElement(new ElementId((long)Num(args, "view", 0))) as View3D ?? throw new ArgumentException("3D görünüş yok");
            GuardView(v, args);
            XYZ mn0, mx0;
            if (v.IsSectionBoxActive)
            {
                var b = v.GetSectionBox(); var t = b.Transform;
                var pts = new[] { b.Min.X, b.Max.X }.SelectMany(x => new[] { b.Min.Y, b.Max.Y }.SelectMany(y => new[] { b.Min.Z, b.Max.Z }.Select(z => t.OfPoint(new XYZ(x, y, z))))).ToList();
                mn0 = new XYZ(pts.Min(p => p.X), pts.Min(p => p.Y), pts.Min(p => p.Z)); mx0 = new XYZ(pts.Max(p => p.X), pts.Max(p => p.Y), pts.Max(p => p.Z));
            }
            else { mn0 = new XYZ(FromMm(-50000), FromMm(-50000), FromMm(-10000)); mx0 = new XYZ(FromMm(120000), FromMm(60000), FromMm(15000)); }
            double[] Get(string k, XYZ d)
            {
                var r = new[] { d.X, d.Y, d.Z };
                if (args.TryGetProperty(k, out var a) && a.ValueKind == JsonValueKind.Array)
                { int i = 0; foreach (var e in a.EnumerateArray()) { if (i < 3 && e.ValueKind == JsonValueKind.Number) r[i] = FromMm(e.GetDouble()); i++; } }
                return r;
            }
            var mn = Get("minMm", mn0); var mx = Get("maxMm", mx0);
            using (var t = new Transaction(doc, "Claude: kesit kutusu"))
            {
                t.Start();
                v.IsSectionBoxActive = true;
                v.SetSectionBox(new BoundingBoxXYZ { Min = new XYZ(mn[0], mn[1], mn[2]), Max = new XYZ(mx[0], mx[1], mx[2]) });
                t.Commit();
            }
            return new { view = v.Name, minMm = mn.Select(ToMm), maxMm = mx.Select(ToMm) };
        }
    }
}
