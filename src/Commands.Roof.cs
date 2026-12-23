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
        /// <summary>
        /// Extrusion roof (Revit "Roof by Extrusion"): profil düşey YZ düzleminde [[y,z],...] mm (mutlak kot) çoklu çizgi,
        /// x ekseni boyunca xStartMm..xEndMm uzatılır. DİKKAT: profil = çatının ÜST yüzü (kalınlık aşağı); Level Offset
        /// extrusion çatıyı taşımaz, yanlışsa silip profili kaydırarak yeniden oluştur. Tip: typeName (yoksa ilk temel çatı tipinden çoğaltılır), tek katman
        /// thicknessMm, malzeme materialName (yoksa oluşturulur, colorRgb). Dönüş: id + gerçek kutu (profilin alt mı üst mü
        /// olduğunu doğrulamak için). Comments = comment.
        /// </summary>
        private static object CreateExtrusionRoof(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            if (!args.TryGetProperty("profile", out var pe) || pe.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("'profile' gerekli: [[y,z],...] mm");
            var prof = pe.EnumerateArray().Select(p => p.EnumerateArray().Select(v => v.GetDouble()).ToArray()).ToList();
            if (prof.Count < 2) throw new ArgumentException("profile en az 2 nokta");
            double x0 = Num(args, "xStartMm", 0), x1 = Num(args, "xEndMm", 1000);
            double tMm = Num(args, "thicknessMm", 50);
            string typeName = Str(args, "typeName") ?? ("Claude Çatı Panel " + tMm);
            string matName = Str(args, "materialName") ?? "Claude Sandviç Panel";
            string comment = Str(args, "comment");
            int[] rgb = { 230, 230, 220 };
            if (args.TryGetProperty("colorRgb", out var ce) && ce.ValueKind == JsonValueKind.Array)
                rgb = ce.EnumerateArray().Select(v => v.GetInt32()).ToArray();
            string levelName = Str(args, "level");

            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();
            double zMin = prof.Min(p => p[1]);
            var level = (levelName != null ? levels.FirstOrDefault(l => Same(l.Name, levelName)) : null)
                        ?? levels.LastOrDefault(l => l.Elevation <= FromMm(zMin) + FromMm(5)) ?? levels.First();
            var planView = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate) ?? throw new InvalidOperationException("Plan görünüşü yok.");

            var catcher = new FailureCatcher();
            long id; string typeInfo;
            using (var t = new Transaction(doc, "Claude: extrusion çatı " + typeName))
            {
                var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                t.Start();
                // malzeme
                var mat = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(m => Same(m.Name, matName));
                bool guncelle = Bool(args, "updateType", false);
                if (mat == null || guncelle)
                {
                    mat = mat ?? doc.GetElement(Material.Create(doc, matName)) as Material;
                    mat.Color = new Color((byte)rgb[0], (byte)rgb[1], (byte)rgb[2]);
                    mat.UseRenderAppearanceForShading = false;
                }
                // tip
                var types = new FilteredElementCollector(doc).OfClass(typeof(RoofType)).Cast<RoofType>().ToList();
                var rt = types.FirstOrDefault(r => Same(r.Name, typeName));
                if (rt == null)
                {
                    var src = types.FirstOrDefault(r => r.GetCompoundStructure() != null) ?? throw new InvalidOperationException("Modelde temel çatı tipi yok.");
                    rt = src.Duplicate(typeName) as RoofType;
                    typeInfo = "yeni tip: " + typeName + " (" + src.Name + " tipinden)";
                    SetSingleLayer(rt, FromMm(tMm), mat.Id);
                }
                else if (guncelle) { SetSingleLayer(rt, FromMm(tMm), mat.Id); typeInfo = "var olan tip güncellendi: " + typeName; }
                else typeInfo = "var olan tip olduğu gibi kullanıldı: " + typeName + " (değiştirmek için updateType:true)";

                // YZ düzlemi x = 0 (normal ±X); uzatma değerleri normal yönüne göre
                var rp = doc.Create.NewReferencePlane(new XYZ(0, 0, 0), new XYZ(0, FromMm(1000), 0), new XYZ(0, 0, FromMm(1000)), planView);
                rp.Name = "Claude çatı " + DateTime.Now.ToString("HHmmss");
                double sgn = rp.GetPlane().Normal.X >= 0 ? 1 : -1;
                var ca = new CurveArray();
                for (int i = 0; i + 1 < prof.Count; i++)
                    ca.Append(Line.CreateBound(new XYZ(0, FromMm(prof[i][0]), FromMm(prof[i][1])), new XYZ(0, FromMm(prof[i + 1][0]), FromMm(prof[i + 1][1]))));
                double s = FromMm(x0) * sgn, e = FromMm(x1) * sgn;
                var roof = doc.Create.NewExtrusionRoof(ca, rp, level, rt, Math.Min(s, e), Math.Max(s, e));
                if (comment != null) roof.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(comment);
                id = roof.Id.Value;
                if (t.Commit() != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors, warnings = catcher.Warnings };
            }
            var el = doc.GetElement(new ElementId(id));
            var bb = el.get_BoundingBox(null);
            double M(double f) => Math.Round(f * 304.8);
            return new
            {
                id, level = level.Name, type = typeInfo, material = matName,
                boxMm = bb == null ? null : new[] { M(bb.Min.X), M(bb.Min.Y), M(bb.Min.Z), M(bb.Max.X), M(bb.Max.Y), M(bb.Max.Z) },
                warnings = catcher.Warnings.Take(10), undo = "Ctrl+Z"
            };
        }
    }
}
