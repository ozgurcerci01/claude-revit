using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Visual;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    /// <summary>Vaziyet: uydu/ortofoto resmini plan görünüşüne ölçekli yerleştirme ve noktalardan çevre arazisi (Toposolid).</summary>
    internal static partial class Commands
    {
        /// <summary>
        /// Resmi (jpg/png) bir plan görünüşüne yerleştirir: merkez (mm), genişlik (mm), arka planda. Resim model eksenlerine göre
        /// önceden döndürülmüş olmalı (Revit resmi döndürmez). Tek Transaction.
        /// args: path, viewId, centerMm [x,y], widthMm, name (opsiyonel, ImageType adı)
        /// </summary>
        private static object PlaceImage(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var path = Str(args, "path") ?? throw new ArgumentException("'path' gerekli.");
            if (!File.Exists(path)) throw new FileNotFoundException("Resim yok: " + path);
            var view = doc.GetElement(new ElementId((long)Num(args, "viewId", 0))) as View
                       ?? throw new ArgumentException("'viewId' bir görünüş olmalı.");
            var c = args.TryGetProperty("centerMm", out var ce) ? ce.EnumerateArray().Select(x => x.GetDouble()).ToArray() : new[] { 0.0, 0.0 };
            double w = Num(args, "widthMm", 0);
            using (var t = new Transaction(doc, "Claude: resim yerleştir"))
            {
                t.Start();
                var it = ImageType.Create(doc, new ImageTypeOptions(path, false, ImageTypeSource.Import));
                var name = Str(args, "name");
                if (name != null) try { it.Name = name; } catch { }
                var center = new XYZ(FromMm(c[0]), FromMm(c[1]), 0);
                var ii = ImageInstance.Create(doc, view, it.Id, new ImagePlacementOptions(center, BoxPlacement.Center));
                if (w > 0) { ii.LockProportions = true; ii.Width = FromMm(w); }
                ii.SetLocation(center, BoxPlacement.Center);
                ii.DrawLayer = DrawLayer.Background;
                t.Commit();
                return new { ok = true, imageId = ii.Id.Value, typeId = it.Id.Value, view = view.Name, widthMm = ToMm(ii.Width), heightMm = ToMm(ii.Height) };
            }
        }

        /// <summary>
        /// Noktalardan Toposolid: dış sınır + boşluklar (ör. parsel) + yüzey noktaları (mm, mutlak z). Veri JSON dosyasında:
        /// {"outer":[[x,y],...], "holes":[[[x,y],...]], "points":[[x,y,z],...]}. args: file, typeName?, levelId?, comments?
        /// </summary>
        /// <summary>
        /// Toposolid alt bölgesi (subdivision): ana arazinin bir parçasına ayrı malzeme (ör. yakın çevre için net uydu resmi).
        /// args: hostId, loop [[x,y],...] (mm), material?, heightMm? (varsayılan 1), comments?
        /// </summary>
        private static object CreateTopoSubdivision(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            long hid = (long)Num(args, "hostId", 0);
            var host = doc.GetElement(new ElementId(hid)) as Toposolid ?? throw new ArgumentException("Toposolid yok: " + hid);
            var p = args.GetProperty("loop").EnumerateArray().Select(q => q.EnumerateArray().Select(v => v.GetDouble()).ToArray())
                        .Select(q => new XYZ(FromMm(q[0]), FromMm(q[1]), 0)).ToList();
            var cl = new CurveLoop();
            for (int i = 0; i < p.Count; i++) cl.Append(Line.CreateBound(p[i], p[(i + 1) % p.Count]));
            string matName = Str(args, "material");
            var catcher = new FailureCatcher();
            using (var t = new Transaction(doc, "Claude: arazi alt bölgesi"))
            {
                var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                t.Start();
                var sub = host.CreateSubDivision(doc, new List<CurveLoop> { cl });
                if (matName != null)
                {
                    var mats = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().ToList();
                    var m = mats.FirstOrDefault(x => x.Name == matName);
                    if (m == null)
                    {   // yoksa copyFrom malzemesinden çoğalt (sonra set_material_image ile kendi resmi bağlanır)
                        var src = mats.FirstOrDefault(x => x.Name == Str(args, "copyFrom")) ?? throw new ArgumentException("Malzeme yok: " + matName);
                        m = src.Duplicate(matName);
                    }
                    sub.get_Parameter(BuiltInParameter.TOPOSOLID_SUBDIVIDE_MATERIAL)?.Set(m.Id);
                }
                sub.get_Parameter(BuiltInParameter.TOPOSOLID_SUBDIVIDE_HEIGHT)?.Set(FromMm(Num(args, "heightMm", 1)));
                var com = Str(args, "comments");
                if (com != null) sub.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(com);
                var st = t.Commit();
                if (st != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10) };
                return new { ok = true, id = sub.Id.Value, host = hid, warnings = catcher.Warnings.Distinct().Take(5) };
            }
        }

        /// <summary>
        /// Toposolid'i dikdörtgen/çokgen loop ile böler (Revit Split); loop içinde kalan parçalar newTypeName tipine geçer
        /// (ana tipten çoğaltılır, tek katman, aynı kalınlık, malzeme = material; yoksa copyFrom'dan çoğaltılır).
        /// args: id, loop [[x,y],...] mm, newTypeName?, material?, copyFrom?
        /// </summary>
        private static object SplitToposolid(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            long id = (long)Num(args, "id", 0);
            var host = doc.GetElement(new ElementId(id)) as Toposolid ?? throw new ArgumentException("Toposolid yok: " + id);
            double z = 0;
            if (doc.GetElement(host.SketchId) is Sketch sk) z = sk.SketchPlane.GetPlane().Origin.Z;
            var p = args.GetProperty("loop").EnumerateArray().Select(q => q.EnumerateArray().Select(v => v.GetDouble()).ToArray())
                        .Select(q => new XYZ(FromMm(q[0]), FromMm(q[1]), z)).ToList();
            var cl = new CurveLoop();
            for (int i = 0; i < p.Count; i++) cl.Append(Line.CreateBound(p[i], p[(i + 1) % p.Count]));
            bool Inside(XYZ c)
            {   // çokgen içinde mi (ışın)
                bool r = false;
                for (int i = 0, j = p.Count - 1; i < p.Count; j = i++)
                    if ((p[i].Y > c.Y) != (p[j].Y > c.Y) && c.X < (p[j].X - p[i].X) * (c.Y - p[i].Y) / (p[j].Y - p[i].Y) + p[i].X) r = !r;
                return r;
            }
            string newType = Str(args, "newTypeName"), matName = Str(args, "material");
            var catcher = new FailureCatcher();
            using (var t = new Transaction(doc, "Claude: araziyi böl"))
            {
                var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                t.Start();
                var ids = host.Split(new List<CurveLoop> { cl }).ToList();
                doc.Regenerate();
                var all = new List<ElementId> { host.Id }; all.AddRange(ids.Where(x => x != host.Id));
                var changed = new List<long>();
                if (newType != null)
                {
                    var ht = doc.GetElement(host.GetTypeId()) as ToposolidType;
                    var varolan = new FilteredElementCollector(doc).OfClass(typeof(ToposolidType)).Cast<ToposolidType>().FirstOrDefault(x => x.Name == newType);
                    var nt = varolan ?? ht.Duplicate(newType) as ToposolidType;
                    if (matName != null && (varolan == null || Bool(args, "updateType", false)))
                    {
                        var mats = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().ToList();
                        var m = mats.FirstOrDefault(x => x.Name == matName);
                        if (m == null)
                        {
                            var src = mats.FirstOrDefault(x => x.Name == Str(args, "copyFrom")) ?? throw new ArgumentException("Malzeme yok: " + matName);
                            m = src.Duplicate(matName);
                        }
                        SetSingleLayer(nt, ht.GetCompoundStructure().GetWidth(), m.Id);
                    }
                    foreach (var eid in all)
                    {
                        var e = doc.GetElement(eid) as Toposolid; if (e == null) continue;
                        // kutu merkezi yanıltır (dıştaki büyük parçanın merkezi de halkanın içine düşebilir): üst yüz üçgenlerinin alanına bak
                        double ic = 0, dis = 0;
                        foreach (var go in e.get_Geometry(new Options())) if (go is Solid so) foreach (Face fc in so.Faces)
                        {
                            var me = fc.Triangulate(); if (me == null) continue;
                            for (int k = 0; k < me.NumTriangles; k++)
                            {
                                var tr = me.get_Triangle(k); XYZ a = tr.get_Vertex(0), b = tr.get_Vertex(1), c = tr.get_Vertex(2);
                                double al = Math.Abs((b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y)) / 2; if (al < 1e-6) continue;
                                if (Inside((a + b + c) / 3)) ic += al; else dis += al;
                            }
                        }
                        if (ic > dis) { e.ChangeTypeId(nt.Id); changed.Add(eid.Value); }
                    }
                }
                var st = t.Commit();
                if (st != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10) };
                return new { ok = true, pieces = all.Select(x => x.Value), changed, warnings = catcher.Warnings.Distinct().Take(5) };
            }
        }

        private static object CreateToposolid(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var file = Str(args, "file") ?? throw new ArgumentException("'file' gerekli.");
            var root = JsonDocument.Parse(File.ReadAllText(file)).RootElement;
            CurveLoop Loop(JsonElement arr)
            {
                var p = arr.EnumerateArray().Select(q => q.EnumerateArray().Select(v => v.GetDouble()).ToArray())
                           .Select(q => new XYZ(FromMm(q[0]), FromMm(q[1]), 0)).ToList();
                var cl = new CurveLoop();
                for (int i = 0; i < p.Count; i++) cl.Append(Line.CreateBound(p[i], p[(i + 1) % p.Count]));
                return cl;
            }
            var loops = new List<CurveLoop> { Loop(root.GetProperty("outer")) };
            if (root.TryGetProperty("holes", out var hs)) foreach (var h in hs.EnumerateArray()) loops.Add(Loop(h));
            var pts = root.GetProperty("points").EnumerateArray()
                          .Select(q => q.EnumerateArray().Select(v => v.GetDouble()).ToArray())
                          .Select(q => new XYZ(FromMm(q[0]), FromMm(q[1]), FromMm(q[2]))).ToList();

            var tn = Str(args, "typeName");
            var types = new FilteredElementCollector(doc).OfClass(typeof(ToposolidType)).Cast<ToposolidType>().ToList();
            if (types.Count == 0) throw new InvalidOperationException("Modelde toposolid tipi yok.");
            var type = (tn != null ? types.FirstOrDefault(x => x.Name == tn) : null) ?? types.First();
            string newType = Str(args, "newTypeName"), matName = Str(args, "material");
            double thick = Num(args, "thicknessMm", 1000);
            int[] rgb = args.TryGetProperty("colorRgb", out var ce) ? ce.EnumerateArray().Select(x => x.GetInt32()).ToArray() : null;
            long lv = (long)Num(args, "levelId", 0);
            var level = lv > 0 ? doc.GetElement(new ElementId(lv)) as Level
                               : new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => Math.Abs(l.Elevation)).First();

            var catcher = new FailureCatcher();
            using (var t = new Transaction(doc, "Claude: çevre arazisi (toposolid)"))
            {
                var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                t.Start();
                if (newType != null)
                {
                    // tip: adıyla varsa kullan, yoksa çoğalt; tek katman (malzeme, kalınlık)
                    var varolan = types.FirstOrDefault(x => x.Name == newType);
                    var nt = varolan ?? type.Duplicate(newType) as ToposolidType;
                    if (varolan == null || Bool(args, "updateType", false))
                    {
                    var mid = ElementId.InvalidElementId;
                    if (matName != null)
                    {
                        var m = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(x => x.Name == matName)
                                ?? doc.GetElement(Material.Create(doc, matName)) as Material;
                        if (rgb != null) m.Color = new Color((byte)rgb[0], (byte)rgb[1], (byte)rgb[2]);
                        mid = m.Id;
                    }
                    SetSingleLayer(nt, FromMm(thick), mid);
                    }
                    type = nt;
                }
                var topo = Toposolid.Create(doc, loops, pts, type.Id, level.Id);
                var com = Str(args, "comments");
                if (com != null) topo.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(com);
                var st = t.Commit();
                if (st != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10) };
                return new { ok = true, id = topo.Id.Value, type = type.Name, level = level.Name, points = pts.Count, loops = loops.Count,
                             warnings = catcher.Warnings.Distinct().Take(5) };
            }
        }

        /// <summary>
        /// Malzemenin render görüntüsüne resim dokusu bağlar (Generic diffuse → UnifiedBitmap), gerçek ölçü ve ötelemeyle
        /// (ör. uydu resmini araziye hizalı giydirme). args: material, path, sizeMm [w,h], offsetMm [x,y], colorRgb? (Shaded rengi)
        /// </summary>
        private static object SetMaterialImage(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            string mname = Str(args, "material") ?? throw new ArgumentException("'material' gerekli.");
            string path = Str(args, "path") ?? throw new ArgumentException("'path' gerekli.");
            if (!File.Exists(path)) throw new FileNotFoundException(path);
            var mat = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(m => m.Name == mname)
                      ?? throw new ArgumentException("Malzeme yok: " + mname);
            var size = args.GetProperty("sizeMm").EnumerateArray().Select(x => x.GetDouble()).ToArray();
            var off = args.TryGetProperty("offsetMm", out var oe) ? oe.EnumerateArray().Select(x => x.GetDouble()).ToArray() : new[] { 0.0, 0.0 };
            string aname = "Claude Doku " + mat.Name;
            var all = new FilteredElementCollector(doc).OfClass(typeof(AppearanceAssetElement)).Cast<AppearanceAssetElement>().ToList();
            var mine = all.FirstOrDefault(x => x.Name == aname);
            var done = new List<string>();
            using (var t = new Transaction(doc, "Claude: resimli malzeme " + mat.Name))
            {
                t.Start();
                if (mine == null)
                {
                    var src = all.FirstOrDefault(x => x.GetRenderingAsset().FindByName("generic_diffuse") != null);
                    if (src != null) mine = src.Duplicate(aname);
                    else
                    {
                        var lib = app.Application.GetAssets(AssetType.Appearance).FirstOrDefault(a => a.FindByName("generic_diffuse") != null)
                                  ?? throw new InvalidOperationException("Generic render görüntüsü bulunamadı.");
                        mine = AppearanceAssetElement.Create(doc, aname, lib);
                    }
                }
                using (var scope = new AppearanceAssetEditScope(doc))
                {
                    var a = scope.Start(mine.Id);
                    var dif = a.FindByName("generic_diffuse") as AssetPropertyDoubleArray4d ?? throw new InvalidOperationException("generic_diffuse yok.");
                    if (dif.NumberOfConnectedProperties == 0) dif.AddConnectedAsset("UnifiedBitmapSchema");
                    var bmp = dif.GetSingleConnectedAsset();
                    void S(string n, string v) { if (bmp.FindByName(n) is AssetPropertyString p && !p.IsReadOnly) { p.Value = v; done.Add(n); } }
                    void D(string n, double mm)
                    {
                        if (bmp.FindByName(n) is AssetPropertyDistance p && !p.IsReadOnly)
                        { p.Value = UnitUtils.Convert(mm, UnitTypeId.Millimeters, p.GetUnitTypeId()); done.Add(n); }
                    }
                    void B(string n, bool v) { if (bmp.FindByName(n) is AssetPropertyBoolean p && !p.IsReadOnly) { p.Value = v; done.Add(n); } }
                    void N(string n, double v) { if (bmp.FindByName(n) is AssetPropertyDouble p && !p.IsReadOnly) { p.Value = v; done.Add(n); } }
                    S("unifiedbitmap_Bitmap", path);
                    D("texture_RealWorldScaleX", size[0]); D("texture_RealWorldScaleY", size[1]);
                    D("texture_RealWorldOffsetX", off[0]); D("texture_RealWorldOffsetY", off[1]);
                    bool rep = args.TryGetProperty("repeat", out var re) && re.ValueKind == JsonValueKind.True;   // döşeme dokusu (asfalt, çim): true
                    B("texture_URepeat", rep); B("texture_VRepeat", rep); N("texture_WAngle", 0);
                    if (a.FindByName("generic_diffuse_image_fade") is AssetPropertyDouble f && !f.IsReadOnly) f.Value = 1;
                    if (a.FindByName("generic_glossiness") is AssetPropertyDouble g && !g.IsReadOnly) g.Value = .05;
                    scope.Commit(true);
                }
                mat.AppearanceAssetId = mine.Id;
                if (args.TryGetProperty("colorRgb", out var ce))
                {
                    var v = ce.EnumerateArray().Select(x => x.GetInt32()).ToArray(); mat.Color = new Color((byte)v[0], (byte)v[1], (byte)v[2]);
                }
                t.Commit();
            }
            return new { ok = true, material = mat.Name, appearance = mine.Name, done, undo = "Ctrl+Z ile geri alınabilir." };
        }
    }
}
