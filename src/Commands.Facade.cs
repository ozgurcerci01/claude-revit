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
        // min/max: dik kutu. Ya da kesit profili (30 Kasım): along "x"|"y", s0..s1 boyunca, prof [[a,z],...] kapalı çokgen
        // (along x → a = y; along y → a = x), mutlak mm.
        private class FacadeBox { public string mark = ""; public double[] min, max; public string along; public double s0, s1; public double[][] prof; }
        private class FacadeFace
        {
            public string name = "";
            public double[] origin, dir, inward;   // dış yüz başlangıcı [x,y], cephe boyunca birim [dx,dy], içeri birim [dx,dy]
            public double length, z0, zTop;
            public double[][] roof;                // üst kesim çizgileri [[s1,z1,s2,z2],...] (altında kalan kısım alınır)
            public double[][] openings;            // [s0,s1,z0,z1]
            public double[] splits;                // yatay panelde düşey ek yerleri (s)
        }
        private class FacadeFile
        {
            public double thickness = 50, module = 1000, grooveDepth = 9, grooveHalf = 13.5;
            public double[] grooves;
            public string material, comment, mode = "V"; // V düşey, H yatay
            public List<FacadeFace> faces;
            public List<FacadeBox> boxes;
        }

        /// create_facade_panels: file (JSON) → düşey (V) veya yatay (H) sandviç cephe panelleri (V oluklu gerçek kesit, DirectShape).
        /// Çatı eğimine ve boşluklara göre kesilir. dryRun varsayılan; face: tek cephe; max: cephe başına en çok panel.
        private static object CreateFacadePanels(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            string file = Str(args, "file") ?? throw new ArgumentException("'file' gerekli.");
            bool dryRun = !(args.TryGetProperty("dryRun", out var dr) && dr.ValueKind == JsonValueKind.False);
            string only = Str(args, "face");
            int max = (int)Num(args, "max", 100000);
            var ff = JsonSerializer.Deserialize<FacadeFile>(File.ReadAllText(file), new JsonSerializerOptions { IncludeFields = true });
            var catId = new[] { BuiltInCategory.OST_CurtainWallPanels, BuiltInCategory.OST_GenericModel }
                .Select(c => new ElementId(c)).First(c => DirectShape.IsValidCategoryId(c, doc));
            var mat = new FilteredElementCollector(doc).OfClass(typeof(Material)).FirstOrDefault(m => m.Name == ff.material);
            var so = new SolidOptions(mat?.Id ?? ElementId.InvalidElementId, ElementId.InvalidElementId);
            var errors = new List<string>(); var ids = new List<long>(); var sum = new Dictionary<string, object>();
            var catcher = new FailureCatcher();
            double G = ff.grooveHalf, D = ff.grooveDepth;

            Solid Extrude(List<XYZ> pts, double h, XYZ dir = null)
            {
                var loop = new CurveLoop();
                for (int i = 0; i < pts.Count; i++) loop.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
                return GeometryCreationUtilities.CreateExtrusionGeometry(new[] { loop }, dir ?? XYZ.BasisZ, h, so);
            }
            // panel kesiti: [genişlik boyunca, derinlik]; left/right: komşu panelle V derz
            List<double[]> Profile(double w, bool left, bool right)
            {
                var prof = new List<double[]>();
                if (left) { prof.Add(new[] { 0.0, D }); prof.Add(new[] { G, 0.0 }); } else prof.Add(new[] { 0.0, 0.0 });
                foreach (var g in ff.grooves)
                {
                    if (g - G < (left ? G : 0) + 3 || g + G > w - (right ? G : 0) - 3) continue;
                    prof.Add(new[] { g - G, 0.0 }); prof.Add(new[] { g, D }); prof.Add(new[] { g + G, 0.0 });
                }
                if (right) { prof.Add(new[] { w - G, 0.0 }); prof.Add(new[] { w, D }); } else prof.Add(new[] { w, 0.0 });
                prof.Add(new[] { w, ff.thickness }); prof.Add(new[] { 0.0, ff.thickness });
                return prof;
            }
            using (var t = new Transaction(doc, "Claude: cephe panelleri"))
            {
                var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                t.Start();
                void Put(IEnumerable<Solid> solids, string name, string mark)
                {
                    var ds = DirectShape.CreateElement(doc, catId);
                    ds.ApplicationId = "ClaudeRevit"; ds.ApplicationDataId = mark;
                    ds.SetShape(solids.Cast<GeometryObject>().ToList());
                    ds.SetName(name);
                    ds.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(ff.comment ?? "YAPILACAK:CEPHE PANEL");
                    ds.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(mark);
                    ids.Add(ds.Id.Value);
                }
                foreach (var f in ff.faces.Where(x => only == null || x.name == only))
                {
                    double area = 0; int n = 0, pieces = 0;
                    var d = new XYZ(f.dir[0], f.dir[1], 0); var inw = new XYZ(f.inward[0], f.inward[1], 0);
                    var org = new XYZ(FromMm(f.origin[0]), FromMm(f.origin[1]), 0);
                    XYZ P(double s, double dep, double z) => org + d * FromMm(s) + inw * FromMm(dep) + XYZ.BasisZ * FromMm(z);
                    void CutAndPut(Solid sol, string mark, double sa, double sb, double za, double zb)
                    {
                        foreach (var r in f.roof ?? new double[0][])
                        {
                            var a = P(r[0], 0, r[1]); var b = P(r[2], 0, r[3]);
                            var nrm = (b - a).CrossProduct(inw).Normalize(); if (nrm.Z > 0) nrm = nrm.Negate();
                            var cs = new[] { P(sa, 0, za), P(sb, 0, za), P(sa, 0, zb), P(sb, 0, zb) }.Select(c => (c - a).DotProduct(nrm)).ToList();
                            if (cs.All(v => v > -1e-6)) continue; // tamamı çatının altında
                            if (cs.All(v => v < 1e-6)) return;    // tamamı üstünde: panel yok
                            sol = BooleanOperationsUtils.CutWithHalfSpace(sol, Plane.CreateByNormalAndOrigin(nrm, a));
                            if (sol == null || sol.Volume < 1e-9) return;
                        }
                        foreach (var o in f.openings ?? new double[0][])
                        {
                            double x0 = Math.Max(o[0], sa - 5), x1 = Math.Min(o[1], sb + 5), y0 = Math.Max(o[2], za - 5), y1 = Math.Min(o[3], zb + 5);
                            if (x1 <= sa + 1 || x0 >= sb - 1 || y1 <= za + 1 || y0 >= zb - 1) continue;
                            var box = Extrude(new List<XYZ> { P(x0, -20, y0), P(x1, -20, y0), P(x1, ff.thickness + 20, y0), P(x0, ff.thickness + 20, y0) }, FromMm(y1 - y0));
                            sol = BooleanOperationsUtils.ExecuteBooleanOperation(sol, box, BooleanOperationsType.Difference);
                            if (sol == null || sol.Volume < 1e-9) return;
                        }
                        var parts = SolidUtils.SplitVolumes(sol).Where(x => x.Volume > 1e-6).ToList(); if (parts.Count == 0) return;
                        n++; pieces += parts.Count;
                        double ar = 0; // net alan: içteki düz yüzden
                        foreach (var part in parts) foreach (Face fc in part.Faces)
                                if (fc is PlanarFace pf && pf.FaceNormal.DotProduct(inw) > 0.999) ar += pf.Area;
                        area += ar * 0.09290304;
                        if (!dryRun) Put(parts, "Claude Cephe Panel V 50", mark);
                    }
                    if (ff.mode == "H")
                    {
                        var xs = new List<double> { 0 }; xs.AddRange(f.splits ?? new double[0]); xs.Add(f.length); xs.Sort();
                        int row = 0;
                        for (double z = f.z0; z < f.zTop - 1; z += ff.module)
                        {
                            row++; double h = Math.Min(ff.module, f.zTop - z);
                            var prof = Profile(h, z > f.z0 + 0.5, h > ff.module - 0.5 && z + h < f.zTop - 0.5);
                            for (int k = 0; k + 1 < xs.Count && n < max; k++)
                            {
                                string mark = $"{f.name}-Y{row:00}-{k + 1:00}";
                                try { CutAndPut(Extrude(prof.Select(q => P(xs[k], q[1], z + q[0])).ToList(), FromMm(xs[k + 1] - xs[k]), d), mark, xs[k], xs[k + 1], z, z + h); }
                                catch (Exception ex) { errors.Add(mark + ": " + ex.Message); }
                            }
                        }
                    }
                    else
                    {
                        int col = 0;
                        for (double s0 = 0; s0 < f.length - 1 && n < max; s0 += ff.module)
                        {
                            double w = Math.Min(ff.module, f.length - s0); col++;
                            string mark = $"{f.name}-{col:00}";
                            try
                            {
                                bool left = s0 > 0.5, right = w > ff.module - 0.5 && s0 + w < f.length - 0.5;
                                CutAndPut(Extrude(Profile(w, left, right).Select(q => P(s0 + q[0], q[1], f.z0)).ToList(), FromMm(f.zTop - f.z0)), mark, s0, s0 + w, f.z0, f.zTop);
                            }
                            catch (Exception ex) { errors.Add(mark + ": " + ex.Message); }
                        }
                    }
                    sum[f.name] = new { panel = n, parca = pieces, alanM2 = Math.Round(area, 1) };
                }
                if (!dryRun && only == null)
                    foreach (var b in ff.boxes ?? new List<FacadeBox>())
                        try
                        {
                            if (b.prof != null && b.prof.Length >= 3)
                            {
                                bool ax = b.along != "y"; double s0 = Math.Min(b.s0, b.s1), s1 = Math.Max(b.s0, b.s1);
                                var pp = b.prof.Select(q => ax ? new XYZ(FromMm(s0), FromMm(q[0]), FromMm(q[1])) : new XYZ(FromMm(q[0]), FromMm(s0), FromMm(q[1]))).ToList();
                                Solid sol;
                                try { sol = Extrude(pp, FromMm(s1 - s0), ax ? XYZ.BasisX : XYZ.BasisY); }
                                catch { pp.Reverse(); sol = Extrude(pp, FromMm(s1 - s0), ax ? XYZ.BasisX : XYZ.BasisY); }
                                Put(new[] { sol }, "Claude Cephe Aksesuar", b.mark);
                                continue;
                            }
                            double x0 = FromMm(b.min[0]), y0 = FromMm(b.min[1]), z0 = FromMm(b.min[2]), x1 = FromMm(b.max[0]), y1 = FromMm(b.max[1]);
                            Put(new[] { Extrude(new List<XYZ> { new XYZ(x0, y0, z0), new XYZ(x1, y0, z0), new XYZ(x1, y1, z0), new XYZ(x0, y1, z0) }, FromMm(b.max[2] - b.min[2])) }, "Claude Cephe Aksesuar", b.mark);
                        }
                        catch (Exception ex) { errors.Add(b.mark + ": " + ex.Message); }
                if (dryRun) t.RollBack();
                else if (t.Commit() != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10) };
            }
            string idFile = Path.Combine(Log.Folder, "facade_ids_" + ff.mode + ".json");
            if (!dryRun) File.WriteAllText(idFile, JsonSerializer.Serialize(ids));
            return new { dryRun, category = Category.GetCategory(doc, catId)?.Name, material = mat?.Name, created = ids.Count, summary = sum, errorCount = errors.Count, errors = errors.Take(10), warnings = catcher.Warnings.Distinct().Take(10), idFile };
        }
    }
}
