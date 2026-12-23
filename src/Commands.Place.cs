using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    /// <summary>Bileşen (mobilya, vitrifiye ...) yerleştirme ve basit katılardan mobilya ailesi.</summary>
    internal static partial class Commands
    {
        private const string FurnitureTemplate = @"C:\ProgramData\Autodesk\RVT 2027\Family Templates\English\Metric Furniture.rft";

        /// <summary>
        /// place_family: items:[{typeId, p:[x,y,(z kat üstü)], rotationDeg, hostId?, mark?}], level (ad/id), comment.
        /// rotationDeg: ailenin planda dönüşü (saat yönü tersi). hostId verilirse (duvar) ona bağlanır. Tek Transaction.
        /// </summary>
        private static object PlaceFamily(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            if (!args.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0)
                throw new ArgumentException("'items' gerekli: [{typeId, p:[x,y], rotationDeg}]");
            string ls = Str(args, "level");
            var lv = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(l => Same(l.Name, ls) || l.Id.Value.ToString() == ls)
                     ?? throw new ArgumentException("'level' bulunamadı: " + ls);
            string comment = Str(args, "comment");
            var catcher = new FailureCatcher(); var res = new List<object>();
            using (var t = new Transaction(doc, "Claude: bileşen yerleştir"))
            {
                t.Start();
                var fo = t.GetFailureHandlingOptions(); fo.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fo);
                foreach (var it in arr.EnumerateArray())
                {
                    string mark = Str(it, "mark");
                    var sym = doc.GetElement(new ElementId((long)Num(it, "typeId", -1))) as FamilySymbol;
                    if (sym == null) { res.Add(new { mark, error = "tip yok" }); continue; }
                    if (!sym.IsActive) { sym.Activate(); doc.Regenerate(); }
                    var p = it.GetProperty("p"); double z = p.GetArrayLength() > 2 ? FromMm(p[2].GetDouble()) : 0;
                    var host = doc.GetElement(new ElementId((long)Num(it, "hostId", -1)));
                    var pt = new XYZ(FromMm(p[0].GetDouble()), FromMm(p[1].GetDouble()), lv.Elevation + (host != null ? z : 0));
                    FamilyInstance fi;
                    if (host != null) fi = doc.Create.NewFamilyInstance(pt, sym, host, lv, StructuralType.NonStructural);
                    else
                    {
                        fi = doc.Create.NewFamilyInstance(pt, sym, lv, StructuralType.NonStructural);
                        // bazı ailelerde nokta z'si kat üstüne eklenir (öteleme = kat kotu); her zaman açıkça yaz
                            (fi.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM) ?? fi.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM))?.Set(z);
                    }
                    doc.Regenerate();
                    double rot = Num(it, "rotationDeg", 0) * Math.PI / 180;
                    if (Math.Abs(rot) > 1e-9 && fi.Location is LocationPoint lp)
                        ElementTransformUtils.RotateElement(doc, fi.Id, Line.CreateUnbound(lp.Point, XYZ.BasisZ), rot);
                    if (!string.IsNullOrEmpty(mark)) fi.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(mark);
                    if (!string.IsNullOrEmpty(comment)) fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(comment);
                    doc.Regenerate();
                    var bb = fi.get_BoundingBox(null);
                    res.Add(new
                    {
                        mark, id = fi.Id.Value, type = sym.FamilyName + " : " + sym.Name,
                        min = bb == null ? null : Mm(bb.Min), max = bb == null ? null : Mm(bb.Max),
                        facing = new[] { Math.Round(fi.FacingOrientation.X, 2), Math.Round(fi.FacingOrientation.Y, 2) }
                    });
                }
                if (t.Commit() != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10) };
            }
            return new { placed = res.Count, items = res, warnings = catcher.Warnings.Distinct().Take(10), undo = "Revit'te Ctrl+Z ile geri alınabilir." };
        }

        /// <summary>rotate_elements: ids, angleDeg (kendi yerleşim noktası etrafında, saat yönü tersi).</summary>
        private static object RotateElements(UIApplication app, JsonElement args)
        {
            var doc = Doc(app); var ids = LongList(args, "ids"); double a = Num(args, "angleDeg", 0) * Math.PI / 180; int n = 0;
            var catcher = new FailureCatcher();
            using (var t = new Transaction(doc, "Claude: döndür"))
            {
                t.Start();
                var fo = t.GetFailureHandlingOptions(); fo.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fo);
                foreach (var i in ids)
                    if (doc.GetElement(new ElementId(i))?.Location is LocationPoint lp)
                    { ElementTransformUtils.RotateElement(doc, new ElementId(i), Line.CreateUnbound(lp.Point, XYZ.BasisZ), a); n++; }
                if (t.Commit() != TransactionStatus.Committed) return new { ok = false, errors = catcher.Errors.Distinct().Take(10) };
            }
            return new { rotated = n, warnings = catcher.Warnings.Distinct().Take(10) };
        }

        /// <summary>
        /// create_furniture_family: name, solids:[{loop:[[x,y],...] veya box:[x0,y0,x1,y1], z0, z1, material, rgb:[r,g,b]}] (mm).
        /// Metric Furniture şablonundan, düşey ekstrüzyonlar; projeye yüklenir.
        /// </summary>
        private static void AileEzmeKontrol(Document doc, string ad, JsonElement args)
        {
            if (Bool(args, "overwrite", false)) return;
            var f = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(x => Same(x.Name, ad));
            if (f == null) return;
            var sids = new HashSet<ElementId>(f.GetFamilySymbolIds());
            int n = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().Count(i => sids.Contains(i.GetTypeId()));
            throw new ArgumentException("'" + ad + "' ailesi projede var (" + n + " örnek). Üzerine yazmak hepsinin geometrisini değiştirir; istenen buysa overwrite:true ver.");
        }

        private static object CreateFurnitureFamily(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            string name = Str(args, "name") ?? throw new ArgumentException("'name' gerekli.");
            if (!args.TryGetProperty("solids", out var arr) || arr.ValueKind != JsonValueKind.Array) throw new ArgumentException("'solids' gerekli.");
            AileEzmeKontrol(doc, name, args);
            string outDir = Path.Combine(Log.Folder, "families"); Directory.CreateDirectory(outDir);
            var fdoc = app.Application.NewFamilyDocument(Str(args, "template") ?? FurnitureTemplate);
            try
            {
                int n = 0; var visList = new List<(Extrusion, string)>();
                using (var t = new Transaction(fdoc, "Claude: mobilya ailesi"))
                {
                    t.Start();
                    var fm = fdoc.FamilyManager;
                    if (fm.CurrentType == null) fm.NewType(name); else fm.RenameCurrentType(name);
                    // typeParams: { "Width": 1000, "Height": 2100 } (uzunluk mm) — ör. kapı şablonunda boşluk ölçüsü.
                    // Geometriden ÖNCE: sonra değişirse şablonun Left/Right düzlemleri geometriyi esnetip kaydırıyor (23 Kasım, açık kapı).
                    if (args.TryGetProperty("typeParams", out var tp) && tp.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var kv in tp.EnumerateObject())
                        {
                            var fp = fm.get_Parameter(kv.Name) ?? throw new ArgumentException("Aile parametresi yok: " + kv.Name);
                            if (fp.StorageType == StorageType.Double) fm.Set(fp, fp.Definition.GetDataType() == SpecTypeId.Length ? FromMm(kv.Value.GetDouble()) : kv.Value.GetDouble());
                            else if (fp.StorageType == StorageType.Integer) fm.Set(fp, kv.Value.GetInt32());
                            else if (fp.StorageType == StorageType.String) fm.Set(fp, kv.Value.GetString());
                        }
                        fdoc.Regenerate();
                    }
                    foreach (var s in arr.EnumerateArray())
                    {
                        double z0 = FromMm(Num(s, "z0", 0)), z1 = FromMm(Num(s, "z1", 0));
                        var pts = new List<XYZ>();
                        Extrusion ext;
                        if (s.TryGetProperty("x0", out _))
                        {   // yatay ekstrüzyon (+x yönünde, x0→x1): loop [[y,z],...] veya box [y0,z0,y1,z1] düşey YZ düzleminde
                            double x0 = FromMm(Num(s, "x0", 0)), x1 = FromMm(Num(s, "x1", 0));
                            if (s.TryGetProperty("box", out var bx))
                            {
                                var v = bx.EnumerateArray().Select(x => FromMm(x.GetDouble())).ToArray();
                                pts.Add(new XYZ(x0, v[0], v[1])); pts.Add(new XYZ(x0, v[2], v[1])); pts.Add(new XYZ(x0, v[2], v[3])); pts.Add(new XYZ(x0, v[0], v[3]));
                            }
                            else foreach (var q in s.GetProperty("loop").EnumerateArray()) pts.Add(new XYZ(x0, FromMm(q[0].GetDouble()), FromMm(q[1].GetDouble())));
                            var cx = new CurveArray();
                            for (int i = 0; i < pts.Count; i++) cx.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
                            var ax = new CurveArrArray(); ax.Append(cx);
                            var spx = SketchPlane.Create(fdoc, Plane.CreateByNormalAndOrigin(XYZ.BasisX, new XYZ(x0, 0, 0)));
                            ext = fdoc.FamilyCreate.NewExtrusion(true, ax, spx, x1 - x0);
                        }
                        else
                        {
                        if (s.TryGetProperty("box", out var b))
                        {
                            var v = b.EnumerateArray().Select(x => FromMm(x.GetDouble())).ToArray();
                            pts.Add(new XYZ(v[0], v[1], z0)); pts.Add(new XYZ(v[2], v[1], z0)); pts.Add(new XYZ(v[2], v[3], z0)); pts.Add(new XYZ(v[0], v[3], z0));
                        }
                        else foreach (var q in s.GetProperty("loop").EnumerateArray()) pts.Add(new XYZ(FromMm(q[0].GetDouble()), FromMm(q[1].GetDouble()), z0));
                        var ca = new CurveArray();
                        for (int i = 0; i < pts.Count; i++) ca.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
                        var ar = new CurveArrArray(); ar.Append(ca);
                        var sp = SketchPlane.Create(fdoc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, z0)));
                        ext = fdoc.FamilyCreate.NewExtrusion(true, ar, sp, z1 - z0);
                        }
                        string mn = Str(s, "material");
                        if (!string.IsNullOrEmpty(mn))
                        {
                            var m = new FilteredElementCollector(fdoc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(x => x.Name == mn);
                            if (m == null)
                            {
                                m = fdoc.GetElement(Material.Create(fdoc, mn)) as Material;
                                if (s.TryGetProperty("rgb", out var c)) m.Color = new Color((byte)c[0].GetInt32(), (byte)c[1].GetInt32(), (byte)c[2].GetInt32());
                            }
                            ext.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.Set(m.Id);
                        }
                        string vis = Str(s, "visibleIf");
                        if (!string.IsNullOrEmpty(vis)) visList.Add((ext, vis));
                        n++;
                    }
                    // visibleIf: "Açık" → Evet/Hayır örnek parametresi Açık=Evet iken görünür; "!Açık" → Hayır iken (formül not()).
                    // Varsayılan değer: yesNoDefaults { "Açık": true } (yoksa true).
                    var yn = new Dictionary<string, FamilyParameter>();
                    FamilyParameter YesNo(string pn)
                    {
                        if (yn.TryGetValue(pn, out var x)) return x;
                        bool neg = pn.StartsWith("!"); string bn = neg ? pn.Substring(1) : pn;
                        var baseP = fm.get_Parameter(bn);
                        if (baseP == null)
                        {
                            baseP = fm.AddParameter(bn, GroupTypeId.Visibility, SpecTypeId.Boolean.YesNo, true);
                            bool def = !(args.TryGetProperty("yesNoDefaults", out var yd) && yd.TryGetProperty(bn, out var dv) && dv.ValueKind == JsonValueKind.False);
                            fm.Set(baseP, def ? 1 : 0);
                        }
                        yn[bn] = baseP;
                        if (!neg) return baseP;
                        var np = fm.AddParameter(bn + " (değil)", GroupTypeId.Visibility, SpecTypeId.Boolean.YesNo, true);
                        fm.SetFormula(np, "not(" + bn + ")");
                        return yn[pn] = np;
                    }
                    foreach (var (ext, vis) in visList)
                        fm.AssociateElementParameterToFamilyParameter(ext.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM), YesNo(vis));
                    t.Commit();
                }
                string path = Path.Combine(outDir, name + ".rfa");
                fdoc.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });
                fdoc.LoadFamily(doc, new OverwriteLoadOptions());
                var fam = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(f => Same(f.Name, name));
                return new { family = name, solids = n, types = fam?.GetFamilySymbolIds().Select(i => new { id = i.Value, name = doc.GetElement(i).Name }).ToList(), file = path };
            }
            finally { fdoc.Close(false); }
        }
    }
}
