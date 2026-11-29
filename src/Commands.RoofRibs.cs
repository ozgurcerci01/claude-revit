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
        /// create_roof_ribs: çatı paneli hadveleri (trapez, eğim boyunca), DirectShape, kategori Roofs.
        /// profile [[y,z],…] panel ÜST yüzü; first/xEnd/spacing (hadve ekseni x); baseW/topW/height; perPanel (bir elemandaki hadve);
        /// skips [[x0,x1,y0,y1]] (hadve orada kesilir); material; comment; roofId (bu çatı hangi 3D görünüşte yoksa hadve de gizlenir); dryRun varsayılan.
        private static object CreateRoofRibs(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            bool dry = !(args.TryGetProperty("dryRun", out var de) && de.ValueKind == JsonValueKind.False);
            double[][] Arr(string k) => args.TryGetProperty(k, out var e) && e.ValueKind == JsonValueKind.Array
                ? e.EnumerateArray().Select(r => r.EnumerateArray().Select(v => v.GetDouble()).ToArray()).ToArray() : Array.Empty<double[]>();
            var prof = Arr("profile"); if (prof.Length < 2) throw new ArgumentException("'profile' en az 2 nokta.");
            var skips = Arr("skips");
            double first = Num(args, "first", 0), xEnd = Num(args, "xEnd", 0), sp = Num(args, "spacing", 500);
            double bw = Num(args, "baseW", 70), tw = Num(args, "topW", 40), h = Num(args, "height", 35);
            int per = Math.Max(1, (int)Num(args, "perPanel", 2));
            string comment = Str(args, "comment") ?? "YAPILACAK:CATI HADVE", mname = Str(args, "material");
            var mat = new FilteredElementCollector(doc).OfClass(typeof(Material)).FirstOrDefault(m => Same(m.Name, mname ?? ""));
            if (mname != null && mat == null) throw new ArgumentException("Malzeme yok: " + mname);
            var old = new FilteredElementCollector(doc).OfClass(typeof(DirectShape))
                .Count(x => x.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() == comment);
            if (old > 0 && !dry) throw new InvalidOperationException($"Aynı Comments ile {old} eleman zaten var; önce sil.");
            var catId = new ElementId(BuiltInCategory.OST_Roofs);
            if (!DirectShape.IsValidCategoryId(catId, doc)) throw new InvalidOperationException("DirectShape için Roofs kategorisi geçersiz.");
            var so = new SolidOptions(mat?.Id ?? ElementId.InvalidElementId, ElementId.InvalidElementId);
            var xs = new List<double>(); for (double x = first; x + bw / 2 <= xEnd + 0.01; x += sp) xs.Add(x);
            var ids = new List<ElementId>(); int solids = 0, cut = 0; double vol = 0; var hidden = new List<string>(); var shown = new List<string>();
            var catcher = new FailureCatcher();
            using (var t = new Transaction(doc, "Claude: çatı hadveleri"))
            {
                var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                t.Start();
                for (int k = 0; k + 1 < prof.Length; k++)
                {
                    XYZ V(double[] p) => new XYZ(0, FromMm(p[0]), FromMm(p[1]));
                    // her zaman +y yönünde; normal yukarı
                    var a = V(prof[k]); var b = V(prof[k + 1]); var u = (b - a).Normalize(); var n = XYZ.BasisX.CrossProduct(u).Normalize(); // x × u: u +y ise yukarı
                    if (n.Z < 0) n = n.Negate();
                    XYZ At(double y) => a + (b - a) * ((FromMm(y) - a.Y) / (b.Y - a.Y));
                    for (int i = 0; i < xs.Count; i += per)
                    {
                        var list = new List<GeometryObject>();
                        foreach (var x in xs.Skip(i).Take(per))
                        {
                            // y aralıkları (atlamalar çıkarılır)
                            double y0 = Math.Min(prof[k][0], prof[k + 1][0]), y1 = Math.Max(prof[k][0], prof[k + 1][0]);
                            var segs = new List<(double s, double e)> { (y0, y1) };
                            foreach (var sk in skips.Where(s => x + bw / 2 > s[0] && x - bw / 2 < s[1]))
                            {
                                var next = new List<(double, double)>();
                                foreach (var (s, e) in segs)
                                {
                                    if (sk[3] <= s || sk[2] >= e) { next.Add((s, e)); continue; }
                                    cut++;
                                    if (sk[2] - s > 5) next.Add((s, sk[2]));
                                    if (e - sk[3] > 5) next.Add((sk[3], e));
                                }
                                segs = next;
                            }
                            foreach (var (s, e) in segs)
                            {
                                var p0 = At(s) + XYZ.BasisX * FromMm(x); var p1 = At(e) + XYZ.BasisX * FromMm(x); var dir = (p1 - p0).Normalize();
                                var pts = new[] { p0 - XYZ.BasisX * FromMm(bw / 2), p0 + XYZ.BasisX * FromMm(bw / 2),
                                    p0 + XYZ.BasisX * FromMm(tw / 2) + n * FromMm(h), p0 - XYZ.BasisX * FromMm(tw / 2) + n * FromMm(h) };
                                var loop = new CurveLoop(); for (int j = 0; j < 4; j++) loop.Append(Line.CreateBound(pts[j], pts[(j + 1) % 4]));
                                var sol = GeometryCreationUtilities.CreateExtrusionGeometry(new[] { loop }, dir, p0.DistanceTo(p1), so);
                                list.Add(sol); solids++; vol += sol.Volume;
                            }
                        }
                        if (list.Count == 0) continue;
                        var ds = DirectShape.CreateElement(doc, catId);
                        ds.ApplicationId = "ClaudeRevit"; string mark = $"CATI-{k + 1}-{i / per + 1:00}"; ds.ApplicationDataId = mark;
                        ds.SetShape(list); ds.SetName("Claude Çatı Hadve");
                        ds.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(comment);
                        ds.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(mark);
                        ids.Add(ds.Id);
                    }
                }
                long rid = (long)Num(args, "roofId", -1);
                if (rid > 0)
                {
                    var roofId = new ElementId(rid); doc.Regenerate();
                    foreach (var v in new FilteredElementCollector(doc).OfClass(typeof(View3D)).Cast<View3D>().Where(x => !x.IsTemplate).ToList())
                    {
                        bool vis = new FilteredElementCollector(doc, v.Id).OfCategory(BuiltInCategory.OST_Roofs).Any(x => x.Id == roofId);
                        if (vis) { shown.Add(v.Name); continue; }
                        var can = ids.Where(x => doc.GetElement(x).CanBeHidden(v)).ToList();
                        if (can.Count > 0) { v.HideElements(can); hidden.Add(v.Name); }
                    }
                }
                if (dry) t.RollBack(); else if (t.Commit() != TransactionStatus.Committed) return new { error = string.Join("; ", catcher.Errors.Distinct().Take(5)) };
            }
            return new { dryRun = dry, existing = old, ribsPerSlope = xs.Count, firstX = xs.FirstOrDefault(), lastX = xs.LastOrDefault(), elements = ids.Count, solids, cut,
                volumeM3 = Math.Round(vol * 0.028316846592, 3), material = mat?.Name, idFirst = dry ? 0 : ids.FirstOrDefault()?.Value ?? 0, idLast = dry ? 0 : ids.LastOrDefault()?.Value ?? 0,
                shownIn = shown, hiddenIn = hidden, warnings = catcher.Warnings.Distinct().Take(5), undo = "Ctrl+Z ile geri alınabilir." };
        }
    }
}
