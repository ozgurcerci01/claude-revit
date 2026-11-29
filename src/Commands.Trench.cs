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
    /// <summary>Kanal ızgarası: çizgi tabanlı Generic Model ailesi (boşluk + üstte çelik ızgara), döşemeyi oyar.</summary>
    internal static partial class Commands
    {
        private const string LineBasedTemplate =
            @"C:\ProgramData\Autodesk\RVT 2027\Family Templates\English\Metric Generic Model line based.rft";

        /// <summary>
        /// args: items:[{p1:[x,y], p2:[x,y], width:300}] mm, depth (300), grateT (30), hostId (oyulacak döşeme),
        /// topZ (mutlak mm, ızgara üstü; yoksa host üst kotu), level (ad/id; yoksa host katı), comment,
        /// familyPrefix ("Claude Kanal Izgara "), rebuild (false: aile projede varsa yeniden üretme).
        /// Her genişlik/derinlik için ayrı aile "<prefix><w>x<d>". Tek Transaction (yerleştirme).
        /// </summary>
        private static object CreateTrenches(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            if (doc.IsFamilyDocument) throw new InvalidOperationException("Bir proje açık olmalı.");
            if (!File.Exists(LineBasedTemplate)) throw new InvalidOperationException("Şablon yok: " + LineBasedTemplate);
            double depth = Num(args, "depth", 300), grateT = Num(args, "grateT", 30);
            string prefix = Str(args, "familyPrefix") ?? "Claude Kanal Izgara ";
            string comment = Str(args, "comment");
            bool rebuild = args.TryGetProperty("rebuild", out var rb) && rb.ValueKind == JsonValueKind.True;
            string outDir = Path.Combine(Log.Folder, "families");
            Directory.CreateDirectory(outDir);

            // sadece aileleri yeniden üret/yükle (var olan örnekler güncellenir): reloadWidths:[300,400]
            if (args.TryGetProperty("reloadWidths", out var rw) && rw.ValueKind == JsonValueKind.Array)
            {
                var rn = new List<string>();
                foreach (var w in rw.EnumerateArray().Select(x => x.GetDouble()))
                    BuildTrenchFamily(app, doc, prefix + Math.Round(w) + "x" + Math.Round(depth), w, depth, grateT, outDir, rn);
                return new { reloaded = rn };
            }
            if (!args.TryGetProperty("items", out var ie) || ie.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("'items' gerekli: [{p1:[x,y],p2:[x,y],width}]");

            Element host = null;
            long hostId = (long)Num(args, "hostId", -1);
            if (hostId > 0) host = doc.GetElement(new ElementId(hostId)) ?? throw new ArgumentException("hostId bulunamadı: " + hostId);

            double topZ;
            if (args.TryGetProperty("topZ", out var tz) && tz.ValueKind == JsonValueKind.Number) topZ = FromMm(tz.GetDouble());
            else if (host != null) topZ = host.get_BoundingBox(null).Max.Z;
            else throw new ArgumentException("'topZ' veya 'hostId' gerekli.");

            Level level = Str(args, "level") != null ? ResolveLevel(doc, Str(args, "level"))
                          : host != null ? doc.GetElement(host.LevelId) as Level : null;
            if (level == null) throw new ArgumentException("'level' gerekli.");

            var items = new List<(XYZ a, XYZ b, double w)>();
            foreach (var it in ie.EnumerateArray())
            {
                double[] P(string k) => it.GetProperty(k).EnumerateArray().Select(x => x.GetDouble()).ToArray();
                var p1 = P("p1"); var p2 = P("p2");
                double w = Num(it, "width", 300);
                var a = new XYZ(FromMm(p1[0]), FromMm(p1[1]), topZ);
                var b = new XYZ(FromMm(p2[0]), FromMm(p2[1]), topZ);
                if (a.DistanceTo(b) < FromMm(50)) throw new ArgumentException("Çok kısa kanal: " + string.Join(",", p1));
                items.Add((a, b, w));
            }

            // aileler
            var notes = new List<string>();
            var symbols = new Dictionary<double, FamilySymbol>();
            foreach (var w in items.Select(i => i.w).Distinct())
            {
                string famName = prefix + Math.Round(w) + "x" + Math.Round(depth);
                Family fam = rebuild ? null : new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(f => Same(f.Name, famName));
                if (fam == null)
                {
                    var fid = BuildTrenchFamily(app, doc, famName, w, depth, grateT, outDir, notes);
                    fam = doc.GetElement(fid) as Family;
                }
                var sym = doc.GetElement(fam.GetFamilySymbolIds().First()) as FamilySymbol;
                symbols[w] = sym;
            }

            var res = new List<object>();
            var catcher = new FailureCatcher();
            using (var t = new Transaction(doc, $"Claude: {items.Count} kanal ızgarası"))
            {
                var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                t.Start();
                foreach (var s in symbols.Values) if (!s.IsActive) s.Activate();
                doc.Regenerate();
                foreach (var (a, b, w) in items)
                {
                    var inst = doc.Create.NewFamilyInstance(Line.CreateBound(a, b), symbols[w], level, StructuralType.NonStructural);
                    doc.Regenerate();
                    // üst yüzü topZ'ye getir
                    var bb = inst.get_BoundingBox(null);
                    if (bb != null && Math.Abs(bb.Max.Z - topZ) > FromMm(0.5))
                    {
                        ElementTransformUtils.MoveElement(doc, inst.Id, new XYZ(0, 0, topZ - bb.Max.Z));
                        doc.Regenerate();
                    }
                    string cut = null;
                    if (host != null)
                    {
                        try
                        {
                            if (InstanceVoidCutUtils.CanBeCutWithVoid(host)) { InstanceVoidCutUtils.AddInstanceVoidCut(doc, host, inst); cut = "ok"; }
                            else cut = "host oyulamaz";
                        }
                        catch (Exception ex) { cut = ex.Message; }
                    }
                    if (!string.IsNullOrEmpty(comment)) inst.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(comment);
                    var bb2 = inst.get_BoundingBox(null);
                    res.Add(new { id = inst.Id.Value, width = w, length = Math.Round(ToMm(a.DistanceTo(b))), top = bb2 == null ? (double?)null : Math.Round(ToMm(bb2.Max.Z)), bottom = bb2 == null ? (double?)null : Math.Round(ToMm(bb2.Min.Z)), cut });
                }
                var st = t.Commit();
                if (st != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10), notes };
            }
            return new { created = res, families = symbols.Values.Select(s => new { id = s.Id.Value, family = s.FamilyName, type = s.Name }), notes, warnings = catcher.Warnings.Distinct().Take(10), undo = "Revit'te Ctrl+Z ile geri alınabilir." };
        }

        private static ElementId BuildTrenchFamily(UIApplication app, Document doc, string famName, double wMm, double dMm, double gMm, string outDir, List<string> notes)
        {
            var fdoc = app.Application.NewFamilyDocument(LineBasedTemplate);
            try
            {
                var rps = new FilteredElementCollector(fdoc).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>().ToList();
                var xPlanes = rps.Where(r => Math.Abs(r.Normal.X) > 0.999).ToList();
                double X(ReferencePlane r) => r.GetPlane().Origin.X;
                var left = xPlanes.FirstOrDefault(r => r.Name.IndexOf("Left", StringComparison.OrdinalIgnoreCase) >= 0 && r.Name.IndexOf("Center", StringComparison.OrdinalIgnoreCase) < 0)
                           ?? xPlanes.OrderBy(X).FirstOrDefault();
                var right = xPlanes.FirstOrDefault(r => r.Name.IndexOf("Right", StringComparison.OrdinalIgnoreCase) >= 0 && r.Name.IndexOf("Center", StringComparison.OrdinalIgnoreCase) < 0)
                            ?? xPlanes.OrderBy(X).LastOrDefault();
                if (left == null || right == null || left.Id == right.Id)
                    throw new InvalidOperationException("Şablonda uzunluk düzlemleri yok: " + string.Join(", ", rps.Select(r => r.Name)));
                if (X(left) > X(right)) { var tmp = left; left = right; right = tmp; }
                double x0 = X(left), x1 = X(right);
                var plan = new FilteredElementCollector(fdoc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                    .Where(v => !v.IsTemplate).OrderBy(v => v.Name.IndexOf("Ref", StringComparison.OrdinalIgnoreCase) >= 0 ? 0 : 1).FirstOrDefault()
                    ?? throw new InvalidOperationException("Şablonda plan görünüşü yok.");

                double hw = FromMm(wMm / 2), d = FromMm(dMm), g = FromMm(gMm);
                using (var t = new Transaction(fdoc, "Claude: kanal ailesi"))
                {
                    t.Start();
                    var forms = new FilteredElementCollector(fdoc).OfClass(typeof(GenericForm)).ToElementIds();
                    if (forms.Count > 0) fdoc.Delete(forms);

                    var sp = SketchPlane.Create(fdoc, Plane.CreateByNormalAndOrigin(XYZ.BasisX, new XYZ(x0, 0, 0)));
                    CurveArrArray Rect(double y0, double y1, double z0, double z1)
                    {
                        var p = new[] { new XYZ(x0, y0, z0), new XYZ(x0, y1, z0), new XYZ(x0, y1, z1), new XYZ(x0, y0, z1) };
                        var ca = new CurveArray();
                        for (int i = 0; i < 4; i++) ca.Append(Line.CreateBound(p[i], p[(i + 1) % 4]));
                        var arr = new CurveArrArray(); arr.Append(ca); return arr;
                    }
                    // boşluk: tüm derinlik (döşemeyi oyar)
                    var voidExt = fdoc.FamilyCreate.NewExtrusion(false, Rect(-hw, hw, -d, 0), sp, x1 - x0);
                    // ızgara çerçevesi: kanal yüzlerinde boyuna 2 kenar çubuğu (5 mm)
                    double tb = FromMm(5);
                    var bars = new List<GenericForm>
                    {
                        fdoc.FamilyCreate.NewExtrusion(true, Rect(-hw, -hw + tb, -g, 0), sp, x1 - x0),
                        fdoc.FamilyCreate.NewExtrusion(true, Rect(hw - tb, hw, -g, 0), sp, x1 - x0),
                    };
                    fdoc.Regenerate();

                    var opt = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
                    foreach (var ext in new[] { voidExt }.Concat(bars))
                    {
                        var faces = ext.get_Geometry(opt).OfType<Solid>().Where(s => s.Faces.Size > 0).SelectMany(s => s.Faces.OfType<PlanarFace>()).ToList();
                        foreach (var (rp, xv) in new[] { (left, x0), (right, x1) })
                        {
                            var f = faces.FirstOrDefault(pf => Math.Abs(Math.Abs(pf.FaceNormal.X) - 1) < 1e-6 && Math.Abs(pf.Origin.X - xv) < 1e-6);
                            if (f == null) { notes.Add(famName + ": uç yüzü bulunamadı " + rp.Name); continue; }
                            fdoc.FamilyCreate.NewAlignment(plan, rp.GetReference(), f.Reference).IsLocked = true;
                        }
                    }

                    // ızgara boşluk tarafından kesilmesin
                    try
                    {
                        foreach (var grate in bars)
                            if (SolidSolidCutUtils.CutExistsBetweenElements(grate, voidExt, out _))
                                SolidSolidCutUtils.RemoveCutBetweenSolids(fdoc, grate, voidExt);
                    }
                    catch (Exception ex) { notes.Add(famName + ": kesim kontrolü " + ex.Message); }

                    var fm = fdoc.FamilyManager;
                    string typeName = Math.Round(wMm) + "x" + Math.Round(dMm);
                    if (fm.CurrentType == null) fm.NewType(typeName); else fm.RenameCurrentType(typeName);

                    // ızgara malzemesi
                    try
                    {
                        // ayrı, koyu renkli malzeme: zeminden ayırt edilsin (proje çeliğini etkilemez)
                        const string mName = "Claude Izgara";
                        var mat = new FilteredElementCollector(fdoc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(m => m.Name == mName)
                                  ?? fdoc.GetElement(Material.Create(fdoc, mName)) as Material;
                        mat.Color = new Color(45, 45, 50);
                        mat.MaterialClass = "Metal";
                        foreach (var grate in bars) grate.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.Set(mat.Id);

                        // enine çubuklar: biri Left'e kilitli, dizinin sonuncusu Right'a kilitli; sayı = rounddown(Length/30mm)+1
                        double pitch = FromMm(30), L = x1 - x0;
                        var spY = SketchPlane.Create(fdoc, Plane.CreateByNormalAndOrigin(XYZ.BasisY, new XYZ(0, -hw + tb, 0)));
                        var pr = new[] { new XYZ(x0, -hw + tb, -g), new XYZ(x0 + tb, -hw + tb, -g), new XYZ(x0 + tb, -hw + tb, 0), new XYZ(x0, -hw + tb, 0) };
                        var ca = new CurveArray();
                        for (int i = 0; i < 4; i++) ca.Append(Line.CreateBound(pr[i], pr[(i + 1) % 4]));
                        var cpa = new CurveArrArray(); cpa.Append(ca);
                        var cross = fdoc.FamilyCreate.NewExtrusion(true, cpa, spY, 2 * hw - 2 * tb);
                        cross.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.Set(mat.Id);
                        fdoc.Regenerate();
                        PlanarFace XFace(GenericForm e, double xv) => e.get_Geometry(opt).OfType<Solid>().Where(s => s.Faces.Size > 0)
                            .SelectMany(s => s.Faces.OfType<PlanarFace>())
                            .FirstOrDefault(pf => Math.Abs(Math.Abs(pf.FaceNormal.X) - 1) < 1e-6 && Math.Abs(pf.Origin.X - xv) < 1e-6);
                        var f0 = XFace(cross, x0);
                        if (f0 != null) fdoc.FamilyCreate.NewAlignment(plan, left.GetReference(), f0.Reference).IsLocked = true;
                        else notes.Add(famName + ": enine çubuk sol yüzü yok");

                        int cnt = Math.Max(2, (int)Math.Floor(L / pitch) + 1);
                        // sabit aralık (Second): sayı boydan hesaplanır, son çubuk uca en fazla 30 mm kalır
                        cnt = Math.Max(2, (int)Math.Floor((L - tb) / pitch) + 1);
                        var arr = LinearArray.Create(fdoc, plan, cross.Id, cnt, new XYZ(pitch, 0, 0), ArrayAnchorMember.Second);
                        fdoc.Regenerate();

                        var lenFp = fm.Parameters.Cast<FamilyParameter>().FirstOrDefault(p => Same(p.Definition.Name, "Length"));
                        var cntFp = fm.AddParameter("Cubuk Sayisi", GroupTypeId.Geometry, SpecTypeId.Int.Integer, lenFp?.IsInstance ?? true);
                        fm.Set(cntFp, cnt);
                        arr.Label = cntFp;
                        if (lenFp != null) fm.SetFormula(cntFp, "rounddown((" + lenFp.Definition.Name + " - 5 mm) / 30 mm) + 1");
                        else notes.Add(famName + ": Length parametresi yok, çubuk sayısı sabit " + cnt);
                        notes.Add(famName + ": enine çubuk dizisi (" + cnt + " varsayılan), aralık ~30 mm");
                    }
                    catch (Exception ex) { notes.Add(famName + ": malzeme/çubuk " + ex.Message); }

                    // yüklenince boşluklarla kes
                    try { fdoc.OwnerFamily.get_Parameter(BuiltInParameter.FAMILY_ALLOW_CUT_WITH_VOIDS)?.Set(1); }
                    catch (Exception ex) { notes.Add(famName + ": cut with voids " + ex.Message); }
                    t.Commit();
                }

                string path = Path.Combine(outDir, famName + ".rfa");
                fdoc.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });
                var fam = fdoc.LoadFamily(doc, new OverwriteLoadOptions());
                var id = fam?.Id ?? new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().First(f => Same(f.Name, famName)).Id;
                notes.Add(famName + " -> " + path);
                return id;
            }
            finally { fdoc.Close(false); }
        }
    }
}
