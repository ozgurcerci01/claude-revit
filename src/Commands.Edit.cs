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
        private static double[] Mm(XYZ p) => new[] { ToMm(p.X), ToMm(p.Y), ToMm(p.Z) };

        /// get_locations: ids → konum (çizgi uçları veya nokta, mm) ve sınır kutusu. Salt okunur.
        private static object GetLocations(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var ids = LongList(args, "ids");
            if (ids.Count == 0) throw new ArgumentException("'ids' gerekli.");
            var res = new List<object>();
            foreach (var i in ids)
            {
                var e = doc.GetElement(new ElementId(i));
                if (e == null) { res.Add(new { id = i, error = "bulunamadı" }); continue; }
                object loc = null;
                if (e.Location is LocationCurve lc)
                {
                    var c = lc.Curve;
                    loc = new { p1 = Mm(c.GetEndPoint(0)), p2 = Mm(c.GetEndPoint(1)), lengthMm = ToMm(c.Length) };
                }
                else if (e.Location is LocationPoint lp) loc = new { point = Mm(lp.Point), rotationDeg = Math.Round(lp.Rotation * 180 / Math.PI, 2) };
                if (loc == null && e is Opening op && op.IsRectBoundary && op.BoundaryRect?.Count == 2)
                    loc = new { rectMin = Mm(op.BoundaryRect[0]), rectMax = Mm(op.BoundaryRect[1]), hostId = op.Host?.Id.Value };
                var bb = e.get_BoundingBox(null);
                double? width = (e as Wall)?.Width is double w ? ToMm(w) : (double?)null;
                string locLine = (e as Wall)?.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM)?.AsValueString();
                res.Add(new
                {
                    id = i, category = e.Category?.Name, name = e.Name,
                    location = loc, wallWidthMm = width, locationLine = locLine,
                    bboxMin = bb == null ? null : Mm(bb.Min), bboxMax = bb == null ? null : Mm(bb.Max)
                });
            }
            return new { count = res.Count, elements = res };
        }

        /// move_elements: ids + vectorMm [dx,dy(,dz)]. Tek işlem.
        private static object MoveElements(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var ids = LongList(args, "ids").Select(i => new ElementId(i)).Where(i => doc.GetElement(i) != null).ToList();
            if (ids.Count == 0) throw new ArgumentException("'ids' gerekli (geçerli eleman yok).");
            if (!args.TryGetProperty("vectorMm", out var v) || v.GetArrayLength() < 2) throw new ArgumentException("'vectorMm' gerekli: [dx,dy] veya [dx,dy,dz].");
            var vec = new XYZ(FromMm(v[0].GetDouble()), FromMm(v[1].GetDouble()), v.GetArrayLength() > 2 ? FromMm(v[2].GetDouble()) : 0);
            var catcher = new FailureCatcher();
            using (var t = new Transaction(doc, $"Claude: {ids.Count} eleman taşı"))
            {
                t.Start();
                var o = t.GetFailureHandlingOptions(); o.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(o);
                ElementTransformUtils.MoveElements(doc, ids, vec);
                if (t.Commit() != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10) };
            }
            return new { moved = ids.Count, warnings = catcher.Warnings.Distinct().Take(10), undo = "Revit'te Ctrl+Z ile geri alınabilir." };
        }

        /// create_wall_opening: wallId, p1/p2 [x,y] (duvar boyunca iki uç, eksene izdüşürülür), bottomMm (duvar tabanından), heightMm.
        private static object CreateWallOpening(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            if (!args.TryGetProperty("wallId", out var we) || !we.TryGetInt64(out var wid)) throw new ArgumentException("'wallId' gerekli.");
            var wall = doc.GetElement(new ElementId(wid)) as Wall ?? throw new ArgumentException($"{wid} bir duvar değil.");
            if (!(wall.Location is LocationCurve lc) || !(lc.Curve is Line ln)) throw new ArgumentException("Duvar düz değil.");
            XYZ Pt(string k) { if (!args.TryGetProperty(k, out var p) || p.GetArrayLength() < 2) throw new ArgumentException($"'{k}' gerekli: [x,y] mm."); return new XYZ(FromMm(p[0].GetDouble()), FromMm(p[1].GetDouble()), 0); }
            double bottom = FromMm(Num(args, "bottomMm", 0)), height = FromMm(Num(args, "heightMm", 2100));
            if (height <= 0) throw new ArgumentException("'heightMm' > 0 olmalı.");
            var lv = doc.GetElement(wall.LevelId) as Level;
            double baseZ = (lv?.Elevation ?? 0) + (wall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET)?.AsDouble() ?? 0);
            var o = ln.GetEndPoint(0); var d = (ln.GetEndPoint(1) - o).Normalize(); var o2 = new XYZ(o.X, o.Y, 0);
            double s1 = (Pt("p1") - o2).DotProduct(d), s2 = (Pt("p2") - o2).DotProduct(d);
            if (Math.Abs(s1 - s2) < FromMm(10)) throw new ArgumentException("p1 ile p2 duvar boyunca çok yakın.");
            var a = new XYZ(o.X + d.X * Math.Min(s1, s2), o.Y + d.Y * Math.Min(s1, s2), baseZ + bottom);
            var b = new XYZ(o.X + d.X * Math.Max(s1, s2), o.Y + d.Y * Math.Max(s1, s2), baseZ + bottom + height);
            string comment = Str(args, "comment");
            var catcher = new FailureCatcher(); Opening op;
            using (var t = new Transaction(doc, "Claude: duvar boşluğu"))
            {
                t.Start();
                var fo = t.GetFailureHandlingOptions(); fo.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fo);
                op = doc.Create.NewOpening(wall, a, b);
                if (!string.IsNullOrEmpty(comment)) op.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(comment);
                if (t.Commit() != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10) };
            }
            return new { id = op.Id.Value, wallId = wid, min = Mm(a), max = Mm(b), widthMm = ToMm(Math.Abs(s2 - s1)),
                         warnings = catcher.Warnings.Distinct().Take(10), undo = "Revit'te Ctrl+Z ile geri alınabilir." };
        }

        /// set_wall_ends: walls:[{id, p1:[x,y]?, p2:[x,y]?}] → konum çizgisinin uçlarını değiştirir (verilmeyen uç yerinde kalır; z korunur).
        private static object SetWallEnds(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            if (!args.TryGetProperty("walls", out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0)
                throw new ArgumentException("'walls' gerekli: [{id, p1:[x,y], p2:[x,y]}]");
            var catcher = new FailureCatcher();
            var done = new List<object>();
            using (var t = new Transaction(doc, "Claude: duvar uçları"))
            {
                t.Start();
                var o = t.GetFailureHandlingOptions(); o.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(o);
                foreach (var w in arr.EnumerateArray())
                {
                    long id = w.GetProperty("id").GetInt64();
                    var e = doc.GetElement(new ElementId(id));
                    if (!(e?.Location is LocationCurve lc) || !(lc.Curve is Line)) { done.Add(new { id, error = "düz konum çizgisi yok" }); continue; }
                    var a = lc.Curve.GetEndPoint(0); var b = lc.Curve.GetEndPoint(1);
                    XYZ P(string k, XYZ old) => w.TryGetProperty(k, out var p) && p.ValueKind == JsonValueKind.Array
                        ? new XYZ(FromMm(p[0].GetDouble()), FromMm(p[1].GetDouble()), old.Z) : old;
                    var na = P("p1", a); var nb = P("p2", b);
                    if (na.DistanceTo(nb) < FromMm(10)) { done.Add(new { id, error = "uçlar çok yakın" }); continue; }
                    // Birleşik uç Revit tarafından eski duvara geri çekilebiliyor: değişen uçta birleşimi kapat, taşı, yeniden aç
                    var wl = e as Wall; var reopen = new System.Collections.Generic.List<int>();
                    if (wl != null)
                    {
                        if (na.DistanceTo(a) > FromMm(0.1) && WallUtils.IsWallJoinAllowedAtEnd(wl, 0)) { WallUtils.DisallowWallJoinAtEnd(wl, 0); reopen.Add(0); }
                        if (nb.DistanceTo(b) > FromMm(0.1) && WallUtils.IsWallJoinAllowedAtEnd(wl, 1)) { WallUtils.DisallowWallJoinAtEnd(wl, 1); reopen.Add(1); }
                        if (reopen.Count > 0) doc.Regenerate();
                    }
                    lc.Curve = Line.CreateBound(na, nb);
                    // disallowJoin:true → değişen uçta birleşim KAPALI kalır (ör. hatıl kolon yüzünde bitsin, köşeye geri çekilmesin)
                    bool keep = w.TryGetProperty("disallowJoin", out var dj) && dj.ValueKind == JsonValueKind.True;
                    if (keep && wl != null)
                    {
                        if (na.DistanceTo(a) > FromMm(0.1) && WallUtils.IsWallJoinAllowedAtEnd(wl, 0)) WallUtils.DisallowWallJoinAtEnd(wl, 0);
                        if (nb.DistanceTo(b) > FromMm(0.1) && WallUtils.IsWallJoinAllowedAtEnd(wl, 1)) WallUtils.DisallowWallJoinAtEnd(wl, 1);
                    }
                    if (reopen.Count > 0) { doc.Regenerate(); if (!keep) foreach (var k in reopen) WallUtils.AllowWallJoinAtEnd(wl, k); }
                    done.Add(new { id, p1 = Mm(na), p2 = Mm(nb), oldP1 = Mm(a), oldP2 = Mm(b) });
                }
                if (t.Commit() != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10) };
            }
            return new { walls = done, warnings = catcher.Warnings.Distinct().Take(10), undo = "Revit'te Ctrl+Z ile geri alınabilir." };
        }
    }
}
