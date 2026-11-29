using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    internal static partial class Commands
    {
        /// <summary>
        /// Duvara kapı yerleştirir. doors:[{mark, wallId, typeId, p:[x,y] (açıklık ortası), openDir:[dx,dy], hingeDir:[dx,dy]?}]
        /// openDir: kanadın açıldığı yön; hingeDir: menteşe tarafı (çift kanatta verilmez).
        /// openSign/handSign: ailenin yön kuralı (+1: FacingOrientation = açılış, HandOrientation = menteşe yönü; -1: tersi).
        /// Aynı Mark'lı kapı aynı duvarda varsa yenisi konmaz, tipi/yeri/yönü güncellenir. Tek Transaction.
        /// </summary>
        private static object CreateDoors(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            if (!args.TryGetProperty("doors", out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0)
                throw new ArgumentException("'doors' gerekli: [{mark, wallId, typeId, p:[x,y], openDir, hingeDir}]");
            int openSign = Num(args, "openSign", 1) < 0 ? -1 : 1, handSign = Num(args, "handSign", 1) < 0 ? -1 : 1;
            string comment = Str(args, "comment");
            var existing = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Doors).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().ToList();
            var catcher = new FailureCatcher();
            var res = new List<object>(); int created = 0, updated = 0;
            using (var t = new Transaction(doc, "Claude: kapılar"))
            {
                t.Start();
                var fo = t.GetFailureHandlingOptions(); fo.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fo);
                foreach (var d in arr.EnumerateArray())
                {
                    string mark = Str(d, "mark");
                    XYZ Dir(string k) { if (!d.TryGetProperty(k, out var v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() < 2) return null; var x = new XYZ(v[0].GetDouble(), v[1].GetDouble(), 0); return x.GetLength() < 1e-9 ? null : x.Normalize(); }
                    var wall = doc.GetElement(new ElementId((long)Num(d, "wallId", -1))) as Wall;
                    var sym = doc.GetElement(new ElementId((long)Num(d, "typeId", -1))) as FamilySymbol;
                    if (wall == null || sym == null) { res.Add(new { mark, error = wall == null ? "duvar yok" : "tip yok" }); continue; }
                    if (!(wall.Location is LocationCurve lc) || !(lc.Curve is Line ln)) { res.Add(new { mark, error = "duvar düz değil" }); continue; }
                    var pe = d.GetProperty("p");
                    var lv = doc.GetElement(wall.LevelId) as Level;
                    var a = ln.GetEndPoint(0); var u = ln.Direction;
                    var raw = new XYZ(FromMm(pe[0].GetDouble()), FromMm(pe[1].GetDouble()), a.Z);
                    double s = (raw - a).DotProduct(u);
                    if (s < 0 || s > ln.Length) { res.Add(new { mark, error = "nokta duvar boyunun dışında" }); continue; }
                    var pt = a + u * s;
                    if (!sym.IsActive) { sym.Activate(); doc.Regenerate(); }
                    var fi = string.IsNullOrEmpty(mark) ? null : existing.FirstOrDefault(e => e.IsValidObject && e.Host?.Id == wall.Id && e.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString() == mark);
                    bool isNew = fi == null;
                    if (isNew) { fi = doc.Create.NewFamilyInstance(pt, sym, wall, lv, StructuralType.NonStructural); created++; }
                    else
                    {
                        updated++;
                        if (fi.Symbol.Id != sym.Id) fi.Symbol = sym;
                        if (fi.Location is LocationPoint lp) { var mv = u * (pt - lp.Point).DotProduct(u); if (mv.GetLength() > FromMm(0.2)) ElementTransformUtils.MoveElement(doc, fi.Id, mv); }
                    }
                    doc.Regenerate();
                    var open = Dir("openDir"); var hinge = Dir("hingeDir");
                    if (open != null && fi.CanFlipFacing && fi.FacingOrientation.DotProduct(open) * openSign < 0) { fi.flipFacing(); doc.Regenerate(); }
                    if (hinge != null && fi.CanFlipHand && fi.HandOrientation.DotProduct(hinge) * handSign < 0) { fi.flipHand(); doc.Regenerate(); }
                    if (!string.IsNullOrEmpty(mark)) fi.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(mark);
                    if (isNew && !string.IsNullOrEmpty(comment)) fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(comment);
                    var loc = (fi.Location as LocationPoint)?.Point;
                    res.Add(new
                    {
                        mark, id = fi.Id.Value, isNew, type = sym.Name, p = loc == null ? null : Mm(loc),
                        facing = new[] { Math.Round(fi.FacingOrientation.X), Math.Round(fi.FacingOrientation.Y) },
                        hand = new[] { Math.Round(fi.HandOrientation.X), Math.Round(fi.HandOrientation.Y) },
                        canFlip = new[] { fi.CanFlipFacing, fi.CanFlipHand }
                    });
                }
                if (t.Commit() != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10), doors = res };
            }
            return new { created, updated, doors = res, warnings = catcher.Warnings.GroupBy(x => x).Select(g => g.Key + " ×" + g.Count()).Take(10), undo = "Revit'te Ctrl+Z ile geri alınabilir." };
        }
    }
}
