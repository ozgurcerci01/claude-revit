using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    internal static partial class Commands
    {
        /// <summary>
        /// Korkuluk. list:true → korkuluk tipleri + küpeşte/tutamak tipleri (salt okunur).
        /// Yoksa tek Transaction: typeName (ad / içerir), paths: [{pts:[[x,y],...] mm, level, baseOffsetMm, flip}]
        /// (açık çoklu çizgi, döşeme üstüne), stairs: [id] (kolların iki yanına, Treads), comment.
        /// </summary>
        private static object CreateRailings(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var types = new FilteredElementCollector(doc).OfClass(typeof(RailingType)).Cast<RailingType>().ToList();
            if (Bool(args, "list", false))
            {
                string Nm(ElementId id) => id == null || id == ElementId.InvalidElementId ? null : doc.GetElement(id)?.Name;
                return new
                {
                    railingTypes = types.Select(t => new
                    {
                        id = t.Id.Value, name = t.Name, family = t.FamilyName,
                        topRail = new { id = t.TopRailType?.Value, name = Nm(t.TopRailType) },
                        primaryHandrail = new { id = t.PrimaryHandrailType?.Value, name = Nm(t.PrimaryHandrailType) },
                        secondaryHandrail = new { id = t.SecondaryHandrailType?.Value, name = Nm(t.SecondaryHandrailType) }
                    }).ToList(),
                    topRailTypes = new FilteredElementCollector(doc).OfClass(typeof(TopRailType)).Select(e => new { id = e.Id.Value, name = e.Name }).ToList(),
                    handRailTypes = new FilteredElementCollector(doc).OfClass(typeof(HandRailType)).Select(e => new { id = e.Id.Value, name = e.Name }).ToList(),
                    railingCount = new FilteredElementCollector(doc).OfClass(typeof(Railing)).GetElementCount()
                };
            }

            string typeName = Str(args, "typeName");
            if (string.IsNullOrEmpty(typeName)) throw new ArgumentException("'typeName' gerekli (list:true ile tiplere bak).");
            var rt = types.FirstOrDefault(x => x.Name == typeName)
                     ?? types.FirstOrDefault(x => x.Name.IndexOf(typeName, StringComparison.OrdinalIgnoreCase) >= 0)
                     ?? throw new ArgumentException($"Korkuluk tipi yok: {typeName}. Var olanlar: " + string.Join(", ", types.Select(x => x.Name)));
            string comment = Str(args, "comment");
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
            Level FindLevel(string s) => levels.FirstOrDefault(l => l.Name == s || l.Id.Value.ToString() == s)
                                         ?? throw new ArgumentException($"Kat bulunamadı: {s}");

            var made = new List<object>();
            var catcher = new FailureCatcher();
            using (var t = new Transaction(doc, "Claude: korkuluk"))
            {
                var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                t.Start();
                if (args.TryGetProperty("paths", out var paths) && paths.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in paths.EnumerateArray())
                    {
                        var lv = FindLevel(Str(p, "level") ?? "Asma Kat");
                        var pts = p.GetProperty("pts").EnumerateArray()
                            .Select(q => new XYZ(FromMm(q[0].GetDouble()), FromMm(q[1].GetDouble()), lv.Elevation)).ToList();
                        if (pts.Count < 2) throw new ArgumentException("Her yolda en az 2 nokta olmalı.");
                        var loop = new CurveLoop();
                        for (int i = 0; i < pts.Count - 1; i++) loop.Append(Line.CreateBound(pts[i], pts[i + 1]));
                        var r = Railing.Create(doc, loop, rt.Id, lv.Id);
                        double off = Num(p, "baseOffsetMm", 0);
                        if (off != 0) r.get_Parameter(BuiltInParameter.STAIRS_RAILING_HEIGHT_OFFSET)?.Set(FromMm(off));
                        if (Bool(p, "flip", false) && !r.Flipped) r.Flip();
                        string c = Str(p, "comment") ?? comment;
                        if (!string.IsNullOrEmpty(c)) r.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(c);
                        made.Add(new { id = r.Id.Value, path = Str(p, "ad"), lengthMm = Math.Round(ToMm(loop.GetExactLength())) });
                    }
                }
                foreach (var sid in LongList(args, "stairs"))
                {
                    var host = new ElementId(sid);
                    if (!(doc.GetElement(host) is Stairs)) throw new ArgumentException($"Merdiven değil: {sid}");
                    foreach (var id in Railing.Create(doc, host, rt.Id, RailingPlacementPosition.Treads))
                    {
                        var r = doc.GetElement(id);
                        if (!string.IsNullOrEmpty(comment)) r.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(comment);
                        made.Add(new { id = id.Value, stairs = sid });
                    }
                }
                if (t.Commit() != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10) };
            }
            return new { type = rt.Name, created = made.Count, railings = made, warnings = catcher.Warnings.Distinct().Take(10), undo = "Revit'te Ctrl+Z ile geri alınabilir." };
        }
    }
}
