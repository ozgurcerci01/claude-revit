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
        /// create_roof_panels: hadveli çatı panelleri (her panel tek gövde, DirectShape, kategori Roofs).
        /// profile [[y,z],…] panel ÜST yüzü (iki nokta = bir yamaç); xStart/xEnd/module; thickness; ribs [panel içi hadve ekseni x];
        /// ribBase/ribTop/ribH; grooves [panel içi girinti ekseni x], grooveW/grooveB (üst/alt genişlik)/grooveD;
        /// holes [[x0,x1,y0,y1]] tam delik; notches [[x0,x1,y0,y1]] yalnız üst yüzün üstünü (hadveyi) keser; only: panel no (deneme); dryRun varsayılan.
        private static object CreateRoofPanels(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            bool dry = !(args.TryGetProperty("dryRun", out var de) && de.ValueKind == JsonValueKind.False);
            double[][] Arr(string k) => args.TryGetProperty(k, out var e) && e.ValueKind == JsonValueKind.Array
                ? e.EnumerateArray().Select(r => r.EnumerateArray().Select(v => v.GetDouble()).ToArray()).ToArray() : Array.Empty<double[]>();
            double[] Lst(string k) => args.TryGetProperty(k, out var e) && e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().Select(v => v.GetDouble()).ToArray() : Array.Empty<double>();
            var prof = Arr("profile"); if (prof.Length < 2) throw new ArgumentException("'profile' en az 2 nokta.");
            var holes = Arr("holes"); var notches = Arr("notches"); var ribs = Lst("ribs"); var grooves = Lst("grooves");
            double xs = Num(args, "xStart", 0), xe = Num(args, "xEnd", 0), mod = Num(args, "module", 1000), th = Num(args, "thickness", 50);
            double rb = Num(args, "ribBase", 70), rt = Num(args, "ribTop", 40), rh = Num(args, "ribH", 35);
            double gw = Num(args, "grooveW", 18), gb = Num(args, "grooveB", 12), gd = Num(args, "grooveD", 1.5);
            int only = (int)Num(args, "only", -1);
            string comment = Str(args, "comment") ?? "YAPILACAK:CATI PANEL QF", name = Str(args, "name") ?? "Claude Çatı Panel QF 50", mname = Str(args, "material");
            var mat = new FilteredElementCollector(doc).OfClass(typeof(Material)).FirstOrDefault(m => Same(m.Name, mname ?? ""));
            if (mname != null && mat == null) throw new ArgumentException("Malzeme yok: " + mname);
            int old = new FilteredElementCollector(doc).OfClass(typeof(DirectShape)).Count(x => x.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() == comment);
            if (old > 0 && !dry) throw new InvalidOperationException($"Aynı Comments ile {old} eleman zaten var; önce sil.");
            var catId = new ElementId(BuiltInCategory.OST_Roofs);
            var so = new SolidOptions(mat?.Id ?? ElementId.InvalidElementId, ElementId.InvalidElementId);

            // kesit [x, n] (n: üst yüzden yukarı), soldan sağa üst yüz, sonra alt yüz
            List<double[]> Section(double w)
            {
                var ev = ribs.Select(c => (c, rib: true)).Concat(grooves.Select(c => (c, rib: false))).OrderBy(v => v.c);
                var p = new List<double[]>(); double cur = 0;
                void Add(double x, double n) { if (p.Count == 0 || Math.Abs(p[^1][0] - x) + Math.Abs(p[^1][1] - n) > 0.5) p.Add(new[] { x, n }); cur = x; }
                Add(0, 0);
                foreach (var (c, rib) in ev)
                {
                    double h = (rib ? rb : gw) / 2, h2 = (rib ? rt : gb) / 2, d = rib ? rh : -gd;
                    if (c - h < cur - 0.01 || c + h > w + 0.01 || (!rib && c + h > w - 5)) continue;
                    Add(c - h, 0); Add(c - h2, d); Add(c + h2, d); Add(c + h, 0);
                }
                Add(w, 0); p.Add(new[] { w, -th }); p.Add(new[] { 0.0, -th });
                return p;
            }
            Solid Prism(IList<XYZ> pts, XYZ dir, double len, SolidOptions o)
            {
                var loop = new CurveLoop(); for (int j = 0; j < pts.Count; j++) loop.Append(Line.CreateBound(pts[j], pts[(j + 1) % pts.Count]));
                return GeometryCreationUtilities.CreateExtrusionGeometry(new[] { loop }, dir, len, o);
            }
            var ids = new List<ElementId>(); var errors = new List<string>(); double vol = 0; int cuts = 0; var vols = new List<double>();
            var catcher = new FailureCatcher();
            using (var t = new Transaction(doc, "Claude: hadveli çatı panelleri"))
            {
                var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                t.Start();
                for (int k = 0; k + 1 < prof.Length; k++)
                {
                    var a = new XYZ(0, FromMm(prof[k][0]), FromMm(prof[k][1])); var b = new XYZ(0, FromMm(prof[k + 1][0]), FromMm(prof[k + 1][1]));
                    if (b.Y < a.Y) (a, b) = (b, a);
                    var u = (b - a).Normalize(); var n = XYZ.BasisX.CrossProduct(u).Normalize(); if (n.Z < 0) n = n.Negate();
                    double ZTop(double yMm) => a.Z + (b.Z - a.Z) * ((FromMm(yMm) - a.Y) / (b.Y - a.Y));
                    double ext = FromMm(30), len = a.DistanceTo(b) + 2 * ext; int no = 0;
                    for (double x = xs; x < xe - 20; x += mod)
                    {
                        no++; if (only > 0 && no != only) continue;
                        double w = Math.Min(mod, xe - x); string mark = $"CATI-{k + 1}-{no:00}";
                        try
                        {
                            var o = a - u * ext + XYZ.BasisX * FromMm(x);
                            var pts = Section(w).Select(q => o + XYZ.BasisX * FromMm(q[0]) + n * FromMm(q[1])).ToList();
                            var sol = Prism(pts, u, len, so);
                            // saçak ve mahyada şakul kesim
                            sol = BooleanOperationsUtils.CutWithHalfSpace(sol, Plane.CreateByNormalAndOrigin(XYZ.BasisY, a));
                            sol = BooleanOperationsUtils.CutWithHalfSpace(sol, Plane.CreateByNormalAndOrigin(XYZ.BasisY.Negate(), b));
                            double y0 = a.Y * 304.8, y1 = b.Y * 304.8;
                            foreach (var h in holes.Where(h => h[1] > x && h[0] < x + w && h[3] > y0 && h[2] < y1))
                            {
                                double zb = FromMm(5000);
                                var q = new[] { new XYZ(FromMm(h[0]), FromMm(h[2]), zb), new XYZ(FromMm(h[1]), FromMm(h[2]), zb), new XYZ(FromMm(h[1]), FromMm(h[3]), zb), new XYZ(FromMm(h[0]), FromMm(h[3]), zb) };
                                sol = BooleanOperationsUtils.ExecuteBooleanOperation(sol, Prism(q, XYZ.BasisZ, FromMm(10000), so), BooleanOperationsType.Difference); cuts++;
                            }
                            foreach (var h in notches.Where(h => h[1] > x && h[0] < x + w && h[3] > y0 && h[2] < y1))
                            {
                                var q = new[] { new XYZ(FromMm(h[0]), FromMm(h[2]), ZTop(h[2])), new XYZ(FromMm(h[0]), FromMm(h[3]), ZTop(h[3])),
                                    new XYZ(FromMm(h[0]), FromMm(h[3]), ZTop(h[3]) + FromMm(200)), new XYZ(FromMm(h[0]), FromMm(h[2]), ZTop(h[2]) + FromMm(200)) };
                                sol = BooleanOperationsUtils.ExecuteBooleanOperation(sol, Prism(q, XYZ.BasisX, FromMm(h[1] - h[0]), so), BooleanOperationsType.Difference); cuts++;
                            }
                            if (sol == null || sol.Volume < 1e-6) throw new InvalidOperationException("boş gövde");
                            var ds = DirectShape.CreateElement(doc, catId);
                            ds.ApplicationId = "ClaudeRevit"; ds.ApplicationDataId = mark;
                            ds.SetShape(new List<GeometryObject> { sol }); ds.SetName(name);
                            ds.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(comment);
                            ds.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(mark);
                            ids.Add(ds.Id); vol += sol.Volume; vols.Add(sol.Volume * 0.028316846592);
                        }
                        catch (Exception ex) { errors.Add(mark + ": " + ex.Message); }
                    }
                }
                if (dry) t.RollBack(); else if (t.Commit() != TransactionStatus.Committed) return new { error = string.Join("; ", catcher.Errors.Distinct().Take(5)) };
            }
            return new { dryRun = dry, existing = old, elements = ids.Count, sectionPoints = Section(mod).Count, cuts, volumeM3 = Math.Round(vol * 0.028316846592, 3),
                minPanelM3 = vols.Count > 0 ? Math.Round(vols.Min(), 4) : 0, maxPanelM3 = vols.Count > 0 ? Math.Round(vols.Max(), 4) : 0, material = mat?.Name,
                ids = dry ? new List<long>() : ids.Select(i => i.Value).ToList(), errorCount = errors.Count, errors = errors.Take(8), warnings = catcher.Warnings.Distinct().Take(5), undo = "Ctrl+Z ile geri alınabilir." };
        }
    }
}
