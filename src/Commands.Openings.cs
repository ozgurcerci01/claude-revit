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
        /// Döşemeye (Floor) dikey boşluk açar (Revit "Opening by Face/Vertical"). Döşeme silinmez.
        /// args: floorId, loops: [[[x,y],[x,y],...], ...] mm (her halka ayrı boşluk), comment (isteğe bağlı).
        /// Tek Transaction.
        /// </summary>
        private static object CreateFloorOpening(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            if (!args.TryGetProperty("floorId", out var fe) || !fe.TryGetInt64(out var fid))
                throw new ArgumentException("'floorId' gerekli.");
            var floor = doc.GetElement(new ElementId(fid)) as HostObject
                        ?? throw new ArgumentException($"{fid} bir döşeme/çatı değil.");
            if (!(floor is Floor) && !(floor is RoofBase)) throw new ArgumentException($"{fid} bir döşeme/çatı değil.");
            if (!args.TryGetProperty("loops", out var le) || le.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("'loops' gerekli: [[[x,y],...], ...] mm.");

            var loops = new List<List<XYZ>>();
            foreach (var l in le.EnumerateArray())
            {
                var pts = new List<XYZ>();
                foreach (var p in l.EnumerateArray())
                {
                    var n = p.EnumerateArray().Select(x => x.GetDouble()).ToArray();
                    if (n.Length < 2) throw new ArgumentException("Her nokta [x,y] olmalı.");
                    var q = new XYZ(FromMm(n[0]), FromMm(n[1]), 0);
                    if (pts.Count == 0 || pts[pts.Count - 1].DistanceTo(q) > FromMm(1)) pts.Add(q);
                }
                if (pts.Count > 2 && pts[0].DistanceTo(pts[pts.Count - 1]) < FromMm(1)) pts.RemoveAt(pts.Count - 1);
                if (pts.Count < 3) throw new ArgumentException("Her halkada en az 3 nokta olmalı.");
                loops.Add(pts);
            }
            string comment = Str(args, "comment");

            var res = new List<object>();
            var catcher = new FailureCatcher();
            using (var t = new Transaction(doc, $"Claude: döşemeye {loops.Count} boşluk"))
            {
                var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                t.Start();
                foreach (var pts in loops)
                {
                    var ca = new CurveArray();
                    for (int i = 0; i < pts.Count; i++) ca.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
                    var op = doc.Create.NewOpening(floor, ca, floor is Floor); // çatıda düşey boşluk (true → "Cannot have overlapping lines")
                    if (!string.IsNullOrEmpty(comment))
                        op.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(comment);
                    res.Add(new { id = op.Id.Value, points = pts.Count });
                }
                var st = t.Commit();
                if (st != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10) };
            }
            return new { floor = fid, openings = res, warnings = catcher.Warnings.Distinct().Take(10), undo = "Revit'te Ctrl+Z ile geri alınabilir." };
        }
    }
}
