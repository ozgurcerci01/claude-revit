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
        /// join_elements: ids → (1) duvar uçlarında birleşimi aç (create_concrete_from_ifc kapatıyor),
        /// (2) kutuları değen duvar–döşeme (ve wallJoins:false ise duvar–duvar) çiftlerini Join Geometry ile birleştir.
        /// Görüntüdeki ara çizgiler kaybolur, tek beton gibi görünür. Ctrl+Z ile geri alınır.
        private static object JoinElements(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var els = LongList(args, "ids").Select(i => doc.GetElement(new ElementId(i))).Where(e => e != null).Distinct().ToList();
            if (els.Count == 0) throw new ArgumentException("'ids' gerekli (geçerli eleman yok).");
            bool wallJoins = !(args.TryGetProperty("wallJoins", out var wj) && wj.ValueKind == JsonValueKind.False);
            bool geom = !(args.TryGetProperty("joinGeometry", out var jg) && jg.ValueKind == JsonValueKind.False);
            var walls = els.OfType<Wall>().ToList();
            var catcher = new FailureCatcher();
            int allowed = 0, joined = 0, already = 0; var fails = new List<string>();
            using (var t = new Transaction(doc, $"Claude: {els.Count} eleman birleştir"))
            {
                t.Start();
                var o = t.GetFailureHandlingOptions(); o.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(o);
                if (wallJoins)
                    foreach (var w in walls)
                        for (int end = 0; end < 2; end++)
                            if (!WallUtils.IsWallJoinAllowedAtEnd(w, end)) { WallUtils.AllowWallJoinAtEnd(w, end); allowed++; }
                doc.Regenerate();
                if (geom)
                {
                    double tol = FromMm(1);
                    var boxes = els.ToDictionary(e => e.Id, e => e.get_BoundingBox(null));
                    for (int i = 0; i < els.Count; i++)
                        for (int j = i + 1; j < els.Count; j++)
                        {
                            Element a = els[i], b = els[j];
                            if (wallJoins && a is Wall && b is Wall) continue; // duvar birleşimi halleder
                            var ba = boxes[a.Id]; var bb = boxes[b.Id];
                            if (ba == null || bb == null) continue;
                            if (ba.Min.X > bb.Max.X + tol || bb.Min.X > ba.Max.X + tol || ba.Min.Y > bb.Max.Y + tol || bb.Min.Y > ba.Max.Y + tol || ba.Min.Z > bb.Max.Z + tol || bb.Min.Z > ba.Max.Z + tol) continue;
                            try
                            {
                                if (JoinGeometryUtils.AreElementsJoined(doc, a, b)) { already++; continue; }
                                JoinGeometryUtils.JoinGeometry(doc, a, b); joined++;
                            }
                            catch (Exception ex) { fails.Add($"{a.Id.Value}-{b.Id.Value}: {ex.Message}"); }
                        }
                }
                if (t.Commit() != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10) };
            }
            return new
            {
                elements = els.Count, wallEndsAllowed = allowed, geometryJoined = joined, alreadyJoined = already,
                failCount = fails.Count, fails = fails.Take(10), warnings = catcher.Warnings.Distinct().Take(10),
                undo = "Revit'te Ctrl+Z ile geri alınabilir."
            };
        }
    }
}
