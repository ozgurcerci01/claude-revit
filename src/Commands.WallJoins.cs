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
        /// wall_joins (salt okunur): ids → her duvar ucunda birleşim izni, birleştiği duvarlar ve
        /// duvarın gerçek gövdesinin taban izi (alt yatay yüzlerin köşeleri, mm). Köşe/T birleşimini ölçmek için.
        private static object WallJoins(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var ids = LongList(args, "ids");
            if (ids.Count == 0) throw new ArgumentException("'ids' gerekli.");
            var res = new List<object>();
            foreach (var i in ids)
            {
                if (!(doc.GetElement(new ElementId(i)) is Wall w)) { res.Add(new { id = i, error = "duvar değil" }); continue; }
                var ends = new List<object>();
                if (w.Location is LocationCurve lc)
                    for (int e = 0; e < 2; e++)
                    {
                        var j = new List<long>();
                        try { foreach (Element o in lc.get_ElementsAtJoin(e)) if (o.Id != w.Id) j.Add(o.Id.Value); } catch { }
                        ends.Add(new { p = Mm(lc.Curve.GetEndPoint(e)), allowed = WallUtils.IsWallJoinAllowedAtEnd(w, e), joined = j, joinType = lc.get_JoinType(e).ToString() });
                    }
                var foot = new List<object>(); int solids = 0; double vol = 0;
                foreach (var g in w.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine }))
                {
                    if (!(g is Solid s) || s.Faces.Size == 0) continue;
                    solids++; vol += s.Volume;
                    foreach (Face f in s.Faces)
                    {
                        if (!(f is PlanarFace pf) || pf.FaceNormal.Z > -0.999) continue;
                        foreach (var loop in pf.GetEdgesAsCurveLoops())
                            foot.Add(new { z = Math.Round(ToMm(pf.Origin.Z), 1), pts = loop.Select(c => c.GetEndPoint(0)).Select(p => new[] { Math.Round(ToMm(p.X), 1), Math.Round(ToMm(p.Y), 1) }).ToList() });
                    }
                }
                res.Add(new { id = i, type = w.Name, ends, solids, volM3 = Math.Round(vol * 0.0283168466, 3), foot });
            }
            return new { walls = res };
        }
    }
}
