using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    /// <summary>tools/ifc-plates.js çıktısından levhaları DirectShape (katı ekstrüzyon) olarak oluşturur.</summary>
    internal static partial class Commands
    {
#pragma warning disable CS0649
        private class Plate1 { public string guid, cls, name, prof, mat; public double[][] loop; public double[] ext; }
#pragma warning restore CS0649

        /// <summary>file (varsayılan ifc_plates.json), dryRun varsayılan true. Comments = "IFC:&lt;guid&gt;", tekrar çalışınca var olanı atlar.</summary>
        private static object CreatePlatesFromIfc(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            bool dryRun = Bool(args, "dryRun", true);
            string file = Str(args, "file") ?? Path.Combine(Log.Folder, "ifc_plates.json");
            if (!File.Exists(file)) throw new FileNotFoundException("Levha dosyası yok (tools/ifc-plates.js ile üret): " + file);
            var plates = JsonSerializer.Deserialize<List<Plate1>>(File.ReadAllText(file), new JsonSerializerOptions { IncludeFields = true });

            var existing = new HashSet<string>(new FilteredElementCollector(doc).WherePasses(IfcHostFilter())
                .Select(e => e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString())
                .Where(s => s != null && s.StartsWith("IFC:")).Select(s => s.Substring(4)));
            var todo = plates.Where(p => !existing.Contains(p.guid)).ToList();

            // kategori: Structural Plates → Structural Connections → Generic Models
            ElementId catId = new[] { BuiltInCategory.OST_StructConnectionPlates, BuiltInCategory.OST_StructConnections, BuiltInCategory.OST_GenericModel }
                .Select(c => new ElementId(c)).First(c => DirectShape.IsValidCategoryId(c, doc));
            string catName = Category.GetCategory(doc, catId)?.Name;

            var groups = todo.GroupBy(p => $"{p.name} {p.prof} {p.mat}").Select(g => new { group = g.Key, count = g.Count() }).ToList();
            if (dryRun)
                return new { dryRun = true, inFile = plates.Count, alreadyInModel = plates.Count - todo.Count, toCreate = todo.Count, category = catName, groups, note = "Uygulamak için dryRun:false." };

            var mats = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().ToList();
            var created = new List<long>(); var errors = new List<string>();
            var catcher = new FailureCatcher();
            using (var t = new Transaction(doc, "Claude: IFC levhaları"))
            {
                var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                t.Start();
                foreach (var p in todo)
                {
                    try
                    {
                        var matId = mats.FirstOrDefault(m => m.Name == p.mat)?.Id ?? ElementId.InvalidElementId;
                        var pts = p.loop.Select(v => new XYZ(FromMm(v[0]), FromMm(v[1]), FromMm(v[2]))).ToList();
                        // çok yakın noktaları at (Revit kısa eğri toleransı)
                        var clean = new List<XYZ>();
                        foreach (var q in pts) if (clean.Count == 0 || clean[^1].DistanceTo(q) > doc.Application.ShortCurveTolerance * 1.5) clean.Add(q);
                        if (clean.Count > 2 && clean[0].DistanceTo(clean[^1]) <= doc.Application.ShortCurveTolerance * 1.5) clean.RemoveAt(clean.Count - 1);
                        if (clean.Count < 3) { errors.Add(p.guid + ": çokgen çok küçük"); continue; }
                        var loop = new CurveLoop();
                        for (int i = 0; i < clean.Count; i++) loop.Append(Line.CreateBound(clean[i], clean[(i + 1) % clean.Count]));
                        var ext = new XYZ(FromMm(p.ext[0]), FromMm(p.ext[1]), FromMm(p.ext[2]));
                        double depth = ext.GetLength();
                        var solid = GeometryCreationUtilities.CreateExtrusionGeometry(new[] { loop }, ext.Normalize(), depth, new SolidOptions(matId, ElementId.InvalidElementId));
                        var ds = DirectShape.CreateElement(doc, catId);
                        ds.ApplicationId = "ClaudeRevit";
                        ds.ApplicationDataId = p.guid;
                        ds.SetShape(new GeometryObject[] { solid });
                        ds.SetName(p.prof);
                        ds.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set("IFC:" + p.guid);
                        created.Add(ds.Id.Value);
                    }
                    catch (Exception ex) { errors.Add($"{p.guid} {p.prof}: {ex.Message}"); }
                }
                if (t.Commit() != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10) };
            }
            return new
            {
                created = created.Count, firstIds = created.Take(10), category = catName, groups,
                errorCount = errors.Count, errors = errors.Take(10), warnings = catcher.Warnings.Distinct().Take(5),
                undo = "Revit'te Ctrl+Z ile geri alınabilir; ya da delete_ifc_members."
            };
        }
    }
}
