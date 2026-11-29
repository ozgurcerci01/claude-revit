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
        /// get_floor_boundary: floorId → döşeme çiziminin (sketch) halkaları [[x,y],...] mm. Salt okunur.
        private static object GetFloorBoundary(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            long id = (long)Num(args, "floorId", -1);
            var fl = doc.GetElement(new ElementId(id)) as Floor ?? throw new ArgumentException($"{id} bir döşeme değil.");
            var sk = doc.GetElement(fl.SketchId) as Sketch ?? throw new InvalidOperationException("Döşemenin çizimi okunamadı.");
            var loops = new List<object>();
            foreach (CurveArray ca in sk.Profile)
            {
                var pts = new List<double[]>();
                foreach (Curve c in ca) { var p = c.GetEndPoint(0); pts.Add(new[] { Math.Round(ToMm(p.X)), Math.Round(ToMm(p.Y)) }); }
                loops.Add(pts);
            }
            return new { floorId = id, loopCount = loops.Count, loops };
        }

        /// set_floor_boundary: floorId, loop [[x,y],...] (dış hat, mm), holes [[[x,y],...],...] (isteğe bağlı).
        /// Döşemenin çizimini (Edit Boundary) yeniden yazar; id, tip ve parametreler korunur.
        /// Shape Editing noktaları Revit'te sıfırlanabilir: gerekirse set_slab_shape ile yeniden uygula.
        private static object SetFloorBoundary(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            long id = (long)Num(args, "floorId", -1);
            var fl = doc.GetElement(new ElementId(id)) as Floor ?? throw new ArgumentException($"{id} bir döşeme değil.");
            List<List<double[]>> ReadLoops(string key, bool single)
            {
                var res = new List<List<double[]>>();
                if (!args.TryGetProperty(key, out var a) || a.ValueKind != JsonValueKind.Array) return res;
                IEnumerable<JsonElement> loops = single ? new[] { a } : a.EnumerateArray();
                foreach (var l in loops) res.Add(l.EnumerateArray().Select(p => new[] { p[0].GetDouble(), p[1].GetDouble() }).ToList());
                return res;
            }
            var outer = ReadLoops("loop", true);
            if (outer.Count == 0 || outer[0].Count < 3) throw new ArgumentException("'loop' gerekli: en az 3 nokta [[x,y],...] mm.");
            var all = outer.Concat(ReadLoops("holes", false)).ToList();
            // 20 Kasım: taşıyıcı (Structural) döşemede eski çizgileri silince açıklık yönü (span direction) kayboluyor →
            // "Structural floor span direction not specified" (DocumentCorruption) → SketchEditScope geri alınırken Revit çöktü.
            var sp = fl.get_Parameter(BuiltInParameter.FLOOR_PARAM_IS_STRUCTURAL);
            if (sp != null && sp.AsInteger() == 1)
                throw new ArgumentException($"{id} taşıyıcı (Structural) döşeme: sınır düzenleme Revit'i çökertiyor. Döşemeyi silip yeniden oluştur.");

            var catcher = new FailureCatcher();
            var scope = new SketchEditScope(doc, "Claude: döşeme sınırı");
            scope.Start(fl.SketchId);
            try
            {
                using (var t = new Transaction(doc, "Claude: döşeme sınırı çizgileri"))
                {
                    t.Start();
                    var sk = doc.GetElement(fl.SketchId) as Sketch;
                    double z = sk.SketchPlane.GetPlane().Origin.Z;
                    var old = sk.GetAllElements().Where(eid => doc.GetElement(eid) is CurveElement).ToList();
                    doc.Delete(old);
                    foreach (var l in all)
                        for (int i = 0; i < l.Count; i++)
                        {
                            var a = new XYZ(FromMm(l[i][0]), FromMm(l[i][1]), z);
                            var b = new XYZ(FromMm(l[(i + 1) % l.Count][0]), FromMm(l[(i + 1) % l.Count][1]), z);
                            if (a.DistanceTo(b) < FromMm(1)) continue;
                            doc.Create.NewModelCurve(Line.CreateBound(a, b), sk.SketchPlane);
                        }
                    t.Commit();
                }
                scope.Commit(catcher);
            }
            catch
            {
                if (scope.IsActive) scope.Cancel();
                throw;
            }
            return new { floorId = id, loops = all.Count, points = all.Sum(l => l.Count), warnings = catcher.Warnings.Distinct().Take(10),
                         errors = catcher.Errors.Distinct().Take(10), note = "Eğimli döşemede şekil noktalarını set_slab_shape ile kontrol et.", undo = "Ctrl+Z ile geri alınabilir." };
        }
    }
}
