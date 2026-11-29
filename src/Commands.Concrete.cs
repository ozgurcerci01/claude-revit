using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    /// <summary>tools/ifc-solids.js çıktısından betonarme döşeme (Floor) ve perde (Wall) oluşturma.</summary>
    internal static partial class Commands
    {
#pragma warning disable CS0649
        private class Solid1
        {
            public long ifc; public string guid, kind, name, prof, mat;
            public double[][] loop; public double[][][] holes; public double[] p1, p2;
            public double zBot, zTop, thickness, height;
            public double[][] topPts; // üst kırık noktaları [[p1'den mm, z],...] (ör. mahya); profil duvar
            public double? zTop2, zBot2; // p2 ucundaki üst/alt (verilirse eğimli üst/alt: profil duvar)
        }
#pragma warning restore CS0649

        /// <summary>
        /// Toposolid'i verilen elemanlarla kazar (Revit "Excavate"). toposolidIds yoksa modeldeki tüm toposolid'ler.
        /// remove:true kazıyı geri alır. Tek Transaction.
        /// </summary>
        private static object ExcavateToposolid(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var by = LongList(args, "elementIds");
            if (by.Count == 0) throw new ArgumentException("'elementIds' gerekli (kazacak elemanlar, ör. radye).");
            bool remove = Bool(args, "remove", false);
            var topoIds = LongList(args, "toposolidIds");
            var topos = (topoIds.Count > 0 ? topoIds.Select(i => doc.GetElement(new ElementId(i)))
                                            : new FilteredElementCollector(doc).OfClass(typeof(Toposolid)))
                        .OfType<Toposolid>().ToList();
            if (topos.Count == 0) throw new InvalidOperationException("Modelde toposolid yok.");
            var res = new List<object>();
            var catcher = new FailureCatcher();
            using (var t = new Transaction(doc, remove ? "Claude: kazıyı kaldır" : "Claude: toposolid kazı"))
            {
                var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                t.Start();
                foreach (var tp in topos)
                    foreach (var id in by.Select(i => new ElementId(i)))
                    {
                        try
                        {
                            if (remove) { tp.RemoveExcavationBy(id); res.Add(new { topo = tp.Id.Value, by = id.Value, removed = true }); }
                            else if (!tp.CanBeExcavatedBy(id)) res.Add(new { topo = tp.Id.Value, by = id.Value, error = "bu elemanla kazılamaz" });
                            else { tp.ExcavateBy(id); res.Add(new { topo = tp.Id.Value, by = id.Value, ok = true }); }
                        }
                        catch (Exception ex) { res.Add(new { topo = tp.Id.Value, by = id.Value, error = ex.Message }); }
                    }
                var st = t.Commit();
                if (st != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10), res };
            }
            return new { res, warnings = catcher.Warnings.Distinct().Take(10), undo = "Revit'te Ctrl+Z ile geri alınabilir." };
        }

        /// <summary>
        /// Tipi tek taşıyıcı katmanlı yapar. Kaynak tipin CompoundStructure'ı korunur (döşemede EndCap koşulu
        /// CreateSingleLayerCompoundStructure ile uyuşmuyor), sadece katmanlar değiştirilir. Kalınlık zaten doğruysa dokunmaz.
        /// </summary>
        private static void SetSingleLayer(HostObjAttributes t, double width, ElementId matId)
        {
            var cs = t.GetCompoundStructure();
            if (cs != null && cs.LayerCount == 1 && Math.Abs(cs.GetWidth() - width) < 1e-6 && (matId == ElementId.InvalidElementId || cs.GetMaterialId(0) == matId)) return;
            cs.SetLayers(new List<CompoundStructureLayer> { new CompoundStructureLayer(width, MaterialFunctionAssignment.Structure, matId) });
            cs.SetNumberOfShellLayers(ShellLayerType.Exterior, 0);
            cs.SetNumberOfShellLayers(ShellLayerType.Interior, 0);
            cs.StructuralMaterialIndex = 0;
            t.SetCompoundStructure(cs);
        }

        /// <summary>
        /// kinds: ["slab","wall"] (varsayılan ikisi). dryRun varsayılan true. Tipler kalınlığa göre otomatik:
        /// "Claude BA Döşeme 100", "Claude BA Perde 300" (tek katmanlı, beton malzeme). Comments = "IFC:&lt;guid&gt;".
        /// </summary>
        private static object CreateConcreteFromIfc(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            string file = Str(args, "file") ?? Path.Combine(Log.Folder, "ifc_solids.json");
            if (!File.Exists(file)) throw new ArgumentException("Dosya yok: " + file + ". Önce: node tools/ifc-solids.js <ifc>");
            var all = JsonSerializer.Deserialize<List<Solid1>>(File.ReadAllText(file), new JsonSerializerOptions { IncludeFields = true });
            bool dryRun = Bool(args, "dryRun", true);
            var kinds = StrList(args, "kinds"); if (kinds.Count == 0) kinds = new List<string> { "slab", "wall" };
            var only = LongList(args, "ifcIds");
            bool skipExisting = Bool(args, "skipExisting", true);
            string matName = Str(args, "material");

            var existing = new HashSet<string>(new FilteredElementCollector(doc).WherePasses(IfcHostFilter())
                .Select(e => e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString())
                .Where(s => s != null && s.StartsWith("IFC:")).Select(s => s.Substring(4)));
            var sel = all.Where(s => kinds.Any(k => Same(k, s.kind)) && (only.Count == 0 || only.Contains(s.ifc))).ToList();
            int already = sel.Count(s => existing.Contains(s.guid));
            if (skipExisting) sel = sel.Where(s => !existing.Contains(s.guid)).ToList();

            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();
            Level LevelAtOrBelow(double zft) => levels.LastOrDefault(l => l.Elevation <= zft + FromMm(5)) ?? levels.First();

            var summary = sel.GroupBy(s => s.kind + " " + s.thickness.ToString(CultureInfo.InvariantCulture) + " mm")
                .Select(g => new { key = g.Key, count = g.Count() }).ToList();
            if (dryRun)
                return new { dryRun = true, file, selected = sel.Count, alreadyCreated = already, summary, note = "Oluşturmak için dryRun:false." };

            // malzeme
            var mats = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().ToList();
            var mat = (matName != null ? mats.FirstOrDefault(m => Same(m.Name, matName)) : null)
                      ?? mats.FirstOrDefault(m => m.Name.IndexOf("Cast-in-Place", StringComparison.OrdinalIgnoreCase) >= 0)
                      ?? mats.FirstOrDefault(m => m.Name.IndexOf("Concrete", StringComparison.OrdinalIgnoreCase) >= 0
                                                || m.Name.IndexOf("Beton", StringComparison.OrdinalIgnoreCase) >= 0);
            var matId = mat?.Id ?? ElementId.InvalidElementId;

            var created = new List<long>(); var fails = new List<object>(); var newTypes = new List<string>();
            var catcher = new FailureCatcher();
            using (var t = new Transaction(doc, "Claude: IFC'den " + sel.Count + " betonarme eleman"))
            {
                var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                t.Start();
                var floorTypes = new Dictionary<double, FloorType>(); var wallTypes = new Dictionary<double, WallType>();

                FloorType FloorTypeFor(double tMm)
                {
                    if (floorTypes.TryGetValue(tMm, out var ft)) return ft;
                    string n = "Claude BA Döşeme " + tMm.ToString(CultureInfo.InvariantCulture);
                    var all2 = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().ToList();
                    ft = all2.FirstOrDefault(x => Same(x.Name, n));
                    if (ft == null)
                    {
                        var src = all2.FirstOrDefault(x => !x.IsFoundationSlab && x.GetCompoundStructure() != null) ?? throw new InvalidOperationException("Modelde döşeme tipi yok.");
                        ft = (FloorType)src.Duplicate(n);
                        newTypes.Add(n);
                    }
                    SetSingleLayer(ft, FromMm(tMm), matId); // var olan tip yanlış kalınlıktaysa da düzeltir
                    return floorTypes[tMm] = ft;
                }
                WallType WallTypeFor(double tMm)
                {
                    if (wallTypes.TryGetValue(tMm, out var wt)) return wt;
                    string n = "Claude BA Perde " + tMm.ToString(CultureInfo.InvariantCulture);
                    var all2 = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().Where(x => x.Kind == WallKind.Basic).ToList();
                    wt = all2.FirstOrDefault(x => Same(x.Name, n));
                    if (wt == null)
                    {
                        var src = all2.FirstOrDefault() ?? throw new InvalidOperationException("Modelde temel duvar tipi yok.");
                        wt = (WallType)src.Duplicate(n);
                        wt.SetCompoundStructure(CompoundStructure.CreateSingleLayerCompoundStructure(MaterialFunctionAssignment.Structure, FromMm(tMm), matId));
                        try { wt.get_Parameter(BuiltInParameter.FUNCTION_PARAM)?.Set((int)WallFunction.Foundation); } catch { }
                        newTypes.Add(n);
                    }
                    return wallTypes[tMm] = wt;
                }

                foreach (var s in sel)
                {
                    try
                    {
                        Element el;
                        if (Same(s.kind, "slab"))
                        {
                            var lv = LevelAtOrBelow(FromMm(s.zTop));
                            CurveLoop ToLoop(double[][] ring)
                            {
                                var pts = new List<XYZ>();
                                foreach (var q in ring)
                                {
                                    var p = new XYZ(FromMm(q[0]), FromMm(q[1]), lv.Elevation);
                                    if (pts.Count == 0 || pts[pts.Count - 1].DistanceTo(p) > FromMm(1)) pts.Add(p);
                                }
                                if (pts.Count > 2 && pts[0].DistanceTo(pts[pts.Count - 1]) < FromMm(1)) pts.RemoveAt(pts.Count - 1);
                                var cl = new CurveLoop();
                                for (int i = 0; i < pts.Count; i++) cl.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
                                return cl;
                            }
                            var loops = new List<CurveLoop> { ToLoop(s.loop) };
                            if (s.holes != null) foreach (var h in s.holes) loops.Add(ToLoop(h)); // iç halkalar = döşeme boşlukları
                            var fl = Floor.Create(doc, loops, FloorTypeFor(s.thickness).Id, lv.Id, true, null, 0);
                            fl.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM).Set(FromMm(s.zTop) - lv.Elevation);
                            el = fl;
                        }
                        else
                        {
                            double zb2 = s.zBot2 ?? s.zBot, zt2 = s.zTop2 ?? s.zTop;
                            var lv = LevelAtOrBelow(FromMm(Math.Min(s.zBot, zb2)));
                            Wall w;
                            if (Math.Abs(zb2 - s.zBot) > 1 || Math.Abs(zt2 - s.zTop) > 1 || s.topPts is { Length: > 0 })
                            {
                                // eğimli üst/alt: düşey profil (p1 alt → p2 alt → p2 üst → p1 üst)
                                XYZ P(double[] p, double z) => new XYZ(FromMm(p[0]), FromMm(p[1]), FromMm(z));
                                var q = new List<XYZ> { P(s.p1, s.zBot), P(s.p2, zb2), P(s.p2, zt2) };
                                if (s.topPts != null)
                                {
                                    double len = Math.Sqrt(Math.Pow(s.p2[0] - s.p1[0], 2) + Math.Pow(s.p2[1] - s.p1[1], 2));
                                    foreach (var tp in s.topPts.OrderByDescending(v => v[0]))
                                        q.Add(P(new[] { s.p1[0] + (s.p2[0] - s.p1[0]) * tp[0] / len, s.p1[1] + (s.p2[1] - s.p1[1]) * tp[0] / len }, tp[1]));
                                }
                                q.Add(P(s.p1, s.zTop));
                                var prof = new List<Curve>();
                                for (int i = 0; i < q.Count; i++) prof.Add(Line.CreateBound(q[i], q[(i + 1) % q.Count]));
                                w = Wall.Create(doc, prof, WallTypeFor(s.thickness).Id, lv.Id, true);
                                // Revit profil duvarı yanlış Base Offset ile kuruyor (19 Kasım: −3600 → alt 4,75 m aşağı); alt kotu düzelt
                                w.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET)?.Set(FromMm(Math.Min(s.zBot, zb2)) - lv.Elevation);
                            }
                            else
                            {
                                var a = new XYZ(FromMm(s.p1[0]), FromMm(s.p1[1]), lv.Elevation);
                                var b = new XYZ(FromMm(s.p2[0]), FromMm(s.p2[1]), lv.Elevation);
                                w = Wall.Create(doc, Line.CreateBound(a, b), WallTypeFor(s.thickness).Id, lv.Id,
                                                FromMm(s.zTop - s.zBot), FromMm(s.zBot) - lv.Elevation, false, true);
                            }
                            w.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM)?.Set((int)WallLocationLine.WallCenterline);
                            WallUtils.DisallowWallJoinAtEnd(w, 0); WallUtils.DisallowWallJoinAtEnd(w, 1);
                            el = w;
                        }
                        el.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set("IFC:" + s.guid);
                        created.Add(el.Id.Value);
                    }
                    catch (Exception ex) { fails.Add(new { s.ifc, s.kind, error = ex.Message }); }
                }
                var st = t.Commit();
                if (st != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10), fails = fails.Take(10) };
            }
            return new
            {
                created = created.Count, firstIds = created.Take(20), summary, newTypes, material = mat?.Name,
                fails = fails.Take(20), failCount = fails.Count,
                warnings = catcher.Warnings.GroupBy(w => w).Select(g => g.Key + " (x" + g.Count() + ")").Take(10),
                undo = "Revit'te Ctrl+Z ile geri alınabilir."
            };
        }
    }
}
