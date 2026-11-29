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
        /// Döşeme şekil düzenleme (Revit "Modify Sub Elements"): köşe/nokta kotlarını değiştirir.
        /// args: floorId; points: [{x, y, offsetMm}] (x,y mm; offset döşemenin kendi üst kotuna göre, + yukarı).
        /// Nokta mevcut bir köşeye tolMm (varsayılan 300) içindeyse o köşe, değilse yeni nokta eklenir (AddPoint).
        /// reset:true önce şekli sıfırlar. points verilmezse sadece köşeleri listeler (salt okunur).
        /// </summary>
        private static object SetSlabShape(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            if (!args.TryGetProperty("floorId", out var fe) || !fe.TryGetInt64(out var fid))
                throw new ArgumentException("'floorId' gerekli.");
            var floor = doc.GetElement(new ElementId(fid)) as Floor
                        ?? throw new ArgumentException($"{fid} bir döşeme (Floor) değil.");
            double tol = FromMm(args.TryGetProperty("tolMm", out var te) ? te.GetDouble() : 300);
            bool reset = args.TryGetProperty("reset", out var re) && re.ValueKind == JsonValueKind.True;

            object List(SlabShapeEditor ed) => ed.SlabShapeVertices.Cast<SlabShapeVertex>()
                .Select(v => new { x = Math.Round(ToMm(v.Position.X)), y = Math.Round(ToMm(v.Position.Y)), z = Math.Round(ToMm(v.Position.Z)), type = v.VertexType.ToString() }).ToList();

            var pts = new List<(double x, double y, double off)>();
            if (args.TryGetProperty("points", out var pe) && pe.ValueKind == JsonValueKind.Array)
                foreach (var p in pe.EnumerateArray())
                    pts.Add((FromMm(p.GetProperty("x").GetDouble()), FromMm(p.GetProperty("y").GetDouble()), FromMm(p.GetProperty("offsetMm").GetDouble())));

            if (pts.Count == 0 && !reset)
            {
                var ed0 = floor.GetSlabShapeEditor();
                return new { floor = fid, enabled = ed0.IsEnabled, vertices = ed0.IsEnabled ? List(ed0) : null,
                             note = ed0.IsEnabled ? null : "Şekil düzenleme kapalı (düz döşeme). Köşeler için points ile değer verin." };
            }

            var done = new List<object>();
            var catcher = new FailureCatcher();
            using (var t = new Transaction(doc, $"Claude: döşeme şekli ({pts.Count} nokta)"))
            {
                var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                t.Start();
                var ed = floor.GetSlabShapeEditor();
                if (reset && ed.IsEnabled) ed.ResetSlabShape();
                // Enable sonrası köşeler regenerate olmadan listelenmiyor (ilk çağrıda "Could not add point" hatası)
                if (!ed.IsEnabled) { ed.Enable(); doc.Regenerate(); ed = floor.GetSlabShapeEditor(); }
                foreach (var (x, y, off) in pts)
                {
                    SlabShapeVertex best = null; double bd = double.MaxValue;
                    foreach (SlabShapeVertex v in ed.SlabShapeVertices)
                    {
                        double d = Math.Sqrt(Math.Pow(v.Position.X - x, 2) + Math.Pow(v.Position.Y - y, 2));
                        if (d < bd) { bd = d; best = v; }
                    }
                    bool added = false;
                    if (best == null || bd > tol)
                    {
                        double zTop = best?.Position.Z ?? 0;
                        best = ed.AddPoint(new XYZ(x, y, zTop));
                        added = true;
                        if (best == null) { done.Add(new { x = Math.Round(ToMm(x)), y = Math.Round(ToMm(y)), error = "nokta eklenemedi (döşeme dışında?)" }); continue; }
                    }
                    ed.ModifySubElement(best, off);
                    done.Add(new { x = Math.Round(ToMm(best.Position.X)), y = Math.Round(ToMm(best.Position.Y)), offsetMm = Math.Round(ToMm(off)), added });
                }
                var st = t.Commit();
                if (st != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10) };
            }
            var edA = floor.GetSlabShapeEditor();
            return new { floor = fid, points = done, vertices = List(edA), warnings = catcher.Warnings.Distinct().Take(10), undo = "Revit'te Ctrl+Z ile geri alınabilir." };
        }
    }
}
