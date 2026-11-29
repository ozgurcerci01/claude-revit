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
        /// Asma tavan. list:true → tavan tipleri (salt okunur).
        /// Yoksa tek Transaction: typeName, level, heightMm (kattan), ceilings: [{loops:[[[x,y],...] dış, ...boşluklar], comment}].
        /// </summary>
        private static object CreateCeilings(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var types = new FilteredElementCollector(doc).OfClass(typeof(CeilingType)).Cast<CeilingType>().ToList();
            if (Bool(args, "list", false))
                return new
                {
                    ceilingTypes = types.Select(t => new { id = t.Id.Value, name = t.Name, family = t.FamilyName }).ToList(),
                    ceilingCount = new FilteredElementCollector(doc).OfClass(typeof(Ceiling)).GetElementCount()
                };

            string typeName = Str(args, "typeName") ?? throw new ArgumentException("'typeName' gerekli (list:true ile bak).");
            var ct = types.FirstOrDefault(x => x.Name == typeName)
                     ?? types.FirstOrDefault(x => x.Name.IndexOf(typeName, StringComparison.OrdinalIgnoreCase) >= 0)
                     ?? throw new ArgumentException($"Tavan tipi yok: {typeName}. Var olanlar: " + string.Join(", ", types.Select(x => x.Name)));
            string lvName = Str(args, "level") ?? "Zemin Kat";
            var lv = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                .FirstOrDefault(l => l.Name == lvName || l.Id.Value.ToString() == lvName) ?? throw new ArgumentException($"Kat bulunamadı: {lvName}");
            double h = FromMm(Num(args, "heightMm", 2800));
            if (!args.TryGetProperty("ceilings", out var cs) || cs.ValueKind != JsonValueKind.Array) throw new ArgumentException("'ceilings' gerekli.");

            var made = new List<object>();
            var catcher = new FailureCatcher();
            using (var t = new Transaction(doc, "Claude: asma tavan"))
            {
                var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                t.Start();
                foreach (var c in cs.EnumerateArray())
                {
                    var loops = new List<CurveLoop>();
                    foreach (var lp in c.GetProperty("loops").EnumerateArray())
                    {
                        var pts = lp.EnumerateArray().Select(q => new XYZ(FromMm(q[0].GetDouble()), FromMm(q[1].GetDouble()), lv.Elevation)).ToList();
                        var loop = new CurveLoop();
                        for (int i = 0; i < pts.Count; i++) loop.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
                        loops.Add(loop);
                    }
                    var ce = Ceiling.Create(doc, loops, ct.Id, lv.Id);
                    ce.get_Parameter(BuiltInParameter.CEILING_HEIGHTABOVELEVEL_PARAM)?.Set(h);
                    string cm = Str(c, "comment") ?? Str(args, "comment");
                    if (!string.IsNullOrEmpty(cm)) ce.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(cm);
                    made.Add(new { id = ce.Id.Value, loops = loops.Count });
                }
                if (t.Commit() != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10) };
            }
            return new { type = ct.Name, level = lv.Name, heightMm = ToMm(h), created = made, warnings = catcher.Warnings.Distinct().Take(10), undo = "Revit'te Ctrl+Z ile geri alınabilir." };
        }
    }
}
